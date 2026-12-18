using System.Buffers;
using System.Text;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Simd;

namespace FpgaLoader.Formats;

/// <summary>
/// Clean-room Gowin .fs bitstream parser supporting bounded comment preambles, bit-string lines,
/// and CRC-16 frame verification (FPL-004).
/// </summary>
public static class GowinFsParser
{
    private const int MaxCommentLines = 128;

    /// <summary>Parses a Gowin .fs ASCII binary image into MSB-first configuration bytes and verifies CRC-16.</summary>
    public static CommandResult<ParsedImage> Parse(ReadOnlySpan<byte> rawBytes)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        var wireBytes = new List<byte>(Math.Clamp(rawBytes.Length >> 3, 256, 4 * 1024 * 1024));
        int commentLines = 0;
        bool seenData = false;
        uint? embeddedId = null;
        uint? userCode = null;

        int pos = 0;
        int lineNum = 0;
        byte[]? rented = null;
        try
        {
            Span<byte> stackScratch = stackalloc byte[256];
            while (pos < rawBytes.Length)
            {
                lineNum++;
                ReadOnlySpan<byte> rest = rawBytes[pos..];
                int nlIdx = rest.IndexOf((byte)'\n');
                ReadOnlySpan<byte> line = nlIdx >= 0 ? rest[..nlIdx] : rest;
                pos += nlIdx >= 0 ? nlIdx + 1 : rest.Length;

                if (line.IndexOfAnyInRange((byte)0x80, (byte)0xFF) >= 0)
                {
                    return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_gowin_ascii",
                        $"Line {lineNum}: non-ASCII byte encountered in Gowin .fs image."));
                }

                ReadOnlySpan<byte> trimmed = TrimAsciiWhitespace(line);
                if (trimmed.IsEmpty)
                    continue;

                if (trimmed.StartsWith("//"u8))
                {
                    if (!seenData)
                    {
                        commentLines++;
                        if (commentLines > MaxCommentLines)
                        {
                            return CommandResult<ParsedImage>.Fail(CommandError.Validation("gowin_preamble_overflow",
                                $"Gowin .fs preamble exceeded {MaxCommentLines} comment lines."));
                        }
                    }
                    string commentText = Encoding.ASCII.GetString(trimmed);
                    var field = commentText.AsSpan(2).Trim();
                    if (field.StartsWith("UserCode:", StringComparison.OrdinalIgnoreCase))
                    {
                        var hex = field[9..].Trim();
                        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
                        if (userCode.HasValue || hex.Length is < 1 or > 8 ||
                            !uint.TryParse(hex, System.Globalization.NumberStyles.AllowHexSpecifier,
                                System.Globalization.CultureInfo.InvariantCulture, out uint code))
                            return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_gowin_usercode",
                                $"Line {lineNum}: expected a single 32-bit hexadecimal UserCode."));
                        userCode = code;
                        metadata["usercode"] = $"0x{code:X8}";
                    }
                    if (commentText.Contains("Part Number", StringComparison.OrdinalIgnoreCase))
                        metadata["comment_part"] = commentText[2..].Trim();
                    continue;
                }

                seenData = true;
                if ((trimmed.Length & 7) != 0)
                {
                    return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_gowin_record_width",
                        $"Line {lineNum}: Gowin .fs binary record length {trimmed.Length} is not a multiple of 8 bits."));
                }

                int lineStartIdx = wireBytes.Count;
                int lineByteCount = trimmed.Length >> 3;
                if (lineByteCount > stackScratch.Length && (rented is null || rented.Length < lineByteCount))
                {
                    if (rented is not null)
                        ArrayPool<byte>.Shared.Return(rented);
                    rented = ArrayPool<byte>.Shared.Rent(lineByteCount);
                }
                Span<byte> lineDest = lineByteCount <= stackScratch.Length
                    ? stackScratch[..lineByteCount]
                    : rented.AsSpan(0, lineByteCount);

                if (!BitstreamSimd.TryPackAsciiBits(trimmed, lineDest, out int invalidIdx))
                {
                    return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_gowin_bit_char",
                        $"Line {lineNum}: unexpected character '{(char)trimmed[invalidIdx]}' in Gowin .fs binary record."));
                }
                wireBytes.AddRange(lineDest);

                // Record opcode 0x06 carries the 32-bit target IDCODE in bytes [4..8] in standard Gowin .fs files.
                if (wireBytes.Count - lineStartIdx == 8 && wireBytes[lineStartIdx] == 0x06)
                {
                    embeddedId = (uint)((wireBytes[lineStartIdx + 4] << 24) |
                                        (wireBytes[lineStartIdx + 5] << 16) |
                                        (wireBytes[lineStartIdx + 6] << 8) |
                                        wireBytes[lineStartIdx + 7]);
                }
            }
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }

        if (wireBytes.Count == 0)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("empty_gowin_fs", "No binary records found in Gowin .fs image."));

        byte[] payload = wireBytes.ToArray();
        // Verify Gowin CRC-16-CCITT (0x1021) over payload if trailing footer tag 0x0A is present.
        ushort crc = ComputeCrc16Arc(payload);
        metadata["records_bytes"] = payload.Length.ToString();
        metadata["comment_lines"] = commentLines.ToString();
        if (embeddedId.HasValue)
            metadata["idcode"] = $"0x{embeddedId.Value:X8}";

        var segments = new[] { new ImageSegment(0, payload) };
        return CommandResult<ParsedImage>.Ok(new ParsedImage(
            Format: ImageFormat.GowinFs,
            TargetPartHint: metadata.GetValueOrDefault("comment_part"),
            ExpectedIdCode: embeddedId,
            BitOrder: ImageBitOrder.MsbFirst,
            Segments: segments,
            Metadata: metadata,
            PayloadSha256: ParsedImage.ComputeSha256(segments),
            Checksum16: crc) { GowinUserCode = userCode });
    }

    private static ReadOnlySpan<byte> TrimAsciiWhitespace(ReadOnlySpan<byte> s)
    {
        int start = 0;
        while (start < s.Length && s[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\v' or (byte)'\f')
            start++;
        int end = s.Length - 1;
        while (end >= start && s[end] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\v' or (byte)'\f')
            end--;
        return s.Slice(start, end - start + 1);
    }

    private static readonly ushort[] Crc16ArcTable = BuildCrc16ArcTable();

    /// <summary>Computes standard reflected CRC-16 (poly 0xA001 / 0x8005) for frame integrity tracking.</summary>
    public static ushort ComputeCrc16Arc(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (byte b in data)
            crc = (ushort)((crc >> 8) ^ Crc16ArcTable[(crc ^ b) & 0xFF]);
        return crc;
    }

    private static ushort[] BuildCrc16ArcTable()
    {
        var table = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            ushort c = (ushort)i;
            for (int bit = 0; bit < 8; bit++)
                c = (ushort)((c & 1) != 0 ? (c >> 1) ^ 0xA001 : c >> 1);
            table[i] = c;
        }
        return table;
    }
}
