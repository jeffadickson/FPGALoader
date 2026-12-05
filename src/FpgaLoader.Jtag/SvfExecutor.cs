using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Simd;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Formats;

namespace FpgaLoader.Jtag;

/// <summary>Executes an offline-validated <see cref="SvfPlan"/> over any <see cref="IBatchedJtagTransport"/> (FPL-006).</summary>
public static class SvfExecutor
{
    /// <summary>Runs every SVF operation in order, reporting exact source line on masked TDO mismatch.</summary>
    public static async ValueTask<CommandResult<int>> ExecuteAsync(
        SvfPlan plan,
        IBatchedJtagTransport transport,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(transport);

        TapState endIr = TapState.RunTestIdle;
        TapState endDr = TapState.RunTestIdle;
        SvfScanData? hir = null, hdr = null, tir = null, tdr = null;
        int executed = 0;

        foreach (var op in plan.Operations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            switch (op.Kind)
            {
                case SvfCommandKind.EndIr:
                    endIr = op.EndState!.Value;
                    break;
                case SvfCommandKind.EndDr:
                    endDr = op.EndState!.Value;
                    break;
                case SvfCommandKind.Hir:
                    hir = op.Scan;
                    break;
                case SvfCommandKind.Hdr:
                    hdr = op.Scan;
                    break;
                case SvfCommandKind.Tir:
                    tir = op.Scan;
                    break;
                case SvfCommandKind.Tdr:
                    tdr = op.Scan;
                    break;
                case SvfCommandKind.Frequency:
                    if (op.FrequencyHz is uint hz)
                    {
                        var freqRes = await transport.SetClockHzAsync(hz, cancellationToken).ConfigureAwait(false);
                        if (freqRes.IsFailure)
                            return FailSvfAtOp(op.LineNumber, executed, plan.Operations.Count, freqRes.Error!);
                    }
                    break;
                case SvfCommandKind.Trst:
                    if (op.TrstMode is "ON" or "Z" or "PULSE")
                    {
                        var rst = await transport.ResetToIdleAsync(cancellationToken).ConfigureAwait(false);
                        if (rst.IsFailure)
                            return FailSvfAtOp(op.LineNumber, executed, plan.Operations.Count, rst.Error!);
                    }
                    break;
                case SvfCommandKind.State:
                    var stateBuilder = new JtagBatchBuilder(transport.CurrentState);
                    foreach (var s in op.StatePath!)
                    {
                        if (s == TapState.TestLogicReset && stateBuilder.CurrentState == TapState.TestLogicReset)
                            stateBuilder.ForceTestLogicReset();
                        else
                            stateBuilder.MoveTo(s);
                    }
                    var stateRes = await transport.ExecuteBatchAsync(stateBuilder.Build(), cancellationToken).ConfigureAwait(false);
                    if (stateRes.IsFailure)
                        return FailSvfAtOp(op.LineNumber, executed, plan.Operations.Count, stateRes.Error!);
                    break;
                case SvfCommandKind.RunTest:
                    var rtBuilder = new JtagBatchBuilder(transport.CurrentState);
                    var runState = op.RunState ?? TapState.RunTestIdle;
                    rtBuilder.MoveTo(runState);
                    rtBuilder.ClockInCurrentState(op.RunClocks);
                    if (op.EndState is TapState rtEnd)
                        rtBuilder.MoveTo(rtEnd);
                    var rtRes = await transport.ExecuteBatchAsync(rtBuilder.Build(), cancellationToken).ConfigureAwait(false);
                    if (rtRes.IsFailure)
                        return FailSvfAtOp(op.LineNumber, executed, plan.Operations.Count, rtRes.Error!);
                    break;
                case SvfCommandKind.Sir or SvfCommandKind.Sdr:
                    bool isIr = op.Kind == SvfCommandKind.Sir;
                    var scan = op.Scan!;
                    var header = isIr ? hir : hdr;
                    var trailer = isIr ? tir : tdr;
                    var (totalBits, combinedTdi, payloadStartBit) = CombinePadding(header, scan, trailer);
                    bool checkTdo = scan.TdoExpected is not null;
                    var scanBuilder = new JtagBatchBuilder(transport.CurrentState);
                    var handle = isIr
                        ? scanBuilder.ShiftIr(totalBits, combinedTdi, checkTdo, endIr)
                        : scanBuilder.ShiftDr(totalBits, combinedTdi, checkTdo, endDr);
                    var scanRes = await transport.ExecuteBatchAsync(scanBuilder.Build(), cancellationToken).ConfigureAwait(false);
                    if (scanRes.IsFailure)
                        return FailSvfAtOp(op.LineNumber, executed, plan.Operations.Count, scanRes.Error!);

                    if (checkTdo)
                    {
                        var sampled = handle.Slice(scanRes.Value!);
                        if (!VerifyMaskedTdo(sampled, payloadStartBit, scan.BitCount, scan.TdoExpected!, scan.Mask, out int badBit))
                        {
                            return CommandResult<int>.Fail(CommandError.Execution("svf_tdo_mismatch",
                                $"SVF line {op.LineNumber}: TDO mismatch at bit {badBit} of {op.Kind}."));
                        }
                    }
                    break;
            }
            executed++;
        }

        return CommandResult<int>.Ok(executed);
    }

    private static CommandResult<int> FailSvfAtOp(int lineNumber, int executedOps, int totalOps, CommandError err) =>
        executedOps == 0
            ? CommandResult<int>.Fail(err)
            : CommandResult<int>.Fail(CommandError.UnknownOutcome(err.Code,
                $"SVF halted at line {lineNumber} after {executedOps}/{totalOps} operations: {err.Message}",
                new RecoveryReport("svf.run", lineNumber, totalOps - executedOps, executedOps,
                    "SVF execution mutated target state prior to interruption; reset TAP before retrying.")));

    private static (int TotalBits, byte[] CombinedTdi, int PayloadStartBit) CombinePadding(
        SvfScanData? header, SvfScanData payload, SvfScanData? trailer)
    {
        int hBits = header?.BitCount ?? 0;
        int tBits = trailer?.BitCount ?? 0;
        int totalBits = checked(hBits + payload.BitCount + tBits);
        byte[] buffer = new byte[(totalBits + 7) >> 3];
        if (hBits > 0) WriteBits(buffer, 0, hBits, header!.Tdi);
        if (payload.BitCount > 0) WriteBits(buffer, hBits, payload.BitCount, payload.Tdi);
        if (tBits > 0) WriteBits(buffer, hBits + payload.BitCount, tBits, trailer!.Tdi);
        return (totalBits, buffer, hBits);
    }

    private static void WriteBits(byte[] dst, int dstOffset, int bitCount, ReadOnlySpan<byte> src)
    {
        if (bitCount <= 0 || src.IsEmpty)
            return;

        int srcBytes = Math.Min((bitCount + 7) >> 3, src.Length);
        int byteOffset = dstOffset >> 3;
        int bitShift = dstOffset & 7;

        if (bitShift == 0 && (bitCount & 7) == 0 && byteOffset + srcBytes <= dst.Length)
        {
            src[..srcBytes].CopyTo(dst.AsSpan(byteOffset));
            return;
        }

        for (int b = 0; b < bitCount; b++)
        {
            if ((b >> 3) < src.Length && ((src[b >> 3] >> (b & 7)) & 1) != 0)
            {
                int pos = dstOffset + b;
                dst[pos >> 3] |= (byte)(1 << (pos & 7));
            }
        }
    }

    private static bool VerifyMaskedTdo(
        ReadOnlySpan<byte> sampled,
        int startBit,
        int bitCount,
        ReadOnlySpan<byte> expected,
        ReadOnlySpan<byte> mask,
        out int badBit)
    {
        int bitStart = 0;
        if ((startBit & 7) == 0 && bitCount >= 8)
        {
            int fullBytes = bitCount >> 3;
            int sampledStartByte = startBit >> 3;
            int alignedBytes = Math.Min(fullBytes, Math.Min(Math.Max(0, sampled.Length - sampledStartByte), expected.Length));
            if (!mask.IsEmpty)
                alignedBytes = Math.Min(alignedBytes, mask.Length);

            if (alignedBytes > 0)
            {
                ReadOnlySpan<byte> maskSlice = mask.IsEmpty ? ReadOnlySpan<byte>.Empty : mask[..alignedBytes];
                if (!BitstreamSimd.VerifyMaskedBytes(
                        sampled.Slice(sampledStartByte, alignedBytes),
                        expected[..alignedBytes],
                        maskSlice,
                        out int badByte))
                {
                    int firstBit = badByte * 8;
                    for (int bit = 0; bit < 8; bit++)
                    {
                        int b = firstBit + bit;
                        bool masked = mask.IsEmpty || ((mask[badByte] >> bit) & 1) != 0;
                        if (!masked) continue;
                        bool actualBit = ((sampled[sampledStartByte + badByte] >> bit) & 1) != 0;
                        bool expBit = ((expected[badByte] >> bit) & 1) != 0;
                        if (actualBit != expBit)
                        {
                            badBit = b;
                            return false;
                        }
                    }
                }
                bitStart = alignedBytes * 8;
            }
        }

        for (int b = bitStart; b < bitCount; b++)
        {
            bool masked = mask.IsEmpty || ((b >> 3) < mask.Length && ((mask[b >> 3] >> (b & 7)) & 1) != 0);
            if (!masked) continue;

            int srcBit = startBit + b;
            bool actualBit = (srcBit >> 3) < sampled.Length && ((sampled[srcBit >> 3] >> (srcBit & 7)) & 1) != 0;
            bool expBit = (b >> 3) < expected.Length && ((expected[b >> 3] >> (b & 7)) & 1) != 0;
            if (actualBit != expBit)
            {
                badBit = b;
                return false;
            }
        }
        badBit = -1;
        return true;
    }
}
