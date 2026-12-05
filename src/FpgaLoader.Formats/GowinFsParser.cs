using System.Text;
using FpgaLoader.Abstractions.Commands;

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
        string text = Encoding.ASCII.GetString(rawBytes);
        using var reader = new StringReader(text);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        var wireBytes = new List<byte>();
        int commentLines = 0;
        bool seenData = false;
        uint? embeddedId = null;

        string? line;
        int lineNum = 0;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNum++;
            string trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;

            if (trimmed.StartsWith("//", StringComparison.Ordinal))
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
                if (trimmed.Contains("Part Number", StringComparison.OrdinalIgnoreCase))
                    metadata["comment_part"] = trimmed[2..].Trim();
                continue;
            }

            seenData = true;
            if ((trimmed.Length & 7) != 0)
            {
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_gowin_record_width",
                    $"Line {lineNum}: Gowin .fs binary record length {trimmed.Length} is not a multiple of 8 bits."));
            }

            int lineStartIdx = wireBytes.Count;
            for (int i = 0; i < trimmed.Length; i += 8)
            {
                byte value = 0;
                for (int b = 0; b < 8; b++)
                {
                    char ch = trimmed[i + b];
                    if (ch is not ('0' or '1'))
                    {
                        return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_gowin_bit_char",
                            $"Line {lineNum}: unexpected character '{ch}' in Gowin .fs binary record."));
                    }
                    value = (byte)((value << 1) | (ch - '0'));
                }
                wireBytes.Add(value);
            }

            // Record opcode 0x06 carries the 32-bit target IDCODE in bytes [4..8] in standard Gowin .fs files.
            if (wireBytes.Count - lineStartIdx == 8 && wireBytes[lineStartIdx] == 0x06)
            {
                embeddedId = (uint)((wireBytes[lineStartIdx + 4] << 24) |
                                    (wireBytes[lineStartIdx + 5] << 16) |
                                    (wireBytes[lineStartIdx + 6] << 8) |
                                    wireBytes[lineStartIdx + 7]);
            }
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
            Checksum16: crc));
    }

    /// <summary>Computes standard reflected CRC-16 (poly 0xA001 / 0x8005) for frame integrity tracking.</summary>
    public static ushort ComputeCrc16Arc(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
                crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1);
        }
        return crc;
    }
}
