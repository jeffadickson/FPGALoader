using System.Security.Cryptography;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Formats;
using FpgaLoader.Memory;
using Unit = FpgaLoader.Abstractions.Commands.Unit;

namespace FpgaLoader.Commands;

/// <summary>Applies workspace rules and parses programming inputs.</summary>
internal sealed class ProgrammerFiles(string? workspaceRoot)
{
    internal CommandResult<string> ResolveSafeLocalPath(string rawPath, string domain, bool allowGitRef = false)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return CommandResult<string>.Fail(CommandError.Validation($"missing_{domain}_path", $"A {domain} path must be provided."));

        if (GitBitstreamSource.IsGitRefPath(rawPath))
        {
            return allowGitRef
                ? CommandResult<string>.Ok(rawPath)
                : CommandResult<string>.Fail(CommandError.Validation($"invalid_{domain}_path", $"Git ref syntax is not allowed for {domain} path '{rawPath}'."));
        }

        string candidate;
        try
        {
            candidate = workspaceRoot is not null && !Path.IsPathRooted(rawPath)
                ? Path.GetFullPath(Path.Combine(workspaceRoot, rawPath))
                : Path.GetFullPath(rawPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return CommandResult<string>.Fail(CommandError.Validation($"invalid_{domain}_path", $"Invalid {domain} path '{rawPath}': {ex.Message}"));
        }

        if (workspaceRoot is not null)
        {
            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string normRoot = Path.TrimEndingDirectorySeparator(workspaceRoot);
            string rootPrefix = Path.EndsInDirectorySeparator(normRoot) ? normRoot : normRoot + Path.DirectorySeparatorChar;
            if (!string.Equals(candidate, normRoot, cmp) && !candidate.StartsWith(rootPrefix, cmp))
            {
                return CommandResult<string>.Fail(CommandError.Authorization("path_outside_workspace",
                    $"Path '{rawPath}' resolves outside permitted workspace root '{workspaceRoot}'."));
            }

            if (HasReparsePoint(candidate, workspaceRoot))
            {
                return CommandResult<string>.Fail(CommandError.Authorization("symlink_not_allowed",
                    $"Symbolic link or junction detected in path '{rawPath}'."));
            }
        }

        return CommandResult<string>.Ok(candidate);
    }

    internal static bool HasReparsePoint(string fullPath, string stopAtRoot)
    {
        try
        {
            string? current = fullPath;
            string normStop = Path.TrimEndingDirectorySeparator(stopAtRoot);
            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            while (!string.IsNullOrEmpty(current))
            {
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
                catch (FileNotFoundException)
                {
                }
                catch (DirectoryNotFoundException)
                {
                }

                if (string.Equals(Path.TrimEndingDirectorySeparator(current), normStop, cmp))
                    break;
                current = Path.GetDirectoryName(current);
            }
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        return false;
    }

    internal Task<CommandResult<ParsedImage>> ParseImageAsync(string path, string? fileType, CancellationToken ct) =>
        ResolveSafeLocalPath(path, "image", allowGitRef: true).BindAsync(safePath =>
            ImageFormatRegistry.ParseFileAsync(
                safePath,
                fileType,
                ImageFormatRegistry.DefaultMaxDecompressedBytes,
                workspaceRoot,
                restrictGitRootToWorkingDir: workspaceRoot is not null,
                cancellationToken: ct));

    internal static CommandResult<Unit> VerifyExpectedSha256(string actualLowerHex, string? expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256))
            return CommandResult<Unit>.Ok(Unit.Value);

        string trimmed = expectedSha256.Trim();
        byte[] expectedBytes;
        byte[] actualBytes;
        try
        {
            expectedBytes = Convert.FromHexString(trimmed);
            actualBytes = Convert.FromHexString(actualLowerHex);
        }
        catch (FormatException)
        {
            return CommandResult<Unit>.Fail(CommandError.Validation("invalid_expected_sha256",
                "Expected SHA-256 must be a valid 64-character hexadecimal string."));
        }

        if (expectedBytes.Length != 32)
        {
            return CommandResult<Unit>.Fail(CommandError.Validation("invalid_expected_sha256",
                $"Expected SHA-256 must be 64 hex characters (got {trimmed.Length})."));
        }

        if (!CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
        {
            return CommandResult<Unit>.Fail(CommandError.Validation("sha256_mismatch",
                $"Image SHA-256 {actualLowerHex} did not match expected {trimmed.ToLowerInvariant()}."));
        }

        return CommandResult<Unit>.Ok(Unit.Value);
    }

    internal CommandResult<ReadOnlyMemory<byte>?> ParseBridge(string? path, string? defaultName) =>
        BridgeBitstreamStore.ResolveAndParse(path, defaultName, gitWorkingDirectory: workspaceRoot,
            restrictGitRootToWorkingDir: workspaceRoot is not null)
            .Bind(img => img.TryToContiguousBytes(out byte[] bytes, out CommandError? error)
                ? CommandResult<ReadOnlyMemory<byte>?>.Ok(bytes)
                : CommandResult<ReadOnlyMemory<byte>?>.Fail(error!));

    internal Task<CommandResult<ImageInspectResponse>> InspectImageAsync(ImageInspectRequest req, CancellationToken ct) =>
        ParseImageAsync(req.ImagePath, req.FileType, ct).MapAsync(img =>
            new ImageInspectResponse(img.Format, img.TargetPartHint, img.ExpectedIdCode, img.TotalBytes,
                img.Segments.Count, img.PayloadSha256, img.Checksum16, img.Metadata));
}
