using System.Security.Cryptography;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Formats;

namespace FpgaLoader.Memory;

/// <summary>
/// Resolves JTAG-to-SPI/BPI bridge bitstreams from explicit path or <c>FPGALOADER_SOJ_DIR</c>/<c>OPENFPGALOADER_SOJ_DIR</c>
/// and validates integrity before SRAM loading.
/// </summary>
public static class BridgeBitstreamStore
{
    /// <summary>Resolves and parses a bridge bitstream file, optionally checking an expected SHA-256 hex digest.</summary>
    public static CommandResult<ParsedImage> ResolveAndParse(
        string? explicitBridgePath,
        string? defaultBridgeFileName,
        string? expectedSha256 = null,
        string? gitWorkingDirectory = null,
        bool restrictGitRootToWorkingDir = false)
    {
        string? resolvedPath = explicitBridgePath;
        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            if (string.IsNullOrWhiteSpace(defaultBridgeFileName))
            {
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("missing_bridge_spec",
                    "Target requires an explicit --bridge bitstream path."));
            }

            string? dir = Environment.GetEnvironmentVariable("FPGALOADER_SOJ_DIR")
                       ?? Environment.GetEnvironmentVariable("OPENFPGALOADER_SOJ_DIR");
            if (string.IsNullOrWhiteSpace(dir))
            {
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("bridge_dir_not_configured",
                    $"No --bridge provided and neither FPGALOADER_SOJ_DIR nor OPENFPGALOADER_SOJ_DIR is set for '{defaultBridgeFileName}'."));
            }

            string baseDir = Path.GetFullPath(dir);
            string candidate = Path.GetFullPath(Path.Combine(baseDir, defaultBridgeFileName));
            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string prefix = Path.EndsInDirectorySeparator(baseDir) ? baseDir : baseDir + Path.DirectorySeparatorChar;
            if (!candidate.StartsWith(prefix, cmp))
            {
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_bridge_path",
                    $"Bridge filename '{defaultBridgeFileName}' resolves outside configured bridge directory."));
            }
            if (HasReparsePointInPath(baseDir, candidate))
            {
                return CommandResult<ParsedImage>.Fail(CommandError.Authorization("symlink_not_allowed",
                    $"Bridge path '{candidate}' or an ancestor directory is a symbolic link or junction."));
            }
            resolvedPath = candidate;
        }

        if (!GitBitstreamSource.IsGitRefPath(resolvedPath) && HasReparsePointInPath(null, resolvedPath))
        {
            return CommandResult<ParsedImage>.Fail(CommandError.Authorization("symlink_not_allowed",
                $"Bridge path '{resolvedPath}' or an ancestor directory is a symbolic link or junction."));
        }

        if (GitBitstreamSource.IsGitRefPath(resolvedPath))
        {
            return VerifyExpectedSha256(
                ImageFormatRegistry.ParseFile(
                    resolvedPath,
                    gitWorkingDirectory: gitWorkingDirectory,
                    restrictGitRootToWorkingDir: restrictGitRootToWorkingDir),
                resolvedPath,
                expectedSha256);
        }

        return VerifyExpectedSha256(
            ImageFormatRegistry.ReadBoundedFile(
                    resolvedPath,
                    ImageFormatRegistry.DefaultMaxDecompressedBytes,
                    "missing_bridge_spec",
                    "bridge_not_found",
                    "bridge_too_large",
                    "bridge_read_failed")
                .Bind(fileBytes => ImageFormatRegistry.ParseBytes(fileBytes, Path.GetFileName(resolvedPath))),
            resolvedPath,
            expectedSha256);
    }

    private static bool HasReparsePointInPath(string? stopAtRoot, string candidate)
    {
        try
        {
            string? cur = Path.GetFullPath(candidate);
            string? normStop = string.IsNullOrEmpty(stopAtRoot) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(stopAtRoot));
            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            while (!string.IsNullOrEmpty(cur))
            {
                try
                {
                    if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                }

                if (normStop is not null && string.Equals(Path.TrimEndingDirectorySeparator(cur), normStop, cmp))
                    break;
                cur = Path.GetDirectoryName(cur);
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }
    }

    private static CommandResult<ParsedImage> VerifyExpectedSha256(
        CommandResult<ParsedImage> result,
        string resolvedPath,
        string? expectedSha256)
    {
        if (result.IsFailure || string.IsNullOrWhiteSpace(expectedSha256))
            return result;

        string trimmed = expectedSha256.Trim();
        byte[] expectedBytes;
        try
        {
            expectedBytes = Convert.FromHexString(trimmed);
        }
        catch (FormatException)
        {
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_expected_sha256",
                $"Expected SHA-256 '{trimmed}' is not valid hexadecimal."));
        }
        if (expectedBytes.Length != 32)
        {
            return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_expected_sha256",
                $"Expected SHA-256 must be 64 hex characters (32 bytes); got {expectedBytes.Length} bytes."));
        }

        byte[] actualBytes = Convert.FromHexString(result.Value!.PayloadSha256);
        return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes)
            ? result
            : CommandResult<ParsedImage>.Fail(CommandError.Validation("bridge_hash_mismatch",
                $"Bridge '{resolvedPath}' SHA-256 {result.Value.PayloadSha256} did not match expected {trimmed}."));
    }
}
