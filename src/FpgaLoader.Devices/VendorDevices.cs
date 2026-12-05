using System.Security.Cryptography;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Jtag;

namespace FpgaLoader.Devices;

/// <summary>Shared JTAG scan helpers (bit-reversal and optional multi-TAP BYPASS wrapping) for vendor drivers.</summary>
internal static class DeviceJtagHelpers
{
    private static readonly byte[] BitReverseTable = BuildBitReverseTable();

    public static byte[] ReverseBitsPerByte(ReadOnlySpan<byte> input)
    {
        byte[] output = new byte[input.Length];
        for (int i = 0; i < input.Length; i++)
            output[i] = BitReverseTable[input[i]];
        return output;
    }

    public static string Sha256Hex(ReadOnlySpan<byte> data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    public static void AppendIr(JtagBatchBuilder builder, JtagChainSelection? chain, int irWidth, ulong opcode)
    {
        if (chain is not null)
        {
            byte[] packed = chain.PackInstruction(opcode);
            builder.ShiftIr(chain.TotalIrBits, packed);
        }
        else
        {
            byte[] bytes = BitConverter.GetBytes(opcode);
            builder.ShiftIr(irWidth, bytes);
        }
    }

    public static JtagTdoHandle AppendDr(
        JtagBatchBuilder builder,
        JtagChainSelection? chain,
        int bitCount,
        ReadOnlySpan<byte> data,
        bool captureTdo = false)
    {
        if (chain is not null)
        {
            byte[] packed = chain.PackData(bitCount, data);
            return builder.ShiftDr(chain.PackDataBitCount(bitCount), packed, captureTdo);
        }
        return builder.ShiftDr(bitCount, data, captureTdo);
    }

    public static uint DecodeSelectedDrU32(JtagTdoHandle handle, JtagBatchResult result, JtagChainSelection? chain, int bits = 32)
    {
        if (chain is null)
            return (uint)handle.ReadUInt64(result);
        byte[] unpacked = chain.UnpackData(bits, handle.Slice(result));
        uint val = 0;
        for (int i = 0; i < Math.Min(4, unpacked.Length); i++)
            val |= (uint)unpacked[i] << (8 * i);
        return val;
    }

    public static ulong DecodeSelectedDrU64(JtagTdoHandle handle, JtagBatchResult result, JtagChainSelection? chain, int bits = 64)
    {
        if (chain is null)
            return handle.ReadUInt64(result);
        byte[] unpacked = chain.UnpackData(bits, handle.Slice(result));
        ulong val = 0;
        for (int i = 0; i < Math.Min(8, unpacked.Length); i++)
            val |= (ulong)unpacked[i] << (8 * i);
        return val;
    }

    private static byte[] BuildBitReverseTable()
    {
        byte[] tbl = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            byte b = (byte)i, r = 0;
            for (int bit = 0; bit < 8; bit++)
            {
                r = (byte)((r << 1) | (b & 1));
                b >>= 1;
            }
            tbl[i] = r;
        }
        return tbl;
    }
}

/// <summary>
/// Clean-room Gowin FPGA driver (GW1N / GW2A / GW5A) implementing volatile SRAM loading,
/// register readback, internal flash stub, and JTAG-to-SPI passthrough (FPL-005, FPL-010).
/// </summary>
public sealed class GowinDevice : ISramProgrammable, ISpiBridgeProvider, IInternalFlashProgrammable, IRegisterReadable
{
    private const byte IrNoop = 0x02;
    private const byte IrSramErase = 0x05;
    private const byte IrIdCode = 0x11;
    private const byte IrConfigEnable = 0x15;
    private const byte IrSpiPassthrough = 0x16;
    private const byte IrSramWrite = 0x17;
    private const byte IrConfigDisable = 0x3A;
    private const byte IrReload = 0x3C;
    private const byte IrStatus = 0x41;

    private readonly IBatchedJtagTransport transport;
    private readonly JtagChainSelection? chain;
    private readonly Func<ISpiTransport>? attachedSpiProvider;

    /// <inheritdoc />
    public PartDescriptor Part { get; }
    /// <inheritdoc />
    public QualificationLevel Qualification => Part.Qualification;
    /// <inheritdoc />
    public DeviceCapabilities Capabilities => Part.Capabilities;

    /// <summary>Creates a Gowin family driver.</summary>
    public GowinDevice(
        PartDescriptor part,
        IBatchedJtagTransport transport,
        JtagChainSelection? chain = null,
        Func<ISpiTransport>? attachedSpiProvider = null)
    {
        Part = part ?? throw new ArgumentNullException(nameof(part));
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.chain = chain;
        this.attachedSpiProvider = attachedSpiProvider;
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<DeviceStatus>> ReadStatusAsync(CancellationToken cancellationToken)
    {
        var b = new JtagBatchBuilder(transport.CurrentState);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrIdCode);
        var idHandle = DeviceJtagHelpers.AppendDr(b, chain, 32, new byte[4], captureTdo: true);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrStatus);
        var stHandle = DeviceJtagHelpers.AppendDr(b, chain, 32, new byte[4], captureTdo: true);

        var res = await transport.ExecuteBatchAsync(b.Build(), cancellationToken).ConfigureAwait(false);
        if (res.IsFailure) return CommandResult<DeviceStatus>.Fail(res.Error!);

        uint id = DeviceJtagHelpers.DecodeSelectedDrU32(idHandle, res.Value!, chain);
        uint status = DeviceJtagHelpers.DecodeSelectedDrU32(stHandle, res.Value!, chain);
        bool done = (status & 0x0000_2000u) != 0;
        bool crcErr = (status & 0x0000_0001u) != 0;
        return CommandResult<DeviceStatus>.Ok(new DeviceStatus(
            id, status, done, crcErr, $"Gowin {Part.Id} IDCODE=0x{id:X8} STATUS=0x{status:X8} DONE={done}"));
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<uint>> ReadRegisterAsync(string registerName, CancellationToken cancellationToken)
    {
        string norm = registerName.Trim().ToLowerInvariant();
        if (norm is not ("stat" or "status" or "idcode"))
        {
            return CommandResult<uint>.Fail(CommandError.Validation("unsupported_gowin_register",
                $"Register '{registerName}' is not supported on Gowin; expected 'status' or 'idcode'."));
        }

        var st = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
        if (st.IsFailure) return CommandResult<uint>.Fail(st.Error!);
        return CommandResult<uint>.Ok(norm == "idcode" ? st.Value!.IdCode : st.Value!.RawStatus);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<Unit>> ResetAsync(CancellationToken cancellationToken)
    {
        var b = new JtagBatchBuilder(transport.CurrentState);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrReload);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrNoop);
        b.Idle(64);
        var res = await transport.ExecuteBatchAsync(b.Build(), cancellationToken).ConfigureAwait(false);
        return res.IsFailure ? CommandResult<Unit>.Fail(res.Error!) : CommandResult<Unit>.Ok(Unit.Value);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<SramLoadReceipt>> LoadSramAsync(
        ReadOnlyMemory<byte> bitstreamBytes,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (bitstreamBytes.IsEmpty)
            return CommandResult<SramLoadReceipt>.Fail(CommandError.Validation("empty_bitstream", "Gowin SRAM bitstream is empty."));

        progress?.Report(new ProgrammingProgress(OperationPhase.Connecting, 0, bitstreamBytes.Length, "Checking Gowin IDCODE"));
        var preStatus = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
        if (preStatus.IsFailure) return CommandResult<SramLoadReceipt>.Fail(preStatus.Error!);

        if ((preStatus.Value!.IdCode & Part.IdCodeMask) != (Part.IdCode & Part.IdCodeMask))
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.Validation("idcode_mismatch",
                $"Connected IDCODE 0x{preStatus.Value.IdCode:X8} does not match {Part.Id} (0x{Part.IdCode:X8})."));
        }

        // Clean-room Gowin SRAM sequence: CONFIG_ENABLE -> SRAM_ERASE -> NOOP -> CONFIG_DISABLE -> CONFIG_ENABLE -> SRAM_WRITE -> CONFIG_DISABLE -> NOOP -> STATUS
        byte[] wirePayload = DeviceJtagHelpers.ReverseBitsPerByte(bitstreamBytes.Span);
        var setup = new JtagBatchBuilder(transport.CurrentState);
        DeviceJtagHelpers.AppendIr(setup, chain, Part.IrWidth, IrConfigEnable);
        DeviceJtagHelpers.AppendIr(setup, chain, Part.IrWidth, IrSramErase);
        DeviceJtagHelpers.AppendIr(setup, chain, Part.IrWidth, IrNoop);
        setup.Idle(100);
        DeviceJtagHelpers.AppendIr(setup, chain, Part.IrWidth, IrConfigDisable);
        DeviceJtagHelpers.AppendIr(setup, chain, Part.IrWidth, IrConfigEnable);
        DeviceJtagHelpers.AppendIr(setup, chain, Part.IrWidth, IrSramWrite);
        var setupRes = await transport.ExecuteBatchAsync(setup.Build(), cancellationToken).ConfigureAwait(false);
        if (setupRes.IsFailure) return CommandResult<SramLoadReceipt>.Fail(setupRes.Error!);

        progress?.Report(new ProgrammingProgress(OperationPhase.Writing, 0, wirePayload.Length, "Streaming Gowin SRAM payload"));
        var streamBuilder = new JtagBatchBuilder(transport.CurrentState);
        DeviceJtagHelpers.AppendDr(streamBuilder, chain, wirePayload.Length * 8, wirePayload, captureTdo: false);
        DeviceJtagHelpers.AppendIr(streamBuilder, chain, Part.IrWidth, IrConfigDisable);
        DeviceJtagHelpers.AppendIr(streamBuilder, chain, Part.IrWidth, IrNoop);
        streamBuilder.Idle(32);
        var streamRes = await transport.ExecuteBatchAsync(streamBuilder.Build(), cancellationToken).ConfigureAwait(false);
        if (streamRes.IsFailure)
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.UnknownOutcome("gowin_sram_write_failed",
                $"Gowin SRAM write failed during transfer: {streamRes.Error!.Message}",
                new RecoveryReport("sram.load", 0, wirePayload.Length, null, "Re-probe target status and reload SRAM.")));
        }

        progress?.Report(new ProgrammingProgress(OperationPhase.Verifying, wirePayload.Length, wirePayload.Length, "Verifying Gowin STATUS register"));
        var postStatus = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
        if (postStatus.IsFailure) return CommandResult<SramLoadReceipt>.Fail(postStatus.Error!);

        bool ok = postStatus.Value!.ConfiguredDone && !postStatus.Value.CrcError;
        if (!ok)
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.Execution("gowin_sram_verify_failed",
                $"Gowin SRAM verification failed: STATUS=0x{postStatus.Value.RawStatus:X8} (DONE={postStatus.Value.ConfiguredDone}, CRC_ERR={postStatus.Value.CrcError})."));
        }

        return CommandResult<SramLoadReceipt>.Ok(new SramLoadReceipt(
            Part.Id,
            postStatus.Value.IdCode,
            bitstreamBytes.Length,
            DeviceJtagHelpers.Sha256Hex(bitstreamBytes.Span),
            postStatus.Value.RawStatus,
            Verified: true));
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<ISpiTransport>> OpenSpiBridgeAsync(
        BridgeSelection selection,
        ReadOnlyMemory<byte>? bridgeBitstream,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (attachedSpiProvider is not null)
        {
            // Enter Gowin JTAG SPI passthrough mode (0x16)
            var b = new JtagBatchBuilder(transport.CurrentState);
            DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrSpiPassthrough);
            var res = await transport.ExecuteBatchAsync(b.Build(), cancellationToken).ConfigureAwait(false);
            if (res.IsFailure) return CommandResult<ISpiTransport>.Fail(res.Error!);
            return CommandResult<ISpiTransport>.Ok(attachedSpiProvider());
        }

        return CommandResult<ISpiTransport>.Fail(CommandError.Execution("gowin_spi_bridge_unavailable",
            "Live JTAG SPI passthrough transport requires a connected Gowin passthrough or simulated flash provider."));
    }

    /// <inheritdoc />
    public ValueTask<CommandResult<Unit>> WriteInternalFlashAsync(
        ReadOnlyMemory<byte> payload,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(CommandResult<Unit>.Fail(CommandError.Validation("gowin_internal_flash_unqualified",
            $"Internal flash programming for {Part.Id} is marked {Qualification} and awaits hardware qualification.")));
}

/// <summary>
/// Clean-room AMD/Xilinx Series-7 and UltraScale+ driver implementing UG470/UG570 JPROGRAM/CFG_IN/JSTART,
/// FUSE_DNA, status registers, multi-TAP BYPASS routing, and spiOverJtag bridge attachment (FPL-005).
/// </summary>
public sealed class XilinxDevice : ISramProgrammable, ISpiBridgeProvider, IBpiBridgeProvider, IDnaReadable, IRegisterReadable, IOtpProgrammable
{
    private const byte IrUser1 = 0x02;
    private const byte IrCfgIn = 0x05;
    private const byte IrIdCode = 0x09;
    private const byte IrJProgram = 0x0B;
    private const byte IrJStart = 0x0C;
    private const byte IrBypass = 0x3F;
    private const byte IrStatProbe = 0x14;
    private const byte IrFuseDna = 0x17;

    private readonly IBatchedJtagTransport transport;
    private readonly JtagChainSelection? chain;
    private readonly Func<ISpiTransport>? attachedSpiProvider;

    /// <inheritdoc />
    public PartDescriptor Part { get; }
    /// <inheritdoc />
    public QualificationLevel Qualification => Part.Qualification;
    /// <inheritdoc />
    public DeviceCapabilities Capabilities => Part.Capabilities;

    /// <summary>Creates a Xilinx Series-7 / UltraScale+ driver.</summary>
    public XilinxDevice(
        PartDescriptor part,
        IBatchedJtagTransport transport,
        JtagChainSelection? chain = null,
        Func<ISpiTransport>? attachedSpiProvider = null)
    {
        Part = part ?? throw new ArgumentNullException(nameof(part));
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.chain = chain;
        this.attachedSpiProvider = attachedSpiProvider;
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<DeviceStatus>> ReadStatusAsync(CancellationToken cancellationToken)
    {
        var b = new JtagBatchBuilder(transport.CurrentState);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrIdCode);
        var idHandle = DeviceJtagHelpers.AppendDr(b, chain, 32, new byte[4], captureTdo: true);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrStatProbe);
        var stHandle = DeviceJtagHelpers.AppendDr(b, chain, 32, new byte[4], captureTdo: true);

        var res = await transport.ExecuteBatchAsync(b.Build(), cancellationToken).ConfigureAwait(false);
        if (res.IsFailure) return CommandResult<DeviceStatus>.Fail(res.Error!);

        uint id = DeviceJtagHelpers.DecodeSelectedDrU32(idHandle, res.Value!, chain);
        uint status = DeviceJtagHelpers.DecodeSelectedDrU32(stHandle, res.Value!, chain);
        bool done = (status & 0x0000_4000u) != 0;
        return CommandResult<DeviceStatus>.Ok(new DeviceStatus(
            id, status, done, CrcError: false, $"Xilinx {Part.Id} IDCODE=0x{id:X8} STAT=0x{status:X8} DONE={done}"));
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<string>> ReadDnaAsync(CancellationToken cancellationToken)
    {
        if (!Capabilities.HasFlag(DeviceCapabilities.ReadDna))
            return CommandResult<string>.Fail(CommandError.Validation("dna_unsupported", $"{Part.Id} does not support Device DNA."));

        var b = new JtagBatchBuilder(transport.CurrentState);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrFuseDna);
        var dnaHandle = DeviceJtagHelpers.AppendDr(b, chain, 64, new byte[8], captureTdo: true);
        var res = await transport.ExecuteBatchAsync(b.Build(), cancellationToken).ConfigureAwait(false);
        if (res.IsFailure) return CommandResult<string>.Fail(res.Error!);

        ulong dna = DeviceJtagHelpers.DecodeSelectedDrU64(dnaHandle, res.Value!, chain, 64);
        return CommandResult<string>.Ok($"0x{dna:X16}");
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<uint>> ReadRegisterAsync(string registerName, CancellationToken cancellationToken)
    {
        string norm = registerName.Trim().ToLowerInvariant();
        if (norm is not ("stat" or "status" or "idcode" or "conf"))
        {
            return CommandResult<uint>.Fail(CommandError.Validation("unsupported_xilinx_register",
                $"Register '{registerName}' is not supported; expected 'stat', 'conf', or 'idcode'."));
        }

        var st = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
        if (st.IsFailure) return CommandResult<uint>.Fail(st.Error!);
        return CommandResult<uint>.Ok(norm == "idcode" ? st.Value!.IdCode : st.Value!.RawStatus);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<Unit>> ResetAsync(CancellationToken cancellationToken)
    {
        var b = new JtagBatchBuilder(transport.CurrentState);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrJProgram);
        b.Idle(64);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrBypass);
        var res = await transport.ExecuteBatchAsync(b.Build(), cancellationToken).ConfigureAwait(false);
        return res.IsFailure ? CommandResult<Unit>.Fail(res.Error!) : CommandResult<Unit>.Ok(Unit.Value);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<SramLoadReceipt>> LoadSramAsync(
        ReadOnlyMemory<byte> bitstreamBytes,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (bitstreamBytes.IsEmpty)
            return CommandResult<SramLoadReceipt>.Fail(CommandError.Validation("empty_bitstream", "Xilinx SRAM bitstream is empty."));

        if (chain is not null)
        {
            var verifyChain = await chain.VerifyChainAsync(transport, cancellationToken).ConfigureAwait(false);
            if (verifyChain.IsFailure) return CommandResult<SramLoadReceipt>.Fail(verifyChain.Error!);
        }

        var preStatus = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
        if (preStatus.IsFailure) return CommandResult<SramLoadReceipt>.Fail(preStatus.Error!);
        if ((preStatus.Value!.IdCode & Part.IdCodeMask) != (Part.IdCode & Part.IdCodeMask))
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.Validation("idcode_mismatch",
                $"Connected IDCODE 0x{preStatus.Value.IdCode:X8} does not match {Part.Id} (0x{Part.IdCode:X8})."));
        }

        byte[] wirePayload = DeviceJtagHelpers.ReverseBitsPerByte(bitstreamBytes.Span);
        progress?.Report(new ProgrammingProgress(OperationPhase.Writing, 0, wirePayload.Length, $"Loading {Part.Id} SRAM via CFG_IN"));

        var b = new JtagBatchBuilder(transport.CurrentState);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrJProgram);
        b.Idle(32);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrCfgIn);
        DeviceJtagHelpers.AppendDr(b, chain, wirePayload.Length * 8, wirePayload);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrJStart);
        b.Idle(64);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrBypass);

        var loadRes = await transport.ExecuteBatchAsync(b.Build(), cancellationToken).ConfigureAwait(false);
        if (loadRes.IsFailure)
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.UnknownOutcome("xilinx_sram_load_failed",
                $"Xilinx CFG_IN failed: {loadRes.Error!.Message}",
                new RecoveryReport("sram.load", 0, wirePayload.Length, null, "Issue JPROGRAM reset and reload bitstream.")));
        }

        progress?.Report(new ProgrammingProgress(OperationPhase.Verifying, wirePayload.Length, wirePayload.Length, "Checking DONE bit"));
        var postStatus = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
        if (postStatus.IsFailure) return CommandResult<SramLoadReceipt>.Fail(postStatus.Error!);
        if (!postStatus.Value!.ConfiguredDone)
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.Execution("xilinx_done_not_high",
                $"Xilinx DONE pin did not assert after JSTART (STAT=0x{postStatus.Value.RawStatus:X8})."));
        }

        return CommandResult<SramLoadReceipt>.Ok(new SramLoadReceipt(
            Part.Id,
            postStatus.Value.IdCode,
            bitstreamBytes.Length,
            DeviceJtagHelpers.Sha256Hex(bitstreamBytes.Span),
            postStatus.Value.RawStatus,
            Verified: true));
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<ISpiTransport>> OpenSpiBridgeAsync(
        BridgeSelection selection,
        ReadOnlyMemory<byte>? bridgeBitstream,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!selection.SkipLoadBridge && bridgeBitstream is { IsEmpty: false })
        {
            progress?.Report(new ProgrammingProgress(OperationPhase.LoadingBridge, 0, bridgeBitstream.Value.Length, "Loading spiOverJtag bridge"));
            var load = await LoadSramAsync(bridgeBitstream.Value, progress, cancellationToken).ConfigureAwait(false);
            if (load.IsFailure) return CommandResult<ISpiTransport>.Fail(load.Error!);
        }

        if (attachedSpiProvider is not null)
        {
            var b = new JtagBatchBuilder(transport.CurrentState);
            DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrUser1);
            var res = await transport.ExecuteBatchAsync(b.Build(), cancellationToken).ConfigureAwait(false);
            if (res.IsFailure) return CommandResult<ISpiTransport>.Fail(res.Error!);
            return CommandResult<ISpiTransport>.Ok(attachedSpiProvider());
        }

        return CommandResult<ISpiTransport>.Fail(CommandError.Execution("xilinx_bscan_spi_unavailable",
            "Live BSCANE2 SPI-over-JTAG tunneling requires a connected hardware/simulated SPI bridge."));
    }

    /// <inheritdoc />
    public ValueTask<CommandResult<string>> ProbeBpiInfoAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(CommandResult<string>.Fail(CommandError.Validation("bpi_bridge_required",
            "BPI flash probing requires loading a bpiOverJtag bridge bitstream.")));

    /// <inheritdoc />
    public ValueTask<CommandResult<Unit>> ProgramOtpAsync(
        ReadOnlyMemory<byte> payload, string confirmationToken, CancellationToken cancellationToken) =>
        ValueTask.FromResult(CommandResult<Unit>.Fail(CommandError.Validation("xilinx_efuse_unqualified",
            "Irreversible eFuse programming is blocked until hardware-qualified on target.")));
}

/// <summary>
/// Capability-bounded driver for Lattice, Intel/Altera, Efinix, Anlogic, Cologne Chip, and QuickLogic targets,
/// exposing catalog IDCODE/status/reset and explicit qualification gates (FPL-010).
/// </summary>
public sealed class GenericFpgaDevice : IFpgaDevice
{
    private readonly IBatchedJtagTransport transport;
    private readonly JtagChainSelection? chain;

    /// <inheritdoc />
    public PartDescriptor Part { get; }
    /// <inheritdoc />
    public QualificationLevel Qualification => Part.Qualification;
    /// <inheritdoc />
    public DeviceCapabilities Capabilities => Part.Capabilities;

    /// <summary>Creates a family driver for the resolved <see cref="PartDescriptor"/>.</summary>
    public GenericFpgaDevice(PartDescriptor part, IBatchedJtagTransport transport, JtagChainSelection? chain = null)
    {
        Part = part ?? throw new ArgumentNullException(nameof(part));
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.chain = chain;
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<DeviceStatus>> ReadStatusAsync(CancellationToken cancellationToken)
    {
        var discovered = await JtagChainController.DiscoverChainAsync(transport, cancellationToken).ConfigureAwait(false);
        if (discovered.IsFailure) return CommandResult<DeviceStatus>.Fail(discovered.Error!);
        int idx = chain?.SelectedIndex ?? 0;
        uint id = idx < discovered.Value!.Count ? (discovered.Value[idx].IdCode ?? 0) : 0;
        return CommandResult<DeviceStatus>.Ok(new DeviceStatus(
            id, 0, ConfiguredDone: false, CrcError: false,
            $"{Part.Family} {Part.Id} IDCODE=0x{id:X8} ({Qualification})"));
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<Unit>> ResetAsync(CancellationToken cancellationToken)
    {
        var res = await transport.ResetToIdleAsync(cancellationToken).ConfigureAwait(false);
        return res;
    }
}

/// <summary>Resolves an <see cref="IFpgaDevice"/> implementation from a <see cref="PartDescriptor"/>.</summary>
public static class DeviceFactory
{
    /// <summary>Instantiates the vendor driver matching <paramref name="part"/>.</summary>
    public static IFpgaDevice Create(
        PartDescriptor part,
        IBatchedJtagTransport transport,
        JtagChainSelection? chain = null,
        Func<ISpiTransport>? attachedSpiProvider = null) =>
        part.Family switch
        {
            "gowin" => new GowinDevice(part, transport, chain, attachedSpiProvider),
            "xilinx-7" or "xilinx-usp" or "xilinx-6" => new XilinxDevice(part, transport, chain, attachedSpiProvider),
            _ => new GenericFpgaDevice(part, transport, chain),
        };
}
