using System.Runtime.InteropServices;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;

namespace FpgaLoader.Transports.Usb;

/// <summary>
/// Clean-room FTDI AN_108 MPSSE clock divisor calculator and command packet encoder/decoder.
/// </summary>
public static class FtdiMpsseCodec
{
    /// <summary>MPSSE opcode: Clock Data Bytes Out on -ve edge, LSB first, no read.</summary>
    public const byte CmdBytesOut = 0x19;
    /// <summary>MPSSE opcode: Clock Data Bits Out on -ve edge, LSB first, no read.</summary>
    public const byte CmdBitsOut = 0x1B;
    /// <summary>MPSSE opcode: Clock Data Bytes Out/In, LSB first.</summary>
    public const byte CmdBytesOutIn = 0x39;
    /// <summary>MPSSE opcode: Clock Data Bits Out/In, LSB first.</summary>
    public const byte CmdBitsOutIn = 0x3B;
    /// <summary>MPSSE opcode: Clock Data to TMS pin (no read).</summary>
    public const byte CmdTmsOut = 0x4B;
    /// <summary>MPSSE opcode: Clock Data to TMS pin with read.</summary>
    public const byte CmdTmsOutIn = 0x6B;
    /// <summary>MPSSE opcode: Send Immediate (flush FTDI TX buffer back to host).</summary>
    public const byte CmdSendImmediate = 0x87;

    /// <summary>Smallest integer ceiling in Hz achievable with a 16-bit divisor and the selected source.</summary>
    public static uint MinimumClockHz(bool divideBy5 = false) =>
        ((divideBy5 ? 6_000_000u : 30_000_000u) + ushort.MaxValue) / 65_536u;

    /// <summary>
    /// Computes the FTDI MPSSE 16-bit clock divisor, rounding UP so actual TCK never exceeds <paramref name="requestedHz"/>.
    /// Base clock is 60 MHz when <paramref name="divideBy5"/> is false, or 12 MHz when true.
    /// </summary>
    public static (ushort Divisor, uint ActualHz) ComputeDivisor(uint requestedHz, bool divideBy5 = false)
    {
        if (requestedHz < MinimumClockHz(divideBy5))
            throw new ArgumentOutOfRangeException(nameof(requestedHz), "Clock ceiling is below the MPSSE minimum.");

        ulong baseHalfHz = divideBy5 ? 6_000_000UL : 30_000_000UL;
        if (requestedHz >= baseHalfHz)
            return (0, (uint)baseHalfHz);

        // TCK = baseHalfHz / (1 + divisor) <= requestedHz  =>  divisor >= ceil(baseHalfHz / requestedHz) - 1
        ulong ceilRatio = (baseHalfHz + requestedHz - 1) / requestedHz;
        ulong divisor = ceilRatio - 1;
        uint actual = (uint)(baseHalfHz / (1 + divisor));
        return ((ushort)divisor, actual);
    }

    /// <summary>Builds MPSSE initialization sequence (loopback off, clock divisor, low-byte direction/value).</summary>
    public static byte[] BuildInitSequence(ushort divisor, bool divideBy5, byte lowValue = 0x08, byte lowDirection = 0x0B) =>
    [
        (byte)(divideBy5 ? 0x8B : 0x8A), // Divide by 5 enable/disable
        0x97,                           // Disable adaptive clocking
        0x8D,                           // Disable 3-phase clocking
        0x85,                           // Loopback off
        0x86, (byte)(divisor & 0xFF), (byte)(divisor >> 8),
        0x80, lowValue, lowDirection,
    ];

    /// <summary>Encodes a <see cref="JtagBatch"/> into a contiguous FTDI MPSSE command byte stream.</summary>
    public static (byte[] Commands, int ExpectedReadBytes) EncodeBatch(JtagBatch batch)
    {
        var cmd = new List<byte>(Math.Max(64, batch.TdiAndTmsBuffer.Length + batch.Ops.Count * 8));
        int expectedRx = 0;
        var buf = batch.TdiAndTmsBuffer.Span;

        foreach (var op in batch.Ops)
        {
            switch (op.Kind)
            {
                case JtagOpKind.StateMove:
                    EncodeTmsBits(cmd, buf[op.TdiOffset..], op.BitCount, tdiLevel: false);
                    break;

                case JtagOpKind.IdleClocks:
                    int remainingIdle = op.BitCount;
                    while (remainingIdle > 0)
                    {
                        int chunk = Math.Min(remainingIdle, 7);
                        cmd.Add(CmdTmsOut);
                        cmd.Add((byte)(chunk - 1));
                        cmd.Add(0x00); // TMS=0 keeps Run-Test/Idle
                        remainingIdle -= chunk;
                    }
                    break;

                case JtagOpKind.ShiftBits when op.BitCount > 0:
                    int mainBits = op.ExitShiftOnLastBit ? op.BitCount - 1 : op.BitCount;
                    if (mainBits > 0)
                    {
                        int fullBytes = mainBits / 8;
                        int remBits = mainBits % 8;
                        if (fullBytes > 0)
                        {
                            // The Sipeed debugger loses data on long byte commands even
                            // when USB reports a full write. Keep TMS low between chunks.
                            int bytePos = 0;
                            while (bytePos < fullBytes)
                            {
                                int chunkBytes = Math.Min(512, fullBytes - bytePos);
                                ushort lenMinus1 = (ushort)(chunkBytes - 1);
                                cmd.Add(op.CaptureTdo ? CmdBytesOutIn : CmdBytesOut);
                                cmd.Add((byte)(lenMinus1 & 0xFF));
                                cmd.Add((byte)(lenMinus1 >> 8));
                                cmd.AddRange(buf.Slice(op.TdiOffset + bytePos, chunkBytes));
                                if (op.CaptureTdo) expectedRx += chunkBytes;
                                bytePos += chunkBytes;
                            }
                        }
                        if (remBits > 0)
                        {
                            cmd.Add(op.CaptureTdo ? CmdBitsOutIn : CmdBitsOut);
                            cmd.Add((byte)(remBits - 1));
                            cmd.Add(buf[op.TdiOffset + fullBytes]);
                            if (op.CaptureTdo) expectedRx += 1;
                        }
                    }

                    if (op.ExitShiftOnLastBit)
                    {
                        int lastBitIdx = op.BitCount - 1;
                        bool lastTdi = ((buf[op.TdiOffset + (lastBitIdx >> 3)] >> (lastBitIdx & 7)) & 1) != 0;
                        cmd.Add(op.CaptureTdo ? CmdTmsOutIn : CmdTmsOut);
                        cmd.Add(0x00); // 1 bit
                        cmd.Add((byte)(0x01 | (lastTdi ? 0x80 : 0x00))); // TMS=1, TDI=bit 7
                        if (op.CaptureTdo) expectedRx += 1;
                    }
                    break;
            }
        }

        if (expectedRx > 0)
            cmd.Add(CmdSendImmediate);
        return (cmd.ToArray(), expectedRx);
    }

    private static void EncodeTmsBits(List<byte> cmd, ReadOnlySpan<byte> tmsBytes, int bitCount, bool tdiLevel)
    {
        int bitPos = 0;
        while (bitPos < bitCount)
        {
            int chunk = Math.Min(7, bitCount - bitPos);
            byte packed = (byte)(tdiLevel ? 0x80 : 0x00);
            for (int i = 0; i < chunk; i++)
            {
                int idx = bitPos + i;
                bool tms = ((tmsBytes[idx >> 3] >> (idx & 7)) & 1) != 0;
                if (tms) packed |= (byte)(1 << i);
            }
            cmd.Add(CmdTmsOut);
            cmd.Add((byte)(chunk - 1));
            cmd.Add(packed);
            bitPos += chunk;
        }
    }
}

/// <summary>
/// FTDI MPSSE batched JTAG transport over the selected WinUSB or libusb <see cref="IUsbEndpointIo"/>.
/// </summary>
public sealed class FtdiMpsseUsbTransport : IBatchedJtagTransport
{
    private readonly IUsbEndpointIo usb;
    private readonly ushort wIndex;
    private readonly byte epIn;
    private readonly byte epOut;

    /// <inheritdoc />
    public AdapterCapabilities Capabilities { get; }

    /// <inheritdoc />
    public TapState CurrentState { get; private set; } = TapState.TestLogicReset;

    /// <summary>Initializes an FTDI MPSSE USB transport around an open <see cref="IUsbEndpointIo"/>.</summary>
    public FtdiMpsseUsbTransport(
        IUsbEndpointIo usb,
        string adapterName = "ftdi-libusb",
        int channel = 1,
        byte? epIn = null,
        byte? epOut = null)
    {
        this.usb = usb ?? throw new ArgumentNullException(nameof(usb));
        int clampedCh = Math.Clamp(channel, 1, 4);
        wIndex = (ushort)clampedCh;
        this.epIn = epIn ?? (byte)(0x81 + (clampedCh - 1) * 2);
        this.epOut = epOut ?? (byte)(0x02 + (clampedCh - 1) * 2);
        Capabilities = new AdapterCapabilities(
            AdapterName: adapterName,
            TransportKind: $"{usb.BackendId}-mpsse",
            SupportsJtag: true,
            SupportsDirectSpi: true,
            SupportsDfu: false,
            SupportsBatchedScans: true,
            MinClockHz: 1_000,
            MaxClockHz: 30_000_000,
            Qualification: QualificationLevel.ModelVerified);
    }

    /// <summary>True for a debugger whose physical TCK cannot be selected by this transport.</summary>
    public bool AdapterManagedClock => usb.AdapterManagedJtagClock;

    private static CommandError UncontrolledClock() => CommandError.Validation("jtag_clock_uncontrolled",
        "This debugger cannot enforce a JTAG clock ceiling. Omit --freq to accept adapter timing or use a programmable probe.");

    /// <summary>Resets the FTDI interface. Null accepts adapter timing only on an unmanaged TCK source.</summary>
    public async ValueTask<CommandResult<Unit>> InitializeAsync(
        uint? clockHz,
        CancellationToken cancellationToken,
        byte lowValue = 0x08,
        byte lowDirection = 0x0B,
        byte? highValue = null,
        byte? highDirection = null)
    {
        if (AdapterManagedClock && clockHz.HasValue)
            return CommandResult<Unit>.Fail(UncontrolledClock());
        if (!AdapterManagedClock && clockHz.GetValueOrDefault() < FtdiMpsseCodec.MinimumClockHz())
            return CommandResult<Unit>.Fail(CommandError.Validation("invalid_clock", "MPSSE requires at least 458 Hz."));
        // Reset SIO, purge RX/TX, set latency timer to 1ms, enable MPSSE bitmode (0x02)
        var r1 = await usb.ControlTransferAsync(0x40, 0x00, 0x0000, wIndex, Memory<byte>.Empty, 1000, cancellationToken).ConfigureAwait(false);
        if (r1.IsFailure) return CommandResult<Unit>.Fail(r1.Error!);
        var r2 = await usb.ControlTransferAsync(0x40, 0x09, 0x0001, wIndex, Memory<byte>.Empty, 1000, cancellationToken).ConfigureAwait(false);
        if (r2.IsFailure) return CommandResult<Unit>.Fail(r2.Error!);
        var r3 = await usb.ControlTransferAsync(0x40, 0x0B, 0x0200, wIndex, Memory<byte>.Empty, 1000, cancellationToken).ConfigureAwait(false);
        if (r3.IsFailure) return CommandResult<Unit>.Fail(r3.Error!);

        // Keep loopback off and set the pins without sending H-series clock opcodes
        // to implementations that acknowledge them but do not enforce the divisor.
        byte[] init = clockHz is uint hz
            ? FtdiMpsseCodec.BuildInitSequence(FtdiMpsseCodec.ComputeDivisor(hz).Divisor, false, lowValue, lowDirection)
            : [0x85, 0x80, lowValue, lowDirection];
        if (highValue.HasValue && highDirection.HasValue)
            init = [.. init, 0x82, highValue.Value, highDirection.Value];
        var wr = await usb.BulkWriteAsync(epOut, init, 2000, cancellationToken).ConfigureAwait(false);
        if (wr.IsFailure) return CommandResult<Unit>.Fail(wr.Error!);
        return wr.Value == init.Length ? CommandResult<Unit>.Ok(Unit.Value)
            : CommandResult<Unit>.Fail(CommandError.Execution("mpsse_short_write", "Incomplete MPSSE initialization."));
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken)
    {
        if (AdapterManagedClock) return CommandResult<uint>.Fail(UncontrolledClock());
        if (requestedHz < FtdiMpsseCodec.MinimumClockHz())
            return CommandResult<uint>.Fail(CommandError.Validation("invalid_clock", "MPSSE requires at least 458 Hz."));
        var (div, actual) = FtdiMpsseCodec.ComputeDivisor(requestedHz);
        byte[] cmd = [0x8A, 0x86, (byte)(div & 0xFF), (byte)(div >> 8)];
        var wr = await usb.BulkWriteAsync(epOut, cmd, 2000, cancellationToken).ConfigureAwait(false);
        if (wr.IsFailure) return CommandResult<uint>.Fail(wr.Error!);
        return wr.Value == cmd.Length ? CommandResult<uint>.Ok(actual)
            : CommandResult<uint>.Fail(CommandError.Execution("mpsse_short_write", "Incomplete TCK divisor command."));
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken cancellationToken)
    {
        var batch = new FpgaLoader.Jtag.JtagBatchBuilder(CurrentState).ResetToIdle().Build();
        var res = await ExecuteBatchAsync(batch, cancellationToken).ConfigureAwait(false);
        if (res.IsFailure) return CommandResult<Unit>.Fail(res.Error!);
        CurrentState = TapState.RunTestIdle;
        return CommandResult<Unit>.Ok(Unit.Value);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken cancellationToken)
    {
        var (commands, expectedRx) = FtdiMpsseCodec.EncodeBatch(batch);
        // Bound individual USB writes independently of the MPSSE command size.
        // At 1 MHz a whole Primer image needs >7 s on the wire, beyond a 5 s write.
        const int writeLimit = 16 * 1024;
        for (int offset = 0; offset < commands.Length;)
        {
            var block = commands.AsMemory(offset, Math.Min(writeLimit, commands.Length - offset));
            var wr = await usb.BulkWriteAsync(epOut, block, 5000, cancellationToken).ConfigureAwait(false);
            if (wr.IsFailure) return CommandResult<JtagBatchResult>.Fail(wr.Error!);
            if (wr.Value != block.Length)
                return CommandResult<JtagBatchResult>.Fail(CommandError.Execution("mpsse_short_write",
                    $"USB accepted {wr.Value} of {block.Length} bytes at command offset {offset}."));
            offset += block.Length;
        }

        List<byte>? collected = null;
        if (expectedRx > 0)
        {
            collected = new List<byte>(expectedRx);
            int emptyPackets = 0;
            while (collected.Count < expectedRx)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int needed = expectedRx - collected.Count + 64;
                int alignedRead = ((needed + 511) / 512) * 512;
                var rd = await usb.BulkReadAsync(epIn, alignedRead, 5000, cancellationToken).ConfigureAwait(false);
                if (rd.IsFailure) return CommandResult<JtagBatchResult>.Fail(rd.Error!);
                int added = AppendStrippedFtdiPackets(rd.Value!, 512, collected);
                if (added == 0)
                {
                    if (++emptyPackets > 1024)
                    {
                        return CommandResult<JtagBatchResult>.Fail(CommandError.Execution("ftdi_mpsse_read_timeout",
                            $"Timed out waiting for {expectedRx} TDO bytes (received {collected.Count})."));
                    }
                }
                else
                {
                    emptyPackets = 0;
                }
            }
        }

        // Update tracked state to the last op's destination
        if (batch.Ops.Count > 0)
        {
            var last = batch.Ops[^1];
            CurrentState = last.Kind switch
            {
                JtagOpKind.ShiftBits when last.ExitShiftOnLastBit =>
                    last.TargetState == TapState.ShiftIr ? TapState.Exit1Ir : TapState.Exit1Dr,
                _ => last.TargetState,
            };
        }

        ReadOnlySpan<byte> rxSpan = collected is not null
            ? CollectionsMarshal.AsSpan(collected)[..expectedRx]
            : ReadOnlySpan<byte>.Empty;
        byte[] unpacked = UnpackTdo(batch, rxSpan);
        return CommandResult<JtagBatchResult>.Ok(new JtagBatchResult(unpacked));
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => usb.DisposeAsync();

    internal static int AppendStrippedFtdiPackets(ReadOnlySpan<byte> usbBuffer, int maxPacketSize, List<byte> dst)
    {
        int before = dst.Count;
        for (int off = 0; off < usbBuffer.Length; off += maxPacketSize)
        {
            int pktLen = Math.Min(maxPacketSize, usbBuffer.Length - off);
            if (pktLen > 2)
                dst.AddRange(usbBuffer.Slice(off + 2, pktLen - 2));
        }
        return dst.Count - before;
    }

    private static byte[] UnpackTdo(JtagBatch batch, ReadOnlySpan<byte> rawRx)
    {
        if (batch.ExpectedTdoBufferLength == 0)
            return [];
        byte[] dst = new byte[batch.ExpectedTdoBufferLength];
        int rxPos = 0;

        foreach (var op in batch.Ops)
        {
            if (op.Kind != JtagOpKind.ShiftBits || !op.CaptureTdo || op.BitCount == 0)
                continue;

            int mainBits = op.ExitShiftOnLastBit ? op.BitCount - 1 : op.BitCount;
            int fullBytes = mainBits / 8;
            int remBits = mainBits % 8;

            if (fullBytes > 0 && rxPos + fullBytes <= rawRx.Length)
            {
                rawRx.Slice(rxPos, fullBytes).CopyTo(dst.AsSpan(op.TdoOffset));
                rxPos += fullBytes;
            }
            if (remBits > 0 && rxPos < rawRx.Length)
            {
                // MPSSE shifts partial bits into MSB side of the returned byte
                byte shifted = (byte)(rawRx[rxPos++] >> (8 - remBits));
                dst[op.TdoOffset + fullBytes] = shifted;
            }
            if (op.ExitShiftOnLastBit && rxPos < rawRx.Length)
            {
                // TMS read shifts TDO into bit 7 of the returned byte
                bool lastTdo = (rawRx[rxPos++] & 0x80) != 0;
                if (lastTdo)
                {
                    int bitIdx = op.BitCount - 1;
                    dst[op.TdoOffset + (bitIdx >> 3)] |= (byte)(1 << (bitIdx & 7));
                }
            }
        }
        return dst;
    }
}

/// <summary>Direct SPI master over FTDI MPSSE (<c>0x11</c>/<c>0x31</c> + GPIOL CS pin).</summary>
public sealed class FtdiMpsseSpiTransport : ISpiTransport
{
    private readonly IUsbEndpointIo usb;
    private readonly byte epIn;
    private readonly byte epOut;

    /// <inheritdoc />
    public AdapterCapabilities Capabilities { get; }

    /// <summary>Creates a direct FTDI MPSSE SPI transport.</summary>
    public FtdiMpsseSpiTransport(IUsbEndpointIo usb, string adapterName = "ftdi-spi", byte epIn = 0x81, byte epOut = 0x02)
    {
        this.usb = usb ?? throw new ArgumentNullException(nameof(usb));
        this.epIn = epIn;
        this.epOut = epOut;
        Capabilities = new AdapterCapabilities(adapterName, $"{usb.BackendId}-mpsse-spi", false, true, false, true, 1_000, 30_000_000, QualificationLevel.ModelVerified);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken)
    {
        if (requestedHz < FtdiMpsseCodec.MinimumClockHz())
            return CommandResult<uint>.Fail(CommandError.Validation("invalid_clock", "MPSSE requires at least 458 Hz."));
        var (div, actual) = FtdiMpsseCodec.ComputeDivisor(requestedHz);
        byte[] cmd = [0x8A, 0x86, (byte)(div & 0xFF), (byte)(div >> 8)];
        var wr = await usb.BulkWriteAsync(epOut, cmd, 2000, cancellationToken).ConfigureAwait(false);
        return wr.IsFailure ? CommandResult<uint>.Fail(wr.Error!) : CommandResult<uint>.Ok(actual);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<byte[]>> TransferAsync(
        ReadOnlyMemory<byte> tx, int rxLen, SpiTransferMode mode = SpiTransferMode.Single, CancellationToken cancellationToken = default)
    {
        if (mode != SpiTransferMode.Single)
            return CommandResult<byte[]>.Fail(CommandError.Validation("spi_mode_unsupported", "FTDI MPSSE SPI supports single-bit mode."));
        if (rxLen < 0)
            return CommandResult<byte[]>.Fail(CommandError.Validation("invalid_spi_read_length", $"SPI read length ({rxLen}) must be non-negative."));

        int estimatedCapacity = 16 + tx.Length + (tx.Length >> 16) * 3 + (rxLen >> 16) * 3;
        var cmd = new List<byte>(estimatedCapacity) { 0x80, 0x00, 0x0B }; // Assert CS low

        int txPos = 0;
        while (txPos < tx.Length)
        {
            int chunk = Math.Min(65536, tx.Length - txPos);
            ushort lenMinus1 = (ushort)(chunk - 1);
            cmd.Add(0x11); // Out bytes MSB-first -ve edge
            cmd.Add((byte)(lenMinus1 & 0xFF));
            cmd.Add((byte)(lenMinus1 >> 8));
            cmd.AddRange(tx.Span.Slice(txPos, chunk));
            txPos += chunk;
        }

        int rxRem = rxLen;
        while (rxRem > 0)
        {
            int chunk = Math.Min(65536, rxRem);
            ushort lenMinus1 = (ushort)(chunk - 1);
            cmd.Add(0x20); // In bytes MSB-first +ve edge
            cmd.Add((byte)(lenMinus1 & 0xFF));
            cmd.Add((byte)(lenMinus1 >> 8));
            rxRem -= chunk;
        }

        cmd.AddRange([0x80, 0x08, 0x0B]); // Deassert CS high
        if (rxLen > 0) cmd.Add(FtdiMpsseCodec.CmdSendImmediate);

        var wr = await usb.BulkWriteAsync(epOut, cmd.ToArray(), 5000, cancellationToken).ConfigureAwait(false);
        if (wr.IsFailure) return CommandResult<byte[]>.Fail(wr.Error!);

        if (rxLen == 0)
            return CommandResult<byte[]>.Ok([]);

        var collected = new List<byte>(rxLen);
        int emptyPackets = 0;
        while (collected.Count < rxLen)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int needed = rxLen - collected.Count + 64;
            int alignedRead = ((needed + 511) / 512) * 512;
            var rd = await usb.BulkReadAsync(epIn, alignedRead, 5000, cancellationToken).ConfigureAwait(false);
            if (rd.IsFailure) return CommandResult<byte[]>.Fail(rd.Error!);
            int added = FtdiMpsseUsbTransport.AppendStrippedFtdiPackets(rd.Value!, 512, collected);
            if (added == 0)
            {
                if (++emptyPackets > 1024)
                {
                    return CommandResult<byte[]>.Fail(CommandError.Execution("ftdi_spi_read_timeout",
                        $"Timed out waiting for {rxLen} SPI bytes (received {collected.Count})."));
                }
            }
            else
            {
                emptyPackets = 0;
            }
        }
        return CommandResult<byte[]>.Ok(CollectionsMarshal.AsSpan(collected)[..rxLen].ToArray());
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => usb.DisposeAsync();
}
