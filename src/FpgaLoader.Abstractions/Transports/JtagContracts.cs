using FpgaLoader.Abstractions.Commands;

namespace FpgaLoader.Abstractions.Transports;

/// <summary>All 16 states of the IEEE 1149.1 JTAG Test Access Port (TAP) state machine.</summary>
public enum TapState
{
    /// <summary>Test-Logic-Reset.</summary>
    TestLogicReset = 0,
    /// <summary>Run-Test/Idle.</summary>
    RunTestIdle = 1,
    /// <summary>Select-DR-Scan.</summary>
    SelectDrScan = 2,
    /// <summary>Capture-DR.</summary>
    CaptureDr = 3,
    /// <summary>Shift-DR.</summary>
    ShiftDr = 4,
    /// <summary>Exit1-DR.</summary>
    Exit1Dr = 5,
    /// <summary>Pause-DR.</summary>
    PauseDr = 6,
    /// <summary>Exit2-DR.</summary>
    Exit2Dr = 7,
    /// <summary>Update-DR.</summary>
    UpdateDr = 8,
    /// <summary>Select-IR-Scan.</summary>
    SelectIrScan = 9,
    /// <summary>Capture-IR.</summary>
    CaptureIr = 10,
    /// <summary>Shift-IR.</summary>
    ShiftIr = 11,
    /// <summary>Exit1-IR.</summary>
    Exit1Ir = 12,
    /// <summary>Pause-IR.</summary>
    PauseIr = 13,
    /// <summary>Exit2-IR.</summary>
    Exit2Ir = 14,
    /// <summary>Update-IR.</summary>
    UpdateIr = 15,
}

/// <summary>Kind of primitive operation inside a batched JTAG execution request.</summary>
public enum JtagOpKind
{
    /// <summary>Transition TAP state machine along TMS bits.</summary>
    StateMove = 0,
    /// <summary>Shift arbitrary bit count (LSB-first within bytes) in Shift-IR or Shift-DR.</summary>
    ShiftBits = 1,
    /// <summary>Clock TCK with TMS=0 in Run-Test/Idle.</summary>
    IdleClocks = 2,
    /// <summary>Delay for a bounded number of microseconds.</summary>
    DelayMicroseconds = 3,
}

/// <summary>Immutable descriptor for one primitive step in a JTAG batch.</summary>
/// <param name="Kind">Primitive operation kind.</param>
/// <param name="TargetState">Destination TAP state for <see cref="JtagOpKind.StateMove"/> or current shift state.</param>
/// <param name="BitCount">Number of clocks/bits to shift or idle.</param>
/// <param name="TdiOffset">Byte offset into the batch's packed TDI buffer (or TMS bit buffer for StateMove).</param>
/// <param name="TdoOffset">Byte offset into the batch's TDO capture buffer when <paramref name="CaptureTdo"/> is true.</param>
/// <param name="CaptureTdo">True to record sampled TDO bits.</param>
/// <param name="ExitShiftOnLastBit">True to assert TMS=1 on the final shifted bit (Shift-* -> Exit1-*).</param>
public readonly record struct JtagOp(
    JtagOpKind Kind,
    TapState TargetState,
    int BitCount,
    int TdiOffset,
    int TdoOffset,
    bool CaptureTdo,
    bool ExitShiftOnLastBit);

/// <summary>Packed batch of JTAG operations ready to flush in minimal USB/network round trips.</summary>
/// <param name="Ops">Ordered sequence of primitive operations.</param>
/// <param name="TdiAndTmsBuffer">Packed LSB-first TDI and TMS bytes referenced by <see cref="JtagOp.TdiOffset"/>.</param>
/// <param name="ExpectedTdoBufferLength">Required byte length for captured TDO data.</param>
public sealed record JtagBatch(
    IReadOnlyList<JtagOp> Ops,
    ReadOnlyMemory<byte> TdiAndTmsBuffer,
    int ExpectedTdoBufferLength);

/// <summary>Captured TDO payload returned by <see cref="IBatchedJtagTransport.ExecuteBatchAsync"/>.</summary>
/// <param name="TdoBuffer">Packed LSB-first TDO bytes indexed by each op's <see cref="JtagOp.TdoOffset"/>.</param>
public sealed record JtagBatchResult(byte[] TdoBuffer);

/// <summary>Batched JTAG transport abstraction implemented by USB, legacy FTDI, network, and simulated drivers.</summary>
public interface IBatchedJtagTransport : IAsyncDisposable
{
    /// <summary>Static capability description of this transport instance.</summary>
    AdapterCapabilities Capabilities { get; }

    /// <summary>Current logical TAP state tracked by the transport.</summary>
    TapState CurrentState { get; }

    /// <summary>Configures TCK frequency not exceeding <paramref name="requestedHz"/> and returns the actual frequency.</summary>
    ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken);

    /// <summary>Resets the TAP chain to Test-Logic-Reset and transitions to Run-Test/Idle.</summary>
    ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken cancellationToken);

    /// <summary>Executes an ordered batch of TAP moves, shifts, and idle clocks.</summary>
    ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken cancellationToken);
}
