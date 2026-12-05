using System.IO.Compression;
using FpgaLoader.Abstractions.Commands;

namespace FpgaLoader.Formats;

/// <summary>
/// Parses configuration files with transparent bounded gzip decompression and format auto-detection or override (FPL-004).
/// </summary>
public static class ImageFormatRegistry
{
    /// <summary>Default maximum uncompressed payload size (64 MiB) to guard against zip bombs.</summary>
    public const int DefaultMaxDecompressedBytes = 64 * 1024 * 1024;

    /// <summary>Reads and parses an image file from disk without accessing any hardware.</summary>
    public static CommandResult<ParsedImage> ParseFile(
        string path,
        string? explicitFileType = null,
        int maxBytes = DefaultMaxDecompressedBytes)
    {
        if (string.IsNullOrWhiteSpace(path))
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("missing_image_path", "Image path must not be empty."));
        if (!File.Exists(path))
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("image_not_found", $"Image file '{path}' does not exist."));

        try
        {
            byte[] raw = File.ReadAllBytes(path);
            return ParseBytes(raw, Path.GetFileName(path), explicitFileType, maxBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("image_read_failed", $"Failed to read '{path}': {ex.Message}"));
        }
    }

    /// <summary>Parses an in-memory image buffer with optional filename hint and explicit format override.</summary>
    public static CommandResult<ParsedImage> ParseBytes(
        ReadOnlySpan<byte> rawBytes,
        string? fileName = null,
        string? explicitFileType = null,
        int maxBytes = DefaultMaxDecompressedBytes)
    {
        if (rawBytes.IsEmpty)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("empty_image", "Image payload is empty."));
        if (maxBytes <= 0)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_limit", "Maximum decompressed byte limit must be positive."));

        byte[] payload;
        string effectiveName = fileName ?? string.Empty;
        if (IsGzip(rawBytes) || effectiveName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            var decomp = DecompressBounded(rawBytes, maxBytes);
            if (decomp.IsFailure)
                return CommandResult<ParsedImage>.Fail(decomp.Error!);
            payload = decomp.Value!;
            if (effectiveName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
                effectiveName = effectiveName[..^3];
        }
        else
        {
            if (rawBytes.Length > maxBytes)
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("image_too_large",
                    $"Image size {rawBytes.Length} exceeds limit {maxBytes} bytes."));
            payload = rawBytes.ToArray();
        }

        var formatResult = ResolveFormat(payload, effectiveName, explicitFileType);
        if (formatResult.IsFailure)
            return CommandResult<ParsedImage>.Fail(formatResult.Error!);

        return formatResult.Value switch
        {
            ImageFormat.RawBinary => RawBinaryParser.Parse(payload),
            ImageFormat.XilinxBit => XilinxBitParser.Parse(payload),
            ImageFormat.GowinFs => GowinFsParser.Parse(payload),
            ImageFormat.IntelHex => IntelHexParser.Parse(payload),
            ImageFormat.LatticeBit => LatticeBitParser.Parse(payload),
            ImageFormat.AlteraPof => AlteraPofParser.Parse(payload),
            ImageFormat.Svf => SvfImageAdapter.ParseAsImage(payload),
            _ => CommandResult<ParsedImage>.Fail(CommandError.Validation("unsupported_format", $"Unsupported image format '{formatResult.Value}'.")),
        };
    }

    private static bool IsGzip(ReadOnlySpan<byte> data) => data.Length >= 2 && data[0] == 0x1F && data[1] == 0x8B;

    private static CommandResult<byte[]> DecompressBounded(ReadOnlySpan<byte> compressed, int maxBytes)
    {
        try
        {
            using var input = new MemoryStream(compressed.ToArray(), writable: false);
            using var gz = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            byte[] chunk = new byte[16384];
            int total = 0;
            int read;
            while ((read = gz.Read(chunk, 0, chunk.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    return CommandResult<byte[]>.Fail(CommandError.Validation("decompressed_image_too_large",
                        $"Decompressed payload exceeds bounded limit of {maxBytes} bytes."));
                }
                output.Write(chunk, 0, read);
            }
            return CommandResult<byte[]>.Ok(output.ToArray());
        }
        catch (InvalidDataException ex)
        {
            return CommandResult<byte[]>.Fail(CommandError.Validation("corrupt_gzip", $"Invalid gzip stream: {ex.Message}"));
        }
    }

    private static CommandResult<ImageFormat> ResolveFormat(byte[] data, string fileName, string? explicitType)
    {
        if (!string.IsNullOrWhiteSpace(explicitType))
        {
            return explicitType.Trim().ToLowerInvariant().TrimStart('.') switch
            {
                "bin" or "rbf" or "raw" or "rpd" => CommandResult<ImageFormat>.Ok(ImageFormat.RawBinary),
                "bit" => LooksLikeLatticeBit(data)
                    ? CommandResult<ImageFormat>.Ok(ImageFormat.LatticeBit)
                    : CommandResult<ImageFormat>.Ok(ImageFormat.XilinxBit),
                "xilinx-bit" => CommandResult<ImageFormat>.Ok(ImageFormat.XilinxBit),
                "lattice-bit" => CommandResult<ImageFormat>.Ok(ImageFormat.LatticeBit),
                "fs" => CommandResult<ImageFormat>.Ok(ImageFormat.GowinFs),
                "hex" or "ihex" or "mcs" => CommandResult<ImageFormat>.Ok(ImageFormat.IntelHex),
                "pof" => CommandResult<ImageFormat>.Ok(ImageFormat.AlteraPof),
                "svf" => CommandResult<ImageFormat>.Ok(ImageFormat.Svf),
                _ => CommandResult<ImageFormat>.Fail(CommandError.Validation("unknown_file_type", $"Unknown --file-type '{explicitType}'.")),
            };
        }

        string ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext == ".fs") return CommandResult<ImageFormat>.Ok(ImageFormat.GowinFs);
        if (ext is ".hex" or ".ihex" or ".mcs") return CommandResult<ImageFormat>.Ok(ImageFormat.IntelHex);
        if (ext == ".pof") return CommandResult<ImageFormat>.Ok(ImageFormat.AlteraPof);
        if (ext == ".svf") return CommandResult<ImageFormat>.Ok(ImageFormat.Svf);
        if (ext is ".bin" or ".rbf" or ".rpd") return CommandResult<ImageFormat>.Ok(ImageFormat.RawBinary);
        if (ext == ".bit")
        {
            if (LooksLikeLatticeBit(data)) return CommandResult<ImageFormat>.Ok(ImageFormat.LatticeBit);
            return CommandResult<ImageFormat>.Ok(ImageFormat.XilinxBit);
        }

        // Magic fallback when no extension is available
        if (AlteraPofParser.HasMagic(data)) return CommandResult<ImageFormat>.Ok(ImageFormat.AlteraPof);
        if (XilinxBitParser.HasHeaderMagic(data)) return CommandResult<ImageFormat>.Ok(ImageFormat.XilinxBit);
        if (LooksLikeLatticeBit(data)) return CommandResult<ImageFormat>.Ok(ImageFormat.LatticeBit);
        return CommandResult<ImageFormat>.Ok(ImageFormat.RawBinary);
    }

    private static bool LooksLikeLatticeBit(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[0] == 0xFF && data[1] == 0x00;
}
