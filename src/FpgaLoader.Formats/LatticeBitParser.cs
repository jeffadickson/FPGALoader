using System.Text;
using FpgaLoader.Abstractions.Commands;

namespace FpgaLoader.Formats;

/// <summary>
/// Clean-room Lattice .bit parser handling the 0xFF00..0x00FF comment header and 0xBDB3 preamble marker.
/// </summary>
public static class LatticeBitParser
{
    private static ReadOnlySpan<byte> EndHeaderMarker => [0x00, 0xFF];
    private static ReadOnlySpan<byte> SyncPreamble => [0xBD, 0xB3];

    /// <summary>Parses a Lattice .bit image, extracting comment metadata and verifying the 0xBDB3 sync marker.</summary>
    public static CommandResult<ParsedImage> Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8 || data[0] != 0xFF || data[1] != 0x00)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_lattice_bit",
                "Missing Lattice .bit 0xFF00 header marker."));

        int endHeaderRel = data[2..].IndexOf(EndHeaderMarker);
        if (endHeaderRel < 0)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("truncated_lattice_header",
                "Missing Lattice .bit 0x00FF end-of-header marker."));
        int endHeader = 2 + endHeaderRel + 2;
        if (endHeader >= data.Length)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("truncated_lattice_header",
                "Missing Lattice .bit 0x00FF end-of-header marker."));

        string headerText = Encoding.ASCII.GetString(data[2..(endHeader - 2)]);
        ReadOnlySpan<byte> body = data[endHeader..];
        int syncIdx = body.IndexOf(SyncPreamble);
        if (syncIdx < 0)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("missing_lattice_sync",
                "Lattice .bit sync preamble 0xBDB3 not found after header."));

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        string? partHint = null;
        foreach (string token in headerText.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.StartsWith("Part:", StringComparison.OrdinalIgnoreCase))
            {
                partHint = token[5..].Trim();
                metadata["part"] = partHint;
            }
            else if (token.Contains(':'))
            {
                int colon = token.IndexOf(':');
                metadata[token[..colon].Trim().ToLowerInvariant()] = token[(colon + 1)..].Trim();
            }
        }

        var segments = new[] { new ImageSegment(0, body[syncIdx..].ToArray()) };
        return CommandResult<ParsedImage>.Ok(new ParsedImage(
            Format: ImageFormat.LatticeBit,
            TargetPartHint: partHint,
            ExpectedIdCode: null,
            BitOrder: ImageBitOrder.MsbFirst,
            Segments: segments,
            Metadata: metadata,
            PayloadSha256: ParsedImage.ComputeSha256(segments)));
    }
}
