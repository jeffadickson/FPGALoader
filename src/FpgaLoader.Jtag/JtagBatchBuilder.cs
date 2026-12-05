using System.Runtime.InteropServices;
using FpgaLoader.Abstractions.Transports;

namespace FpgaLoader.Jtag;

/// <summary>Builds a packed <see cref="JtagBatch"/> tracking TAP state transitions and TDO capture slices (FPL-005).</summary>
public sealed class JtagBatchBuilder
{
    private readonly List<JtagOp> ops = [];
    private readonly List<byte> txBuffer = [];
    private int tdoLength;

    /// <summary>Logical TAP state tracked at the tail of the accumulated operations.</summary>
    public TapState CurrentState { get; private set; }

    /// <summary>Initializes a builder starting at <paramref name="initialState"/>.</summary>
    public JtagBatchBuilder(TapState initialState = TapState.RunTestIdle)
    {
        CurrentState = initialState;
    }

    /// <summary>Appends 5 TMS=1 clocks to guarantee Test-Logic-Reset, then enters <see cref="TapState.RunTestIdle"/>.</summary>
    public JtagBatchBuilder ResetToIdle()
    {
        int offset = txBuffer.Count;
        txBuffer.Add(0b011111); // 5 ones then 0 -> TestLogicReset -> RunTestIdle
        ops.Add(new JtagOp(JtagOpKind.StateMove, TapState.RunTestIdle, 6, offset, 0, false, false));
        CurrentState = TapState.RunTestIdle;
        return this;
    }

    /// <summary>Transitions from <see cref="CurrentState"/> to <paramref name="target"/> via shortest TMS path.</summary>
    public JtagBatchBuilder MoveTo(TapState target)
    {
        if (CurrentState == target)
            return this;
        var (len, bits) = TapFsm.GetTmsPath(CurrentState, target);
        if (len > 0)
        {
            int offset = txBuffer.Count;
            txBuffer.Add((byte)(bits & 0xFF));
            if (len > 8)
                txBuffer.Add((byte)((bits >> 8) & 0xFF));
            ops.Add(new JtagOp(JtagOpKind.StateMove, target, len, offset, 0, false, false));
            CurrentState = target;
        }
        return this;
    }

    /// <summary>Moves to Shift-IR, shifts <paramref name="bitCount"/> LSB-first bits, and ends in <paramref name="endState"/>.</summary>
    public JtagTdoHandle ShiftIr(
        int bitCount,
        ReadOnlySpan<byte> tdiBytes,
        bool captureTdo = false,
        TapState endState = TapState.RunTestIdle) =>
        ShiftRegister(isIr: true, bitCount, tdiBytes, captureTdo, endState);

    /// <summary>Moves to Shift-DR, shifts <paramref name="bitCount"/> LSB-first bits, and ends in <paramref name="endState"/>.</summary>
    public JtagTdoHandle ShiftDr(
        int bitCount,
        ReadOnlySpan<byte> tdiBytes,
        bool captureTdo = false,
        TapState endState = TapState.RunTestIdle) =>
        ShiftRegister(isIr: false, bitCount, tdiBytes, captureTdo, endState);

    /// <summary>Clocks <paramref name="clocks"/> TCK cycles in <see cref="TapState.RunTestIdle"/>.</summary>
    public JtagBatchBuilder Idle(int clocks)
    {
        if (clocks <= 0) return this;
        MoveTo(TapState.RunTestIdle);
        ops.Add(new JtagOp(JtagOpKind.IdleClocks, TapState.RunTestIdle, clocks, 0, 0, false, false));
        return this;
    }

    /// <summary>Appends 5 TMS=1 clocks unconditionally (even if already in Test-Logic-Reset) ending in <see cref="TapState.TestLogicReset"/>.</summary>
    public JtagBatchBuilder ForceTestLogicReset()
    {
        int offset = txBuffer.Count;
        txBuffer.Add(0b11111); // 5 TMS=1 edges guarantee Test-Logic-Reset from any starting state
        ops.Add(new JtagOp(JtagOpKind.StateMove, TapState.TestLogicReset, 5, offset, 0, false, false));
        CurrentState = TapState.TestLogicReset;
        return this;
    }

    /// <summary>Clocks <paramref name="clocks"/> TCK cycles while holding in <see cref="CurrentState"/> (IDLE/PAUSE/RESET).</summary>
    public JtagBatchBuilder ClockInCurrentState(int clocks)
    {
        if (clocks <= 0)
            return this;

        if (CurrentState == TapState.RunTestIdle)
        {
            ops.Add(new JtagOp(JtagOpKind.IdleClocks, TapState.RunTestIdle, clocks, 0, 0, false, false));
            return this;
        }

        if (CurrentState is TapState.PauseDr or TapState.PauseIr or TapState.ShiftDr or TapState.ShiftIr)
        {
            // TMS=0 preserves stable states RunTestIdle/PauseDr/PauseIr/Shift*
            int remaining = clocks;
            while (remaining > 0)
            {
                int chunk = Math.Min(remaining, 64);
                int byteLen = (chunk + 7) >> 3;
                int offset = txBuffer.Count;
                for (int i = 0; i < byteLen; i++)
                    txBuffer.Add(0x00);
                ops.Add(new JtagOp(JtagOpKind.StateMove, CurrentState, chunk, offset, 0, false, false));
                remaining -= chunk;
            }
            return this;
        }

        if (CurrentState == TapState.TestLogicReset)
        {
            int remaining = clocks;
            while (remaining > 0)
            {
                int chunk = Math.Min(remaining, 64);
                int byteLen = (chunk + 7) >> 3;
                int offset = txBuffer.Count;
                for (int i = 0; i < byteLen; i++)
                    txBuffer.Add(0xFF);
                ops.Add(new JtagOp(JtagOpKind.StateMove, TapState.TestLogicReset, chunk, offset, 0, false, false));
                remaining -= chunk;
            }
            return this;
        }

        return Idle(clocks);
    }

    /// <summary>Appends a bounded microsecond delay.</summary>
    public JtagBatchBuilder DelayMicroseconds(int microseconds)
    {
        if (microseconds > 0)
            ops.Add(new JtagOp(JtagOpKind.DelayMicroseconds, CurrentState, microseconds, 0, 0, false, false));
        return this;
    }

    /// <summary>Finalizes the immutable <see cref="JtagBatch"/>.</summary>
    public JtagBatch Build() => new(ops.ToArray(), txBuffer.ToArray(), tdoLength);

    private JtagTdoHandle ShiftRegister(
        bool isIr,
        int bitCount,
        ReadOnlySpan<byte> tdiBytes,
        bool captureTdo,
        TapState endState)
    {
        if (bitCount < 0)
            throw new ArgumentOutOfRangeException(nameof(bitCount));
        var shiftState = isIr ? TapState.ShiftIr : TapState.ShiftDr;
        var exitState = isIr ? TapState.Exit1Ir : TapState.Exit1Dr;

        // IEEE 1149.1 / SVF requires entering Capture-* and updating any paused register before a new scan.
        if (isIr && CurrentState is TapState.CaptureIr or TapState.ShiftIr or TapState.Exit1Ir or TapState.PauseIr or TapState.Exit2Ir)
            MoveTo(TapState.UpdateIr);
        else if (!isIr && CurrentState is TapState.CaptureDr or TapState.ShiftDr or TapState.Exit1Dr or TapState.PauseDr or TapState.Exit2Dr)
            MoveTo(TapState.UpdateDr);

        MoveTo(shiftState);
        if (bitCount == 0)
        {
            MoveTo(endState);
            return default;
        }

        int byteCount = (int)(((uint)bitCount + 7) >> 3);
        int tdiOffset = txBuffer.Count;
        CollectionsMarshal.SetCount(txBuffer, checked(tdiOffset + byteCount));
        Span<byte> dest = CollectionsMarshal.AsSpan(txBuffer).Slice(tdiOffset, byteCount);
        int copyLen = Math.Min(byteCount, tdiBytes.Length);
        if (copyLen > 0)
            tdiBytes[..copyLen].CopyTo(dest);
        if (copyLen < byteCount)
            dest[copyLen..].Clear();

        int tdoOffset = 0;
        if (captureTdo)
        {
            tdoOffset = tdoLength;
            tdoLength += byteCount;
        }

        bool exitOnLast = endState != shiftState;
        ops.Add(new JtagOp(JtagOpKind.ShiftBits, shiftState, bitCount, tdiOffset, tdoOffset, captureTdo, exitOnLast));
        CurrentState = exitOnLast ? exitState : shiftState;

        if (endState != CurrentState)
            MoveTo(endState);

        return captureTdo ? new JtagTdoHandle(tdoOffset, byteCount, bitCount) : default;
    }
}

/// <summary>Slice handle referencing captured TDO bits inside a <see cref="JtagBatchResult"/>.</summary>
public readonly record struct JtagTdoHandle(int Offset, int ByteLength, int BitCount)
{
    /// <summary>Extracts the captured bytes as a read-only span.</summary>
    public ReadOnlySpan<byte> Slice(JtagBatchResult result) =>
        ByteLength == 0 ? ReadOnlySpan<byte>.Empty : result.TdoBuffer.AsSpan(Offset, ByteLength);

    /// <summary>Decodes up to 64 LSB-first bits into an unsigned integer.</summary>
    public ulong ReadUInt64(JtagBatchResult result)
    {
        var span = Slice(result);
        ulong value = 0;
        int limit = Math.Min(span.Length, 8);
        for (int i = 0; i < limit; i++)
            value |= (ulong)span[i] << (8 * i);
        if (BitCount < 64)
            value &= (1UL << BitCount) - 1;
        return value;
    }
}
