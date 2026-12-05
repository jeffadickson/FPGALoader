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
            string prefix = Path.TrimEndingDirectorySeparator(baseDir) + Path.DirectorySeparatorChar;
            if (!candidate.StartsWith(prefix, cmp))
            {
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("invalid_bridge_path",
                    $"Bridge filename '{defaultBridgeFileName}' resolves outside configured bridge directory."));
            }
            if ((File.Exists(candidate) && (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0) ||
                (Directory.Exists(baseDir) && (new DirectoryInfo(baseDir).Attributes & FileAttributes.ReparsePoint) != 0))
            {
                return CommandResult<ParsedImage>.Fail(CommandError.Authorization("symlink_not_allowed",
                    $"Bridge path '{candidate}' or base directory is a symbolic link or junction."));
            }
            resolvedPath = candidate;
        }

        if (GitBitstreamSource.IsGitRefPath(resolvedPath))
        {
            return ImageFormatRegistry.ParseFile(
                    resolvedPath,
                    gitWorkingDirectory: gitWorkingDirectory,
                    restrictGitRootToWorkingDir: restrictGitRootToWorkingDir)
                .Ensure(
                    img => string.IsNullOrWhiteSpace(expectedSha256)
                           || string.Equals(img.PayloadSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase),
                    img => CommandError.Validation("bridge_hash_mismatch",
                        $"Bridge '{resolvedPath}' SHA-256 {img.PayloadSha256} did not match expected {expectedSha256}."));
        }

        return ImageFormatRegistry.ReadBoundedFile(
                resolvedPath,
                ImageFormatRegistry.DefaultMaxDecompressedBytes,
                "missing_bridge_spec",
                "bridge_not_found",
                "bridge_too_large",
                "bridge_read_failed")
            .Bind(fileBytes => ImageFormatRegistry.ParseBytes(fileBytes, Path.GetFileName(resolvedPath)))
            .Ensure(
                img => string.IsNullOrWhiteSpace(expectedSha256)
                       || string.Equals(img.PayloadSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase),
                img => CommandError.Validation("bridge_hash_mismatch",
                    $"Bridge '{resolvedPath}' SHA-256 {img.PayloadSha256} did not match expected {expectedSha256}."));
    }
}
