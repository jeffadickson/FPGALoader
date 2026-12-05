using System.Buffers.Binary;
using System.Text;
using FpgaLoader.Abstractions.Commands;

namespace FpgaLoader.Formats;

/// <summary>Clean-room Intel/Altera Programmer Object File (.pof) header and packet parser.</summary>
public static class AlteraPofParser
{
    private static ReadOnlySpan<byte> Magic => "POF\0"u8;

    /// <summary>Returns true if <paramref name="data"/> begins with the 4-byte <c>POF\0</c> signature.</summary>
    public static bool HasMagic(ReadOnlySpan<byte> data) => data.Length >= 4 && data[..4].SequenceEqual(Magic);

    /// <summary>Validates a POF header and extracts its payload packets.</summary>
    public static CommandResult<ParsedImage> Parse(ReadOnlySpan<byte> data)
    {
        if (!HasMagic(data) || data.Length < 12)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_pof_header", "Missing POF\\0 signature or truncated header."));

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
        uint packetCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(6, 4));
        int pos = 10;
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["version"] = version.ToString(),
            ["declared_packets"] = packetCount.ToString(),
        };
        string? partHint = null;
        var dataPayload = new List<byte>();

        for (uint p = 0; p < packetCount && pos < data.Length; p++)
        {
            if (pos + 6 > data.Length)
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("truncated_pof_packet", $"Truncated POF packet {p} header."));
            ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2));
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 2, 4));
            pos += 6;
            if (pos + (long)len > data.Length)
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("truncated_pof_packet", $"Truncated POF packet {p} body."));
            ReadOnlySpan<byte> body = data.Slice(pos, (int)len);
            pos += (int)len;

            if (tag == 0x0001)
            {
                partHint = Encoding.ASCII.GetString(body).TrimEnd('\0');
                metadata["device"] = partHint;
            }
            else if (tag == 0x0011)
            {
                dataPayload.AddRange(body);
            }
        }

        if (dataPayload.Count == 0)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("missing_pof_data",
                "POF container contains no 0x0011 bitstream payload packet."));

        byte[] bytes = dataPayload.ToArray();
        var segments = new[] { new ImageSegment(0, bytes) };
        return CommandResult<ParsedImage>.Ok(new ParsedImage(
            Format: ImageFormat.AlteraPof,
            TargetPartHint: partHint,
            ExpectedIdCode: null,
            BitOrder: ImageBitOrder.LsbFirst,
            Segments: segments,
            Metadata: metadata,
            PayloadSha256: ParsedImage.ComputeSha256(segments)));
    }
}
