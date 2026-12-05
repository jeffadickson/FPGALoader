using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Simd;

namespace FpgaLoader.Formats;

/// <summary>One IEEE 1149.1 boundary cell parsed from a BSDL <c>BOUNDARY_REGISTER</c> attribute.</summary>
public sealed record BsdlBoundaryCell(
    int Index,
    string CellType,
    string PortName,
    string Function,
    string SafeValue,
    int? ControlCell,
    string? DisableValue,
    string? DisableResult);

/// <summary>Device metadata extracted offline from an IEEE 1149.1 BSDL file.</summary>
public sealed record BsdlDeviceModel(
    string EntityName,
    uint IdCodeValue,
    uint IdCodeMask,
    int InstructionLength,
    IReadOnlyDictionary<string, ulong> InstructionOpcodes,
    int BoundaryLength,
    IReadOnlyList<BsdlBoundaryCell> BoundaryCells);

/// <summary>Clean-room bounded UTF-8 IEEE 1149.1 BSDL metadata parser.</summary>
public static partial class BsdlParser
{
    private const int MaxFileBytes = 2 * 1024 * 1024;

    [GeneratedRegex(@"entity\s+([A-Za-z_][A-Za-z0-9_]*)\s+is", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 5000)]
    private static partial Regex EntityRegex();

    [GeneratedRegex(@"attribute\s+INSTRUCTION_LENGTH\s+of\s+[A-Za-z0-9_]+\s*:\s*entity\s+is\s+(\d+)\s*;", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 5000)]
    private static partial Regex IrLenRegex();

    [GeneratedRegex(@"attribute\s+BOUNDARY_LENGTH\s+of\s+[A-Za-z0-9_]+\s*:\s*entity\s+is\s+(\d+)\s*;", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 5000)]
    private static partial Regex BoundaryLenRegex();

    [GeneratedRegex(@"attribute\s+IDCODE_REGISTER\s+of\s+[A-Za-z0-9_]+\s*:\s*entity\s+is\s+([\s\S]*?);", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 5000)]
    private static partial Regex IdCodeRegex();

    [GeneratedRegex(@"attribute\s+INSTRUCTION_OPCODE\s+of\s+[A-Za-z0-9_]+\s*:\s*entity\s+is\s+([\s\S]*?);", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 5000)]
    private static partial Regex OpcodeRegex();

    [GeneratedRegex(@"attribute\s+BOUNDARY_REGISTER\s+of\s+[A-Za-z0-9_]+\s*:\s*entity\s+is\s+([\s\S]*?);", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 5000)]
    private static partial Regex BoundaryRegRegex();

    /// <summary>Reads and validates a BSDL file from disk.</summary>
    public static CommandResult<BsdlDeviceModel> ParseFile(string path) =>
        ImageFormatRegistry.ReadBoundedFile(path, MaxFileBytes, "bsdl_not_found", "bsdl_not_found", "bsdl_too_large", "bsdl_read_failed")
            .Bind(bytes => ParseText(Encoding.UTF8.GetString(bytes)));

    /// <summary>Asynchronously reads and validates a BSDL file from disk.</summary>
    public static Task<CommandResult<BsdlDeviceModel>> ParseFileAsync(string path, CancellationToken cancellationToken = default) =>
        ImageFormatRegistry.ReadBoundedFileAsync(path, MaxFileBytes, "bsdl_not_found", "bsdl_not_found", "bsdl_too_large", "bsdl_read_failed", cancellationToken)
            .BindAsync(bytes => ParseText(Encoding.UTF8.GetString(bytes)));

    /// <summary>Parses BSDL entity attributes into a <see cref="BsdlDeviceModel"/>.</summary>
    public static CommandResult<BsdlDeviceModel> ParseText(string bsdlText)
    {
        if (string.IsNullOrWhiteSpace(bsdlText))
            return CommandResult<BsdlDeviceModel>.Fail(CommandError.Validation("empty_bsdl", "BSDL text is empty."));

        // Strip VHDL -- line comments outside quotes simply line-by-line
        var clean = new StringBuilder();
        using (var sr = new StringReader(bsdlText))
        {
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                int comment = line.IndexOf("--", StringComparison.Ordinal);
                clean.AppendLine(comment >= 0 ? line[..comment] : line);
            }
        }
        string text = clean.ToString();

        try
        {
            var entMatch = EntityRegex().Match(text);
            if (!entMatch.Success)
                return CommandResult<BsdlDeviceModel>.Fail(CommandError.Validation("missing_bsdl_entity", "Missing BSDL entity declaration."));
            string entityName = entMatch.Groups[1].Value;

            var irMatch = IrLenRegex().Match(text);
            if (!irMatch.Success || !int.TryParse(irMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int irLen) || irLen is < 2 or > 64)
                return CommandResult<BsdlDeviceModel>.Fail(CommandError.Validation("invalid_bsdl_ir_length", "Missing or invalid INSTRUCTION_LENGTH."));

            var bLenMatch = BoundaryLenRegex().Match(text);
            if (!bLenMatch.Success || !int.TryParse(bLenMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int boundaryLen) || boundaryLen <= 0)
                return CommandResult<BsdlDeviceModel>.Fail(CommandError.Validation("invalid_bsdl_boundary_length", "Missing or invalid BOUNDARY_LENGTH."));

            uint idVal = 0, idMask = 0;
            var idMatch = IdCodeRegex().Match(text);
            if (idMatch.Success)
            {
                string bits = JoinQuotedLiterals(idMatch.Groups[1].Value);
                if (bits.Length != 32)
                    return CommandResult<BsdlDeviceModel>.Fail(CommandError.Validation("invalid_bsdl_idcode", "IDCODE_REGISTER must have 32 bits."));
                for (int i = 0; i < 32; i++)
                {
                    char ch = char.ToUpperInvariant(bits[i]);
                    idVal <<= 1;
                    idMask <<= 1;
                    if (ch == '1') { idVal |= 1; idMask |= 1; }
                    else if (ch == '0') { idMask |= 1; }
                    else if (ch != 'X')
                        return CommandResult<BsdlDeviceModel>.Fail(CommandError.Validation("invalid_bsdl_idcode", $"Invalid IDCODE bit '{ch}'."));
                }
            }

            var opcodes = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
            var opMatch = OpcodeRegex().Match(text);
            if (opMatch.Success)
            {
                string joined = JoinQuotedLiterals(opMatch.Groups[1].Value);
                foreach (string entry in SplitTopLevel(joined))
                {
                    int lp = entry.IndexOf('(');
                    int rp = entry.LastIndexOf(')');
                    if (lp <= 0 || rp <= lp)
                        continue;
                    string name = entry[..lp].Trim();
                    string rawList = entry[(lp + 1)..rp];
                    // IEEE 1149.1 permits comma-separated alternative opcodes; record the first opcode.
                    string[] alts = rawList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (alts.Length == 0)
                    {
                        return CommandResult<BsdlDeviceModel>.Fail(CommandError.Validation("invalid_bsdl_opcode_bits",
                            $"Opcode '{name}' contains no bit pattern."));
                    }
                    string bitStr = alts[0];
                    if (bitStr.Length != irLen)
                    {
                        return CommandResult<BsdlDeviceModel>.Fail(CommandError.Validation("invalid_bsdl_opcode_width",
                            $"Opcode '{name}' width {bitStr.Length} does not match INSTRUCTION_LENGTH {irLen}."));
                    }
                    if (bitStr.AsSpan().ContainsAnyExcept(BitstreamSimd.AsciiBinaryChars))
                        return CommandResult<BsdlDeviceModel>.Fail(CommandError.Validation("invalid_bsdl_opcode_bits", $"Invalid opcode bit in '{name}'."));

                    ulong code = 0;
                    foreach (char ch in bitStr)
                        code = (code << 1) | (uint)(ch - '0');
                    opcodes[name] = code;
                }
            }

            var cells = new List<BsdlBoundaryCell>();
            var regMatch = BoundaryRegRegex().Match(text);
            if (!regMatch.Success)
                return CommandResult<BsdlDeviceModel>.Fail(CommandError.Validation("missing_bsdl_boundary_register", "Missing BOUNDARY_REGISTER attribute."));

            string regText = JoinQuotedLiterals(regMatch.Groups[1].Value);
            foreach (string entry in SplitTopLevel(regText))
            {
                int lp = entry.IndexOf('(');
                int rp = entry.LastIndexOf(')');
                if (lp <= 0 || rp <= lp)
                    continue;

                if (!int.TryParse(entry[..lp].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) || idx < 0)
                    return CommandResult<BsdlDeviceModel>.Fail(CommandError.Validation("malformed_bsdl_cell", $"Invalid boundary cell index '{entry[..lp].Trim()}'."));

                string[] parts = entry[(lp + 1)..rp].Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length < 4)
                    return CommandResult<BsdlDeviceModel>.Fail(CommandError.Validation("malformed_bsdl_cell", $"Malformed boundary cell {idx}."));

                int? ctrl = parts.Length >= 5 && int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cVal) ? cVal : null;
                string? disVal = parts.Length >= 6 ? parts[5] : null;
                string? disRes = parts.Length >= 7 ? parts[6] : null;
                cells.Add(new BsdlBoundaryCell(idx, parts[0], parts[1], parts[2], parts[3], ctrl, disVal, disRes));
            }

            cells.Sort((a, b) => a.Index.CompareTo(b.Index));
            if (cells.Count != boundaryLen)
                return CommandResult<BsdlDeviceModel>.Fail(CommandError.Validation("bsdl_cell_count_mismatch",
                    $"Declared BOUNDARY_LENGTH {boundaryLen} does not match parsed cells ({cells.Count})."));

            for (int i = 0; i < cells.Count; i++)
            {
                if (cells[i].Index != i)
                    return CommandResult<BsdlDeviceModel>.Fail(CommandError.Validation("bsdl_cell_gap", $"Expected boundary cell index {i}, found {cells[i].Index}."));
                if (cells[i].ControlCell is int cc && (cc < 0 || cc >= boundaryLen))
                    return CommandResult<BsdlDeviceModel>.Fail(CommandError.Validation("bsdl_invalid_control_cell", $"Cell {i} references out-of-range control cell {cc}."));
            }

            return CommandResult<BsdlDeviceModel>.Ok(new BsdlDeviceModel(
                entityName, idVal, idMask, irLen, opcodes, boundaryLen, cells));
        }
        catch (RegexMatchTimeoutException)
        {
            return CommandResult<BsdlDeviceModel>.Fail(CommandError.Validation("bsdl_parse_timeout",
                "BSDL pattern matching timed out on malformed input."));
        }
    }

    private static List<string> SplitTopLevel(string input)
    {
        var items = new List<string>();
        int depth = 0;
        int start = 0;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '(') depth++;
            else if (c == ')' && depth > 0) depth--;
            else if (c == ',' && depth == 0)
            {
                string slice = input[start..i].Trim();
                if (slice.Length > 0) items.Add(slice);
                start = i + 1;
            }
        }
        if (start < input.Length)
        {
            string tail = input[start..].Trim();
            if (tail.Length > 0) items.Add(tail);
        }
        return items;
    }

    private static string JoinQuotedLiterals(string raw)
    {
        var sb = new StringBuilder();
        bool inQuote = false;
        foreach (char c in raw)
        {
            if (c == '"') { inQuote = !inQuote; continue; }
            if (inQuote) sb.Append(c);
        }
        return sb.ToString();
    }
}
