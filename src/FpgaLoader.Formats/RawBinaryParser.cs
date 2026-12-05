using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Simd;

namespace FpgaLoader.Formats;

/// <summary>Parses raw binary bitstreams (.bin, .rbf).</summary>
public static class RawBinaryParser
{
    /// <summary>Wraps a non-empty raw payload as a single segment at offset 0.</summary>
    public static CommandResult<ParsedImage> Parse(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("empty_raw_image", "Raw binary image is empty."));

        var segments = new[] { new ImageSegment(0, data.ToArray()) };
        return CommandResult<ParsedImage>.Ok(new ParsedImage(
            Format: ImageFormat.RawBinary,
            TargetPartHint: null,
            ExpectedIdCode: null,
            BitOrder: ImageBitOrder.MsbFirst,
            Segments: segments,
            Metadata: new Dictionary<string, string> { ["bytes"] = data.Length.ToString() },
            PayloadSha256: ParsedImage.ComputeSha256(segments),
            Checksum16: BitstreamSimd.Checksum16(data)));
    }
}
