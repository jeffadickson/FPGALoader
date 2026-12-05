using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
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
    string? TrstMode = null);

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

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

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
                string trimmed = WhitespaceRegex().Replace(stmt.ToString().Trim(), " ");
                stmt.Clear();
                if (trimmed.Length > 0)
                {
                    if (ops.Count >= MaxOperations)
                    {
                        return CommandResult<SvfPlan>.Fail(CommandError.Validation("svf_limit_exceeded",
                            $"SVF exceeds maximum bounded operation count of {MaxOperations}."));
                    }
                    var compiled = CompileStatement(stmtStartLine, trimmed);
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

    private static CommandResult<SvfOperation> CompileStatement(int line, string text)
    {
        string[] tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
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
            "SIR" => CompileScan(line, SvfCommandKind.Sir, tokens),
            "SDR" => CompileScan(line, SvfCommandKind.Sdr, tokens),
            "HIR" => CompileScan(line, SvfCommandKind.Hir, tokens),
            "HDR" => CompileScan(line, SvfCommandKind.Hdr, tokens),
            "TIR" => CompileScan(line, SvfCommandKind.Tir, tokens),
            "TDR" => CompileScan(line, SvfCommandKind.Tdr, tokens),
            _ => CommandResult<SvfOperation>.Fail(CommandError.Validation("unsupported_svf_command",
                $"Line {line}: unsupported SVF command '{tokens[0]}'.")),
        };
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
        if (idx + 1 >= tokens.Length || !int.TryParse(tokens[idx], NumberStyles.Integer, CultureInfo.InvariantCulture, out int clocks) || clocks < 0)
            return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_runtest", $"Line {line}: invalid RUNTEST count."));
        string unit = tokens[idx + 1].ToUpperInvariant();
        if (unit is not ("TCK" or "SCK"))
            return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_runtest_unit", $"Line {line}: RUNTEST expects TCK/SCK."));
        return CommandResult<SvfOperation>.Ok(new SvfOperation(line, SvfCommandKind.RunTest, EndState: runState, RunClocks: clocks));
    }

    private static CommandResult<SvfOperation> CompileFrequency(int line, string[] tokens)
    {
        if (tokens.Length < 3 || !double.TryParse(tokens[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double hz) || hz <= 0)
            return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_frequency", $"Line {line}: invalid FREQUENCY."));
        return CommandResult<SvfOperation>.Ok(new SvfOperation(line, SvfCommandKind.Frequency, FrequencyHz: (uint)Math.Clamp(hz, 1, uint.MaxValue)));
    }

    private static CommandResult<SvfOperation> CompileTrst(int line, string[] tokens)
    {
        if (tokens.Length != 2)
            return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_trst", $"Line {line}: invalid TRST arguments."));
        return CommandResult<SvfOperation>.Ok(new SvfOperation(line, SvfCommandKind.Trst, TrstMode: tokens[1].ToUpperInvariant()));
    }

    private static CommandResult<SvfOperation> CompileScan(int line, SvfCommandKind kind, string[] tokens)
    {
        if (tokens.Length < 2 || !int.TryParse(tokens[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int bitCount) || bitCount < 0)
            return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_scan_length", $"Line {line}: invalid bit length."));

        int byteCount = (bitCount + 7) / 8;
        byte[] tdi = new byte[byteCount];
        byte[]? tdo = null;
        byte[]? mask = null;
        bool hasTdi = false;

        for (int i = 2; i < tokens.Length; i += 2)
        {
            if (i + 1 >= tokens.Length)
                return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_scan_param", $"Line {line}: missing value for '{tokens[i]}'."));
            string kw = tokens[i].ToUpperInvariant();
            string rawHex = tokens[i + 1];
            if (!rawHex.StartsWith('(') || !rawHex.EndsWith(')'))
                return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_hex_parens", $"Line {line}: expected parenthesized hex '{rawHex}'."));
            if (!TryParseSvfHex(rawHex[1..^1], bitCount, out byte[] decoded))
                return CommandResult<SvfOperation>.Fail(CommandError.Validation("invalid_svf_hex", $"Line {line}: invalid SVF hex payload '{rawHex}'."));

            switch (kw)
            {
                case "TDI": tdi = decoded; hasTdi = true; break;
                case "TDO": tdo = decoded; break;
                case "MASK": mask = decoded; break;
                case "SMASK": break;
                default:
                    return CommandResult<SvfOperation>.Fail(CommandError.Validation("unknown_svf_scan_kw", $"Line {line}: unknown scan parameter '{kw}'."));
            }
        }

        if (bitCount > 0 && !hasTdi && kind is SvfCommandKind.Sir or SvfCommandKind.Sdr)
            Array.Clear(tdi);

        return CommandResult<SvfOperation>.Ok(new SvfOperation(line, kind, Scan: new SvfScanData(bitCount, tdi, tdo, mask)));
    }

    private static bool TryParseSvfHex(string hex, int bitCount, out byte[] lsbFirstBytes)
    {
        int byteCount = (bitCount + 7) / 8;
        lsbFirstBytes = new byte[byteCount];
        if (byteCount == 0)
            return hex.Length == 0 || hex == "0";
        string clean = hex.Replace(" ", string.Empty);
        if (clean.Length == 0 || clean.Length > byteCount * 2)
            return false;
        if ((clean.Length & 1) != 0)
            clean = "0" + clean;

        // SVF hex strings are MSB-first; byte[0] of lsbFirstBytes corresponds to the rightmost hex byte.
        int parsedBytes = clean.Length / 2;
        for (int i = 0; i < parsedBytes; i++)
        {
            if (!byte.TryParse(clean.AsSpan(clean.Length - 2 - i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
                return false;
            lsbFirstBytes[i] = b;
        }
        return true;
    }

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
