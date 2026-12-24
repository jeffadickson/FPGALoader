using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Jtag;

namespace FpgaLoader.Devices;

/// <summary>
/// Clean-room Lattice ECP5 JTAG driver (TN1260) implementing IDCODE, LSC_READ_STATUS,
/// LSC_REFRESH reset, and volatile SRAM bitstream loading via LSC_BITSTREAM_BURST.
/// </summary>
public sealed class Ecp5Device : ISramProgrammable, IRegisterReadable
{
    private const byte IrIscErase = 0x0E;
    private const byte IrIscDisable = 0x26;
    private const byte IrReadStatus = 0x3C;
    private const byte IrLscInitAddress = 0x46;
    private const byte IrLscRefresh = 0x79;
    private const byte IrLscBitstreamBurst = 0x7A;
    private const byte IrIscEnable = 0xC6;
    private const byte IrIdCode = 0xE0;
    private const byte IrBypass = 0xFF;

    private const uint StatusDoneMask = 0x0000_0100u;
    private const uint StatusFailMask = 0x0000_2000u;

    private readonly IBatchedJtagTransport transport;
    private readonly JtagChainSelection? chain;

    /// <inheritdoc />
    public PartDescriptor Part { get; }

    /// <inheritdoc />
    public QualificationLevel Qualification => Part.Qualification;

    /// <inheritdoc />
    public DeviceCapabilities Capabilities => Part.Capabilities;

    /// <summary>Creates a Lattice ECP5 family driver.</summary>
    /// <param name="part">Catalog descriptor for the target ECP5 part.</param>
    /// <param name="transport">Underlying batched JTAG transport.</param>
    /// <param name="chain">Optional multi-TAP chain selection.</param>
    public Ecp5Device(PartDescriptor part, IBatchedJtagTransport transport, JtagChainSelection? chain = null)
    {
        Part = part ?? throw new ArgumentNullException(nameof(part));
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.chain = chain;
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<DeviceStatus>> ReadStatusAsync(CancellationToken cancellationToken)
    {
        var b = new JtagBatchBuilder(transport.CurrentState);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrIdCode);
        var idHandle = DeviceJtagHelpers.AppendDr(b, chain, 32, ReadOnlySpan<byte>.Empty, captureTdo: true);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrReadStatus);
        var stHandle = DeviceJtagHelpers.AppendDr(b, chain, 32, ReadOnlySpan<byte>.Empty, captureTdo: true);

        var res = await transport.ExecuteBatchAsync(b.Build(), cancellationToken).ConfigureAwait(false);
        if (res.IsFailure) return CommandResult<DeviceStatus>.Fail(res.Error!);

        uint id = DeviceJtagHelpers.DecodeSelectedDrU32(idHandle, res.Value!, chain);
        uint status = DeviceJtagHelpers.DecodeSelectedDrU32(stHandle, res.Value!, chain);
        bool done = (status & StatusDoneMask) != 0;
        bool fail = (status & StatusFailMask) != 0;
        return CommandResult<DeviceStatus>.Ok(new DeviceStatus(
            id, status, done, fail, $"ECP5 {Part.Id} IDCODE=0x{id:X8} STATUS=0x{status:X8} DONE={done} FAIL={fail}"));
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<uint>> ReadRegisterAsync(string registerName, CancellationToken cancellationToken)
    {
        string norm = registerName.Trim().ToLowerInvariant();
        if (norm is not ("stat" or "status" or "idcode"))
        {
            return CommandResult<uint>.Fail(CommandError.Validation("unsupported_ecp5_register",
                $"Register '{registerName}' is not supported on ECP5; expected 'status' or 'idcode'."));
        }

        var st = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
        if (st.IsFailure) return CommandResult<uint>.Fail(st.Error!);
        return CommandResult<uint>.Ok(norm == "idcode" ? st.Value!.IdCode : st.Value!.RawStatus);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<Unit>> ResetAsync(CancellationToken cancellationToken)
    {
        var b = new JtagBatchBuilder(transport.CurrentState);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrLscRefresh);
        b.Idle(64);
        DeviceJtagHelpers.AppendIr(b, chain, Part.IrWidth, IrBypass);
        var res = await transport.ExecuteBatchAsync(b.Build(), cancellationToken).ConfigureAwait(false);
        return res.IsFailure
            ? CommandResult<Unit>.Fail(CommandError.UnknownOutcome("ecp5_refresh_failed",
                $"ECP5 LSC_REFRESH command failed: {res.Error!.Message}",
                new RecoveryReport("reset", null, null, null, "Re-probe ECP5 IDCODE/STATUS before retrying refresh.")))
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
            return CommandResult<SramLoadReceipt>.Fail(CommandError.Validation("empty_bitstream", "ECP5 SRAM bitstream is empty."));

        if (chain is not null)
        {
            var verifyChain = await chain.VerifyChainAsync(transport, cancellationToken).ConfigureAwait(false);
            if (verifyChain.IsFailure) return CommandResult<SramLoadReceipt>.Fail(verifyChain.Error!);
        }

        progress?.Report(new ProgrammingProgress(OperationPhase.Connecting, 0, bitstreamBytes.Length, "Checking ECP5 IDCODE"));
        var preStatus = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
        if (preStatus.IsFailure) return CommandResult<SramLoadReceipt>.Fail(preStatus.Error!);
        if ((preStatus.Value!.IdCode & Part.IdCodeMask) != (Part.IdCode & Part.IdCodeMask))
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.Validation("idcode_mismatch",
                $"Connected IDCODE 0x{preStatus.Value.IdCode:X8} does not match {Part.Id} (0x{Part.IdCode:X8})."));
        }

        byte[]? reversed = isMsbFirst ? DeviceJtagHelpers.ReverseBitsPerByte(bitstreamBytes.Span) : null;
        ReadOnlySpan<byte> wireSpan = reversed is not null ? reversed : bitstreamBytes.Span;

        // ISC_ENABLE (0x08) -> ISC_ERASE (0x01) -> LSC_INIT_ADDRESS -> LSC_BITSTREAM_BURST
        var setup = new JtagBatchBuilder(transport.CurrentState);
        DeviceJtagHelpers.AppendIr(setup, chain, Part.IrWidth, IrIscEnable);
        DeviceJtagHelpers.AppendDr(setup, chain, 8, [0x08]);
        setup.Idle(2);
        DeviceJtagHelpers.AppendIr(setup, chain, Part.IrWidth, IrIscErase);
        DeviceJtagHelpers.AppendDr(setup, chain, 8, [0x01]);
        setup.Idle(32);
        DeviceJtagHelpers.AppendIr(setup, chain, Part.IrWidth, IrLscInitAddress);
        setup.Idle(2);
        DeviceJtagHelpers.AppendIr(setup, chain, Part.IrWidth, IrLscBitstreamBurst);
        var setupRes = await transport.ExecuteBatchAsync(setup.Build(), cancellationToken).ConfigureAwait(false);
        if (setupRes.IsFailure)
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.UnknownOutcome("ecp5_sram_erase_ambiguous",
                $"ECP5 SRAM erase/setup failed: {setupRes.Error!.Message}",
                new RecoveryReport("sram.load", 0, wireSpan.Length, null, "Re-probe ECP5 status and reload SRAM.")));
        }

        progress?.Report(new ProgrammingProgress(OperationPhase.Writing, 0, wireSpan.Length, "Streaming ECP5 SRAM bitstream"));
        var stream = new JtagBatchBuilder(transport.CurrentState);
        DeviceJtagHelpers.AppendDr(stream, chain, checked(wireSpan.Length * 8), wireSpan, captureTdo: false);
        DeviceJtagHelpers.AppendIr(stream, chain, Part.IrWidth, IrIscDisable);
        stream.Idle(32);
        DeviceJtagHelpers.AppendIr(stream, chain, Part.IrWidth, IrBypass);

        CommandResult<JtagBatchResult> streamRes;
        try
        {
            streamRes = await transport.ExecuteBatchAsync(stream.Build(), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.UnknownOutcome("ecp5_sram_write_cancelled",
                "ECP5 SRAM write was cancelled after ISC_ERASE.",
                new RecoveryReport("sram.load", 0, wireSpan.Length, null, "Re-probe ECP5 status and reload SRAM.")));
        }
        if (streamRes.IsFailure)
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.UnknownOutcome("ecp5_sram_write_failed",
                $"ECP5 SRAM write failed during LSC_BITSTREAM_BURST: {streamRes.Error!.Message}",
                new RecoveryReport("sram.load", 0, wireSpan.Length, null, "Re-probe ECP5 status and reload SRAM.")));
        }

        progress?.Report(new ProgrammingProgress(OperationPhase.Verifying, wireSpan.Length, wireSpan.Length, "Verifying ECP5 STATUS register"));
        CommandResult<DeviceStatus> postStatus;
        try
        {
            postStatus = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.UnknownOutcome("ecp5_post_status_cancelled",
                "ECP5 SRAM payload shifted, but post-load STATUS verification was cancelled.",
                new RecoveryReport("sram.load", 0, wireSpan.Length, bitstreamBytes.Length, "Re-read ECP5 STATUS before reloading.")));
        }
        if (postStatus.IsFailure)
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.UnknownOutcome("ecp5_post_status_failed",
                $"ECP5 SRAM payload shifted, but post-load STATUS read failed: {postStatus.Error!.Message}",
                new RecoveryReport("sram.load", 0, wireSpan.Length, bitstreamBytes.Length, "Re-read ECP5 STATUS before reloading.")));
        }

        bool ok = postStatus.Value!.ConfiguredDone && !postStatus.Value.CrcError;
        if (!ok)
        {
            return CommandResult<SramLoadReceipt>.Fail(CommandError.Execution("ecp5_sram_verify_failed",
                $"ECP5 SRAM verification failed: STATUS=0x{postStatus.Value.RawStatus:X8} (DONE={postStatus.Value.ConfiguredDone}, FAIL={postStatus.Value.CrcError})."));
        }

        return CommandResult<SramLoadReceipt>.Ok(new SramLoadReceipt(
            Part.Id,
            postStatus.Value.IdCode,
            bitstreamBytes.Length,
            DeviceJtagHelpers.Sha256Hex(bitstreamBytes.Span),
            postStatus.Value.RawStatus,
            Verified: true));
    }
}
