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
        string? expectedSha256 = null)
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
            resolvedPath = Path.Combine(dir, defaultBridgeFileName);
        }

        var parsed = ImageFormatRegistry.ParseFile(resolvedPath);
        if (parsed.IsFailure)
            return parsed;

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            byte[] fileBytes = File.ReadAllBytes(resolvedPath);
            string actual = Convert.ToHexStringLower(SHA256.HashData(fileBytes));
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return CommandResult<ParsedImage>.Fail(CommandError.Validation("bridge_hash_mismatch",
                    $"Bridge '{resolvedPath}' SHA-256 {actual} did not match expected {expectedSha256}."));
            }
        }

        return parsed;
    }
}
