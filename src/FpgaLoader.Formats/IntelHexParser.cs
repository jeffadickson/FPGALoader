using System.Buffers;
using System.Globalization;
using System.Text;
using FpgaLoader.Abstractions.Commands;

namespace FpgaLoader.Formats;

/// <summary>
/// Clean-room Intel HEX / MCS (.hex, .ihex, .mcs) parser supporting records 00, 01, 02, 04, and 05
/// with checksum validation and contiguous segment coalescing (FPL-004).
/// </summary>
public static class IntelHexParser
{
    private static readonly SearchValues<char> HexChars = SearchValues.Create("0123456789abcdefABCDEF");
    /// <summary>Parses an Intel HEX or MCS ASCII file into coalesced <see cref="ImageSegment"/> entries.</summary>
    public static CommandResult<ParsedImage> Parse(ReadOnlySpan<byte> rawBytes)
    {
        string text = Encoding.ASCII.GetString(rawBytes);
        using var reader = new StringReader(text);

        uint upperBase = 0;
        bool sawEof = false;
        var segments = new List<ImageSegment>();
        var currentBytes = new List<byte>();
        uint currentStart = 0;
        bool hasActiveSegment = false;

        string? line;
        int lineNum = 0;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNum++;
            string trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;
            if (sawEof)
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("trailing_ihex_data",
                    $"Line {lineNum}: unexpected record after EOF (:00000001FF)."));
            if (!trimmed.StartsWith(':'))
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_ihex_prefix",
                    $"Line {lineNum}: Intel HEX record must begin with ':'."));
            if (trimmed.Length < 11 || ((trimmed.Length - 1) & 1) != 0)
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_ihex_length",
                    $"Line {lineNum}: malformed Intel HEX record length."));

            if (!TryDecodeHex(trimmed.AsSpan(1), out byte[] record))
            {
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_ihex_hex",
                    $"Line {lineNum}: non-hex characters in record."));
            }

            byte byteCount = record[0];
            if (record.Length != byteCount + 5)
            {
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("ihex_count_mismatch",
                    $"Line {lineNum}: declared byte count {byteCount} does not match record bytes {record.Length - 5}."));
            }

            byte sum = 0;
            foreach (byte b in record) sum += b;
            if (sum != 0)
            {
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("ihex_checksum_mismatch",
                    $"Line {lineNum}: checksum verification failed."));
            }

            ushort offset = (ushort)((record[1] << 8) | record[2]);
            byte type = record[3];
            ReadOnlySpan<byte> payload = record.AsSpan(4, byteCount);

            switch (type)
            {
                case 0x00:
                    uint fullAddr = upperBase + offset;
                    if (!hasActiveSegment)
                    {
                        currentStart = fullAddr;
                        hasActiveSegment = true;
                    }
                    else if (fullAddr != currentStart + (uint)currentBytes.Count)
                    {
                        segments.Add(new ImageSegment(currentStart, currentBytes.ToArray()));
                        currentBytes.Clear();
                        currentStart = fullAddr;
                    }
                    currentBytes.AddRange(payload);
                    break;

                case 0x01:
                    sawEof = true;
                    break;

                case 0x02 when byteCount == 2:
                    upperBase = (uint)((payload[0] << 8) | payload[1]) << 4;
                    break;

                case 0x04 when byteCount == 2:
                    upperBase = (uint)((payload[0] << 8) | payload[1]) << 16;
                    break;

                case 0x03 or 0x05:
                    break; // Start address metadata records

                default:
                    return CommandResult<ParsedImage>.Fail(CommandError.Validation("unsupported_ihex_record",
                        $"Line {lineNum}: unsupported Intel HEX record type 0x{type:X2} (len {byteCount})."));
            }
        }

        if (hasActiveSegment && currentBytes.Count > 0)
            segments.Add(new ImageSegment(currentStart, currentBytes.ToArray()));

        if (!sawEof)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("missing_ihex_eof", "Missing Intel HEX EOF record (:00000001FF)."));
        if (segments.Count == 0)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("empty_ihex", "Intel HEX image contains no data records."));

        return CommandResult<ParsedImage>.Ok(new ParsedImage(
            Format: ImageFormat.IntelHex,
            TargetPartHint: null,
            ExpectedIdCode: null,
            BitOrder: ImageBitOrder.MsbFirst,
            Segments: segments,
            Metadata: new Dictionary<string, string> { ["segments"] = segments.Count.ToString() },
            PayloadSha256: ParsedImage.ComputeSha256(segments)));
    }

    private static bool TryDecodeHex(ReadOnlySpan<char> hex, out byte[] bytes)
    {
        if (hex.ContainsAnyExcept(HexChars))
        {
            bytes = [];
            return false;
        }
        bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            if (!byte.TryParse(hex.Slice(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                return false;
        }
        return true;
    }
}
