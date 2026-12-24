using System.Buffers.Binary;
using System.Security.Cryptography;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Simd;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Jtag;

namespace FpgaLoader.Devices;

/// <summary>Shared JTAG scan helpers (bit-reversal and optional multi-TAP BYPASS wrapping) for vendor drivers.</summary>
internal static class DeviceJtagHelpers
{
    public static byte[] ReverseBitsPerByte(ReadOnlySpan<byte> input)
    {
        byte[] output = new byte[input.Length];
        BitstreamSimd.ReverseBits(input, output);
        return output;
    }

    public static string Sha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(data, digest);
        return Convert.ToHexStringLower(digest);
    }

    public static void AppendIr(JtagBatchBuilder builder, JtagChainSelection? chain, int irWidth, ulong opcode)
    {
        if (chain is not null)
        {
            byte[] packed = chain.PackInstruction(opcode);
            builder.ShiftIr(chain.TotalIrBits, packed);
        }
        else
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, opcode);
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
    private const byte IrUserCode = 0x13;
    // TN653 Table 2-8. The four low flags are CRC, command, ID and timeout faults.
    private const uint ConfigurationErrors = 0x0F, MemoryErased = 0x20, Editing = 0x80, Done = 0x2000;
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
        Instruction(b, IrIdCode);
        var idHandle = DeviceJtagHelpers.AppendDr(b, chain, 32, ReadOnlySpan<byte>.Empty, captureTdo: true);
        Instruction(b, IrStatus);
        var stHandle = DeviceJtagHelpers.AppendDr(b, chain, 32, ReadOnlySpan<byte>.Empty, captureTdo: true);

        var res = await transport.ExecuteBatchAsync(b.Build(), cancellationToken).ConfigureAwait(false);
        if (res.IsFailure) return CommandResult<DeviceStatus>.Fail(res.Error!);

        uint id = DeviceJtagHelpers.DecodeSelectedDrU32(idHandle, res.Value!, chain);
        uint status = DeviceJtagHelpers.DecodeSelectedDrU32(stHandle, res.Value!, chain);
        bool done = (status & Done) != 0;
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
        return res.IsFailure
            ? CommandResult<Unit>.Fail(CommandError.UnknownOutcome("gowin_reset_failed",
                $"Gowin reset/reload command failed: {res.Error!.Message}",
                new RecoveryReport("reset", null, null, null, "Re-probe target IDCODE/STATUS before retrying reset.")))
            : CommandResult<Unit>.Ok(Unit.Value);
    }

    /// <inheritdoc />
    public ValueTask<CommandResult<SramLoadReceipt>> LoadSramAsync(
        ReadOnlyMemory<byte> bitstreamBytes,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken) =>
        LoadSramAsync(bitstreamBytes, isMsbFirst: true, progress, cancellationToken);

    /// <inheritdoc />
    public ValueTask<CommandResult<SramLoadReceipt>> LoadSramAsync(
        ReadOnlyMemory<byte> bitstreamBytes,
        bool isMsbFirst,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken) =>
        LoadSramAsync(bitstreamBytes, isMsbFirst, progress, cancellationToken, null);

    /// <summary>Require a fresh configuration and optionally match the image USERCODE (FPL-024).</summary>
    public async ValueTask<CommandResult<SramLoadReceipt>> LoadSramAsync(
        ReadOnlyMemory<byte> bitstreamBytes,
        bool isMsbFirst,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken, uint? expectedUserCode)
    {
        if (bitstreamBytes.IsEmpty)
            return CommandResult<SramLoadReceipt>.Fail(CommandError.Validation("empty_bitstream", "Gowin SRAM bitstream is empty."));
        // The batched transport counts bits with a signed Int32. Reject before
        // touching a caller-provided MemoryManager or starting a JTAG session.
        if (bitstreamBytes.Length > int.MaxValue / 8)
            return CommandResult<SramLoadReceipt>.Fail(CommandError.Validation("gowin_scan_size", "SRAM scan exceeds Int32 bits."));

        if (chain is not null)
        {
            var verifyChain = await chain.VerifyChainAsync(transport, cancellationToken).ConfigureAwait(false);
            if (verifyChain.IsFailure) return CommandResult<SramLoadReceipt>.Fail(verifyChain.Error!);
        }

        progress?.Report(new ProgrammingProgress(OperationPhase.Connecting, 0, bitstreamBytes.Length, "Checking Gowin IDCODE"));
        var preStatus = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
        if (preStatus.IsFailure) return CommandResult<SramLoadReceipt>.Fail(preStatus.Error!);

        if ((preStatus.Value!.IdCode & Part.IdCodeMask) != (Part.IdCode & Part.IdCodeMask))
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.Validation("idcode_mismatch",
                $"Connected IDCODE 0x{preStatus.Value.IdCode:X8} does not match {Part.Id} (0x{Part.IdCode:X8})."));
        }

        // TN653 §§2.2.5–6, 2.2.13–16. Prebuild the large scan before disturbing
        // the running design. The whole image must share a single Shift-DR.
        int bits = bitstreamBytes.Length * 8;
        ReadOnlyMemory<byte> wire = isMsbFirst ? DeviceJtagHelpers.ReverseBitsPerByte(bitstreamBytes.Span) : bitstreamBytes;
        var stream = new JtagBatchBuilder(TapState.RunTestIdle);
        Instruction(stream, IrConfigEnable);
        Instruction(stream, IrSramWrite);
        DeviceJtagHelpers.AppendDr(stream, chain, bits, wire.Span, false);
        stream.Idle(8);
        Disable(stream);
        stream.Idle(128);
        var payload = stream.Build();

        // A capture fences the outgoing USB queue. Sleeping before this fence would
        // measure host scheduling, not elapsed time after the FPGA received NOOP.
        var erase = new JtagBatchBuilder(transport.CurrentState);
        Instruction(erase, IrConfigEnable);
        Instruction(erase, IrSramErase);
        Instruction(erase, IrNoop);
        erase.Idle(1024);
        var fence = StatusScan(erase);
        string phase = "erase";
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var started = await transport.ExecuteBatchAsync(erase.Build(), cancellationToken).ConfigureAwait(false);
            if (started.IsFailure) return Unknown(started.Error!.Message);
            uint during = DeviceJtagHelpers.DecodeSelectedDrU32(fence, started.Value!, chain);
            // Additional device settling margin. Require an actual state change below.
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            var finish = new JtagBatchBuilder(transport.CurrentState);
            Disable(finish);
            var check = StatusScan(finish);
            var finished = await transport.ExecuteBatchAsync(finish.Build(), cancellationToken).ConfigureAwait(false);
            if (finished.IsFailure) return Unknown(finished.Error!.Message);
            uint erased = DeviceJtagHelpers.DecodeSelectedDrU32(check, finished.Value!, chain);
            // Memory Erase set, DONE and Edit clear, no CRC/command/ID/timeout errors.
            if ((during & Editing) == 0 ||
                (erased & (Done | Editing | ConfigurationErrors | MemoryErased)) != MemoryErased)
                return Unknown($"Erase not confirmed (during=0x{during:X8}, after=0x{erased:X8}). Payload withheld.");

            phase = "write";
            progress?.Report(new ProgrammingProgress(OperationPhase.Writing, 0, bitstreamBytes.Length, "Streaming Gowin SRAM payload"));
            var sent = await transport.ExecuteBatchAsync(payload, cancellationToken).ConfigureAwait(false);
            if (sent.IsFailure) return Unknown(sent.Error!.Message);

            phase = "verify";
            progress?.Report(new ProgrammingProgress(OperationPhase.Verifying, bitstreamBytes.Length, bitstreamBytes.Length, "Checking Gowin configuration"));
            var status = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
            if (status.IsFailure) return Unknown(status.Error!.Message);
            var final = status.Value!;
            if (final.IdCode != preStatus.Value.IdCode ||
                (final.RawStatus & (Done | Editing | ConfigurationErrors)) != Done)
                return Unknown($"Unexpected ID=0x{final.IdCode:X8}, STATUS=0x{final.RawStatus:X8}.");

            uint? observed = null;
            if (expectedUserCode is uint expected)
            {
                var read = new JtagBatchBuilder(transport.CurrentState);
                Instruction(read, IrUserCode);
                var marker = DeviceJtagHelpers.AppendDr(read, chain, 32, [], true);
                var result = await transport.ExecuteBatchAsync(read.Build(), cancellationToken).ConfigureAwait(false);
                if (result.IsFailure) return Unknown(result.Error!.Message);
                observed = DeviceJtagHelpers.DecodeSelectedDrU32(marker, result.Value!, chain);
                if (observed != expected)
                    return Unknown($"Expected USERCODE 0x{expected:X8}, read 0x{observed:X8}.");
            }
            return CommandResult<SramLoadReceipt>.Ok(new SramLoadReceipt(Part.Id, final.IdCode,
                bitstreamBytes.Length, DeviceJtagHelpers.Sha256Hex(bitstreamBytes.Span), final.RawStatus,
                Verified: observed.HasValue) { ObservedUserCode = observed });
        }
        catch (OperationCanceledException) { return Unknown("Cancelled after erase dispatch."); }
        catch (IOException ex) { return Unknown(ex.Message); }
        catch (TimeoutException ex) { return Unknown(ex.Message); }

        CommandResult<SramLoadReceipt> Unknown(string reason) =>
            CommandResult<SramLoadReceipt>.Fail(CommandError.UnknownOutcome($"gowin_sram_{phase}_failed",
                $"Gowin SRAM {phase} failed. {reason}", new RecoveryReport("sram.load", 0, bitstreamBytes.Length,
                    null, "Inspect IDCODE, status and design behavior before deciding whether to reload SRAM.")));
    }

    private void Instruction(JtagBatchBuilder batch, byte opcode)
    {
        DeviceJtagHelpers.AppendIr(batch, chain, Part.IrWidth, opcode);
        batch.Idle(8); // TN653 requires at least three Run-Test/Idle clocks after Update-IR.
    }

    private void Disable(JtagBatchBuilder batch)
    {
        Instruction(batch, IrConfigDisable);
        Instruction(batch, IrNoop);
    }

    private JtagTdoHandle StatusScan(JtagBatchBuilder batch)
    {
        Instruction(batch, IrStatus);
        return DeviceJtagHelpers.AppendDr(batch, chain, 32, [], true);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<ISpiTransport>> OpenSpiBridgeAsync(
        BridgeSelection selection,
        ReadOnlyMemory<byte>? bridgeBitstream,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (attachedSpiProvider is null)
        {
            return CommandResult<ISpiTransport>.Fail(CommandError.Execution("gowin_spi_bridge_unavailable",
                "Live JTAG SPI passthrough transport requires a connected Gowin passthrough or simulated flash provider."));
        }

        if (chain is not null)
        {
            var verifyChain = await chain.VerifyChainAsync(transport, cancellationToken).ConfigureAwait(false);
            if (verifyChain.IsFailure) return CommandResult<ISpiTransport>.Fail(verifyChain.Error!);
        }

        var preStatus = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
        if (preStatus.IsFailure) return CommandResult<ISpiTransport>.Fail(preStatus.Error!);
        if ((preStatus.Value!.IdCode & Part.IdCodeMask) != (Part.IdCode & Part.IdCodeMask))
        {
            return CommandResult<ISpiTransport>.Fail(CommandError.Validation("idcode_mismatch",
                $"Connected IDCODE 0x{preStatus.Value.IdCode:X8} does not match {Part.Id} (0x{Part.IdCode:X8})."));
        }

        // Enter Gowin JTAG SPI passthrough mode (0x16)
        var b = new JtagBatchBuilder(transport.CurrentState);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrSpiPassthrough);
        var res = await transport.ExecuteBatchAsync(b.Build(), cancellationToken).ConfigureAwait(false);
        if (res.IsFailure) return CommandResult<ISpiTransport>.Fail(res.Error!);
        return CommandResult<ISpiTransport>.Ok(attachedSpiProvider());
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
    private const byte IrCfgOut = 0x04;
    private const byte IrCfgIn = 0x05;
    private const byte IrIdCode = 0x09;
    private const byte IrJProgram = 0x0B;
    private const byte IrJStart = 0x0C;
    private const byte IrBypass = 0x3F;
    private const byte IrFuseDna = 0x17;

    // UG470 Type 1 Read STAT register (0x07) packet words (big-endian before byte-wise bit-reversal)
    private static readonly byte[] StatReadCmdWire = BuildStatReadCmdWire();

    private static byte[] BuildStatReadCmdWire()
    {
        Span<uint> words = [0xAA995566u, 0x20000000u, 0x2800E001u, 0x20000000u, 0x20000000u];
        byte[] wire = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteUInt32BigEndian(wire.AsSpan(i * 4, 4), words[i]);
        BitstreamSimd.ReverseBitsInPlace(wire);
        return wire;
    }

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
        var idHandle = DeviceJtagHelpers.AppendDr(b, chain, 32, ReadOnlySpan<byte>.Empty, captureTdo: true);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrCfgIn);
        DeviceJtagHelpers.AppendDr(b, chain, StatReadCmdWire.Length * 8, StatReadCmdWire);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrCfgOut);
        var stHandle = DeviceJtagHelpers.AppendDr(b, chain, 32, ReadOnlySpan<byte>.Empty, captureTdo: true);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrBypass);

        var res = await transport.ExecuteBatchAsync(b.Build(), cancellationToken).ConfigureAwait(false);
        if (res.IsFailure) return CommandResult<DeviceStatus>.Fail(res.Error!);

        uint id = DeviceJtagHelpers.DecodeSelectedDrU32(idHandle, res.Value!, chain);
        Span<byte> statWire = stackalloc byte[4];
        if (chain is not null)
        {
            byte[] unpacked = chain.UnpackData(32, stHandle.Slice(res.Value!));
            unpacked.AsSpan(0, Math.Min(4, unpacked.Length)).CopyTo(statWire);
        }
        else
        {
            var sl = stHandle.Slice(res.Value!);
            sl[..Math.Min(4, sl.Length)].CopyTo(statWire);
        }
        BitstreamSimd.ReverseBitsInPlace(statWire);
        uint status = BinaryPrimitives.ReadUInt32BigEndian(statWire);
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
        var dnaHandle = DeviceJtagHelpers.AppendDr(b, chain, 64, ReadOnlySpan<byte>.Empty, captureTdo: true);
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
        return res.IsFailure
            ? CommandResult<Unit>.Fail(CommandError.UnknownOutcome("xilinx_reset_failed",
                $"Xilinx JPROGRAM reset failed: {res.Error!.Message}",
                new RecoveryReport("reset", null, null, null, "Check JTAG STAT/IDCODE before retrying reset.")))
            : CommandResult<Unit>.Ok(Unit.Value);
    }

    /// <inheritdoc />
    public ValueTask<CommandResult<SramLoadReceipt>> LoadSramAsync(
        ReadOnlyMemory<byte> bitstreamBytes,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken) =>
        LoadSramAsync(bitstreamBytes, isMsbFirst: true, progress, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<CommandResult<SramLoadReceipt>> LoadSramAsync(
        ReadOnlyMemory<byte> bitstreamBytes,
        bool isMsbFirst,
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

        byte[]? reversed = isMsbFirst ? DeviceJtagHelpers.ReverseBitsPerByte(bitstreamBytes.Span) : null;
        ReadOnlySpan<byte> wireSpan = reversed is not null ? reversed : bitstreamBytes.Span;
        progress?.Report(new ProgrammingProgress(OperationPhase.Writing, 0, wireSpan.Length, $"Loading {Part.Id} SRAM via CFG_IN"));

        var b = new JtagBatchBuilder(transport.CurrentState);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrJProgram);
        b.Idle(32);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrCfgIn);
        DeviceJtagHelpers.AppendDr(b, chain, checked(wireSpan.Length * 8), wireSpan);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrJStart);
        b.Idle(64);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrBypass);

        CommandResult<JtagBatchResult> loadRes;
        try
        {
            loadRes = await transport.ExecuteBatchAsync(b.Build(), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.UnknownOutcome("xilinx_sram_load_cancelled",
                "Xilinx CFG_IN canceled during transfer after JPROGRAM.",
                new RecoveryReport("sram.load", 0, wireSpan.Length, null, "Issue JPROGRAM reset and reload bitstream.")));
        }
        if (loadRes.IsFailure)
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.UnknownOutcome("xilinx_sram_load_failed",
                $"Xilinx CFG_IN failed: {loadRes.Error!.Message}",
                new RecoveryReport("sram.load", 0, wireSpan.Length, null, "Issue JPROGRAM reset and reload bitstream.")));
        }

        progress?.Report(new ProgrammingProgress(OperationPhase.Verifying, wireSpan.Length, wireSpan.Length, "Checking DONE bit"));
        CommandResult<DeviceStatus> postStatus;
        try
        {
            postStatus = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.UnknownOutcome("xilinx_post_status_cancelled",
                "Xilinx CFG_IN shifted, but STAT readback verification was cancelled.",
                new RecoveryReport("sram.load", 0, wireSpan.Length, bitstreamBytes.Length, "Re-read STAT before reloading.")));
        }
        if (postStatus.IsFailure)
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.UnknownOutcome("xilinx_post_status_failed",
                $"Xilinx CFG_IN shifted, but STAT readback failed: {postStatus.Error!.Message}",
                new RecoveryReport("sram.load", 0, wireSpan.Length, bitstreamBytes.Length, "Re-read STAT before reloading.")));
        }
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
        if (attachedSpiProvider is null)
        {
            return CommandResult<ISpiTransport>.Fail(CommandError.Execution("xilinx_bscan_spi_unavailable",
                "Live BSCANE2 SPI-over-JTAG tunneling requires a connected hardware/simulated SPI bridge."));
        }

        bool bridgeLoaded = false;
        if (!selection.SkipLoadBridge && bridgeBitstream is { IsEmpty: false })
        {
            progress?.Report(new ProgrammingProgress(OperationPhase.LoadingBridge, 0, bridgeBitstream.Value.Length, "Loading spiOverJtag bridge"));
            var load = await LoadSramAsync(bridgeBitstream.Value, progress, cancellationToken).ConfigureAwait(false);
            if (load.IsFailure) return CommandResult<ISpiTransport>.Fail(load.Error!);
            bridgeLoaded = true;
        }

        var b = new JtagBatchBuilder(transport.CurrentState);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrUser1);
        CommandResult<JtagBatchResult> res;
        try
        {
            res = await transport.ExecuteBatchAsync(b.Build(), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (bridgeLoaded)
        {
            return CommandResult<ISpiTransport>.Fail(CommandError.UnknownOutcome("xilinx_bridge_user1_cancelled",
                "Bridge bitstream loaded to SRAM, but IR USER1 selection was cancelled.",
                new RecoveryReport("bridge.open", 0, 0, null, "Reset target or re-probe JTAG status.")));
        }
        if (res.IsFailure)
        {
            return CommandResult<ISpiTransport>.Fail(bridgeLoaded
                ? CommandError.UnknownOutcome("xilinx_bridge_user1_failed",
                    $"Bridge bitstream loaded to SRAM, but IR USER1 selection failed: {res.Error!.Message}",
                    new RecoveryReport("bridge.open", 0, 0, null, "Reset target or re-probe JTAG status."))
                : res.Error!);
        }
        return CommandResult<ISpiTransport>.Ok(attachedSpiProvider());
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
        var taps = discovered.Value!;
        int idx = chain?.SelectedIndex ?? 0;
        if (idx < 0 || idx >= taps.Count)
        {
            return CommandResult<DeviceStatus>.Fail(CommandError.Execution("chain_index_out_of_range",
                $"Configured chain index {idx} is out of range (discovered {taps.Count} TAP(s))."));
        }
        if (taps[idx].IdCode is not uint id || id == 0)
        {
            return CommandResult<DeviceStatus>.Fail(CommandError.Execution("missing_idcode",
                $"TAP index {idx} ({Part.Id}) did not return a valid IDCODE."));
        }
        return CommandResult<DeviceStatus>.Ok(new DeviceStatus(
            id, 0, ConfiguredDone: false, CrcError: false,
            $"{Part.Family} {Part.Id} IDCODE=0x{id:X8} ({Qualification})"));
    }

    /// <inheritdoc />
    public ValueTask<CommandResult<Unit>> ResetAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(CommandResult<Unit>.Fail(CommandError.Validation("generic_reload_unsupported",
            $"Target-specific FPGA reload is not implemented for family '{Part.Family}' ({Part.Id}); use chain probe/TAP reset instead.")));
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
            "xilinx-7" or "xilinx-usp" => new XilinxDevice(part, transport, chain, attachedSpiProvider),
            "lattice-ecp5" => new Ecp5Device(part, transport, chain),
            _ => new GenericFpgaDevice(part, transport, chain),
        };
}
