using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SharpCoder.Cli;

/// <summary>Verifies and persists trusted SSH server host keys.</summary>
internal interface IKnownHostsStore
{
    bool CanSave { get; }
    string StoreFilePath { get; }

    KnownHostsCheckResult Check(
        SshResolvedConfig config,
        string presentedKeyAlgorithm,
        ReadOnlySpan<byte> publicKeyBlob,
        SshPinnedHostKey? sessionPin = null);

    KnownHostsCheckResult RevalidateForConnection(
        SshResolvedConfig config,
        SshPinnedHostKey candidatePin);

    Task<KnownHostsCheckResult> TrustAndSaveAsync(
        SshResolvedConfig config,
        string presentedKeyAlgorithm,
        byte[] publicKeyBlob,
        CancellationToken ct = default);
}

/// <summary>
/// Reads OpenSSH system/user <c>known_hosts</c> files strictly read-only, while reading and
/// atomically persisting SharpCoder TOFU pins to app-owned <c>&lt;home&gt;/ssh_known_hosts</c>.
/// Note: the app lock serializes cooperating SharpCoder processes; external <c>ssh</c> /
/// <c>ssh-keygen</c> processes editing OpenSSH files are not serialized by this lock.
/// </summary>
internal sealed class AppOwnedKnownHostsStore : IKnownHostsStore
{
    public const string StoreFileName = "ssh_known_hosts";
    public const string LockFileName = "ssh_known_hosts.lock";
    private const int MaxFileBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan LockAcquireTimeout = TimeSpan.FromSeconds(3);

    private readonly string _trustedHomePath;
    private readonly IReadOnlyList<string> _systemKnownHostsPaths;

    public AppOwnedKnownHostsStore(
        string trustedHomePath,
        bool canSave = true,
        IReadOnlyList<string>? systemKnownHostsPaths = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trustedHomePath);
        _trustedHomePath = Path.GetFullPath(trustedHomePath);
        CanSave = canSave;
        _systemKnownHostsPaths = systemKnownHostsPaths ?? GetDefaultSystemKnownHostsPaths();
    }

    public bool CanSave { get; }
    public string StoreFilePath => Path.Combine(_trustedHomePath, StoreFileName);

    public KnownHostsCheckResult Check(
        SshResolvedConfig config,
        string presentedKeyAlgorithm,
        ReadOnlySpan<byte> publicKeyBlob,
        SshPinnedHostKey? sessionPin = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (!TryExtractKeyType(publicKeyBlob, out var keyType) ||
            keyType.EndsWith("-cert-v01@openssh.com", StringComparison.OrdinalIgnoreCase) ||
            presentedKeyAlgorithm.EndsWith("-cert-v01@openssh.com", StringComparison.OrdinalIgnoreCase))
        {
            return new KnownHostsCheckResult(
                KnownHostsOutcome.Unsupported,
                Diagnostic: "Unsupported or certificate host key type.");
        }

        // 1. Read all trust sources (app-owned store + OpenSSH read-only files).
        if (!TryLoadAllEntries(config, pinnedHomeHandle: null, out var entries, out var failureDiagnostic))
        {
            return new KnownHostsCheckResult(
                KnownHostsOutcome.StoreFailure,
                Diagnostic: failureDiagnostic ?? "Failed to read known_hosts store.");
        }

        return EvaluateEntries(config.HostName, config.Port, keyType, publicKeyBlob, entries, sessionPin);
    }

    public KnownHostsCheckResult RevalidateForConnection(
        SshResolvedConfig config,
        SshPinnedHostKey candidatePin)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(candidatePin);

        var check = Check(config, candidatePin.KeyType, candidatePin.PublicKeyBlob, sessionPin: null);
        return check.Outcome switch
        {
            KnownHostsOutcome.Trusted => check,
            KnownHostsOutcome.Unknown => new KnownHostsCheckResult(KnownHostsOutcome.Trusted),
            _ => check,
        };
    }

    public async Task<KnownHostsCheckResult> TrustAndSaveAsync(
        SshResolvedConfig config,
        string presentedKeyAlgorithm,
        byte[] publicKeyBlob,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(publicKeyBlob);
        ct.ThrowIfCancellationRequested();

        if (!CanSave)
        {
            return new KnownHostsCheckResult(
                KnownHostsOutcome.StoreFailure,
                Diagnostic: "Saving host keys is disabled under --no-session-history; choose [o]nce instead.");
        }

        if (!TryExtractKeyType(publicKeyBlob, out var keyType) ||
            keyType.EndsWith("-cert-v01@openssh.com", StringComparison.OrdinalIgnoreCase) ||
            presentedKeyAlgorithm.EndsWith("-cert-v01@openssh.com", StringComparison.OrdinalIgnoreCase))
        {
            return new KnownHostsCheckResult(
                KnownHostsOutcome.Unsupported,
                Diagnostic: "Unsupported or certificate host key type.");
        }

        try
        {
            SessionPermissions.CreateDirectory(_trustedHomePath, _trustedHomePath);
            if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpen(_trustedHomePath, null, out var dirHandle) ||
                dirHandle is null)
            {
                return new KnownHostsCheckResult(
                    KnownHostsOutcome.StoreFailure,
                    Diagnostic: $"Unable to open trusted directory '{_trustedHomePath}' safely.");
            }

            using (dirHandle)
            {
                if (!VerifyDirectoryOwnershipAndAcl(_trustedHomePath, out var aclError))
                {
                    return new KnownHostsCheckResult(
                        KnownHostsOutcome.StoreFailure,
                        Diagnostic: aclError);
                }

                using var storeLock = await AcquireCrossProcessStoreLockAsync(_trustedHomePath, dirHandle, ct)
                    .ConfigureAwait(false);
                if (storeLock is null)
                {
                    return new KnownHostsCheckResult(
                        KnownHostsOutcome.StoreFailure,
                        Diagnostic: $"Timed out waiting for lock on '{StoreFilePath}'.");
                }

                // Re-read ALL trust sources under the lock to catch concurrent pins or revocations.
                if (!TryLoadAllEntries(config, dirHandle, out var entries, out var failureDiagnostic))
                {
                    return new KnownHostsCheckResult(
                        KnownHostsOutcome.StoreFailure,
                        Diagnostic: failureDiagnostic ?? "Failed to re-read known_hosts store under lock.");
                }

                var eval = EvaluateEntries(config.HostName, config.Port, keyType, publicKeyBlob, entries, sessionPin: null);
                if (eval.Outcome is KnownHostsOutcome.Revoked or KnownHostsOutcome.Mismatch or
                    KnownHostsOutcome.Unsupported or KnownHostsOutcome.StoreFailure)
                {
                    return eval;
                }

                if (eval.Outcome == KnownHostsOutcome.Trusted)
                {
                    return eval;
                }

                // Read current app-owned file text under the pinned directory handle.
                var existingText = string.Empty;
                if (dirHandle.TryOpenRegularFileForRead(StoreFileName, out var readStream, out var isMissing) &&
                    readStream is not null)
                {
                    using (readStream)
                    {
                        if (readStream.Length > MaxFileBytes)
                        {
                            return new KnownHostsCheckResult(
                                KnownHostsOutcome.StoreFailure,
                                Diagnostic: $"App known_hosts store '{StoreFilePath}' exceeds {MaxFileBytes} bytes.");
                        }
                        using var sr = new StreamReader(readStream, Encoding.UTF8);
                        existingText = await sr.ReadToEndAsync(ct).ConfigureAwait(false);
                    }
                }
                else if (!isMissing)
                {
                    return new KnownHostsCheckResult(
                        KnownHostsOutcome.StoreFailure,
                        Diagnostic: $"App known_hosts store '{StoreFilePath}' is not a regular file.");
                }

                var canonicalHost = FormatCanonicalLookupHost(config.HostName, config.Port);
                var newLine = $"{canonicalHost} {keyType} {Convert.ToBase64String(publicKeyBlob)}\n";
                var updated = existingText.Length == 0
                    ? newLine
                    : existingText.EndsWith('\n')
                        ? existingText + newLine
                        : existingText + "\n" + newLine;

                await dirHandle.WriteFileAtomicallyAsync(StoreFileName, updated, ct).ConfigureAwait(false);
                var lineCount = updated.Count(c => c == '\n');
                return new KnownHostsCheckResult(KnownHostsOutcome.Trusted, StoreFilePath, lineCount);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new KnownHostsCheckResult(
                KnownHostsOutcome.StoreFailure,
                Diagnostic: $"Failed to save host key to '{StoreFilePath}': {ex.Message}");
        }
    }

    internal static string FormatCanonicalLookupHost(string host, int port)
    {
        var normalized = host.Trim();
        if (normalized.StartsWith('[') && normalized.EndsWith(']') && normalized.Length > 2)
            normalized = normalized[1..^1];

        return port == 22 ? normalized : $"[{normalized}]:{port}";
    }

    internal static string ComputeFingerprintSha256(ReadOnlySpan<byte> publicKeyBlob)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(publicKeyBlob, hash);
        return "SHA256:" + Convert.ToBase64String(hash).TrimEnd('=');
    }

    internal static bool TryExtractKeyType(ReadOnlySpan<byte> publicKeyBlob, out string keyType)
    {
        keyType = string.Empty;
        if (publicKeyBlob.Length < 4)
            return false;
        var len = BinaryPrimitives.ReadUInt32BigEndian(publicKeyBlob[..4]);
        if (len == 0 || len > 128 || 4 + len > (uint)publicKeyBlob.Length)
            return false;
        var text = Encoding.ASCII.GetString(publicKeyBlob.Slice(4, (int)len));
        if (string.IsNullOrWhiteSpace(text) || TerminalSanitizer.ContainsControlOrBidi(text))
            return false;
        keyType = text;
        return true;
    }

    private static KnownHostsCheckResult EvaluateEntries(
        string host,
        int port,
        string presentedKeyType,
        ReadOnlySpan<byte> presentedBlob,
        List<KnownHostEntry> entries,
        SshPinnedHostKey? sessionPin)
    {
        var lookupHosts = GetLookupCandidates(host, port);

        // 1. @revoked takes highest priority across all trust sources.
        foreach (var entry in entries)
        {
            if (entry.Marker != KnownHostMarker.Revoked)
                continue;
            if (!MatchesAnyLookupHost(entry, lookupHosts))
                continue;
            if (entry.KeyBlob.Length == presentedBlob.Length &&
                CryptographicOperations.FixedTimeEquals(entry.KeyBlob, presentedBlob))
            {
                return new KnownHostsCheckResult(
                    KnownHostsOutcome.Revoked,
                    MatchedSource: entry.SourcePath,
                    MatchedLine: entry.LineNumber,
                    ConflictFingerprintSha256: ComputeFingerprintSha256(entry.KeyBlob),
                    Diagnostic: $"Host key is explicitly @revoked in {entry.SourcePath}:{entry.LineNumber}.");
            }
        }

        // 2. Evaluate all non-marker pin entries for this canonical (host, port).
        KnownHostEntry? firstConflict = null;
        var existingKeyTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.Marker != KnownHostMarker.None)
                continue;
            if (!MatchesAnyLookupHost(entry, lookupHosts))
                continue;

            existingKeyTypes.Add(entry.KeyType);
            if (string.Equals(entry.KeyType, presentedKeyType, StringComparison.Ordinal) &&
                entry.KeyBlob.Length == presentedBlob.Length &&
                CryptographicOperations.FixedTimeEquals(entry.KeyBlob, presentedBlob))
            {
                return new KnownHostsCheckResult(
                    KnownHostsOutcome.Trusted,
                    MatchedSource: entry.SourcePath,
                    MatchedLine: entry.LineNumber);
            }

            firstConflict ??= entry;
        }

        if (firstConflict is not null)
        {
            return new KnownHostsCheckResult(
                KnownHostsOutcome.Mismatch,
                MatchedSource: firstConflict.SourcePath,
                MatchedLine: firstConflict.LineNumber,
                ConflictFingerprintSha256: ComputeFingerprintSha256(firstConflict.KeyBlob),
                ExistingKeyTypes: existingKeyTypes.OrderBy(k => k, StringComparer.Ordinal).ToArray(),
                Diagnostic: $"Host key mismatch against {firstConflict.SourcePath}:{firstConflict.LineNumber}.");
        }

        // 3. Check session-only [o]nce pin if provided.
        if (sessionPin is not null)
        {
            if (sessionPin.Matches(presentedKeyType, presentedBlob))
                return new KnownHostsCheckResult(KnownHostsOutcome.Trusted, MatchedSource: "session-pin");

            return new KnownHostsCheckResult(
                KnownHostsOutcome.Mismatch,
                MatchedSource: "session-pin",
                ConflictFingerprintSha256: sessionPin.FingerprintSha256,
                ExistingKeyTypes: [sessionPin.KeyType],
                Diagnostic: "Server host key does not match the pin accepted for this connection.");
        }

        return new KnownHostsCheckResult(KnownHostsOutcome.Unknown);
    }

    private bool TryLoadAllEntries(
        SshResolvedConfig config,
        SessionFileBoundary.OwnedDirectoryHandle? pinnedHomeHandle,
        out List<KnownHostEntry> entries,
        out string? failureDiagnostic)
    {
        entries = [];
        failureDiagnostic = null;

        // 1. System OpenSSH files (read-only)
        if (!config.GlobalKnownHostsDisabled)
        {
            foreach (var sysPath in _systemKnownHostsPaths)
            {
                if (!TryReadExternalKnownHostsFile(sysPath, entries, out failureDiagnostic))
                    return false;
            }
        }

        // 2. User OpenSSH files (read-only)
        if (!config.KnownHostsDisabled)
        {
            foreach (var userPath in config.KnownHostsPaths)
            {
                if (!TryReadExternalKnownHostsFile(userPath, entries, out failureDiagnostic))
                    return false;
            }
        }

        // 3. App-owned <home>/ssh_known_hosts (ALWAYS read, even under --no-session-history)
        if (pinnedHomeHandle is not null)
        {
            if (!TryReadAppStoreThroughPinnedHandle(pinnedHomeHandle, entries, out failureDiagnostic))
                return false;
        }
        else if (Directory.Exists(_trustedHomePath))
        {
            if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpen(_trustedHomePath, null, out var handle) || handle is null)
            {
                failureDiagnostic = $"Trusted home directory '{_trustedHomePath}' is inaccessible or a symlink/reparse point.";
                return false;
            }
            using (handle)
            {
                if (!TryReadAppStoreThroughPinnedHandle(handle, entries, out failureDiagnostic))
                    return false;
            }
        }

        return true;
    }

    private bool TryReadAppStoreThroughPinnedHandle(
        SessionFileBoundary.OwnedDirectoryHandle dirHandle,
        List<KnownHostEntry> entries,
        out string? failureDiagnostic)
    {
        failureDiagnostic = null;
        if (!dirHandle.TryOpenRegularFileForRead(StoreFileName, out var stream, out var isMissing) ||
            stream is null)
        {
            if (isMissing)
                return true;
            failureDiagnostic = $"App known_hosts store '{StoreFilePath}' is unreadable or not a regular file.";
            return false;
        }

        using (stream)
        {
            return ParseKnownHostsStream(StoreFilePath, stream, entries, out failureDiagnostic);
        }
    }

    private static bool TryReadExternalKnownHostsFile(
        string path,
        List<KnownHostEntry> entries,
        out string? failureDiagnostic)
    {
        failureDiagnostic = null;
        if (!File.Exists(path))
            return true;

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return ParseKnownHostsStream(path, fs, entries, out failureDiagnostic);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            failureDiagnostic = $"Failed to read known_hosts file '{path}': {ex.Message}";
            return false;
        }
    }

    private static bool ParseKnownHostsStream(
        string sourcePath,
        Stream stream,
        List<KnownHostEntry> entries,
        out string? failureDiagnostic)
    {
        failureDiagnostic = null;
        if (stream.CanSeek && stream.Length > MaxFileBytes)
        {
            failureDiagnostic = $"known_hosts file '{sourcePath}' exceeds max size of {MaxFileBytes} bytes.";
            return false;
        }

        using var sr = new StreamReader(stream, Encoding.UTF8);
        var lineNum = 0;
        var totalRead = 0;
        while (sr.ReadLine() is { } rawLine)
        {
            lineNum++;
            totalRead += rawLine.Length + 1;
            if (totalRead > MaxFileBytes)
            {
                failureDiagnostic = $"known_hosts file '{sourcePath}' exceeds max size of {MaxFileBytes} bytes.";
                return false;
            }

            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            if (!TryParseLine(sourcePath, lineNum, line, out var entry, out var error))
            {
                failureDiagnostic = error;
                return false;
            }

            if (entry is not null)
                entries.Add(entry);
        }

        return true;
    }

    private static bool TryParseLine(
        string sourcePath,
        int lineNumber,
        string line,
        out KnownHostEntry? entry,
        out string? error)
    {
        entry = null;
        error = null;

        var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var idx = 0;
        var marker = KnownHostMarker.None;
        if (parts.Length > 0 && parts[0].StartsWith('@'))
        {
            var m = parts[0];
            idx++;
            if (m.Equals("@revoked", StringComparison.OrdinalIgnoreCase))
                marker = KnownHostMarker.Revoked;
            else if (m.Equals("@cert-authority", StringComparison.OrdinalIgnoreCase))
                marker = KnownHostMarker.CertAuthority;
            else
            {
                error = $"Unknown marker '{m}' in {sourcePath}:{lineNumber}.";
                return false;
            }
        }

        if (parts.Length - idx < 3)
        {
            error = $"Malformed known_hosts line at {sourcePath}:{lineNumber}.";
            return false;
        }

        var hostPatternField = parts[idx];
        var keyType = parts[idx + 1];
        var base64Key = parts[idx + 2];

        byte[] keyBlob;
        try
        {
            keyBlob = Convert.FromBase64String(base64Key);
        }
        catch (FormatException)
        {
            error = $"Invalid base64 host key in {sourcePath}:{lineNumber}.";
            return false;
        }

        if (keyBlob.Length == 0)
        {
            error = $"Empty host key blob in {sourcePath}:{lineNumber}.";
            return false;
        }

        var hostPatterns = hostPatternField.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (hostPatterns.Length == 0)
        {
            error = $"Empty host pattern list in {sourcePath}:{lineNumber}.";
            return false;
        }

        entry = new KnownHostEntry(sourcePath, lineNumber, marker, hostPatterns, keyType, keyBlob);
        return true;
    }

    private static string[] GetLookupCandidates(string host, int port)
    {
        var normalized = host.Trim();
        if (normalized.StartsWith('[') && normalized.EndsWith(']') && normalized.Length > 2)
            normalized = normalized[1..^1];

        return port == 22
            ? [normalized, $"[{normalized}]:22"]
            : [$"[{normalized}]:{port}"];
    }

    private static bool MatchesAnyLookupHost(KnownHostEntry entry, string[] lookupHosts)
    {
        foreach (var candidate in lookupHosts)
        {
            if (MatchesHostPatternList(entry.HostPatterns, candidate))
                return true;
        }
        return false;
    }

    private static bool MatchesHostPatternList(string[] patterns, string lookupHost)
    {
        var positive = false;
        foreach (var pat in patterns)
        {
            if (pat.StartsWith('!'))
            {
                if (MatchesSinglePattern(pat[1..], lookupHost))
                    return false;
            }
            else if (MatchesSinglePattern(pat, lookupHost))
            {
                positive = true;
            }
        }
        return positive;
    }

    private static bool MatchesSinglePattern(string pattern, string lookupHost)
    {
        if (pattern.StartsWith("|1|", StringComparison.Ordinal))
            return MatchesHashedHost(pattern, lookupHost);

        return SshConfigParser.WildcardMatch(lookupHost, pattern);
    }

    private static bool MatchesHashedHost(string pattern, string lookupHost)
    {
        // Format: |1|<base64-salt>|<base64-hmac-sha1>
        var rest = pattern[3..];
        var sep = rest.IndexOf('|', StringComparison.Ordinal);
        if (sep <= 0 || sep >= rest.Length - 1)
            return false;

        try
        {
            var salt = Convert.FromBase64String(rest[..sep]);
            var expectedHash = Convert.FromBase64String(rest[(sep + 1)..]);
            if (expectedHash.Length != 20)
                return false;

            var actualHash = HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes(lookupHost));
            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static IReadOnlyList<string> GetDefaultSystemKnownHostsPaths()
    {
        if (OperatingSystem.IsWindows())
        {
            var progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (string.IsNullOrWhiteSpace(progData))
                return Array.Empty<string>();
            return
            [
                Path.Combine(progData, "ssh", "ssh_known_hosts"),
                Path.Combine(progData, "ssh", "ssh_known_hosts2"),
            ];
        }

        return ["/etc/ssh/ssh_known_hosts", "/etc/ssh/ssh_known_hosts2"];
    }

    private static bool VerifyDirectoryOwnershipAndAcl(string directory, out string? error)
    {
        error = null;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var info = new DirectoryInfo(directory);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    error = $"Trusted directory '{directory}' must not be a symlink or junction.";
                    return false;
                }

                var acl = info.GetAccessControl();
                var currentSid = WindowsIdentity.GetCurrent().User;
                var ownerSid = acl.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
                if (currentSid is null || ownerSid is null || !ownerSid.Equals(currentSid))
                {
                    error = $"Trusted directory '{directory}' is not owned by the current user.";
                    return false;
                }

                var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                {
                    if (rule.AccessControlType != AccessControlType.Allow)
                        continue;
                    if (rule.IdentityReference is not SecurityIdentifier sid)
                        continue;
                    if (sid.Equals(currentSid) || sid.Equals(systemSid) || sid.Equals(adminsSid))
                        continue;

                    var writeRights = FileSystemRights.WriteData | FileSystemRights.AppendData |
                                      FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories |
                                      FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership |
                                      FileSystemRights.Modify | FileSystemRights.FullControl;
                    if ((rule.FileSystemRights & writeRights) != 0)
                    {
                        error = $"Trusted directory '{directory}' allows write access by another principal ({sid.Value}).";
                        return false;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                error = $"Failed to verify ACL on '{directory}': {ex.Message}";
                return false;
            }
            return true;
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
        {
            try
            {
                var mode = File.GetUnixFileMode(directory);
                if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                {
                    error = $"Trusted directory '{directory}' has group/other write permissions ({mode}); expected 0700.";
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                error = $"Failed to verify Unix permissions on '{directory}': {ex.Message}";
                return false;
            }
        }

        return true;
    }

    private static async Task<IDisposable?> AcquireCrossProcessStoreLockAsync(
        string directory,
        SessionFileBoundary.OwnedDirectoryHandle dirHandle,
        CancellationToken ct)
    {
        _ = directory;
        var deadline = Environment.TickCount64 + (long)LockAcquireTimeout.TotalMilliseconds;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (dirHandle.TryAcquireExclusiveLock(LockFileName, out var lockHandle, out var contended))
            {
                // Ensure store entry inside pinned directory isn't a symlink while locked.
                if (dirHandle.TryOpenRegularFileForRead(StoreFileName, out var existing, out var isMissing))
                    existing!.Dispose();
                else if (!isMissing)
                {
                    lockHandle!.Dispose();
                    throw new IOException($"App known_hosts store '{StoreFileName}' is not a regular file.");
                }

                return lockHandle;
            }

            if (!contended || Environment.TickCount64 >= deadline)
                return null;

            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    private enum KnownHostMarker
    {
        None,
        Revoked,
        CertAuthority,
    }

    private sealed record KnownHostEntry(
        string SourcePath,
        int LineNumber,
        KnownHostMarker Marker,
        string[] HostPatterns,
        string KeyType,
        byte[] KeyBlob);
}
