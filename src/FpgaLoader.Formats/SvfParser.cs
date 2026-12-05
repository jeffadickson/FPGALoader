using System.Globalization;
using System.Text;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;

namespace FpgaLoader.Formats;

/// <summary>Kind of compiled SVF instruction.</summary>
public enum SvfCommandKind
{
    /// <summary>STATE transition path.</summary>
    State = 0,
    /// <summary>RUNTEST idle clocks.</summary>
    RunTest = 1,
    /// <summary>SIR instruction scan.</summary>
    Sir = 2,
    /// <summary>SDR data scan.</summary>
    Sdr = 3,
    /// <summary>HIR header IR padding.</summary>
    Hir = 4,
    /// <summary>HDR header DR padding.</summary>
    Hdr = 5,
    /// <summary>TIR trailer IR padding.</summary>
    Tir = 6,
    /// <summary>TDR trailer DR padding.</summary>
    Tdr = 7,
    /// <summary>ENDIR default IR end state.</summary>
    EndIr = 8,
    /// <summary>ENDDR default DR end state.</summary>
    EndDr = 9,
    /// <summary>FREQUENCY TCK limit in Hz.</summary>
    Frequency = 10,
    /// <summary>TRST test reset mode.</summary>
    Trst = 11,
}

/// <summary>Validated SVF scan parameters (LSB-first byte arrays).</summary>
public sealed record SvfScanData(
    int BitCount,
    byte[] Tdi,
    byte[]? TdoExpected,
    byte[]? Mask);

/// <summary>One compiled SVF instruction traced to its 1-based source line (FPL-006).</summary>
public sealed record SvfOperation(
    int LineNumber,
    SvfCommandKind Kind,
    TapState? EndState = null,
    IReadOnlyList<TapState>? StatePath = null,
    int RunClocks = 0,
    uint? FrequencyHz = null,
    SvfScanData? Scan = null,
    string? TrstMode = null,
    TapState? RunState = null,
    double? MinTimeSeconds = null);

/// <summary>Offline-validated SVF execution plan.</summary>
public sealed record SvfPlan(IReadOnlyList<SvfOperation> Operations);

/// <summary>
/// Clean-room bounded Serial Vector Format (.svf) compiler validating syntax, scan widths, and states
/// offline before opening any hardware transport (FPL-006).
/// </summary>
public static partial class SvfParser
{
    /// <summary>Maximum number of compiled SVF operations allowed in a single bounded plan.</summary>
    public const int MaxOperations = 100_000;

    /// <summary>Maximum bits allowed in a single SVF SIR/SDR/HIR/HDR/TIR/TDR scan (64 Mbit = 8 MiB).</summary>
    public const int MaxScanBits = 64 * 1024 * 1024;

    /// <summary>Maximum cumulative allocated payload bytes across all operations in a single SVF plan (64 MiB).</summary>
    public const long MaxTotalScanBytes = 64L * 1024 * 1024;

    /// <summary>Parses and validates an SVF script into a typed <see cref="SvfPlan"/>.</summary>
    public static CommandResult<SvfPlan> Parse(string svfText)
    {
        if (string.IsNullOrWhiteSpace(svfText))
            return CommandResult<SvfPlan>.Fail(CommandError.Validation("empty_svf", "SVF input is empty."));

        var ops = new List<SvfOperation>();
        var stmt = new StringBuilder();
        int stmtStartLine = 1;
        int currentLine = 1;
        bool inLineComment = false;
        long totalScanBytes = 0;
        byte[]? stickyIrMask = null;
        byte[]? stickyDrMask = null;

        for (int i = 0; i < svfText.Length; i++)
        {
            char c = svfText[i];
            if (c == '\n')
            {
                currentLine++;
                inLineComment = false;
                if (stmt.Length > 0)
                    stmt.Append(' ');
                continue;
            }
            if (inLineComment)
                continue;

            if (c == '!' || (c == '/' && i + 1 < svfText.Length && svfText[i + 1] == '/'))
            {
                inLineComment = true;
                continue;
            }

            if (c == ';')
            {
                string trimmed = stmt.ToString().Trim();
                stmt.Clear();
                if (trimmed.Length > 0)
                {
                    if (ops.Count >= MaxOperations)
                    {
                        return CommandResult<SvfPlan>.Fail(CommandError.Validation("svf_limit_exceeded",
                            $"SVF exceeds maximum bounded operation count of {MaxOperations}."));
                    }
                    var compiled = CompileStatement(stmtStartLine, trimmed, ref totalScanBytes, ref stickyIrMask, ref stickyDrMask);
                    if (compiled.IsFailure)
                        return CommandResult<SvfPlan>.Fail(compiled.Error!);
                    ops.Add(compiled.Value!);
                }
                stmtStartLine = currentLine;
                continue;
            }

            if (stmt.Length == 0 && !char.IsWhiteSpace(c))
                stmtStartLine = currentLine;
            stmt.Append(c);
        }

        if (stmt.ToString().Trim().Length > 0)
        {
            return CommandResult<SvfPlan>.Fail(CommandError.Validation("unterminated_svf_statement",
                $"Line {stmtStartLine}: SVF statement is missing terminating ';'."));
        }

        if (ops.Count == 0)
            return CommandResult<SvfPlan>.Fail(CommandError.Validation("empty_svf", "No SVF operations found."));

        return CommandResult<SvfPlan>.Ok(new SvfPlan(ops));
    }

    private static CommandResult<SvfOperation> CompileStatement(
        int line, string text, ref long totalScanBytes, ref byte[]? stickyIrMask, ref byte[]? stickyDrMask)
    {
        var tokRes = TokenizePreservingParens(line, text);
        if (tokRes.IsFailure)
            return CommandResult<SvfOperation>.Fail(tokRes.Error!);
        string[] tokens = tokRes.Value!;
        if (tokens.Length == 0)
            return CommandResult<SvfOperation>.Fail(CommandError.Validation("empty_svf_stmt", $"Line {line}: empty statement."));

        string cmd = tokens[0].ToUpperInvariant();
        return cmd switch
        {
            "ENDIR" => CompileEndState(line, SvfCommandKind.EndIr, tokens),
            "ENDDR" => CompileEndState(line, SvfCommandKind.EndDr, tokens),
            "STATE" => CompileState(line, tokens),
            "RUNTEST" => CompileRunTest(line, tokens),
            "FREQUENCY" => CompileFrequency(line, tokens),
            "TRST" => CompileTrst(line, tokens),
            "SIR" => CompileScan(line, SvfCommandKind.Sir, tokens, ref totalScanBytes, ref stickyIrMask),
            "SDR" => CompileScan(line, SvfCommandKind.Sdr, tokens, ref totalScanBytes, ref stickyDrMask),
            "HIR" => CompileScanNoSticky(line, SvfCommandKind.Hir, tokens, ref totalScanBytes),
            "HDR" => CompileScanNoSticky(line, SvfCommandKind.Hdr, tokens, ref totalScanBytes),
            "TIR" => CompileScanNoSticky(line, SvfCommandKind.Tir, tokens, ref totalScanBytes),
            "TDR" => CompileScanNoSticky(line, SvfCommandKind.Tdr, tokens, ref totalScanBytes),
            _ => CommandResult<SvfOperation>.Fail(CommandError.Validation("unsupported_svf_command",
                $"Line {line}: unsupported SVF command '{tokens[0]}'.")),
        };
    }

    private static CommandResult<string[]> TokenizePreservingParens(int line, string text)
    {
        var tokens = new List<string>();
        var cur = new StringBuilder();
        int parenDepth = 0;

        foreach (char c in text)
        {
            if (c == '(')
            {
                if (parenDepth == 0 && cur.Length > 0)
                {
                    tokens.Add(cur.ToString());
                    cur.Clear();
                }
                parenDepth++;
                cur.Append(c);
            }
            else if (c == ')')
            {
                if (parenDepth == 0)
                {
                    return CommandResult<string[]>.Fail(CommandError.Validation("invalid_svf_hex_parens",
                        $"Line {line}: unmatched closing ')'."));
                }
                cur.Append(c);
                parenDepth--;
                if (parenDepth == 0)
                {
                    tokens.Add(cur.ToString());
                    cur.Clear();
                }
            }
            else if (char.IsWhiteSpace(c) && parenDepth == 0)
            {
                if (cur.Length > 0)
                {
                    tokens.Add(cur.ToString());
                    cur.Clear();
                }
            }
            else
            {
                cur.Append(c);
            }
        }

        if (parenDepth > 0)
        {
            return CommandResult<string[]>.Fail(CommandError.Validation("invalid_svf_hex_parens",
                $"Line {line}: unterminated '(' hex group."));
        }
        if (cur.Length > 0)
            tokens.Add(cur.ToString());

        return CommandResult<string[]>.Ok(tokens.ToArray());
    }

    private static CommandResult<SvfOperation> CompileEndState(int line, SvfCommandKind kind, string[] tokens)
    {
        if (tokens.Length != 2 || !TryParseState(tokens[1], out var state))
            return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_endstate", $"Line {line}: invalid {tokens[0]} state."));
        return CommandResult<SvfOperation>.Ok(new SvfOperation(line, kind, EndState: state));
    }

    private static CommandResult<SvfOperation> CompileState(int line, string[] tokens)
    {
        if (tokens.Length < 2)
            return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_state", $"Line {line}: STATE requires at least one state."));
        var path = new List<TapState>(tokens.Length - 1);
        for (int i = 1; i < tokens.Length; i++)
        {
            if (!TryParseState(tokens[i], out var state))
                return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_state", $"Line {line}: unknown TAP state '{tokens[i]}'."));
            path.Add(state);
        }
        return CommandResult<SvfOperation>.Ok(new SvfOperation(line, SvfCommandKind.State, StatePath: path));
    }

    private static CommandResult<SvfOperation> CompileRunTest(int line, string[] tokens)
    {
        int idx = 1;
        TapState? runState = null;
        if (idx < tokens.Length && TryParseState(tokens[idx], out var maybeState))
        {
            runState = maybeState;
            idx++;
        }

        if (idx + 1 >= tokens.Length)
            return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_runtest", $"Line {line}: incomplete RUNTEST statement."));

        int clocks = 0;
        double? minTimeSec = null;
        if (int.TryParse(tokens[idx], NumberStyles.Integer, CultureInfo.InvariantCulture, out int countVal)
            && countVal >= 0
            && tokens[idx + 1].ToUpperInvariant() is "TCK" or "SCK")
        {
            clocks = countVal;
            idx += 2;
        }
        else if (double.TryParse(tokens[idx], NumberStyles.Float, CultureInfo.InvariantCulture, out double minSec)
                 && minSec >= 0
                 && tokens[idx + 1].Equals("SEC", StringComparison.OrdinalIgnoreCase))
        {
            minTimeSec = minSec;
            idx += 2;
        }
        else
        {
            return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_runtest", $"Line {line}: invalid RUNTEST count or unit."));
        }

        // Optional trailing SEC clause or ENDSTATE <state>
        TapState? endState = null;
        while (idx < tokens.Length)
        {
            if (idx + 1 < tokens.Length
                && tokens[idx].Equals("ENDSTATE", StringComparison.OrdinalIgnoreCase)
                && TryParseState(tokens[idx + 1], out var es))
            {
                endState = es;
                idx += 2;
            }
            else if (idx + 1 < tokens.Length
                     && double.TryParse(tokens[idx], NumberStyles.Float, CultureInfo.InvariantCulture, out double extraSec)
                     && extraSec >= 0
                     && tokens[idx + 1].Equals("SEC", StringComparison.OrdinalIgnoreCase))
            {
                minTimeSec = minTimeSec.HasValue ? Math.Max(minTimeSec.Value, extraSec) : extraSec;
                idx += 2;
            }
            else
            {
                return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_runtest",
                    $"Line {line}: unexpected RUNTEST token '{tokens[idx]}'."));
            }
        }

        return CommandResult<SvfOperation>.Ok(new SvfOperation(
            line, SvfCommandKind.RunTest, EndState: endState, RunClocks: clocks, RunState: runState, MinTimeSeconds: minTimeSec));
    }

    private static CommandResult<SvfOperation> CompileFrequency(int line, string[] tokens)
    {
        if (tokens.Length == 1)
            return CommandResult<SvfOperation>.Ok(new SvfOperation(line, SvfCommandKind.Frequency, FrequencyHz: null));
        if (tokens.Length != 3 ||
            !double.TryParse(tokens[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double hz) ||
            !double.IsFinite(hz) ||
            hz <= 0 ||
            !tokens[2].Equals("HZ", StringComparison.OrdinalIgnoreCase))
        {
            return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_frequency", $"Line {line}: invalid FREQUENCY."));
        }
        return CommandResult<SvfOperation>.Ok(new SvfOperation(line, SvfCommandKind.Frequency, FrequencyHz: (uint)Math.Clamp(hz, 1, uint.MaxValue)));
    }

    private static CommandResult<SvfOperation> CompileTrst(int line, string[] tokens)
    {
        if (tokens.Length != 2)
            return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_trst", $"Line {line}: invalid TRST arguments."));
        string mode = tokens[1].ToUpperInvariant();
        if (mode is not ("ON" or "OFF" or "Z" or "ABSENT"))
            return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_trst", $"Line {line}: invalid TRST mode '{tokens[1]}' (expected ON, OFF, Z, or ABSENT)."));
        return CommandResult<SvfOperation>.Ok(new SvfOperation(line, SvfCommandKind.Trst, TrstMode: mode));
    }

    private static CommandResult<SvfOperation> CompileScanNoSticky(int line, SvfCommandKind kind, string[] tokens, ref long totalScanBytes)
    {
        byte[]? unused = null;
        return CompileScan(line, kind, tokens, ref totalScanBytes, ref unused, trackSticky: false);
    }

    private static CommandResult<SvfOperation> CompileScan(
        int line, SvfCommandKind kind, string[] tokens, ref long totalScanBytes, ref byte[]? stickyMask, bool trackSticky = true)
    {
        if (tokens.Length < 2
            || !int.TryParse(tokens[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int bitCount)
            || bitCount < 0
            || bitCount > MaxScanBits)
        {
            return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_scan_length",
                $"Line {line}: scan bit length must be within 0..{MaxScanBits}."));
        }

        int byteCount = (int)(((long)bitCount + 7L) / 8L);
        if (totalScanBytes + byteCount > MaxTotalScanBytes)
        {
            return CommandResult<SvfOperation>.Fail(CommandError.Validation("svf_memory_budget_exceeded",
                $"Line {line}: cumulative SVF scan buffer exceeds {MaxTotalScanBytes} bytes."));
        }
        totalScanBytes += byteCount;

        byte[]? tdi = null;
        byte[]? tdo = null;
        byte[]? mask = null;
        bool hasSmask = false;

        for (int i = 2; i < tokens.Length; i += 2)
        {
            if (i + 1 >= tokens.Length)
                return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_scan_param", $"Line {line}: missing value for '{tokens[i]}'."));
            string kw = tokens[i].ToUpperInvariant();
            string rawHex = tokens[i + 1];
            if (!rawHex.StartsWith('(') || !rawHex.EndsWith(')'))
                return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_hex_parens", $"Line {line}: expected parenthesized hex '{rawHex}'."));

            ReadOnlySpan<char> hexInner = rawHex.AsSpan(1, rawHex.Length - 2);
            switch (kw)
            {
                case "TDI":
                    if (tdi is not null)
                        return CommandResult<SvfOperation>.Fail(CommandError.Validation("duplicate_svf_scan_kw", $"Line {line}: duplicate scan parameter 'TDI'."));
                    if (!TryParseSvfHex(hexInner, bitCount, out tdi))
                        return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_hex", $"Line {line}: invalid SVF hex payload '{rawHex}'."));
                    break;
                case "TDO":
                    if (tdo is not null)
                        return CommandResult<SvfOperation>.Fail(CommandError.Validation("duplicate_svf_scan_kw", $"Line {line}: duplicate scan parameter 'TDO'."));
                    totalScanBytes += byteCount;
                    if (totalScanBytes > MaxTotalScanBytes)
                        return CommandResult<SvfOperation>.Fail(CommandError.Validation("svf_memory_budget_exceeded", $"Line {line}: cumulative SVF scan buffer exceeds {MaxTotalScanBytes} bytes."));
                    if (!TryParseSvfHex(hexInner, bitCount, out tdo))
                        return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_hex", $"Line {line}: invalid SVF hex payload '{rawHex}'."));
                    break;
                case "MASK":
                    if (mask is not null)
                        return CommandResult<SvfOperation>.Fail(CommandError.Validation("duplicate_svf_scan_kw", $"Line {line}: duplicate scan parameter 'MASK'."));
                    totalScanBytes += byteCount;
                    if (totalScanBytes > MaxTotalScanBytes)
                        return CommandResult<SvfOperation>.Fail(CommandError.Validation("svf_memory_budget_exceeded", $"Line {line}: cumulative SVF scan buffer exceeds {MaxTotalScanBytes} bytes."));
                    if (!TryParseSvfHex(hexInner, bitCount, out mask))
                        return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_hex", $"Line {line}: invalid SVF hex payload '{rawHex}'."));
                    break;
                case "SMASK":
                    if (hasSmask)
                        return CommandResult<SvfOperation>.Fail(CommandError.Validation("duplicate_svf_scan_kw", $"Line {line}: duplicate scan parameter 'SMASK'."));
                    hasSmask = true;
                    if (!TryValidateSvfHex(hexInner, bitCount))
                        return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_hex", $"Line {line}: invalid SVF hex payload '{rawHex}'."));
                    break;
                default:
                    return CommandResult<SvfOperation>.Fail(CommandError.Validation("unknown_svf_scan_kw", $"Line {line}: unknown scan parameter '{kw}'."));
            }
        }

        tdi ??= new byte[byteCount];

        if (trackSticky)
        {
            if (mask is not null)
                stickyMask = mask;
            else if (tdo is not null && stickyMask is not null && stickyMask.Length == byteCount)
                mask = stickyMask;
        }

        return CommandResult<SvfOperation>.Ok(new SvfOperation(line, kind, Scan: new SvfScanData(bitCount, tdi, tdo, mask)));
    }

    private static bool TryValidateSvfHex(ReadOnlySpan<char> hex, int bitCount)
    {
        int byteCount = (bitCount + 7) / 8;
        int nibbleCount = 0;
        for (int i = 0; i < hex.Length; i++)
        {
            char c = hex[i];
            if (char.IsWhiteSpace(c)) continue;
            if (ParseHexNibble(c) < 0) return false;
            nibbleCount++;
        }
        return byteCount == 0
            ? nibbleCount == 0 || (nibbleCount == 1 && hex.Contains('0'))
            : nibbleCount > 0 && nibbleCount <= byteCount * 2;
    }

    private static bool TryParseSvfHex(ReadOnlySpan<char> hex, int bitCount, out byte[] lsbFirstBytes)
    {
        int byteCount = (bitCount + 7) / 8;
        lsbFirstBytes = new byte[byteCount];

        int nibbleCount = 0;
        for (int i = 0; i < hex.Length; i++)
        {
            char c = hex[i];
            if (char.IsWhiteSpace(c)) continue;
            if (ParseHexNibble(c) < 0) return false;
            nibbleCount++;
        }

        if (byteCount == 0)
            return nibbleCount == 0 || (nibbleCount == 1 && hex.Contains('0'));
        if (nibbleCount == 0 || nibbleCount > byteCount * 2)
            return false;

        // Decode MSB-first SVF hex digits right-to-left into LSB-first bytes with zero heap string allocations.
        int dstByte = 0;
        bool lowNibble = true;
        int currentByte = 0;
        for (int i = hex.Length - 1; i >= 0; i--)
        {
            char c = hex[i];
            if (char.IsWhiteSpace(c)) continue;
            int nib = ParseHexNibble(c);
            if (lowNibble)
            {
                currentByte = nib;
                lowNibble = false;
            }
            else
            {
                lsbFirstBytes[dstByte++] = (byte)(currentByte | (nib << 4));
                lowNibble = true;
            }
        }
        if (!lowNibble)
            lsbFirstBytes[dstByte] = (byte)currentByte;

        return true;
    }

    private static int ParseHexNibble(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };

    /// <summary>Parses standard SVF state names into <see cref="TapState"/>.</summary>
    public static bool TryParseState(string name, out TapState state)
    {
        state = default;
        switch (name.ToUpperInvariant())
        {
            case "RESET": state = TapState.TestLogicReset; return true;
            case "IDLE": state = TapState.RunTestIdle; return true;
            case "DRSELECT": state = TapState.SelectDrScan; return true;
            case "DRCAPTURE": state = TapState.CaptureDr; return true;
            case "DRSHIFT": state = TapState.ShiftDr; return true;
            case "DREXIT1": state = TapState.Exit1Dr; return true;
            case "DRPAUSE": state = TapState.PauseDr; return true;
            case "DREXIT2": state = TapState.Exit2Dr; return true;
            case "DRUPDATE": state = TapState.UpdateDr; return true;
            case "IRSELECT": state = TapState.SelectIrScan; return true;
            case "IRCAPTURE": state = TapState.CaptureIr; return true;
            case "IRSHIFT": state = TapState.ShiftIr; return true;
            case "IREXIT1": state = TapState.Exit1Ir; return true;
            case "IRPAUSE": state = TapState.PauseIr; return true;
            case "IREXIT2": state = TapState.Exit2Ir; return true;
            case "IRUPDATE": state = TapState.UpdateIr; return true;
            default: return false;
        }
    }
}

/// <summary>Adapts SVF text parsing into <see cref="ParsedImage"/> for unified inspection.</summary>
public static class SvfImageAdapter
{
    /// <summary>Validates SVF syntax and returns a <see cref="ParsedImage"/> carrying operation count metadata.</summary>
    public static CommandResult<ParsedImage> ParseAsImage(ReadOnlySpan<byte> payload)
    {
        string text = Encoding.UTF8.GetString(payload);
        var plan = SvfParser.Parse(text);
        if (plan.IsFailure)
            return CommandResult<ParsedImage>.Fail(plan.Error!);

        var segments = new[] { new ImageSegment(0, payload.ToArray()) };
        return CommandResult<ParsedImage>.Ok(new ParsedImage(
            Format: ImageFormat.Svf,
            TargetPartHint: null,
            ExpectedIdCode: null,
            BitOrder: ImageBitOrder.LsbFirst,
            Segments: segments,
            Metadata: new Dictionary<string, string> { ["operations"] = plan.Value!.Operations.Count.ToString() },
            PayloadSha256: ParsedImage.ComputeSha256(segments)));
    }
}
