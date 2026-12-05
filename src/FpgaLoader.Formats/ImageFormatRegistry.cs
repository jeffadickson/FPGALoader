using System.Buffers;
using System.IO.Compression;
using FpgaLoader.Abstractions.Commands;

namespace FpgaLoader.Formats;

/// <summary>
/// Parses configuration files and read-only local <c>git:&lt;rev&gt;:&lt;path&gt;</c> blobs with transparent
/// bounded gzip decompression and format auto-detection or override (FPL-004).
/// </summary>
public static class ImageFormatRegistry
{
    /// <summary>Default maximum uncompressed payload size (64 MiB) to guard against zip bombs.</summary>
    public const int DefaultMaxDecompressedBytes = 64 * 1024 * 1024;

    /// <summary>Reads and parses an image file or local <c>git:&lt;rev&gt;:&lt;path&gt;</c> ref without accessing hardware.</summary>
    public static CommandResult<ParsedImage> ParseFile(
        string path,
        string? explicitFileType = null,
        int maxBytes = DefaultMaxDecompressedBytes,
        string? gitWorkingDirectory = null,
        bool restrictGitRootToWorkingDir = false)
    {
        if (string.IsNullOrWhiteSpace(path))
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("missing_image_path", "Image path must not be empty."));
        if (maxBytes <= 0)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_limit", "Maximum decompressed byte limit must be positive."));

        if (GitBitstreamSource.IsGitRefPath(path))
        {
            var gitRes = GitBitstreamSource.ReadBlob(path, gitWorkingDirectory, maxBytes, restrictGitRootToWorkingDir);
            return gitRes.Bind(blob => ParseOwnedBuffer(blob.RawBytes, blob.SuggestedFileName, explicitFileType, maxBytes)
                .Map(img => WithGitProvenance(img, blob.Provenance)));
        }

        return ReadBoundedFile(path, maxBytes, "missing_image_path", "image_not_found", "image_too_large", "image_read_failed")
            .Bind(raw => ParseOwnedBuffer(raw, Path.GetFileName(path), explicitFileType, maxBytes));
    }

    private static CommandResult<ParsedImage> ParseOwnedBuffer(
        byte[] raw,
        string fileName,
        string? explicitFileType,
        int maxBytes)
    {
        if (raw.Length == 0)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("empty_image", "Image payload is empty."));

        if (IsGzip(raw) || fileName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            var decomp = DecompressBounded(raw, maxBytes);
            if (decomp.IsFailure)
                return CommandResult<ParsedImage>.Fail(decomp.Error!);
            string innerName = fileName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? fileName[..^3] : fileName;
            return ParseUncompressed(decomp.Value!, innerName, explicitFileType);
        }

        if (raw.Length > maxBytes)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("image_too_large",
                $"Image size {raw.Length} exceeds limit {maxBytes} bytes."));

        return ParseUncompressed(raw, fileName, explicitFileType);
    }

    /// <summary>Asynchronously reads and parses an image file or local <c>git:&lt;rev&gt;:&lt;path&gt;</c> ref.</summary>
    public static async Task<CommandResult<ParsedImage>> ParseFileAsync(
        string path,
        string? explicitFileType = null,
        int maxBytes = DefaultMaxDecompressedBytes,
        string? gitWorkingDirectory = null,
        bool restrictGitRootToWorkingDir = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("missing_image_path", "Image path must not be empty."));
        if (maxBytes <= 0)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_limit", "Maximum decompressed byte limit must be positive."));

        if (GitBitstreamSource.IsGitRefPath(path))
        {
            var gitRes = await GitBitstreamSource.ReadBlobAsync(
                    path, gitWorkingDirectory, maxBytes, restrictGitRootToWorkingDir, cancellationToken)
                .ConfigureAwait(false);
            if (gitRes.IsFailure)
                return CommandResult<ParsedImage>.Fail(gitRes.Error!);

            var parsed = await ParseOwnedBufferAsync(
                    gitRes.Value!.RawBytes, gitRes.Value.SuggestedFileName, explicitFileType, maxBytes, cancellationToken)
                .ConfigureAwait(false);
            return parsed.Map(img => WithGitProvenance(img, gitRes.Value.Provenance));
        }

        var rawRes = await ReadBoundedFileAsync(
                path, maxBytes, "missing_image_path", "image_not_found", "image_too_large", "image_read_failed", cancellationToken)
            .ConfigureAwait(false);
        if (rawRes.IsFailure)
            return CommandResult<ParsedImage>.Fail(rawRes.Error!);

        return await ParseOwnedBufferAsync(
                rawRes.Value!, Path.GetFileName(path), explicitFileType, maxBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<CommandResult<ParsedImage>> ParseOwnedBufferAsync(
        byte[] raw,
        string fileName,
        string? explicitFileType,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (raw.Length == 0)
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("empty_image", "Image payload is empty."));

        if (IsGzip(raw) || fileName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            var decomp = await DecompressBoundedAsync(raw, maxBytes, cancellationToken).ConfigureAwait(false);
            if (decomp.IsFailure)
                return CommandResult<ParsedImage>.Fail(decomp.Error!);
            string innerName = fileName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? fileName[..^3] : fileName;
            return ParseUncompressed(decomp.Value!, innerName, explicitFileType);
        }

        if (raw.Length > maxBytes)
        {
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("image_too_large",
                $"Image size {raw.Length} exceeds limit {maxBytes} bytes."));
        }

        return ParseUncompressed(raw, fileName, explicitFileType);
    }

    private static ParsedImage WithGitProvenance(ParsedImage image, GitBitstreamProvenance prov)
    {
        var meta = new Dictionary<string, string>(image.Metadata, StringComparer.Ordinal)
        {
            ["git_rev"] = prov.RequestedRev,
            ["git_commit"] = prov.ResolvedCommitSha,
            ["git_path"] = prov.RepoRelativePath,
            ["git_repo"] = prov.RepositoryRoot,
        };
        return image with { Metadata = meta };
    }

    /// <summary>Streams up to <paramref name="maxBytes"/> from a local file before buffering in memory.</summary>
    public static CommandResult<byte[]> ReadBoundedFile(
        string path,
        int maxBytes,
        string missingCode = "missing_file_path",
        string notFoundCode = "file_not_found",
        string tooLargeCode = "file_too_large",
        string ioErrorCode = "file_read_failed")
    {
        if (string.IsNullOrWhiteSpace(path))
            return CommandResult<byte[]>.Fail(CommandError.Validation(missingCode, "File path must not be empty."));
        if (maxBytes <= 0)
            return CommandResult<byte[]>.Fail(CommandError.Validation("invalid_limit", "Maximum file size must be positive."));
        if (!File.Exists(path))
            return CommandResult<byte[]>.Fail(CommandError.Validation(notFoundCode, $"File '{path}' does not exist."));
        if (!IsRegularFileSafe(path))
            return CommandResult<byte[]>.Fail(CommandError.Validation(ioErrorCode, $"Path '{path}' is a non-regular file or device node."));

        byte[] chunk = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 16384, FileOptions.SequentialScan);
            if (fs.CanSeek && fs.Length > maxBytes)
            {
                return CommandResult<byte[]>.Fail(CommandError.Validation(tooLargeCode,
                    $"File '{path}' size {fs.Length} exceeds bounded limit {maxBytes} bytes."));
            }

            using var ms = fs.CanSeek && fs.Length > 0 && fs.Length <= maxBytes
                ? new MemoryStream((int)fs.Length)
                : new MemoryStream();
            long total = 0;
            int read;
            while ((read = fs.Read(chunk, 0, chunk.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    return CommandResult<byte[]>.Fail(CommandError.Validation(tooLargeCode,
                        $"File '{path}' exceeds bounded limit {maxBytes} bytes."));
                }
                ms.Write(chunk, 0, read);
            }
            return CommandResult<byte[]>.Ok(ms.ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CommandResult<byte[]>.Fail(CommandError.Validation(ioErrorCode, $"Failed to read '{path}': {ex.Message}"));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    /// <summary>Asynchronously streams up to <paramref name="maxBytes"/> from a local file before buffering in memory.</summary>
    public static async Task<CommandResult<byte[]>> ReadBoundedFileAsync(
        string path,
        int maxBytes,
        string missingCode = "missing_file_path",
        string notFoundCode = "file_not_found",
        string tooLargeCode = "file_too_large",
        string ioErrorCode = "file_read_failed",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return CommandResult<byte[]>.Fail(CommandError.Validation(missingCode, "File path must not be empty."));
        if (maxBytes <= 0)
            return CommandResult<byte[]>.Fail(CommandError.Validation("invalid_limit", "Maximum file size must be positive."));
        if (!File.Exists(path))
            return CommandResult<byte[]>.Fail(CommandError.Validation(notFoundCode, $"File '{path}' does not exist."));
        if (!IsRegularFileSafe(path))
            return CommandResult<byte[]>.Fail(CommandError.Validation(ioErrorCode, $"Path '{path}' is a non-regular file or device node."));

        byte[] chunk = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 16384, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (fs.CanSeek && fs.Length > maxBytes)
            {
                return CommandResult<byte[]>.Fail(CommandError.Validation(tooLargeCode,
                    $"File '{path}' size {fs.Length} exceeds bounded limit {maxBytes} bytes."));
            }

            using var ms = fs.CanSeek && fs.Length > 0 && fs.Length <= maxBytes
                ? new MemoryStream((int)fs.Length)
                : new MemoryStream();
            long total = 0;
            int read;
            while ((read = await fs.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    return CommandResult<byte[]>.Fail(CommandError.Validation(tooLargeCode,
                        $"File '{path}' exceeds bounded limit {maxBytes} bytes."));
                }
                ms.Write(chunk, 0, read);
            }
            return CommandResult<byte[]>.Ok(ms.ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CommandResult<byte[]>.Fail(CommandError.Validation(ioErrorCode, $"Failed to read '{path}': {ex.Message}"));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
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

        return ParseUncompressed(payload, effectiveName, explicitFileType);
    }

    private static CommandResult<ParsedImage> ParseUncompressed(byte[] payload, string effectiveName, string? explicitFileType)
    {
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
        byte[] chunk = ArrayPool<byte>.Shared.Rent(16384);
        byte[]? rentedCopy = null;
        try
        {
            rentedCopy = ArrayPool<byte>.Shared.Rent(compressed.Length);
            compressed.CopyTo(rentedCopy);
            using var input = new MemoryStream(rentedCopy, 0, compressed.Length, writable: false);
            using var gz = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            long total = 0;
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
        finally
        {
            if (rentedCopy is not null)
                ArrayPool<byte>.Shared.Return(rentedCopy);
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static async Task<CommandResult<byte[]>> DecompressBoundedAsync(
        byte[] compressed,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        byte[] chunk = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            await using var input = new MemoryStream(compressed, writable: false);
            await using var gz = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            long total = 0;
            int read;
            while ((read = await gz.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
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
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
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
        if (LooksLikeLatticeBitMagic(data)) return CommandResult<ImageFormat>.Ok(ImageFormat.LatticeBit);
        return CommandResult<ImageFormat>.Ok(ImageFormat.RawBinary);
    }

    private static bool IsRegularFileSafe(string path)
    {
        try
        {
            FileAttributes attrs = File.GetAttributes(path);
            return (attrs & (FileAttributes.Directory | FileAttributes.Device)) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static ReadOnlySpan<byte> LatticeEndComment => [0x00, 0xFF];
    private static ReadOnlySpan<byte> LatticeSync => [0xBD, 0xB3];

    private static bool LooksLikeLatticeBit(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[0] == 0xFF && data[1] == 0x00;

    private static bool LooksLikeLatticeBitMagic(ReadOnlySpan<byte> data) =>
        LooksLikeLatticeBit(data) &&
        (data[2..].IndexOf(LatticeEndComment) >= 0 || data[2..].IndexOf(LatticeSync) >= 0);
}
