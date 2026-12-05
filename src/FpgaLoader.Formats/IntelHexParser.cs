using System.Buffers;
using System.Text;
using FpgaLoader.Abstractions.Commands;

namespace FpgaLoader.Formats;

/// <summary>
/// Clean-room Intel HEX / MCS (.hex, .ihex, .mcs) parser supporting records 00, 01, 02, 04, and 05
/// with checksum validation and contiguous segment coalescing (FPL-004).
/// </summary>
public static class IntelHexParser
{
    private static readonly SearchValues<byte> HexAsciiBytes = SearchValues.Create("0123456789abcdefABCDEF"u8);

    /// <summary>Parses an Intel HEX or MCS ASCII file into coalesced <see cref="ImageSegment"/> entries.</summary>
    public static CommandResult<ParsedImage> Parse(ReadOnlySpan<byte> rawBytes)
    {
        uint upperBase = 0;
        bool sawEof = false;
        var segments = new List<ImageSegment>();
        var currentBytes = new List<byte>();
        ulong currentStart = 0;
        bool hasActiveSegment = false;

        Span<byte> recordScratch = stackalloc byte[260];
        int pos = 0;
        int lineNum = 0;
        while (pos < rawBytes.Length)
        {
            lineNum++;
            ReadOnlySpan<byte> rest = rawBytes[pos..];
            int nlIdx = rest.IndexOf((byte)'\n');
            ReadOnlySpan<byte> line = nlIdx >= 0 ? rest[..nlIdx] : rest;
            pos += nlIdx >= 0 ? nlIdx + 1 : rest.Length;

            if (line.IndexOfAnyInRange((byte)0x80, (byte)0xFF) >= 0)
            {
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_ihex_ascii",
                    $"Line {lineNum}: non-ASCII byte encountered in Intel HEX input."));
            }

            ReadOnlySpan<byte> trimmed = TrimAsciiWhitespace(line);
            if (trimmed.IsEmpty)
                continue;
            if (sawEof)
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("trailing_ihex_data",
                    $"Line {lineNum}: unexpected record after EOF (:00000001FF)."));
            if (trimmed[0] != (byte)':')
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_ihex_prefix",
                    $"Line {lineNum}: Intel HEX record must begin with ':'."));

            ReadOnlySpan<byte> hexPart = trimmed[1..];
            if (hexPart.Length < 10 || (hexPart.Length & 1) != 0 || hexPart.Length > 520)
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_ihex_length",
                    $"Line {lineNum}: malformed Intel HEX record length."));

            int recordLen = hexPart.Length >> 1;
            if (!TryDecodeHex(hexPart, recordScratch[..recordLen]))
            {
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_ihex_hex",
                    $"Line {lineNum}: non-hex characters in record."));
            }

            Span<byte> record = recordScratch[..recordLen];
            byte byteCount = record[0];
            if (recordLen != byteCount + 5)
            {
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("ihex_count_mismatch",
                    $"Line {lineNum}: declared byte count {byteCount} does not match record bytes {recordLen - 5}."));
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
            ReadOnlySpan<byte> payload = record.Slice(4, byteCount);

            switch (type)
            {
                case 0x00:
                    if (byteCount == 0)
                        break;
                    ulong fullAddr = (ulong)upperBase + offset;
                    if (fullAddr + byteCount > 0x1_0000_0000UL)
                    {
                        return CommandResult<ParsedImage>.Fail(CommandError.Validation("ihex_address_overflow",
                            $"Line {lineNum}: Intel HEX record crosses 32-bit address space boundary."));
                    }
                    if (!hasActiveSegment)
                    {
                        currentStart = fullAddr;
                        hasActiveSegment = true;
                    }
                    else if (fullAddr != currentStart + (uint)currentBytes.Count)
                    {
                        segments.Add(new ImageSegment((uint)currentStart, currentBytes.ToArray()));
                        currentBytes.Clear();
                        currentStart = fullAddr;
                    }
                    currentBytes.AddRange(payload);
                    break;

                case 0x01 when byteCount == 0 && offset == 0:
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
                        $"Line {lineNum}: unsupported Intel HEX record type 0x{type:X2} (len {byteCount}, offset 0x{offset:X4})."));
            }
        }

        if (hasActiveSegment && currentBytes.Count > 0)
            segments.Add(new ImageSegment((uint)currentStart, currentBytes.ToArray()));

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

    private static bool TryDecodeHex(ReadOnlySpan<byte> hex, Span<byte> dst)
    {
        if (hex.ContainsAnyExcept(HexAsciiBytes))
            return false;

        for (int i = 0; i < dst.Length; i++)
        {
            int hi = HexNibble(hex[i * 2]);
            int lo = HexNibble(hex[i * 2 + 1]);
            dst[i] = (byte)((hi << 4) | lo);
        }
        return true;
    }

    private static int HexNibble(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        _ => b - 'a' + 10,
    };
}
