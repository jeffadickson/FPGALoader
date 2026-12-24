using System.Runtime.InteropServices;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;

namespace FpgaLoader.Transports.Usb;

/// <summary>
/// Clean-room Altera/Intel USB-Blaster I JTAG transport running over <see cref="IUsbEndpointIo"/>.
/// Uses bit-bang bytes for state moves/sub-byte tails and byte-shift mode (<c>0x80 | len</c>) for bulk shifts,
/// stripping FTDI 2-byte modem-status headers from bulk IN packets.
/// </summary>
public sealed class UsbBlasterJtagTransport : IBatchedJtagTransport
{
    private const byte BitTck = 0x01;
    private const byte BitTms = 0x02;
    private const byte BitTdi = 0x10;
    private const byte BitOe = 0x20;
    private const byte FlagRead = 0x40;
    private const byte FlagByteShift = 0x80;
    private const int MaxByteShiftChunk = 63;

    private readonly IUsbEndpointIo usb;
    private readonly byte epIn;
    private readonly byte epOut;

    /// <inheritdoc />
    public AdapterCapabilities Capabilities { get; } = new(
        "usb-blaster", "libusb-blaster", true, false, false, true, 100_000, 12_000_000, QualificationLevel.ModelVerified);

    /// <inheritdoc />
    public TapState CurrentState { get; private set; } = TapState.TestLogicReset;

    /// <summary>Initializes a USB-Blaster I transport.</summary>
    /// <param name="usb">Open USB bulk endpoint handle.</param>
    /// <param name="epIn">Bulk IN endpoint address (default <c>0x81</c>).</param>
    /// <param name="epOut">Bulk OUT endpoint address (default <c>0x02</c>).</param>
    public UsbBlasterJtagTransport(IUsbEndpointIo usb, byte epIn = 0x81, byte epOut = 0x02)
    {
        this.usb = usb ?? throw new ArgumentNullException(nameof(usb));
        this.epIn = epIn;
        this.epOut = epOut;
    }

    /// <inheritdoc />
    public ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Original USB-Blaster I uses a fixed ~12 MHz / ~6 MHz shift clock.
        return ValueTask.FromResult(CommandResult<uint>.Ok(Math.Clamp(requestedHz, 100_000u, 12_000_000u)));
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken cancellationToken)
    {
        byte[] pkt = new byte[12];
        for (int i = 0; i < 5; i++)
        {
            pkt[i * 2] = BitOe | BitTms;
            pkt[i * 2 + 1] = BitOe | BitTms | BitTck;
        }
        pkt[10] = BitOe;
        pkt[11] = BitOe | BitTck;
        var wr = await usb.BulkWriteAsync(epOut, pkt, 2000, cancellationToken).ConfigureAwait(false);
        if (wr.IsFailure) return CommandResult<Unit>.Fail(wr.Error!);
        CurrentState = TapState.RunTestIdle;
        return CommandResult<Unit>.Ok(Unit.Value);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken cancellationToken)
    {
        byte[] tdoOut = new byte[batch.ExpectedTdoBufferLength];
        var buf = batch.TdiAndTmsBuffer;

        foreach (var op in batch.Ops)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (op.Kind == JtagOpKind.StateMove && op.BitCount > 0)
            {
                byte[] pkt = new byte[op.BitCount * 2];
                for (int b = 0; b < op.BitCount; b++)
                {
                    bool tms = ((buf.Span[op.TdiOffset + (b >> 3)] >> (b & 7)) & 1) != 0;
                    byte baseVal = (byte)(BitOe | (tms ? BitTms : 0));
                    pkt[b * 2] = baseVal;
                    pkt[b * 2 + 1] = (byte)(baseVal | BitTck);
                }
                var wr = await usb.BulkWriteAsync(epOut, pkt, 2000, cancellationToken).ConfigureAwait(false);
                if (wr.IsFailure) return CommandResult<JtagBatchResult>.Fail(wr.Error!);
                CurrentState = op.TargetState;
            }
            else if (op.Kind == JtagOpKind.IdleClocks && op.BitCount > 0)
            {
                int remaining = op.BitCount;
                while (remaining > 0)
                {
                    int chunk = Math.Min(32, remaining);
                    byte[] pkt = new byte[chunk * 2];
                    for (int i = 0; i < chunk; i++)
                    {
                        pkt[i * 2] = BitOe;
                        pkt[i * 2 + 1] = BitOe | BitTck;
                    }
                    var wr = await usb.BulkWriteAsync(epOut, pkt, 2000, cancellationToken).ConfigureAwait(false);
                    if (wr.IsFailure) return CommandResult<JtagBatchResult>.Fail(wr.Error!);
                    remaining -= chunk;
                }
            }
            else if (op.Kind == JtagOpKind.ShiftBits && op.BitCount > 0)
            {
                int mainBits = op.ExitShiftOnLastBit ? op.BitCount - 1 : op.BitCount;
                int fullBytes = mainBits >> 3;
                int bytePos = 0;

                // Full-byte shifts via USB-Blaster byte-shift mode (0x80 | len [| 0x40 read])
                while (bytePos < fullBytes)
                {
                    int chunk = Math.Min(MaxByteShiftChunk, fullBytes - bytePos);
                    byte[] pkt = new byte[1 + chunk];
                    pkt[0] = (byte)(FlagByteShift | (op.CaptureTdo ? FlagRead : 0) | chunk);
                    buf.Span.Slice(op.TdiOffset + bytePos, chunk).CopyTo(pkt.AsSpan(1));
                    var wr = await usb.BulkWriteAsync(epOut, pkt, 5000, cancellationToken).ConfigureAwait(false);
                    if (wr.IsFailure) return CommandResult<JtagBatchResult>.Fail(wr.Error!);
                    if (op.CaptureTdo)
                    {
                        var rd = await ReadFtdiBytesAsync(chunk, cancellationToken).ConfigureAwait(false);
                        if (rd.IsFailure) return CommandResult<JtagBatchResult>.Fail(rd.Error!);
                        rd.Value!.AsSpan(0, chunk).CopyTo(tdoOut.AsSpan(op.TdoOffset + bytePos));
                    }
                    bytePos += chunk;
                }

                // Sub-byte tail and optional final TMS=1 exit bit via bit-bang mode
                int tailStart = fullBytes << 3;
                int tailCount = op.BitCount - tailStart;
                if (tailCount > 0)
                {
                    byte[] pkt = new byte[tailCount * 2];
                    for (int i = 0; i < tailCount; i++)
                    {
                        int bitIdx = tailStart + i;
                        bool tdi = ((buf.Span[op.TdiOffset + (bitIdx >> 3)] >> (bitIdx & 7)) & 1) != 0;
                        bool tms = op.ExitShiftOnLastBit && bitIdx == op.BitCount - 1;
                        byte lo = (byte)(BitOe | (tdi ? BitTdi : 0) | (tms ? BitTms : 0));
                        pkt[i * 2] = (byte)(lo | (op.CaptureTdo ? FlagRead : 0));
                        pkt[i * 2 + 1] = (byte)(lo | BitTck);
                    }
                    var wr = await usb.BulkWriteAsync(epOut, pkt, 2000, cancellationToken).ConfigureAwait(false);
                    if (wr.IsFailure) return CommandResult<JtagBatchResult>.Fail(wr.Error!);
                    if (op.CaptureTdo)
                    {
                        var rd = await ReadFtdiBytesAsync(tailCount, cancellationToken).ConfigureAwait(false);
                        if (rd.IsFailure) return CommandResult<JtagBatchResult>.Fail(rd.Error!);
                        for (int i = 0; i < tailCount; i++)
                        {
                            if ((rd.Value![i] & 1) != 0)
                            {
                                int bitIdx = tailStart + i;
                                tdoOut[op.TdoOffset + (bitIdx >> 3)] |= (byte)(1 << (bitIdx & 7));
                            }
                        }
                    }
                }

                CurrentState = op.ExitShiftOnLastBit
                    ? (op.TargetState == TapState.ShiftIr ? TapState.Exit1Ir : TapState.Exit1Dr)
                    : op.TargetState;
            }
        }

        return CommandResult<JtagBatchResult>.Ok(new JtagBatchResult(tdoOut));
    }

    private async ValueTask<CommandResult<byte[]>> ReadFtdiBytesAsync(int expectedBytes, CancellationToken ct)
    {
        var collected = new List<byte>(expectedBytes);
        int emptyPackets = 0;
        while (collected.Count < expectedBytes)
        {
            ct.ThrowIfCancellationRequested();
            int needed = expectedBytes - collected.Count + 64;
            int alignedRead = ((needed + 63) / 64) * 64;
            var rd = await usb.BulkReadAsync(epIn, alignedRead, 5000, ct).ConfigureAwait(false);
            if (rd.IsFailure) return CommandResult<byte[]>.Fail(rd.Error!);
            int added = FtdiMpsseUsbTransport.AppendStrippedFtdiPackets(rd.Value!, 64, collected);
            if (added == 0 && ++emptyPackets > 1024)
            {
                return CommandResult<byte[]>.Fail(CommandError.Execution("usb_blaster_read_timeout",
                    $"Timed out waiting for {expectedBytes} USB-Blaster TDO bytes (received {collected.Count})."));
            }
            if (added > 0) emptyPackets = 0;
        }
        return CommandResult<byte[]>.Ok(CollectionsMarshal.AsSpan(collected)[..expectedBytes].ToArray());
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => usb.DisposeAsync();
}
