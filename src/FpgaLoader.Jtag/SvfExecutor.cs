using FpgaLoader.Abstractions.Commands;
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
                            return CommandResult<int>.Fail(freqRes.Error!);
                    }
                    break;
                case SvfCommandKind.Trst:
                    if (op.TrstMode is "ON" or "Z" or "PULSE")
                    {
                        var rst = await transport.ResetToIdleAsync(cancellationToken).ConfigureAwait(false);
                        if (rst.IsFailure) return CommandResult<int>.Fail(rst.Error!);
                    }
                    break;
                case SvfCommandKind.State:
                    var stateBuilder = new JtagBatchBuilder(transport.CurrentState);
                    foreach (var s in op.StatePath!)
                        stateBuilder.MoveTo(s);
                    var stateRes = await transport.ExecuteBatchAsync(stateBuilder.Build(), cancellationToken).ConfigureAwait(false);
                    if (stateRes.IsFailure) return CommandResult<int>.Fail(stateRes.Error!);
                    break;
                case SvfCommandKind.RunTest:
                    var rtBuilder = new JtagBatchBuilder(transport.CurrentState);
                    if (op.EndState is TapState rtState)
                        rtBuilder.MoveTo(rtState);
                    rtBuilder.Idle(op.RunClocks);
                    var rtRes = await transport.ExecuteBatchAsync(rtBuilder.Build(), cancellationToken).ConfigureAwait(false);
                    if (rtRes.IsFailure) return CommandResult<int>.Fail(rtRes.Error!);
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
                        return CommandResult<int>.Fail(scanRes.Error!);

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

    private static (int TotalBits, byte[] CombinedTdi, int PayloadStartBit) CombinePadding(
        SvfScanData? header, SvfScanData payload, SvfScanData? trailer)
    {
        int hBits = header?.BitCount ?? 0;
        int tBits = trailer?.BitCount ?? 0;
        int totalBits = hBits + payload.BitCount + tBits;
        byte[] buffer = new byte[(totalBits + 7) / 8];
        if (hBits > 0) WriteBits(buffer, 0, hBits, header!.Tdi);
        if (payload.BitCount > 0) WriteBits(buffer, hBits, payload.BitCount, payload.Tdi);
        if (tBits > 0) WriteBits(buffer, hBits + payload.BitCount, tBits, trailer!.Tdi);
        return (totalBits, buffer, hBits);
    }

    private static void WriteBits(byte[] dst, int dstOffset, int bitCount, ReadOnlySpan<byte> src)
    {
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
        for (int b = 0; b < bitCount; b++)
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
