using System.Buffers.Binary;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Simd;
using FpgaLoader.Abstractions.Transports;

namespace FpgaLoader.Transports.Usb;

/// <summary>Clean-room WCH CH347 USB High-Speed JTAG packet framer and transport (FPL-008).</summary>
public sealed class Ch347JtagTransport : IBatchedJtagTransport
{
    private const byte CmdClockInit = 0xD0;
    private const byte CmdBitOpRead = 0xD1;
    private const byte CmdBitOp = 0xD2;
    private const byte CmdShiftWriteRead = 0xD3;
    private const byte CmdShiftWriteOnly = 0xD4;
    private const int MaxShiftBytesPerPacket = 4096;
    private readonly IUsbEndpointIo usb;
    private readonly byte epIn;
    private readonly byte epOut;

    /// <inheritdoc />
    public AdapterCapabilities Capabilities { get; } = new(
        "ch347", "libusb-ch347", true, true, false, true, 468_750, 60_000_000, QualificationLevel.ModelVerified);

    /// <inheritdoc />
    public TapState CurrentState { get; private set; } = TapState.TestLogicReset;

    /// <summary>Initializes a CH347 JTAG transport.</summary>
    public Ch347JtagTransport(IUsbEndpointIo usb, byte epIn = 0x86, byte epOut = 0x06)
    {
        this.usb = usb ?? throw new ArgumentNullException(nameof(usb));
        this.epIn = epIn;
        this.epOut = epOut;
    }

    /// <summary>Encodes a CH347 clock-init frame (divisor index 0..7).</summary>
    public static byte[] BuildClockFrame(uint requestedHz, out uint actualHz)
    {
        uint[] speeds = [468_750, 937_500, 1_875_000, 3_750_000, 7_500_000, 15_000_000, 30_000_000, 60_000_000];
        byte idx = 0;
        for (byte i = 0; i < speeds.Length; i++)
        {
            if (speeds[i] <= requestedHz) idx = i;
        }
        actualHz = speeds[idx];
        return [CmdClockInit, 0x06, 0x00, 0x00, idx, 0x00, 0x00, 0x00, 0x00];
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken)
    {
        byte[] frame = BuildClockFrame(requestedHz, out uint actual);
        var wr = await usb.BulkWriteAsync(epOut, frame, 2000, cancellationToken).ConfigureAwait(false);
        if (wr.IsFailure) return CommandResult<uint>.Fail(wr.Error!);
        var rd = await usb.BulkReadAsync(epIn, 64, 2000, cancellationToken).ConfigureAwait(false);
        return rd.IsFailure ? CommandResult<uint>.Fail(rd.Error!) : CommandResult<uint>.Ok(actual);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken cancellationToken)
    {
        // Bitbang TMS=1 x5 then TMS=0
        byte[] pkt = [CmdBitOp, 0x0C, 0x00, 0x02, 0x03, 0x02, 0x03, 0x02, 0x03, 0x02, 0x03, 0x02, 0x03, 0x00, 0x01];
        var wr = await usb.BulkWriteAsync(epOut, pkt, 2000, cancellationToken).ConfigureAwait(false);
        if (wr.IsFailure) return CommandResult<Unit>.Fail(wr.Error!);
        CurrentState = TapState.RunTestIdle;
        return CommandResult<Unit>.Ok(Unit.Value);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken cancellationToken)
    {
        byte[] tdoOut = new byte[batch.ExpectedTdoBufferLength];
        var tdiBuf = batch.TdiAndTmsBuffer;

        foreach (var op in batch.Ops)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (op.Kind == JtagOpKind.StateMove && op.BitCount > 0)
            {
                var err = await ClockBitSequenceAsync(op.BitCount, b =>
                    ((tdiBuf.Span[op.TdiOffset + (b >> 3)] >> (b & 7)) & 1) != 0, _ => false, null, 0, cancellationToken).ConfigureAwait(false);
                if (err.IsFailure) return CommandResult<JtagBatchResult>.Fail(err.Error!);
                CurrentState = op.TargetState;
            }
            else if (op.Kind == JtagOpKind.IdleClocks && op.BitCount > 0)
            {
                var err = await ClockBitSequenceAsync(op.BitCount, _ => false, _ => false, null, 0, cancellationToken).ConfigureAwait(false);
                if (err.IsFailure) return CommandResult<JtagBatchResult>.Fail(err.Error!);
            }
            else if (op.Kind == JtagOpKind.ShiftBits && op.BitCount > 0)
            {
                int mainBits = op.ExitShiftOnLastBit ? op.BitCount - 1 : op.BitCount;
                int fullBytes = mainBits >> 3;
                int bytePos = 0;

                // Full-byte bulk shifts via CmdShiftWriteRead / CmdShiftWriteOnly (TMS stays 0)
                while (bytePos < fullBytes)
                {
                    int chunk = Math.Min(MaxShiftBytesPerPacket, fullBytes - bytePos);
                    byte[] pkt = new byte[3 + chunk];
                    pkt[0] = op.CaptureTdo ? CmdShiftWriteRead : CmdShiftWriteOnly;
                    pkt[1] = (byte)(chunk & 0xFF);
                    pkt[2] = (byte)(chunk >> 8);
                    tdiBuf.Span.Slice(op.TdiOffset + bytePos, chunk).CopyTo(pkt.AsSpan(3));
                    var wr = await usb.BulkWriteAsync(epOut, pkt, 5000, cancellationToken).ConfigureAwait(false);
                    if (wr.IsFailure) return CommandResult<JtagBatchResult>.Fail(wr.Error!);

                    if (op.CaptureTdo)
                    {
                        var rd = await usb.BulkReadAsync(epIn, chunk + 3, 5000, cancellationToken).ConfigureAwait(false);
                        if (rd.IsFailure) return CommandResult<JtagBatchResult>.Fail(rd.Error!);
                        byte[] rx = rd.Value!;
                        if (rx.Length > 3)
                            rx.AsSpan(3, Math.Min(chunk, rx.Length - 3)).CopyTo(tdoOut.AsSpan(op.TdoOffset + bytePos));
                    }
                    bytePos += chunk;
                }

                // Remainder sub-byte bits + optional TMS=1 exit bit via CmdBitOp
                int tailStartBit = fullBytes << 3;
                int tailCount = op.BitCount - tailStartBit;
                if (tailCount > 0)
                {
                    var err = await ClockBitSequenceAsync(
                        tailCount,
                        b => op.ExitShiftOnLastBit && b == tailCount - 1,
                        b =>
                        {
                            int srcBit = tailStartBit + b;
                            return ((tdiBuf.Span[op.TdiOffset + (srcBit >> 3)] >> (srcBit & 7)) & 1) != 0;
                        },
                        op.CaptureTdo ? tdoOut : null,
                        op.TdoOffset,
                        tailStartBit,
                        op.CaptureTdo,
                        cancellationToken).ConfigureAwait(false);
                    if (err.IsFailure) return CommandResult<JtagBatchResult>.Fail(err.Error!);
                }

                CurrentState = op.ExitShiftOnLastBit
                    ? (op.TargetState == TapState.ShiftIr ? TapState.Exit1Ir : TapState.Exit1Dr)
                    : op.TargetState;
            }
        }
        return CommandResult<JtagBatchResult>.Ok(new JtagBatchResult(tdoOut));
    }

    private ValueTask<CommandResult<Unit>> ClockBitSequenceAsync(
        int bitCount,
        Func<int, bool> getTms,
        Func<int, bool> getTdi,
        byte[]? tdoDst,
        int tdoBaseOffset,
        CancellationToken ct) =>
        ClockBitSequenceAsync(bitCount, getTms, getTdi, tdoDst, tdoBaseOffset, 0, captureTdo: false, ct);

    private async ValueTask<CommandResult<Unit>> ClockBitSequenceAsync(
        int bitCount,
        Func<int, bool> getTms,
        Func<int, bool> getTdi,
        byte[]? tdoDst,
        int tdoBaseOffset,
        int bitBaseIndex,
        bool captureTdo,
        CancellationToken ct)
    {
        const int maxBitsPerBitOp = 128;
        int pos = 0;
        while (pos < bitCount)
        {
            int chunk = Math.Min(maxBitsPerBitOp, bitCount - pos);
            int dataLen = chunk * 2;
            byte[] pkt = new byte[3 + dataLen];
            pkt[0] = captureTdo ? CmdBitOpRead : CmdBitOp;
            pkt[1] = (byte)(dataLen & 0xFF);
            pkt[2] = (byte)(dataLen >> 8);
            for (int b = 0; b < chunk; b++)
            {
                bool tms = getTms(pos + b);
                bool tdi = getTdi(pos + b);
                byte level = (byte)((tms ? 0x02 : 0x00) | (tdi ? 0x10 : 0x00));
                pkt[3 + b * 2] = level;
                pkt[4 + b * 2] = (byte)(level | 0x01);
            }
            var wr = await usb.BulkWriteAsync(epOut, pkt, 2000, ct).ConfigureAwait(false);
            if (wr.IsFailure) return CommandResult<Unit>.Fail(wr.Error!);
            if (captureTdo && tdoDst is not null)
            {
                // Drain/capture TDO bit readings if returned by adapter
                var rd = await usb.BulkReadAsync(epIn, Math.Max(64, chunk + 3), 2000, ct).ConfigureAwait(false);
                if (rd.IsFailure) return CommandResult<Unit>.Fail(rd.Error!);
                byte[] rx = rd.Value!;
                for (int b = 0; b < chunk && 3 + b < rx.Length; b++)
                {
                    if ((rx[3 + b] & 0x01) != 0)
                    {
                        int dstBit = bitBaseIndex + pos + b;
                        tdoDst[tdoBaseOffset + (dstBit >> 3)] |= (byte)(1 << (dstBit & 7));
                    }
                }
            }
            pos += chunk;
        }
        return CommandResult<Unit>.Ok(Unit.Value);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => usb.DisposeAsync();
}

/// <summary>Clean-room ARM CMSIS-DAP (v1 HID / v2 Bulk) JTAG transport.</summary>
public sealed class CmsisDapJtagTransport : IBatchedJtagTransport
{
    private const byte DapSwjClock = 0x11;
    private const byte DapJtagSequence = 0x14;
    private readonly IHidReportIo? hid;
    private readonly IUsbEndpointIo? bulk;
    private readonly byte epIn;
    private readonly byte epOut;

    /// <inheritdoc />
    public AdapterCapabilities Capabilities { get; } = new(
        "cmsisdap", "cmsis-dap", true, false, false, true, 10_000, 20_000_000, QualificationLevel.ModelVerified);

    /// <inheritdoc />
    public TapState CurrentState { get; private set; } = TapState.TestLogicReset;

    /// <summary>Creates a CMSIS-DAP v1 HID transport.</summary>
    public CmsisDapJtagTransport(IHidReportIo hid) => this.hid = hid ?? throw new ArgumentNullException(nameof(hid));

    /// <summary>Creates a CMSIS-DAP v2 WinUSB Bulk transport.</summary>
    public CmsisDapJtagTransport(IUsbEndpointIo bulk, byte epIn = 0x81, byte epOut = 0x01)
    {
        this.bulk = bulk ?? throw new ArgumentNullException(nameof(bulk));
        this.epIn = epIn;
        this.epOut = epOut;
    }

    /// <summary>Encodes a CMSIS-DAP <c>DAP_JTAG_Sequence</c> command packet (1..64 bits per sequence).</summary>
    public static byte[] BuildJtagSequenceFrame(int bitCount, bool tmsHigh, bool captureTdo, ReadOnlySpan<byte> tdi)
    {
        if (bitCount is <= 0 or > 64)
            throw new ArgumentOutOfRangeException(nameof(bitCount), "CMSIS-DAP sequence supports 1..64 bits per frame.");
        int cycles = bitCount == 64 ? 0 : bitCount; // CMSIS-DAP encodes 64 as 0
        byte info = (byte)((cycles & 0x3F) | (tmsHigh ? 0x40 : 0x00) | (captureTdo ? 0x80 : 0x00));
        int byteLen = (bitCount + 7) / 8;
        byte[] pkt = new byte[3 + byteLen];
        pkt[0] = DapJtagSequence;
        pkt[1] = 1; // 1 sequence
        pkt[2] = info;
        tdi[..Math.Min(byteLen, tdi.Length)].CopyTo(pkt.AsSpan(3));
        return pkt;
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken)
    {
        byte[] cmd = new byte[5];
        cmd[0] = DapSwjClock;
        BinaryPrimitives.WriteUInt32LittleEndian(cmd.AsSpan(1, 4), requestedHz);
        var rsp = await ExchangeAsync(cmd, cancellationToken).ConfigureAwait(false);
        return rsp.IsFailure ? CommandResult<uint>.Fail(rsp.Error!) : CommandResult<uint>.Ok(requestedHz);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken cancellationToken)
    {
        byte[] seq = BuildJtagSequenceFrame(5, tmsHigh: true, captureTdo: false, [0]);
        var r1 = await ExchangeAsync(seq, cancellationToken).ConfigureAwait(false);
        if (r1.IsFailure) return CommandResult<Unit>.Fail(r1.Error!);
        byte[] idle = BuildJtagSequenceFrame(1, tmsHigh: false, captureTdo: false, [0]);
        var r2 = await ExchangeAsync(idle, cancellationToken).ConfigureAwait(false);
        if (r2.IsFailure) return CommandResult<Unit>.Fail(r2.Error!);
        CurrentState = TapState.RunTestIdle;
        return CommandResult<Unit>.Ok(Unit.Value);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken cancellationToken)
    {
        byte[] tdo = new byte[batch.ExpectedTdoBufferLength];
        var buf = batch.TdiAndTmsBuffer;

        foreach (var op in batch.Ops)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (op.Kind == JtagOpKind.StateMove)
            {
                for (int b = 0; b < op.BitCount; b++)
                {
                    bool tms = ((buf.Span[op.TdiOffset + (b >> 3)] >> (b & 7)) & 1) != 0;
                    var rsp = await ExchangeAsync(BuildJtagSequenceFrame(1, tms, false, [0]), cancellationToken).ConfigureAwait(false);
                    if (rsp.IsFailure) return CommandResult<JtagBatchResult>.Fail(rsp.Error!);
                }
                CurrentState = op.TargetState;
            }
            else if (op.Kind == JtagOpKind.IdleClocks && op.BitCount > 0)
            {
                int remaining = op.BitCount;
                byte[] zero = new byte[8];
                while (remaining > 0)
                {
                    int chunkBits = Math.Min(64, remaining);
                    var rsp = await ExchangeAsync(BuildJtagSequenceFrame(chunkBits, tmsHigh: false, captureTdo: false, zero), cancellationToken).ConfigureAwait(false);
                    if (rsp.IsFailure) return CommandResult<JtagBatchResult>.Fail(rsp.Error!);
                    remaining -= chunkBits;
                }
            }
            else if (op.Kind == JtagOpKind.ShiftBits && op.BitCount > 0)
            {
                int main = op.ExitShiftOnLastBit ? op.BitCount - 1 : op.BitCount;
                int bitPos = 0;
                byte[] chunkTdi = new byte[8];

                while (bitPos < main)
                {
                    int chunkBits = Math.Min(64, main - bitPos);
                    int chunkBytes = (chunkBits + 7) >> 3;
                    Array.Clear(chunkTdi);
                    ExtractBitSlice(buf.Span, op.TdiOffset, bitPos, chunkBits, chunkTdi);

                    var rsp = await ExchangeAsync(
                        BuildJtagSequenceFrame(chunkBits, tmsHigh: false, op.CaptureTdo, chunkTdi.AsSpan(0, chunkBytes)),
                        cancellationToken).ConfigureAwait(false);
                    if (rsp.IsFailure) return CommandResult<JtagBatchResult>.Fail(rsp.Error!);

                    if (op.CaptureTdo && rsp.Value!.Length >= 2 + chunkBytes)
                        InsertBitSlice(rsp.Value.AsSpan(2, chunkBytes), chunkBits, tdo, op.TdoOffset, bitPos);

                    bitPos += chunkBits;
                }

                if (op.ExitShiftOnLastBit)
                {
                    int lastIdx = op.BitCount - 1;
                    byte lastBit = (byte)((buf.Span[op.TdiOffset + (lastIdx >> 3)] >> (lastIdx & 7)) & 1);
                    var rsp = await ExchangeAsync(BuildJtagSequenceFrame(1, true, op.CaptureTdo, [lastBit]), cancellationToken).ConfigureAwait(false);
                    if (rsp.IsFailure) return CommandResult<JtagBatchResult>.Fail(rsp.Error!);
                    if (op.CaptureTdo && rsp.Value!.Length >= 3 && (rsp.Value[2] & 1) != 0)
                        tdo[op.TdoOffset + (lastIdx >> 3)] |= (byte)(1 << (lastIdx & 7));
                }

                CurrentState = op.ExitShiftOnLastBit
                    ? (op.TargetState == TapState.ShiftIr ? TapState.Exit1Ir : TapState.Exit1Dr)
                    : op.TargetState;
            }
        }

        return CommandResult<JtagBatchResult>.Ok(new JtagBatchResult(tdo));
    }

    private async ValueTask<CommandResult<byte[]>> ExchangeAsync(byte[] cmd, CancellationToken ct)
    {
        CommandResult<byte[]> res;
        if (hid is not null)
        {
            res = await hid.ExchangeReportAsync(cmd, 2000, ct).ConfigureAwait(false);
        }
        else
        {
            var wr = await bulk!.BulkWriteAsync(epOut, cmd, 2000, ct).ConfigureAwait(false);
            if (wr.IsFailure) return CommandResult<byte[]>.Fail(wr.Error!);
            res = await bulk.BulkReadAsync(epIn, 512, 2000, ct).ConfigureAwait(false);
        }

        if (res.IsFailure) return res;
        if (res.Value!.Length < 2 || res.Value[0] != cmd[0] || res.Value[1] != 0x00)
        {
            byte status = res.Value.Length >= 2 ? res.Value[1] : (byte)0xFF;
            return CommandResult<byte[]>.Fail(CommandError.Execution("cmsisdap_command_failed",
                $"CMSIS-DAP command 0x{cmd[0]:X2} failed with status 0x{status:X2}."));
        }
        return res;
    }

    private static void ExtractBitSlice(ReadOnlySpan<byte> src, int srcByteOffset, int srcStartBit, int bitCount, Span<byte> dst)
    {
        int byteShift = srcStartBit >> 3;
        int bitOffset = srcStartBit & 7;
        int dstBytes = (bitCount + 7) >> 3;
        if (bitOffset == 0)
        {
            int copy = Math.Min(dstBytes, Math.Max(0, src.Length - (srcByteOffset + byteShift)));
            if (copy > 0)
                src.Slice(srcByteOffset + byteShift, copy).CopyTo(dst);
            return;
        }
        for (int b = 0; b < bitCount; b++)
        {
            int sBit = srcStartBit + b;
            int sByte = srcByteOffset + (sBit >> 3);
            if (sByte < src.Length && ((src[sByte] >> (sBit & 7)) & 1) != 0)
                dst[b >> 3] |= (byte)(1 << (b & 7));
        }
    }

    private static void InsertBitSlice(ReadOnlySpan<byte> src, int bitCount, byte[] dst, int dstByteOffset, int dstStartBit)
    {
        if ((dstStartBit & 7) == 0 && (bitCount & 7) == 0)
        {
            int dstOff = dstByteOffset + (dstStartBit >> 3);
            int copy = Math.Min(bitCount >> 3, Math.Min(src.Length, dst.Length - dstOff));
            if (copy > 0)
                src[..copy].CopyTo(dst.AsSpan(dstOff));
            return;
        }
        for (int b = 0; b < bitCount; b++)
        {
            if ((b >> 3) < src.Length && ((src[b >> 3] >> (b & 7)) & 1) != 0)
            {
                int dBit = dstStartBit + b;
                int dByte = dstByteOffset + (dBit >> 3);
                if (dByte < dst.Length)
                    dst[dByte] |= (byte)(1 << (dBit & 7));
            }
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => hid?.DisposeAsync() ?? bulk!.DisposeAsync();
}

/// <summary>Clean-room DirtyJTAG (v1/v2/v3) USB JTAG framer and transport.</summary>
public sealed class DirtyJtagTransport : IBatchedJtagTransport
{
    private const byte CmdSetSig = 0x01;
    private const byte CmdSetFreq = 0x02;
    private const byte CmdXfer = 0x03;
    private const byte CmdClk = 0x06;
    private const byte SigTck = 0x02;
    private const byte SigTdi = 0x04;
    private const byte SigTms = 0x08;
    private const byte SigReadTdo = 0x80;
    private const int MaxXferBits = 240; // 30 bytes fits safely inside 64-byte full-speed/512-byte HS USB frames
    private readonly IUsbEndpointIo usb;
    private readonly byte epIn;
    private readonly byte epOut;

    /// <inheritdoc />
    public AdapterCapabilities Capabilities { get; } = new(
        "dirtyJtag", "libusb-dirtyjtag", true, false, false, true, 10_000, 24_000_000, QualificationLevel.ModelVerified);

    /// <inheritdoc />
    public TapState CurrentState { get; private set; } = TapState.TestLogicReset;

    /// <summary>Initializes a DirtyJTAG USB transport.</summary>
    public DirtyJtagTransport(IUsbEndpointIo usb, byte epIn = 0x82, byte epOut = 0x01)
    {
        this.usb = usb ?? throw new ArgumentNullException(nameof(usb));
        this.epIn = epIn;
        this.epOut = epOut;
    }

    /// <summary>Encodes a DirtyJTAG <c>CMD_FREQ</c> packet (frequency in kHz, big-endian).</summary>
    public static byte[] BuildSetFreqPacket(uint hz)
    {
        ushort khz = (ushort)Math.Clamp(hz / 1000, 1, ushort.MaxValue);
        return [CmdSetFreq, (byte)(khz >> 8), (byte)(khz & 0xFF)];
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken)
    {
        var wr = await usb.BulkWriteAsync(epOut, BuildSetFreqPacket(requestedHz), 2000, cancellationToken).ConfigureAwait(false);
        return wr.IsFailure ? CommandResult<uint>.Fail(wr.Error!) : CommandResult<uint>.Ok(requestedHz);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken cancellationToken)
    {
        // 5 TCK edges with TMS=1, then 1 TCK edge with TMS=0
        byte[] pkt = [CmdClk, SigTms, 5, CmdClk, 0x00, 1];
        var wr = await usb.BulkWriteAsync(epOut, pkt, 2000, cancellationToken).ConfigureAwait(false);
        if (wr.IsFailure) return CommandResult<Unit>.Fail(wr.Error!);
        CurrentState = TapState.RunTestIdle;
        return CommandResult<Unit>.Ok(Unit.Value);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken cancellationToken)
    {
        byte[] tdo = new byte[batch.ExpectedTdoBufferLength];
        var buf = batch.TdiAndTmsBuffer;

        foreach (var op in batch.Ops)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (op.Kind == JtagOpKind.StateMove && op.BitCount > 0)
            {
                var pkt = new List<byte>(op.BitCount * 3);
                for (int b = 0; b < op.BitCount; b++)
                {
                    bool tms = ((buf.Span[op.TdiOffset + (b >> 3)] >> (b & 7)) & 1) != 0;
                    pkt.Add(CmdClk);
                    pkt.Add(tms ? SigTms : (byte)0x00);
                    pkt.Add(1);
                }
                var wr = await usb.BulkWriteAsync(epOut, pkt.ToArray(), 2000, cancellationToken).ConfigureAwait(false);
                if (wr.IsFailure) return CommandResult<JtagBatchResult>.Fail(wr.Error!);
                CurrentState = op.TargetState;
            }
            else if (op.Kind == JtagOpKind.IdleClocks && op.BitCount > 0)
            {
                int remaining = op.BitCount;
                while (remaining > 0)
                {
                    byte chunk = (byte)Math.Min(remaining, 255);
                    var wr = await usb.BulkWriteAsync(epOut, new byte[] { CmdClk, 0x00, chunk }, 2000, cancellationToken).ConfigureAwait(false);
                    if (wr.IsFailure) return CommandResult<JtagBatchResult>.Fail(wr.Error!);
                    remaining -= chunk;
                }
            }
            else if (op.Kind == JtagOpKind.ShiftBits && op.BitCount > 0)
            {
                int mainBits = op.ExitShiftOnLastBit ? op.BitCount - 1 : op.BitCount;
                int fullByteBits = (mainBits >> 3) << 3;
                int bitPos = 0;

                // Full-byte chunks via CMD_XFER (bit-reverse per byte for DirtyJTAG MSB-first wire convention)
                while (bitPos < fullByteBits)
                {
                    int chunkBits = Math.Min(MaxXferBits, fullByteBits - bitPos);
                    int chunkBytes = chunkBits >> 3;
                    int srcByteOffset = op.TdiOffset + (bitPos >> 3);

                    byte[] pkt = new byte[2 + chunkBytes];
                    pkt[0] = (byte)(CmdXfer | (op.CaptureTdo ? 0x00 : 0x80));
                    pkt[1] = (byte)chunkBits;
                    BitstreamSimd.ReverseBits(buf.Span.Slice(srcByteOffset, chunkBytes), pkt.AsSpan(2));

                    var wr = await usb.BulkWriteAsync(epOut, pkt, 5000, cancellationToken).ConfigureAwait(false);
                    if (wr.IsFailure) return CommandResult<JtagBatchResult>.Fail(wr.Error!);
                    if (op.CaptureTdo)
                    {
                        var rd = await usb.BulkReadAsync(epIn, chunkBytes, 5000, cancellationToken).ConfigureAwait(false);
                        if (rd.IsFailure) return CommandResult<JtagBatchResult>.Fail(rd.Error!);
                        byte[] rx = rd.Value!;
                        int rxLen = Math.Min(chunkBytes, rx.Length);
                        BitstreamSimd.ReverseBits(rx.AsSpan(0, rxLen), tdo.AsSpan(op.TdoOffset + (bitPos >> 3), rxLen));
                    }
                    bitPos += chunkBits;
                }

                // Sub-byte remainder bits and optional final TMS=1 exit bit via CMD_CLK
                for (int b = fullByteBits; b < op.BitCount; b++)
                {
                    bool tdi = ((buf.Span[op.TdiOffset + (b >> 3)] >> (b & 7)) & 1) != 0;
                    bool tms = op.ExitShiftOnLastBit && b == op.BitCount - 1;
                    byte sig = (byte)((tdi ? SigTdi : 0) | (tms ? SigTms : 0) | (op.CaptureTdo ? SigReadTdo : 0));
                    var wr = await usb.BulkWriteAsync(epOut, new byte[] { CmdClk, sig, 1 }, 2000, cancellationToken).ConfigureAwait(false);
                    if (wr.IsFailure) return CommandResult<JtagBatchResult>.Fail(wr.Error!);
                    if (op.CaptureTdo)
                    {
                        var rd = await usb.BulkReadAsync(epIn, 1, 2000, cancellationToken).ConfigureAwait(false);
                        if (rd.IsFailure) return CommandResult<JtagBatchResult>.Fail(rd.Error!);
                        if (rd.Value!.Length > 0 && (rd.Value[0] & SigTck) != 0)
                            tdo[op.TdoOffset + (b >> 3)] |= (byte)(1 << (b & 7));
                    }
                }

                CurrentState = op.ExitShiftOnLastBit
                    ? (op.TargetState == TapState.ShiftIr ? TapState.Exit1Ir : TapState.Exit1Dr)
                    : op.TargetState;
            }
        }
        return CommandResult<JtagBatchResult>.Ok(new JtagBatchResult(tdo));
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => usb.DisposeAsync();
}

/// <summary>Clean-room USB DFU 1.1 transport over <see cref="IUsbEndpointIo"/>.</summary>
public sealed class UsbDfuTransport : IDfuTransport
{
    private const byte DfuDnload = 1;
    private const byte DfuGetStatus = 3;
    private const byte DfuDetach = 0;

    private readonly IUsbEndpointIo usb;
    private readonly ushort interfaceIndex;
    private readonly int blockSize;

    /// <summary>Initializes a USB DFU 1.1 transport.</summary>
    public UsbDfuTransport(IUsbEndpointIo usb, ushort interfaceIndex = 0, int blockSize = 1024)
    {
        this.usb = usb ?? throw new ArgumentNullException(nameof(usb));
        this.interfaceIndex = interfaceIndex;
        this.blockSize = blockSize;
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<Unit>> DownloadAsync(
        byte altSetting, ReadOnlyMemory<byte> payload, IProgress<ProgrammingProgress>? progress, CancellationToken cancellationToken)
    {
        // Set alternate interface via SET_INTERFACE (0x01)
        var setAlt = await usb.ControlTransferAsync(0x01, 0x0B, altSetting, interfaceIndex, Memory<byte>.Empty, 2000, cancellationToken).ConfigureAwait(false);
        if (setAlt.IsFailure) return CommandResult<Unit>.Fail(setAlt.Error!);

        ushort blockNum = 0;
        int offset = 0;
        while (offset < payload.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int len = Math.Min(blockSize, payload.Length - offset);
            byte[] block = payload.Span.Slice(offset, len).ToArray();
            var dl = await usb.ControlTransferAsync(0x21, DfuDnload, blockNum++, interfaceIndex, block, 5000, cancellationToken).ConfigureAwait(false);
            if (dl.IsFailure) return CommandResult<Unit>.Fail(dl.Error!);

            var status = await GetStatusAsync(cancellationToken).ConfigureAwait(false);
            if (status.IsFailure) return CommandResult<Unit>.Fail(status.Error!);
            if (status.Value!.Status != 0)
                return CommandResult<Unit>.Fail(CommandError.Execution("dfu_device_error", $"DFU returned error status 0x{status.Value.Status:X2}."));

            offset += len;
            progress?.Report(new ProgrammingProgress(OperationPhase.Writing, offset, payload.Length, $"DFU transferred {offset}/{payload.Length}"));
        }

        // Zero-length DFU_DNLOAD terminates download phase
        var end = await usb.ControlTransferAsync(0x21, DfuDnload, blockNum, interfaceIndex, Memory<byte>.Empty, 5000, cancellationToken).ConfigureAwait(false);
        return end.IsFailure ? CommandResult<Unit>.Fail(end.Error!) : CommandResult<Unit>.Ok(Unit.Value);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<DfuStatus>> GetStatusAsync(CancellationToken cancellationToken)
    {
        byte[] buf = new byte[6];
        var res = await usb.ControlTransferAsync(0xA1, DfuGetStatus, 0, interfaceIndex, buf, 2000, cancellationToken).ConfigureAwait(false);
        if (res.IsFailure) return CommandResult<DfuStatus>.Fail(res.Error!);
        int pollMs = buf[1] | (buf[2] << 8) | (buf[3] << 16);
        return CommandResult<DfuStatus>.Ok(new DfuStatus(buf[0], pollMs, buf[4]));
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<Unit>> DetachAsync(CancellationToken cancellationToken)
    {
        var res = await usb.ControlTransferAsync(0x21, DfuDetach, 1000, interfaceIndex, Memory<byte>.Empty, 2000, cancellationToken).ConfigureAwait(false);
        return res.IsFailure ? CommandResult<Unit>.Fail(res.Error!) : CommandResult<Unit>.Ok(Unit.Value);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => usb.DisposeAsync();
}
