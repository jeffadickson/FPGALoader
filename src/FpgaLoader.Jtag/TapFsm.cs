using FpgaLoader.Abstractions.Transports;

namespace FpgaLoader.Jtag;

/// <summary>
/// Deterministic 16-state IEEE 1149.1 Test Access Port (TAP) finite state machine and shortest-path TMS router (FPL-005).
/// </summary>
public static class TapFsm
{
    private static readonly (TapState Tms0, TapState Tms1)[] Transitions =
    [
        /* TestLogicReset */ (TapState.RunTestIdle, TapState.TestLogicReset),
        /* RunTestIdle    */ (TapState.RunTestIdle, TapState.SelectDrScan),
        /* SelectDrScan   */ (TapState.CaptureDr,   TapState.SelectIrScan),
        /* CaptureDr      */ (TapState.ShiftDr,     TapState.Exit1Dr),
        /* ShiftDr        */ (TapState.ShiftDr,     TapState.Exit1Dr),
        /* Exit1Dr        */ (TapState.PauseDr,     TapState.UpdateDr),
        /* PauseDr        */ (TapState.PauseDr,     TapState.Exit2Dr),
        /* Exit2Dr        */ (TapState.ShiftDr,     TapState.UpdateDr),
        /* UpdateDr       */ (TapState.RunTestIdle, TapState.SelectDrScan),
        /* SelectIrScan   */ (TapState.CaptureIr,   TapState.TestLogicReset),
        /* CaptureIr      */ (TapState.ShiftIr,     TapState.Exit1Ir),
        /* ShiftIr        */ (TapState.ShiftIr,     TapState.Exit1Ir),
        /* Exit1Ir        */ (TapState.PauseIr,     TapState.UpdateIr),
        /* PauseIr        */ (TapState.PauseIr,     TapState.Exit2Ir),
        /* Exit2Ir        */ (TapState.ShiftIr,     TapState.UpdateIr),
        /* UpdateIr       */ (TapState.RunTestIdle, TapState.SelectDrScan),
    ];

    private static readonly (int Length, uint TmsBits)[,] ShortestPaths = BuildShortestPaths();

    /// <summary>Returns the next TAP state for a single TCK rising edge with the given <paramref name="tms"/> value.</summary>
    public static TapState NextState(TapState current, bool tms)
    {
        var pair = Transitions[(int)current];
        return tms ? pair.Tms1 : pair.Tms0;
    }

    /// <summary>
    /// Returns the shortest LSB-first TMS bit sequence transitioning from <paramref name="from"/> to <paramref name="to"/>.
    /// Returns length 0 when <paramref name="from"/> == <paramref name="to"/>.
    /// </summary>
    public static (int BitCount, uint TmsBits) GetTmsPath(TapState from, TapState to)
    {
        if (to == TapState.TestLogicReset && from != TapState.TestLogicReset)
            return (5, 0b11111u);
        return ShortestPaths[(int)from, (int)to];
    }

    private static (int Length, uint TmsBits)[,] BuildShortestPaths()
    {
        var table = new (int Length, uint TmsBits)[16, 16];
        for (int start = 0; start < 16; start++)
        {
            var visited = new bool[16];
            var queue = new Queue<(TapState State, int Len, uint Bits)>();
            visited[start] = true;
            queue.Enqueue(((TapState)start, 0, 0));

            while (queue.Count > 0)
            {
                var (state, len, bits) = queue.Dequeue();
                table[start, (int)state] = (len, bits);

                for (int tms = 0; tms <= 1; tms++)
                {
                    var next = NextState(state, tms == 1);
                    if (!visited[(int)next])
                    {
                        visited[(int)next] = true;
                        uint nextBits = bits | ((uint)tms << len);
                        queue.Enqueue((next, len + 1, nextBits));
                    }
                }
            }
        }
        return table;
    }
}
