using System.Buffers.Binary;
using System.Text;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Simd;

namespace FpgaLoader.Formats;

/// <summary>
/// Clean-room Xilinx .bit container parser following UG470/UG570 TLV header and sync word layout.
/// </summary>
public static class XilinxBitParser
{
    private static ReadOnlySpan<byte> HeaderMagic => [0x00, 0x09, 0x0F, 0xF0, 0x0F, 0xF0, 0x0F, 0xF0, 0x0F, 0xF0, 0x00, 0x00, 0x01];
    private static ReadOnlySpan<byte> SyncWord => [0xAA, 0x99, 0x55, 0x66];

    /// <summary>Returns true when <paramref name="data"/> starts with the standard Xilinx .bit TLV preamble.</summary>
    public static bool HasHeaderMagic(ReadOnlySpan<byte> data) =>
        data.Length >= HeaderMagic.Length && data[..HeaderMagic.Length].SequenceEqual(HeaderMagic);

    /// <summary>Parses TLV metadata, locates bitstream payload, verifies sync word, and extracts optional IDCODE.</summary>
    public static CommandResult<ParsedImage> Parse(ReadOnlySpan<byte> data)
    {
        if (!HasHeaderMagic(data))
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_xilinx_bit_header",
                "Missing standard Xilinx .bit 13-byte header preamble."));

        int pos = HeaderMagic.Length;
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        string? partHint = null;
        ReadOnlySpan<byte> payload = default;

        while (pos < data.Length)
        {
            char key = (char)data[pos++];
            if (key == 'e')
            {
                if (pos + 4 > data.Length)
                    return CommandResult<ParsedImage>.Fail(CommandError.Validation("truncated_xilinx_bit", "Truncated section 'e' length."));
                uint len = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
                pos += 4;
                if (len == 0 || pos + (long)len > data.Length)
                    return CommandResult<ParsedImage>.Fail(CommandError.Validation("truncated_xilinx_bit",
                        $"Section 'e' declares {len} bytes, but only {data.Length - pos} bytes remain."));
                payload = data.Slice(pos, (int)len);
                break;
            }

            if (pos + 2 > data.Length)
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("truncated_xilinx_bit", $"Truncated TLV length for key '{key}'."));
            ushort fieldLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            pos += 2;
            if ((long)pos + fieldLen > data.Length)
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("truncated_xilinx_bit", $"Truncated TLV value for key '{key}'."));

            string text = Encoding.ASCII.GetString(data.Slice(pos, fieldLen)).TrimEnd('\0');
            pos += fieldLen;
            switch (key)
            {
                case 'a': metadata["design"] = text; break;
                case 'b': partHint = text; metadata["part"] = text; break;
                case 'c': metadata["date"] = text; break;
                case 'd': metadata["time"] = text; break;
                default: metadata[$"field_{key}"] = text; break;
            }
        }

        if (payload.IsEmpty)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("missing_xilinx_payload", "No section 'e' bitstream payload found."));

        int syncIdx = payload.IndexOf(SyncWord);
        if (syncIdx < 0)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("missing_xilinx_sync_word",
                "Xilinx configuration sync word 0xAA995566 not found in payload."));

        uint? idCode = TryExtractIdCode(payload[(syncIdx + 4)..]);
        var segments = new[] { new ImageSegment(0, payload.ToArray()) };
        return CommandResult<ParsedImage>.Ok(new ParsedImage(
            Format: ImageFormat.XilinxBit,
            TargetPartHint: partHint,
            ExpectedIdCode: idCode,
            BitOrder: ImageBitOrder.MsbFirst,
            Segments: segments,
            Metadata: metadata,
            PayloadSha256: ParsedImage.ComputeSha256(segments),
            Checksum16: BitstreamSimd.Checksum16(payload)));
    }

    private static uint? TryExtractIdCode(ReadOnlySpan<byte> afterSync)
    {
        // Scan Type 1 config packets after sync for Write IDCODE register (reg 0x0C: header 0x30018001).
        for (int i = 0; i + 8 <= Math.Min(afterSync.Length, 256); i += 4)
        {
            uint word = BinaryPrimitives.ReadUInt32BigEndian(afterSync.Slice(i, 4));
            if (word == 0x30018001u)
                return BinaryPrimitives.ReadUInt32BigEndian(afterSync.Slice(i + 4, 4));
        }
        return null;
    }
}
