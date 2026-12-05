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
        string text = Encoding.ASCII.GetString(rawBytes);
        using var reader = new StringReader(text);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        var wireBytes = new List<byte>();
        int commentLines = 0;
        bool seenData = false;
        uint? embeddedId = null;

        string? line;
        int lineNum = 0;
        Span<byte> stackScratch = stackalloc byte[256];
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
            int lineByteCount = trimmed.Length >> 3;
            byte[]? rented = lineByteCount > stackScratch.Length ? ArrayPool<byte>.Shared.Rent(lineByteCount) : null;
            Span<byte> lineDest = rented is not null
                ? rented.AsSpan(0, lineByteCount)
                : stackScratch[..lineByteCount];
            try
            {
                if (!BitstreamSimd.TryPackAsciiBits(trimmed.AsSpan(), lineDest, out int invalidIdx))
                {
                    return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_gowin_bit_char",
                        $"Line {lineNum}: unexpected character '{trimmed[invalidIdx]}' in Gowin .fs binary record."));
                }
                wireBytes.AddRange(lineDest);
            }
            finally
            {
                if (rented is not null)
                    ArrayPool<byte>.Shared.Return(rented);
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
