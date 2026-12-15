using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SharpCoder.Cli;

/// <summary>
/// Active sensitive paths resolved from startup/CLI/SSH context so <see cref="SshLocalTransferPolicy"/>
/// prevents model-initiated transfers or sync operations from exposing or overwriting them even when
/// they sit inside <see cref="AgentOptions.WorkDirectory"/>.
/// </summary>
internal sealed record SshSensitivePathsContext(
    string? TrustedSshHomePath = null,
    string? EffectiveSharpCoderHomePath = null,
    string? ActiveConfigPath = null,
    string? ActiveDotenvPath = null,
    IReadOnlyList<string>? ExplicitIdentityFiles = null,
    IReadOnlyList<string>? ResolvedIdentityFiles = null,
    IReadOnlyList<string>? KnownHostsPaths = null);

/// <summary>Digest and metadata computed from a verified regular local file.</summary>
internal sealed record SshLocalFileDigest(
    long Length,
    string Sha256Hex,
    string GitBlobSha1Hex,
    short? UnixMode);

/// <summary>
/// CLI-only local filesystem confinement, sensitive-path denylist, non-blocking regular-file
/// inspection, SHA-256 content binding, and verified atomic publication helper shared by
/// <c>ssh_upload</c>, <c>ssh_download</c>, and Git-native <c>/ssh push</c>/<c>/ssh pull</c>.
/// <para>
/// Threat model: aligned with <c>FileTools</c> — protects against prompt injection, path traversal,
/// raw <c>..</c> segments, static symlinks/junctions/reparse points, Windows ADS/device/8.3 aliases,
/// trailing dots/spaces, case/Unicode collisions, Unix FIFOs/devices, sensitive-path exposure, and
/// silent overwrites. Does not claim kernel-level immunity against a hostile concurrent local
/// process racing symlinks on the same filesystem (so transfers and sync are disabled when container
/// <c>--sandbox</c> is active).
/// </para>
/// </summary>
internal static class SshLocalTransferPolicy
{
    public const long MaxTransferBytes = 50L * 1024 * 1024; // 50 MiB

    private static readonly StringComparison PathComparison =
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static readonly HashSet<string> AllowedDotEnvTemplates = new(StringComparer.OrdinalIgnoreCase)
    {
        ".env.example",
        ".env.sample",
        ".env.template",
    };

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "COM¹", "COM²", "COM³",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>
    /// Validates <paramref name="rawLocalPath"/> relative to <paramref name="workDirectory"/> (or
    /// rooted strictly inside it), rejecting raw <c>..</c>, controls, Windows ADS/device/8.3 tricks,
    /// static symlinks/reparse points below canonical root, and sensitive paths.
    /// </summary>
    public static bool TryValidateLocalPath(
        string workDirectory,
        string rawLocalPath,
        SshSensitivePathsContext? sensitiveContext,
        out string fullPath,
        out string relativePosixPath,
        out string? error)
    {
        fullPath = string.Empty;
        relativePosixPath = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(workDirectory))
        {
            error = "Working directory is not configured.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(rawLocalPath))
        {
            error = "Local path cannot be empty.";
            return false;
        }

        if (rawLocalPath.Contains('\0', StringComparison.Ordinal) || TerminalSanitizer.ContainsControlOrBidi(rawLocalPath))
        {
            error = "Local path contains disallowed control or invisible characters.";
            return false;
        }

        // Reject extended/device/UNC prefixes and drive-relative paths upfront.
        if (rawLocalPath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            rawLocalPath.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            rawLocalPath.StartsWith(@"\\", StringComparison.Ordinal) ||
            rawLocalPath.StartsWith("//", StringComparison.Ordinal))
        {
            error = "UNC and device-namespace local paths are not allowed.";
            return false;
        }

        if (rawLocalPath.Length >= 2 &&
            ((rawLocalPath[0] >= 'A' && rawLocalPath[0] <= 'Z') || (rawLocalPath[0] >= 'a' && rawLocalPath[0] <= 'z')) &&
            rawLocalPath[1] == ':' &&
            (rawLocalPath.Length == 2 || (rawLocalPath[2] != '\\' && rawLocalPath[2] != '/')))
        {
            error = "Drive-relative local paths are not allowed.";
            return false;
        }

        string canonicalRoot;
        try
        {
            canonicalRoot = TrimTrailingRootSeparators(Path.GetFullPath(workDirectory));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            error = $"Invalid working directory: {ex.Message}";
            return false;
        }

        // Validate raw segments BEFORE Path.GetFullPath normalization so trailing dots/spaces or '..'
        // cannot be silently stripped by Windows normalization.
        if (ContainsRawTraversalSegment(rawLocalPath))
        {
            error = "Local paths containing '..' traversal segments are not allowed.";
            return false;
        }
        if (!TryValidateRawInputSegments(rawLocalPath, out var rawSegErr))
        {
            error = rawSegErr;
            return false;
        }

        string candidateFull;
        try
        {
            candidateFull = Path.IsPathRooted(rawLocalPath)
                ? TrimTrailingRootSeparators(Path.GetFullPath(rawLocalPath))
                : TrimTrailingRootSeparators(Path.GetFullPath(Path.Combine(canonicalRoot, rawLocalPath)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            error = $"Invalid local path: {ex.Message}";
            return false;
        }

        if (!IsLexicallyWithinRoot(canonicalRoot, candidateFull))
        {
            error = "Local path must stay strictly inside the active working directory.";
            return false;
        }

        var rel = Path.GetRelativePath(canonicalRoot, candidateFull);
        if (rel == "." || string.IsNullOrEmpty(rel))
        {
            error = "Local path must name a file inside the working directory, not the root directory itself.";
            return false;
        }

        var segments = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            error = "Local path must name a file inside the working directory.";
            return false;
        }

        foreach (var seg in segments)
        {
            if (!TryValidateSegmentSafety(seg, out var segErr))
            {
                error = segErr;
                return false;
            }
        }

        // Check every existing segment below canonicalRoot for ReparsePoint (blocks ALL in-root & escaping links).
        var current = canonicalRoot;
        foreach (var seg in segments)
        {
            current = Path.Combine(current, seg);
            try
            {
                var attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    error = $"Refusing symlink or reparse point in local path ('{TerminalSanitizer.SanitizeSingleLine(seg, 64)}').";
                    return false;
                }
            }
            catch (FileNotFoundException)
            {
                break;
            }
            catch (DirectoryNotFoundException)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                error = $"Unable to inspect local path '{TerminalSanitizer.SanitizeSingleLine(seg, 64)}': {ex.Message}";
                return false;
            }
        }

        // Verify Windows 8.3 short-name aliases against actual directory entries when existing on Windows.
        if (OperatingSystem.IsWindows() && HasSuspiciousShortNameCollision(canonicalRoot, segments))
        {
            error = "Refusing Windows 8.3 short-name alias in local path.";
            return false;
        }

        if (IsSensitiveRelativeSegments(segments, out var sensitiveReason) ||
            IsOverlappingConfiguredSensitivePath(canonicalRoot, candidateFull, sensitiveContext, out sensitiveReason))
        {
            error = sensitiveReason;
            return false;
        }

        fullPath = candidateFull;
        relativePosixPath = string.Join('/', segments);
        return true;
    }

    /// <summary>
    /// Validates a canonical POSIX relative path (used by Git sync manifests) without allowing
    /// Windows drive letters, backslashes, traversal, reserved names, or sensitive paths.
    /// </summary>
    public static bool TryValidateCanonicalRelativePosixPath(
        string workDirectory,
        string posixRelativePath,
        SshSensitivePathsContext? sensitiveContext,
        out string fullPath,
        out string normalizedPosixPath,
        out string? error)
    {
        fullPath = string.Empty;
        normalizedPosixPath = string.Empty;
        error = null;

        if (string.IsNullOrEmpty(posixRelativePath))
        {
            error = "Relative path cannot be empty.";
            return false;
        }
        if (posixRelativePath.Contains('\0', StringComparison.Ordinal) ||
            TerminalSanitizer.ContainsControlOrBidi(posixRelativePath))
        {
            error = "Path contains disallowed control or invisible characters.";
            return false;
        }
        if (posixRelativePath.StartsWith('/') || posixRelativePath.Contains('\\', StringComparison.Ordinal))
        {
            error = "Path must be a canonical relative POSIX path.";
            return false;
        }
        if (posixRelativePath.Length >= 2 &&
            ((posixRelativePath[0] >= 'A' && posixRelativePath[0] <= 'Z') || (posixRelativePath[0] >= 'a' && posixRelativePath[0] <= 'z')) &&
            posixRelativePath[1] == ':')
        {
            error = "Path must not start with a drive letter.";
            return false;
        }

        var parts = posixRelativePath.Split('/');
        foreach (var part in parts)
        {
            if (part.Length == 0 || part is "." or "..")
            {
                error = $"Invalid relative path segment in '{TerminalSanitizer.SanitizeSingleLine(posixRelativePath, 120)}'.";
                return false;
            }
            if (!TryValidateSegmentSafety(part, out var segErr))
            {
                error = segErr;
                return false;
            }
        }

        return TryValidateLocalPath(workDirectory, posixRelativePath.Replace('/', Path.DirectorySeparatorChar), sensitiveContext, out fullPath, out normalizedPosixPath, out error);
    }

    /// <summary>True when the validated relative POSIX path targets workspace instructions auto-loaded by SharpCoder.</summary>
    public static bool IsWorkspaceInstructionPath(string relativePosixPath)
    {
        if (string.IsNullOrEmpty(relativePosixPath))
            return false;
        var norm = relativePosixPath.Normalize(NormalizationForm.FormC);
        return string.Equals(norm, "AGENTS.md", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(norm, ".github/copilot-instructions.md", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the validated relative POSIX path targets a high-impact Git sync policy file.</summary>
    public static bool IsGitPolicyPath(string relativePosixPath)
    {
        if (string.IsNullOrEmpty(relativePosixPath))
            return false;
        var norm = relativePosixPath.Normalize(NormalizationForm.FormC);
        return string.Equals(norm, ".gitignore", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(norm, ".gitattributes", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Opens an existing local file via <see cref="SessionFileBoundary.TryOpenRegularFileNoFollow"/>,
    /// checks the byte ceiling, and computes SHA-256 + Git blob SHA-1 in one streaming pass.
    /// </summary>
    public static async Task<(SshLocalFileDigest? Digest, bool IsMissing, string? Error)> InspectRegularFileAsync(
        string fullPath,
        long maxBytes,
        CancellationToken ct)
    {
        if (!SessionFileBoundary.TryOpenRegularFileNoFollow(fullPath, out var stream, out var isMissing, out var refusal) || stream is null)
            return (null, isMissing, refusal);

        await using (stream)
        {
            var len = stream.Length;
            if (len > maxBytes)
                return (null, false, $"Local file size ({len:n0} bytes) exceeds the {maxBytes:n0} byte transfer limit.");

            short? unixMode = null;
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    var mode = File.GetUnixFileMode(fullPath);
                    unixMode = (mode & UnixFileMode.UserExecute) != 0 ? (short)0x1ED /* 0755 */ : (short)0x1A4 /* 0644 */;
                }
                catch
                {
                    unixMode = null;
                }
            }

            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var gitSha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            var headerBytes = Encoding.ASCII.GetBytes($"blob {len.ToString(CultureInfo.InvariantCulture)}\0");
            gitSha1.AppendData(headerBytes);

            var buf = new byte[65_536];
            long totalRead = 0;
            while (true)
            {
                var n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                if (n == 0)
                    break;
                totalRead += n;
                if (totalRead > maxBytes)
                    return (null, false, $"Local file grew past the {maxBytes:n0} byte transfer limit while reading.");
                sha256.AppendData(buf.AsSpan(0, n));
                gitSha1.AppendData(buf.AsSpan(0, n));
            }

            var sha256Hex = Convert.ToHexStringLower(sha256.GetHashAndReset());
            var gitSha1Hex = Convert.ToHexStringLower(gitSha1.GetHashAndReset());
            return (new SshLocalFileDigest(totalRead, sha256Hex, gitSha1Hex, unixMode), false, null);
        }
    }

    /// <summary>
    /// Copies a verified local source file into a private exclusive temporary file while confirming
    /// its length and SHA-256 hash match the exact approved values so only the approved bytes leave the host.
    /// </summary>
    public static async Task<(bool Ok, string? Error)> CopyVerifiedToPrivateSnapshotAsync(
        string sourceFullPath,
        string snapshotTempPath,
        long expectedLength,
        string expectedSha256Hex,
        long maxBytes,
        CancellationToken ct)
    {
        if (!SessionFileBoundary.TryOpenRegularFileNoFollow(sourceFullPath, out var source, out _, out var refusal) || source is null)
            return (false, refusal ?? "Cannot open source file safely.");

        var created = false;
        var verified = false;
        try
        {
            await using (source)
            await using (var dest = CreatePrivateNewFileStream(snapshotTempPath))
            {
                created = true;
                using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buf = new byte[65_536];
                long total = 0;
                while (true)
                {
                    var n = await source.ReadAsync(buf, ct).ConfigureAwait(false);
                    if (n == 0)
                        break;
                    total += n;
                    if (total > maxBytes || total > expectedLength)
                        return (false, "Local file grew after approval; refusing upload.");
                    sha256.AppendData(buf.AsSpan(0, n));
                    await dest.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                }

                await dest.FlushAsync(ct).ConfigureAwait(false);

                if (total != expectedLength)
                    return (false, "Local file size changed after approval; refusing upload.");

                var actualHex = Convert.ToHexStringLower(sha256.GetHashAndReset());
                if (!string.Equals(actualHex, expectedSha256Hex, StringComparison.OrdinalIgnoreCase))
                    return (false, "Local file contents changed after approval; refusing upload.");
            }

            verified = true;
            return (true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, $"Failed staging local snapshot: {TerminalSanitizer.SanitizeSingleLine(ex.Message, 200)}");
        }
        finally
        {
            if (created && !verified)
            {
                try { File.Delete(snapshotTempPath); } catch { }
            }
        }
    }

    /// <summary>
    /// Creates a brand-new exclusive file with owner-only permissions (<c>0600</c> on Unix,
    /// user-only ACL on Windows) BEFORE any payload bytes are written.
    /// </summary>
    public static FileStream CreatePrivateNewFileStream(string tempPath)
    {
        if (OperatingSystem.IsWindows())
        {
            var security = new FileSecurity();
            var userSid = WindowsIdentity.GetCurrent().User;
            if (userSid is not null)
            {
                security.SetOwner(userSid);
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.SetAccessRule(new FileSystemAccessRule(
                    userSid,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));
            }

            return new FileInfo(tempPath).Create(
                FileMode.CreateNew,
                FileSystemRights.Write | FileSystemRights.Read | FileSystemRights.Delete,
                FileShare.None,
                bufferSize: 65_536,
                FileOptions.None,
                security);
        }

        var opts = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 65_536,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        return new FileStream(tempPath, opts);
    }

    /// <summary>
    /// Atomically publishes <paramref name="tempPath"/> to <paramref name="destPath"/> without replacing
    /// an existing target (zero overwrite or cross-filesystem copy fallback). Separates publish success
    /// from post-link temp-unlink warnings so an already-live file is never reported as failed.
    /// </summary>
    public static bool PublishNoReplace(
        string tempPath,
        string destPath,
        out string? error,
        out string? cleanupWarning)
    {
        error = null;
        cleanupWarning = null;

        if (OperatingSystem.IsLinux())
        {
            const int AT_FDCWD = -100;
            const uint RENAME_NOREPLACE = 1;
            var usedRenameAt2 = false;
            try
            {
                usedRenameAt2 = true;
                if (LinuxRenameAt2(AT_FDCWD, tempPath, AT_FDCWD, destPath, RENAME_NOREPLACE) == 0)
                    return true;
            }
            catch (EntryPointNotFoundException)
            {
                usedRenameAt2 = false;
            }

            if (usedRenameAt2)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno is 17 /* EEXIST */)
                {
                    error = "Destination file already exists (no-replace refused overwrite).";
                    return false;
                }
                if (errno is not (38 /* ENOSYS */ or 22 /* EINVAL */))
                {
                    error = errno == 18 /* EXDEV */
                        ? "Staging file and destination must reside on the same filesystem."
                        : $"Atomic no-replace publish failed (errno {errno}).";
                    return false;
                }
            }

            // Fallback ONLY when kernel/libc/fs lacks renameat2(RENAME_NOREPLACE): hard-link no-replace + unlink.
            if (PosixLink(tempPath, destPath) != 0)
            {
                var linkErr = Marshal.GetLastPInvokeError();
                error = linkErr == 17
                    ? "Destination file already exists (no-replace refused overwrite)."
                    : $"Atomic link publish failed (errno {linkErr}).";
                return false;
            }

            if (PosixUnlink(tempPath) != 0)
            {
                var unlinkErr = Marshal.GetLastPInvokeError();
                cleanupWarning = $"Published file, but removing staging file failed (errno {unlinkErr}).";
            }
            return true;
        }

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
        {
            if (PosixLink(tempPath, destPath) != 0)
            {
                var linkErr = Marshal.GetLastPInvokeError();
                error = linkErr == 17
                    ? "Destination file already exists (no-replace refused overwrite)."
                    : $"Atomic no-replace publish failed (errno {linkErr}).";
                return false;
            }

            if (PosixUnlink(tempPath) != 0)
            {
                var unlinkErr = Marshal.GetLastPInvokeError();
                cleanupWarning = $"Published file, but removing staging file failed (errno {unlinkErr}).";
            }
            return true;
        }

        if (OperatingSystem.IsWindows())
        {
            if (MoveFileExW(tempPath, destPath, 0))
                return true;

            var winErr = Marshal.GetLastPInvokeError();
            error = winErr switch
            {
                80 /* ERROR_FILE_EXISTS */ or 183 /* ERROR_ALREADY_EXISTS */ =>
                    "Destination file already exists (no-replace refused overwrite).",
                32 /* ERROR_SHARING_VIOLATION */ or 33 /* ERROR_LOCK_VIOLATION */ =>
                    "Destination file is locked by another process.",
                _ => $"Atomic no-replace publish failed (Win32 error {winErr}).",
            };
            return false;
        }

        error = "Atomic no-replace publication is not supported on this platform.";
        return false;
    }

    /// <summary>
    /// Creates a brand-new exclusive private directory (<c>0700</c> on Unix, user-only ACL on Windows)
    /// and fails atomically if the directory already exists.
    /// </summary>
    public static bool TryCreatePrivateNewDirectory(string dirPath, out string? error)
    {
        error = null;
        try
        {
            var full = Path.GetFullPath(dirPath);
            if (!OperatingSystem.IsWindows())
            {
                if (PosixMkdir(full, 0x1C0 /* 0700 */) != 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    error = errno == 17
                        ? $"Directory '{Path.GetFileName(full)}' already exists."
                        : $"Failed creating private directory (errno {errno}).";
                    return false;
                }
                return true;
            }

            if (Path.Exists(full))
            {
                error = $"Directory '{Path.GetFileName(full)}' already exists.";
                return false;
            }

            var security = new DirectorySecurity();
            var userSid = WindowsIdentity.GetCurrent().User;
            if (userSid is not null)
            {
                security.SetOwner(userSid);
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.SetAccessRule(new FileSystemAccessRule(
                    userSid,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }
            FileSystemAclExtensions.CreateDirectory(security, full);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            error = $"Failed creating private directory: {TerminalSanitizer.SanitizeSingleLine(ex.Message, 200)}";
            return false;
        }
    }

    /// <summary>
    /// Re-verifies containment, zero reparse points, regular-file type, and exact SHA-256 content
    /// digest of <paramref name="destPath"/> (closing verification handles first), checks
    /// <paramref name="isStillAdmitted"/>, and replaces <paramref name="destPath"/> with <paramref name="tempPath"/>.
    /// </summary>
    public static async Task<(bool Ok, string? Error)> PublishReplaceVerifiedAsync(
        string workDirectory,
        string rawLocalPath,
        string tempPath,
        string destPath,
        SshSensitivePathsContext? sensitiveContext,
        string expectedExistingSha256Hex,
        long maxBytes,
        CancellationToken ct,
        Func<string?>? preMoveAdmitCheck = null)
    {
        if (!TryValidateLocalPath(workDirectory, rawLocalPath, sensitiveContext, out var validatedFull, out _, out var pathErr) ||
            !string.Equals(validatedFull, destPath, PathComparison))
        {
            return (false, pathErr ?? "Destination path failed revalidation before replace.");
        }

        var (digest, isMissing, inspectErr) = await InspectRegularFileAsync(destPath, maxBytes, ct).ConfigureAwait(false);
        if (isMissing)
            return (false, "Approved overwrite target disappeared before commit; refusing to create a new file.");
        if (digest is null)
            return (false, inspectErr ?? "Unable to re-verify destination file before overwrite.");

        if (!string.Equals(digest.Sha256Hex, expectedExistingSha256Hex, StringComparison.OrdinalIgnoreCase))
            return (false, "Local destination file changed after approval; refusing overwrite — re-request approval.");

        if (preMoveAdmitCheck is not null && preMoveAdmitCheck() is { } admitErr)
            return (false, admitErr);

        try
        {
            File.Move(tempPath, destPath, overwrite: true);
            return (true, null);
        }
        catch (IOException ex) when (OperatingSystem.IsWindows() &&
                                     (ex.HResult == unchecked((int)0x80070020) || ex.HResult == unchecked((int)0x80070021)))
        {
            return (false, "Local destination file is locked by another process (sharing violation).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, $"Failed replacing local file: {TerminalSanitizer.SanitizeSingleLine(ex.Message, 200)}");
        }
    }

    private static bool TryValidateRawInputSegments(string rawPath, out string? error)
    {
        error = null;
        var parts = rawPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawSeg in parts)
        {
            // Skip Windows drive root prefix like "C:"
            if (rawSeg.Length == 2 && rawSeg[1] == ':' &&
                ((rawSeg[0] >= 'A' && rawSeg[0] <= 'Z') || (rawSeg[0] >= 'a' && rawSeg[0] <= 'z')))
            {
                continue;
            }
            if (!TryValidateSegmentSafety(rawSeg, out error))
                return false;
        }
        return true;
    }

    private static bool TryValidateSegmentSafety(string seg, out string? error)
    {
        error = null;
        if (seg is "." or "..")
        {
            error = "Traversal segments are not allowed.";
            return false;
        }
        if (seg.Contains(':', StringComparison.Ordinal))
        {
            error = "Colons and Windows alternate data streams are not allowed in local path segments.";
            return false;
        }
        if (seg[^1] is ' ' or '.')
        {
            error = $"Local path segment '{TerminalSanitizer.SanitizeSingleLine(seg, 64)}' must not end with a space or dot.";
            return false;
        }
        var dotIdx = seg.IndexOf('.');
        var stem = dotIdx >= 0 ? seg[..dotIdx] : seg;
        if (WindowsReservedNames.Contains(stem))
        {
            error = $"Reserved device name '{TerminalSanitizer.SanitizeSingleLine(seg, 64)}' is not allowed.";
            return false;
        }
        return true;
    }

    private static bool HasSuspiciousShortNameCollision(string canonicalRoot, string[] segments)
    {
        var current = canonicalRoot;
        foreach (var seg in segments)
        {
            if (seg.Contains('~', StringComparison.Ordinal))
            {
                try
                {
                    if (Directory.Exists(current))
                    {
                        var actual = Directory.EnumerateFileSystemEntries(current, seg)
                            .Select(Path.GetFileName)
                            .FirstOrDefault();
                        if (actual is not null && !string.Equals(actual, seg, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
                catch
                {
                    return true;
                }
            }
            current = Path.Combine(current, seg);
        }
        return false;
    }

    private static bool IsSensitiveRelativeSegments(string[] segments, out string? reason)
    {
        reason = null;
        var first = segments[0];
        if (string.Equals(first, ".git", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Refusing access to .git metadata directory.";
            return true;
        }
        if (string.Equals(first, ".gitmodules", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Refusing access to .gitmodules.";
            return true;
        }
        if (string.Equals(first, ".ssh", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Refusing access to .ssh directory.";
            return true;
        }
        foreach (var seg in segments)
        {
            if (string.Equals(seg, ".git", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(seg, ".ssh", StringComparison.OrdinalIgnoreCase))
            {
                reason = $"Refusing access to sensitive directory '{seg}'.";
                return true;
            }
            if ((string.Equals(seg, ".env", StringComparison.OrdinalIgnoreCase) ||
                 seg.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)) &&
                !AllowedDotEnvTemplates.Contains(seg))
            {
                reason = $"Refusing access to dotenv secret file '{TerminalSanitizer.SanitizeSingleLine(seg, 64)}'.";
                return true;
            }
        }
        return false;
    }

    private static bool IsOverlappingConfiguredSensitivePath(
        string canonicalRoot,
        string candidateFull,
        SshSensitivePathsContext? ctx,
        out string? reason)
    {
        reason = null;
        if (ctx is null)
            return false;

        if (OverlapsProtectedPath(candidateFull, ctx.TrustedSshHomePath, isDirectory: true))
        {
            reason = "Refusing access inside the trusted SharpCoder home directory.";
            return true;
        }
        if (OverlapsProtectedPath(candidateFull, ctx.EffectiveSharpCoderHomePath, isDirectory: true))
        {
            reason = "Refusing access inside the effective SharpCoder home directory.";
            return true;
        }
        if (OverlapsProtectedPath(candidateFull, ctx.ActiveConfigPath, isDirectory: false))
        {
            reason = "Refusing access to the active SharpCoder config.yaml file.";
            return true;
        }
        if (OverlapsProtectedPath(candidateFull, ctx.ActiveDotenvPath, isDirectory: false))
        {
            reason = "Refusing access to the active --env dotenv file.";
            return true;
        }
        if (ctx.ExplicitIdentityFiles is not null)
        {
            foreach (var key in ctx.ExplicitIdentityFiles)
            {
                if (OverlapsProtectedPath(candidateFull, key, isDirectory: false))
                {
                    reason = "Refusing access to an explicit SSH identity key.";
                    return true;
                }
            }
        }
        if (ctx.ResolvedIdentityFiles is not null)
        {
            foreach (var key in ctx.ResolvedIdentityFiles)
            {
                if (OverlapsProtectedPath(candidateFull, key, isDirectory: false) ||
                    OverlapsProtectedPath(candidateFull, key + ".pub", isDirectory: false))
                {
                    reason = "Refusing access to a configured SSH identity key.";
                    return true;
                }
            }
        }
        if (ctx.KnownHostsPaths is not null)
        {
            foreach (var kh in ctx.KnownHostsPaths)
            {
                if (OverlapsProtectedPath(candidateFull, kh, isDirectory: false))
                {
                    reason = "Refusing access to a configured known_hosts file.";
                    return true;
                }
            }
        }

        _ = canonicalRoot;
        return false;
    }

    private static bool OverlapsProtectedPath(string candidateFull, string? protectedPath, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(protectedPath))
            return false;
        string fullProtected;
        try
        {
            fullProtected = TrimTrailingRootSeparators(Path.GetFullPath(EnvFile.ResolvePath(protectedPath.Trim())));
        }
        catch
        {
            return false;
        }

        var candidateNorm = candidateFull.Normalize(NormalizationForm.FormC);
        if (MatchesSingleProtectedPath(candidateNorm, fullProtected, isDirectory))
            return true;

        // Also resolve symlink/reparse targets of configured protected paths (and their ancestor dirs)
        // so transferring an ordinary in-workspace referent cannot exfiltrate or overwrite a protected file!
        var resolvedTarget = ResolveSymlinkTargetBestEffort(fullProtected, isDirectory);
        if (resolvedTarget is not null &&
            MatchesSingleProtectedPath(candidateNorm, resolvedTarget, isDirectory))
        {
            return true;
        }

        return false;
    }

    private static bool MatchesSingleProtectedPath(string candidateNorm, string protectedPath, bool isDirectory)
    {
        var protNorm = protectedPath.Normalize(NormalizationForm.FormC);
        if (string.Equals(candidateNorm, protNorm, PathComparison))
            return true;

        return isDirectory && IsLexicallyWithinRoot(protNorm, candidateNorm);
    }

    private static string? ResolveSymlinkTargetBestEffort(string fullPath, bool isDirectory)
    {
        try
        {
            if (isDirectory && Directory.Exists(fullPath))
            {
                var resolved = new DirectoryInfo(fullPath).ResolveLinkTarget(returnFinalTarget: true);
                if (resolved is not null)
                    return TrimTrailingRootSeparators(Path.GetFullPath(resolved.FullName));
            }
            else if (!isDirectory && File.Exists(fullPath))
            {
                var resolved = new FileInfo(fullPath).ResolveLinkTarget(returnFinalTarget: true);
                if (resolved is not null)
                    return TrimTrailingRootSeparators(Path.GetFullPath(resolved.FullName));
            }

            // Walk ancestor segments in case a parent directory of the configured path is a symlink.
            var parent = Path.GetDirectoryName(fullPath);
            var leaf = Path.GetFileName(fullPath);
            if (!string.IsNullOrEmpty(parent) && !string.IsNullOrEmpty(leaf))
            {
                var resolvedParent = ResolveDirectoryChainTargetBestEffort(parent);
                if (resolvedParent is not null)
                    return TrimTrailingRootSeparators(Path.GetFullPath(Path.Combine(resolvedParent, leaf)));
            }
        }
        catch
        {
        }
        return null;
    }

    private static string? ResolveDirectoryChainTargetBestEffort(string dirPath)
    {
        var current = TrimTrailingRootSeparators(Path.GetFullPath(dirPath));
        var suffix = new Stack<string>();
        while (true)
        {
            if (Directory.Exists(current))
            {
                try
                {
                    var target = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true);
                    var baseDir = target is not null
                        ? TrimTrailingRootSeparators(Path.GetFullPath(target.FullName))
                        : current;
                    while (suffix.Count > 0)
                        baseDir = Path.Combine(baseDir, suffix.Pop());
                    return baseDir;
                }
                catch
                {
                    return null;
                }
            }
            var parent = Path.GetDirectoryName(current);
            var name = Path.GetFileName(current);
            if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(name) || parent == current)
                return null;
            suffix.Push(name);
            current = parent;
        }
    }

    private static bool ContainsRawTraversalSegment(string rawPath)
    {
        var parts = rawPath.Split(['/', '\\']);
        foreach (var part in parts)
        {
            if (part == "..")
                return true;
        }
        return false;
    }

    private static bool IsLexicallyWithinRoot(string canonicalRoot, string candidateFull)
    {
        if (string.Equals(candidateFull, canonicalRoot, PathComparison))
            return true;
        var rootPrefix = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
            ? canonicalRoot
            : canonicalRoot + Path.DirectorySeparatorChar;
        return candidateFull.StartsWith(rootPrefix, PathComparison);
    }

    private static string TrimTrailingRootSeparators(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.Equals(fullPath, root, PathComparison))
            return fullPath;
        return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int LinuxRenameAt2(int olddirfd, string oldpath, int newdirfd, string newpath, uint flags);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int PosixLink(string oldpath, string newpath);

    [DllImport("libc", EntryPoint = "unlink", SetLastError = true)]
    private static extern int PosixUnlink(string pathname);

    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    private static extern int PosixMkdir(string pathname, uint mode);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool MoveFileExW(string lpExistingFileName, string lpNewFileName, uint dwFlags);
}
