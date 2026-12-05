using System.Buffers;
using System.Diagnostics;
using System.Text;
using FpgaLoader.Abstractions.Commands;

namespace FpgaLoader.Formats;

/// <summary>Provenance metadata for a bitstream read directly from a local Git object (read-only).</summary>
public sealed record GitBitstreamProvenance(
    string RepositoryRoot,
    string RequestedRev,
    string ResolvedCommitSha,
    string RepoRelativePath);

/// <summary>Result returned by <see cref="GitBitstreamSource"/> containing raw bytes and commit provenance.</summary>
public sealed record GitBlobResult(
    byte[] RawBytes,
    GitBitstreamProvenance Provenance,
    string SuggestedFileName);

/// <summary>Parsed, sanitized components of a <c>git:&lt;rev&gt;:&lt;path&gt;</c> bitstream specification.</summary>
public sealed record ParsedGitSpec(string Revision, string RepoRelativePath);

/// <summary>
/// Read-only local Git object bitstream resolver (<c>git:&lt;rev&gt;:&lt;path&gt;</c>).
/// Reads blobs strictly from the local Git object database via <c>git cat-file</c> without modifying the
/// working tree, executing checkout filters/hooks, or accessing remote repositories.
/// </summary>
public static class GitBitstreamSource
{
    private const string Prefix = "git:";

    /// <summary>Returns <see langword="true"/> when <paramref name="spec"/> uses the <c>git:&lt;rev&gt;:&lt;path&gt;</c> syntax.</summary>
    public static bool IsGitRefPath(string? spec) =>
        !string.IsNullOrWhiteSpace(spec) && spec.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Validates and splits a <c>git:&lt;rev&gt;:&lt;path&gt;</c> specification while blocking flag injection,
    /// remote URLs, rooted paths, and directory traversal segments.
    /// </summary>
    public static CommandResult<ParsedGitSpec> ParseGitSpec(string spec)
    {
        if (string.IsNullOrWhiteSpace(spec) || !spec.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return CommandResult<ParsedGitSpec>.Fail(CommandError.Validation("invalid_git_spec", "Expected 'git:<rev>:<repo-relative-path>'."));

        foreach (char ch in spec)
        {
            if (char.IsControl(ch))
                return CommandResult<ParsedGitSpec>.Fail(CommandError.Validation("invalid_git_spec", "Git bitstream specification contains control characters."));
        }

        string body = spec[Prefix.Length..];
        int colon = body.IndexOf(':');
        if (colon <= 0 || colon >= body.Length - 1)
        {
            return CommandResult<ParsedGitSpec>.Fail(CommandError.Validation("invalid_git_spec",
                "Expected 'git:<rev>:<repo-relative-path>' with non-empty revision and path."));
        }

        string rev = body[..colon].Trim();
        string relPath = body[(colon + 1)..].Trim();

        if (string.IsNullOrEmpty(rev) || rev.StartsWith('-') || rev.Contains("://", StringComparison.Ordinal) || rev.IndexOfAny([' ', '\t', '\r', '\n', '\\']) >= 0)
        {
            return CommandResult<ParsedGitSpec>.Fail(CommandError.Validation("invalid_git_revision",
                $"Git revision '{rev}' is invalid or disallowed."));
        }

        if (string.IsNullOrEmpty(relPath)
            || relPath.StartsWith('-')
            || relPath.StartsWith('/')
            || relPath.Contains('\\')
            || (relPath.Length >= 2 && relPath[1] == ':')
            || relPath.Contains("://", StringComparison.Ordinal))
        {
            return CommandResult<ParsedGitSpec>.Fail(CommandError.Validation("invalid_git_path",
                $"Git repository path '{relPath}' must be a relative POSIX path without traversal."));
        }

        string[] segments = relPath.Split('/');
        foreach (string seg in segments)
        {
            if (seg.Length == 0 || seg is "." or "..")
            {
                return CommandResult<ParsedGitSpec>.Fail(CommandError.Validation("invalid_git_path",
                    $"Git repository path '{relPath}' contains forbidden segment '{seg}'."));
            }
        }

        return CommandResult<ParsedGitSpec>.Ok(new ParsedGitSpec(rev, relPath));
    }

    /// <summary>Synchronously resolves and reads a local Git blob bounded by <paramref name="maxBytes"/>.</summary>
    public static CommandResult<GitBlobResult> ReadBlob(
        string spec,
        string? workingDirectory = null,
        int maxBytes = ImageFormatRegistry.DefaultMaxDecompressedBytes,
        bool restrictRepoRootToWorkingDirectory = false) =>
        ReadBlobAsync(spec, workingDirectory, maxBytes, restrictRepoRootToWorkingDirectory, CancellationToken.None)
            .GetAwaiter()
            .GetResult();

    /// <summary>Asynchronously resolves and reads a local Git blob bounded by <paramref name="maxBytes"/>.</summary>
    public static async Task<CommandResult<GitBlobResult>> ReadBlobAsync(
        string spec,
        string? workingDirectory = null,
        int maxBytes = ImageFormatRegistry.DefaultMaxDecompressedBytes,
        bool restrictRepoRootToWorkingDirectory = false,
        CancellationToken cancellationToken = default)
    {
        if (maxBytes <= 0)
            return CommandResult<GitBlobResult>.Fail(CommandError.Validation("invalid_limit", "Maximum byte limit must be positive."));

        var parsed = ParseGitSpec(spec);
        if (parsed.IsFailure)
            return CommandResult<GitBlobResult>.Fail(parsed.Error!);

        string workDir = string.IsNullOrWhiteSpace(workingDirectory)
            ? Environment.CurrentDirectory
            : Path.GetFullPath(workingDirectory);
        if (!Directory.Exists(workDir))
        {
            return CommandResult<GitBlobResult>.Fail(CommandError.Validation("git_workdir_missing",
                $"Git working directory '{workDir}' does not exist."));
        }

        var topRes = await RunGitTextAsync(workDir, ["rev-parse", "--show-toplevel"], cancellationToken).ConfigureAwait(false);
        if (topRes.IsFailure)
            return CommandResult<GitBlobResult>.Fail(CommandError.Validation("not_a_git_repository", topRes.Error!.Message));

        string repoRoot = Path.GetFullPath(topRes.Value!.Trim());
        if (restrictRepoRootToWorkingDirectory && !IsSameOrSubPath(workDir, repoRoot))
        {
            return CommandResult<GitBlobResult>.Fail(CommandError.Authorization("git_repo_outside_workspace",
                $"Git repository '{repoRoot}' lies outside allowed workspace '{workDir}'."));
        }

        if (restrictRepoRootToWorkingDirectory)
        {
            var dotGitCheck = ValidateDotGitSafe(repoRoot, workDir);
            if (dotGitCheck.IsFailure)
                return CommandResult<GitBlobResult>.Fail(dotGitCheck.Error!);
        }

        var shaRes = await RunGitTextAsync(
                repoRoot,
                ["rev-parse", "--verify", "--end-of-options", $"{parsed.Value!.Revision}^{{commit}}"],
                cancellationToken)
            .ConfigureAwait(false);
        if (shaRes.IsFailure)
        {
            return CommandResult<GitBlobResult>.Fail(CommandError.Validation("git_revision_not_found",
                $"Could not resolve commit for revision '{parsed.Value.Revision}': {shaRes.Error!.Message}"));
        }

        string commitSha = shaRes.Value!.Trim();
        var treeRes = await RunGitTextAsync(
                repoRoot,
                ["ls-tree", "-z", commitSha, "--", parsed.Value.RepoRelativePath],
                cancellationToken)
            .ConfigureAwait(false);
        if (treeRes.IsFailure || string.IsNullOrEmpty(treeRes.Value))
        {
            return CommandResult<GitBlobResult>.Fail(CommandError.Validation("git_object_not_found",
                $"Git tree entry '{commitSha}:{parsed.Value.RepoRelativePath}' could not be found."));
        }
        // Format: "<mode> <type> <sha>\t<path>\0" -> require regular file mode 100644 or 100755 (reject 120000 symlinks / 160000 gitlinks)
        if (!treeRes.Value.StartsWith("100644 blob ", StringComparison.Ordinal) &&
            !treeRes.Value.StartsWith("100755 blob ", StringComparison.Ordinal))
        {
            return CommandResult<GitBlobResult>.Fail(CommandError.Validation("git_object_not_blob",
                $"Git tree entry '{parsed.Value.RepoRelativePath}' must be a regular file blob (not a symlink or submodule)."));
        }

        string objectSpec = $"{commitSha}:{parsed.Value.RepoRelativePath}";

        var sizeRes = await RunGitTextAsync(
                repoRoot,
                ["cat-file", "-s", "--", objectSpec],
                cancellationToken)
            .ConfigureAwait(false);
        if (sizeRes.IsFailure)
        {
            return CommandResult<GitBlobResult>.Fail(CommandError.Validation("git_object_not_found",
                $"Git object '{objectSpec}' could not be inspected: {sizeRes.Error!.Message}"));
        }

        if (!long.TryParse(sizeRes.Value!.Trim(), out long declaredSize) || declaredSize < 0)
        {
            return CommandResult<GitBlobResult>.Fail(CommandError.Validation("git_object_invalid_size",
                $"Invalid Git object size output '{sizeRes.Value.Trim()}'."));
        }
        if (declaredSize > maxBytes)
        {
            return CommandResult<GitBlobResult>.Fail(CommandError.Validation("image_too_large",
                $"Git object '{objectSpec}' size {declaredSize} exceeds bounded limit {maxBytes} bytes."));
        }

        var typeRes = await RunGitTextAsync(
                repoRoot,
                ["cat-file", "-t", "--", objectSpec],
                cancellationToken)
            .ConfigureAwait(false);
        if (typeRes.IsFailure || !string.Equals(typeRes.Value!.Trim(), "blob", StringComparison.Ordinal))
        {
            return CommandResult<GitBlobResult>.Fail(CommandError.Validation("git_object_not_blob",
                $"Git object '{objectSpec}' must resolve to a blob."));
        }

        var blobRes = await RunGitBytesBoundedAsync(
                repoRoot,
                ["cat-file", "blob", "--", objectSpec],
                maxBytes,
                cancellationToken)
            .ConfigureAwait(false);
        if (blobRes.IsFailure)
            return CommandResult<GitBlobResult>.Fail(blobRes.Error!);

        var provenance = new GitBitstreamProvenance(repoRoot, parsed.Value.Revision, commitSha, parsed.Value.RepoRelativePath);
        string suggestedName = Path.GetFileName(parsed.Value.RepoRelativePath);
        return CommandResult<GitBlobResult>.Ok(new GitBlobResult(blobRes.Value!, provenance, suggestedName));
    }

    private static bool IsSameOrSubPath(string allowedRoot, string candidatePath)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(allowedRoot));
        string cand = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return string.Equals(cand, root, cmp)
            || cand.StartsWith(prefix, cmp);
    }

    private static bool HasAnyReparsePointBetween(string workDir, string targetPath)
    {
        string? cur = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
        string normWork = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workDir));
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        while (!string.IsNullOrEmpty(cur))
        {
            try
            {
                FileAttributes attrs = File.GetAttributes(cur);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Non-existent intermediate path
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }

            if (string.Equals(cur, normWork, cmp))
                break;
            cur = Path.GetDirectoryName(cur);
        }
        return false;
    }

    private static bool TryReadBoundedSmallText(string path, int maxBytes, out string text)
    {
        text = string.Empty;
        try
        {
            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                return false;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] buf = new byte[maxBytes];
            int total = 0;
            while (total < buf.Length)
            {
                int n = fs.Read(buf, total, buf.Length - total);
                if (n == 0) break;
                total += n;
            }
            if (fs.ReadByte() != -1)
                return false;

            text = System.Text.Encoding.UTF8.GetString(buf, 0, total);
            return true;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsReparseOrUnsafeSpecial(string path)
    {
        try
        {
            FileAttributes attrs = File.GetAttributes(path);
            return (attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static CommandResult<Unit> ValidateDotGitSafe(string repoRoot, string workDir)
    {
        if (HasAnyReparsePointBetween(workDir, repoRoot))
        {
            return CommandResult<Unit>.Fail(CommandError.Authorization("git_repo_outside_workspace",
                $"Repository root '{repoRoot}' or ancestor directory is a reparse point / symlink."));
        }

        string dotGit = Path.Combine(repoRoot, ".git");
        string? resolvedGitDir = null;
        if (Directory.Exists(dotGit))
        {
            if (IsReparseOrUnsafeSpecial(dotGit))
            {
                return CommandResult<Unit>.Fail(CommandError.Authorization("git_repo_outside_workspace",
                    $"Repository '.git' directory '{dotGit}' is a reparse point / symlink."));
            }
            resolvedGitDir = dotGit;
        }
        else if (File.Exists(dotGit))
        {
            if (IsReparseOrUnsafeSpecial(dotGit) || !TryReadBoundedSmallText(dotGit, 4096, out string text))
            {
                return CommandResult<Unit>.Fail(CommandError.Authorization("git_repo_outside_workspace",
                    $"Repository '.git' pointer '{dotGit}' is unsafe or unreadable."));
            }
            string trimmed = text.Trim();
            if (trimmed.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
            {
                string rawTarget = trimmed["gitdir:".Length..].Trim();
                string fullTarget = Path.GetFullPath(Path.IsPathRooted(rawTarget) ? rawTarget : Path.Combine(repoRoot, rawTarget));
                if (!IsSameOrSubPath(workDir, fullTarget) || HasAnyReparsePointBetween(workDir, fullTarget))
                {
                    return CommandResult<Unit>.Fail(CommandError.Authorization("git_repo_outside_workspace",
                        $"Git pointer '.git' targets '{fullTarget}' outside allowed workspace '{workDir}'."));
                }
                resolvedGitDir = fullTarget;
            }
        }

        if (resolvedGitDir is not null)
        {
            string objectsDir = Path.Combine(resolvedGitDir, "objects");
            string objectsInfoDir = Path.Combine(objectsDir, "info");
            if (IsReparseOrUnsafeSpecial(objectsDir) || IsReparseOrUnsafeSpecial(objectsInfoDir))
            {
                return CommandResult<Unit>.Fail(CommandError.Authorization("git_repo_outside_workspace",
                    $"Git objects directory inside '{resolvedGitDir}' is a reparse point / symlink."));
            }

            string commonDirFile = Path.Combine(resolvedGitDir, "commondir");
            if (File.Exists(commonDirFile))
            {
                if (!TryReadBoundedSmallText(commonDirFile, 4096, out string commonRaw))
                {
                    return CommandResult<Unit>.Fail(CommandError.Authorization("git_repo_outside_workspace",
                        $"Git 'commondir' at '{commonDirFile}' is unsafe or unreadable."));
                }
                string commonTrimmed = commonRaw.Trim();
                string commonTarget = Path.GetFullPath(Path.IsPathRooted(commonTrimmed) ? commonTrimmed : Path.Combine(resolvedGitDir, commonTrimmed));
                if (!IsSameOrSubPath(workDir, commonTarget) || HasAnyReparsePointBetween(workDir, commonTarget))
                {
                    return CommandResult<Unit>.Fail(CommandError.Authorization("git_repo_outside_workspace",
                        $"Git 'commondir' targets '{commonTarget}' outside allowed workspace '{workDir}'."));
                }
            }

            string alternatesFile = Path.Combine(objectsInfoDir, "alternates");
            if (File.Exists(alternatesFile))
            {
                if (!TryReadBoundedSmallText(alternatesFile, 16384, out string alternatesText))
                {
                    return CommandResult<Unit>.Fail(CommandError.Authorization("git_repo_outside_workspace",
                        $"Git alternates file '{alternatesFile}' is unsafe or unreadable."));
                }
                foreach (string line in alternatesText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (line.StartsWith('#')) continue;
                    string altTarget = Path.GetFullPath(Path.IsPathRooted(line) ? line : Path.Combine(objectsDir, line));
                    if (!IsSameOrSubPath(workDir, altTarget) || HasAnyReparsePointBetween(workDir, altTarget))
                    {
                        return CommandResult<Unit>.Fail(CommandError.Authorization("git_repo_outside_workspace",
                            $"Git alternate object store '{altTarget}' resolves outside allowed workspace '{workDir}'."));
                    }
                }
            }
        }
        return CommandResult<Unit>.Ok(Unit.Value);
    }

    private static ProcessStartInfo CreateGitStartInfo(string workDir, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            CreateNoWindow = true,
        };
        foreach (string envKey in new[]
        {
            "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE",
            "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES",
            "GIT_CONFIG_PARAMETERS", "GIT_CONFIG_COUNT"
        })
        {
            psi.Environment.Remove(envKey);
        }
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GIT_PAGER"] = string.Empty;
        psi.Environment["GCM_INTERACTIVE"] = "never";
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);
        return psi;
    }

    private static readonly TimeSpan DefaultGitTimeout = TimeSpan.FromSeconds(30);

    private static async Task<CommandResult<string>> RunGitTextAsync(
        string workDir,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DefaultGitTimeout);
        CancellationToken linkedCt = timeoutCts.Token;

        try
        {
            using var proc = Process.Start(CreateGitStartInfo(workDir, args));
            if (proc is null)
                return CommandResult<string>.Fail(CommandError.Execution("git_launch_failed", "Failed to start 'git' executable."));

            using var reg = linkedCt.Register(() => TryKill(proc));
            Task<string> outTask = proc.StandardOutput.ReadToEndAsync(linkedCt);
            Task<string> errTask = proc.StandardError.ReadToEndAsync(linkedCt);
            await proc.WaitForExitAsync(linkedCt).ConfigureAwait(false);

            string stdout = await outTask.ConfigureAwait(false);
            string stderr = await errTask.ConfigureAwait(false);
            return proc.ExitCode == 0
                ? CommandResult<string>.Ok(stdout)
                : CommandResult<string>.Fail(CommandError.Validation("git_command_failed",
                    string.IsNullOrWhiteSpace(stderr) ? $"git exited with code {proc.ExitCode}." : stderr.Trim()));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            return CommandResult<string>.Fail(CommandError.Execution("git_timeout", "Git command timed out."));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return CommandResult<string>.Fail(CommandError.Execution("git_unavailable", $"Git CLI failed: {ex.Message}"));
        }
    }

    private static async Task<CommandResult<byte[]>> RunGitBytesBoundedAsync(
        string workDir,
        IReadOnlyList<string> args,
        int maxBytes,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DefaultGitTimeout);
        CancellationToken linkedCt = timeoutCts.Token;

        try
        {
            using var proc = Process.Start(CreateGitStartInfo(workDir, args));
            if (proc is null)
                return CommandResult<byte[]>.Fail(CommandError.Execution("git_launch_failed", "Failed to start 'git' executable."));

            using var reg = linkedCt.Register(() => TryKill(proc));
            Task<string> errTask = proc.StandardError.ReadToEndAsync(linkedCt);

            byte[] buffer = ArrayPool<byte>.Shared.Rent(16384);
            using var ms = new MemoryStream();
            bool exceeded = false;
            try
            {
                int read;
                while ((read = await proc.StandardOutput.BaseStream.ReadAsync(buffer.AsMemory(), linkedCt).ConfigureAwait(false)) > 0)
                {
                    if (ms.Length + read > maxBytes)
                    {
                        exceeded = true;
                        TryKill(proc);
                        break;
                    }
                    ms.Write(buffer, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (exceeded)
            {
                using var killWaitCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await proc.WaitForExitAsync(killWaitCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                try { _ = await errTask.ConfigureAwait(false); }
                catch { /* best effort drain */ }
                return CommandResult<byte[]>.Fail(CommandError.Validation("image_too_large",
                    $"Git object exceeded bounded limit {maxBytes} bytes."));
            }

            await proc.WaitForExitAsync(linkedCt).ConfigureAwait(false);
            string stderr = await errTask.ConfigureAwait(false);
            if (proc.ExitCode != 0)
            {
                return CommandResult<byte[]>.Fail(CommandError.Validation("git_command_failed",
                    string.IsNullOrWhiteSpace(stderr) ? $"git cat-file exited with code {proc.ExitCode}." : stderr.Trim()));
            }

            return CommandResult<byte[]>.Ok(ms.ToArray());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            return CommandResult<byte[]>.Fail(CommandError.Execution("git_timeout", "Git cat-file command timed out."));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return CommandResult<byte[]>.Fail(CommandError.Execution("git_unavailable", $"Git CLI failed: {ex.Message}"));
        }
    }

    private static void TryKill(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Process already exited or cannot be terminated.
        }
    }
}
