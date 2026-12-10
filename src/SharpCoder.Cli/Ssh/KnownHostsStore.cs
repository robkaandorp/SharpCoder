using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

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
        SshPinnedHostKey? requiredGenerationPin = null);

    KnownHostsCheckResult RevalidateOnceApproval(
        SshResolvedConfig config,
        SshPinnedHostKey approvedOncePin);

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
    public const int MaxSingleFileBytes = 4 * 1024 * 1024;
    public const int MaxAggregateBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan LockAcquireTimeout = TimeSpan.FromSeconds(3);
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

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
        SshPinnedHostKey? requiredGenerationPin = null)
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

        if (!TryLoadAllEntries(config, pinnedHomeHandle: null, out var entries, out var failureDiagnostic))
        {
            return new KnownHostsCheckResult(
                KnownHostsOutcome.StoreFailure,
                Diagnostic: failureDiagnostic ?? "Failed to read known_hosts store.");
        }

        return EvaluateEntries(config.HostName, config.Port, keyType, publicKeyBlob, entries, requiredGenerationPin);
    }

    /// <summary>
    /// Revalidates an explicitly user-approved <c>[o]nce</c> host-key pin immediately before the
    /// pinned retry connection, ensuring no conflicting pin or <c>@revoked</c> entry appeared while
    /// the prompt was open.
    /// </summary>
    public KnownHostsCheckResult RevalidateOnceApproval(
        SshResolvedConfig config,
        SshPinnedHostKey approvedOncePin)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(approvedOncePin);

        var blobSpan = approvedOncePin.PublicKeyBlob.AsSpan();
        if (!approvedOncePin.Matches(config.HostName, config.Port, approvedOncePin.KeyType, blobSpan))
        {
            return new KnownHostsCheckResult(
                KnownHostsOutcome.Mismatch,
                Diagnostic: "Approved [o]nce pin does not match the target endpoint.");
        }

        var check = Check(config, approvedOncePin.KeyType, blobSpan, requiredGenerationPin: null);
        return check.Outcome switch
        {
            KnownHostsOutcome.Trusted => check,
            KnownHostsOutcome.Unknown => new KnownHostsCheckResult(KnownHostsOutcome.Trusted, MatchedSource: "session-once-pin"),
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

        try
        {
            SshTargetParser.ValidateHost(config.HostName);
        }
        catch (ArgumentException ex)
        {
            return new KnownHostsCheckResult(KnownHostsOutcome.StoreFailure, Diagnostic: ex.Message);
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
            // Never call chmod/CreateDirectory on an existing path before validating it!
            if (!TryEnsureMissingTrustedHomeDirectory(out var createError))
            {
                return new KnownHostsCheckResult(KnownHostsOutcome.StoreFailure, Diagnostic: createError);
            }

            if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpen(_trustedHomePath, null, out var dirHandle) ||
                dirHandle is null)
            {
                return new KnownHostsCheckResult(
                    KnownHostsOutcome.StoreFailure,
                    Diagnostic: $"Unable to open trusted directory '{SanitizeDiag(_trustedHomePath)}' safely.");
            }

            using (dirHandle)
            {
                if (!dirHandle.TryVerifyDirectoryOwnershipAndMode(out var dirError))
                {
                    return new KnownHostsCheckResult(KnownHostsOutcome.StoreFailure, Diagnostic: dirError);
                }

                using var storeLock = await AcquireCrossProcessStoreLockAsync(dirHandle, ct).ConfigureAwait(false);
                if (storeLock is null)
                {
                    return new KnownHostsCheckResult(
                        KnownHostsOutcome.StoreFailure,
                        Diagnostic: $"Timed out waiting for lock on '{SanitizeDiag(StoreFilePath)}'.");
                }

                // Re-read ALL trust sources under the lock to catch concurrent pins or revocations.
                if (!TryLoadAllEntries(config, dirHandle, out var entries, out var failureDiagnostic))
                {
                    return new KnownHostsCheckResult(
                        KnownHostsOutcome.StoreFailure,
                        Diagnostic: failureDiagnostic ?? "Failed to re-read known_hosts store under lock.");
                }

                var eval = EvaluateEntries(config.HostName, config.Port, keyType, publicKeyBlob, entries, requiredGenerationPin: null);
                if (eval.Outcome is KnownHostsOutcome.Revoked or KnownHostsOutcome.Mismatch or
                    KnownHostsOutcome.Unsupported or KnownHostsOutcome.StoreFailure or KnownHostsOutcome.Trusted)
                {
                    return eval;
                }

                // Read current app-owned file under the pinned directory handle (verifying file ownership/mode).
                var existingText = string.Empty;
                if (dirHandle.TryOpenRegularFileForRead(StoreFileName, out var readStream, out var isMissing) &&
                    readStream is not null)
                {
                    using (readStream)
                    {
                        if (!dirHandle.TryVerifyFileHandleOwnershipAndMode(readStream.SafeFileHandle, StoreFilePath, out var fileErr))
                        {
                            return new KnownHostsCheckResult(KnownHostsOutcome.StoreFailure, Diagnostic: fileErr);
                        }
                        var existingBytes = ReadBoundedBytes(readStream, MaxSingleFileBytes, out var exceeded);
                        if (exceeded)
                        {
                            return new KnownHostsCheckResult(
                                KnownHostsOutcome.StoreFailure,
                                Diagnostic: $"App known_hosts store exceeds {MaxSingleFileBytes} bytes.");
                        }
                        existingText = StrictUtf8.GetString(existingBytes);
                    }
                }
                else if (!isMissing)
                {
                    return new KnownHostsCheckResult(
                        KnownHostsOutcome.StoreFailure,
                        Diagnostic: $"App known_hosts store '{SanitizeDiag(StoreFilePath)}' is not a regular file.");
                }

                var canonicalHost = FormatCanonicalLookupHost(config.HostName, config.Port);
                var newLine = $"{canonicalHost} {keyType} {Convert.ToBase64String(publicKeyBlob)}\n";
                var updated = existingText.Length == 0
                    ? newLine
                    : existingText.EndsWith('\n')
                        ? existingText + newLine
                        : existingText + "\n" + newLine;

                var encodedByteCount = StrictUtf8.GetByteCount(updated);
                if (encodedByteCount > MaxSingleFileBytes)
                {
                    return new KnownHostsCheckResult(
                        KnownHostsOutcome.StoreFailure,
                        Diagnostic: $"Updated app known_hosts store ({encodedByteCount} bytes) exceeds limit of {MaxSingleFileBytes} bytes.");
                }

                await dirHandle.WriteFileAtomicallyAsync(StoreFileName, updated, ct).ConfigureAwait(false);
                var lineCount = updated.Count(c => c == '\n');
                return new KnownHostsCheckResult(KnownHostsOutcome.Trusted, StoreFilePath, lineCount);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or DecoderFallbackException)
        {
            return new KnownHostsCheckResult(
                KnownHostsOutcome.StoreFailure,
                Diagnostic: $"Failed to save host key to '{SanitizeDiag(StoreFilePath)}': {SanitizeDiag(ex.Message)}");
        }
    }

    internal static string NormalizeCanonicalHost(string host)
    {
        var normalized = host.Trim();
        if (normalized.StartsWith('[') && normalized.EndsWith(']') && normalized.Length > 2)
            normalized = normalized[1..^1];
        return normalized.ToLowerInvariant();
    }

    internal static string FormatCanonicalLookupHost(string host, int port)
    {
        var normalized = NormalizeCanonicalHost(host);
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
        // Must have at least one key-parameter field following the algorithm string.
        if (4 + len >= (uint)publicKeyBlob.Length)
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
        SshPinnedHostKey? requiredGenerationPin)
    {
        var lookupHosts = GetLookupCandidates(host, port);

        // 1. @revoked ALWAYS takes highest priority across all trust sources.
        foreach (var entry in entries)
        {
            if (entry.Marker != KnownHostMarker.Revoked)
                continue;
            if (!MatchesLookupHostRow(entry.HostPatterns, lookupHosts))
                continue;
            if (entry.KeyBlob.Length == presentedBlob.Length &&
                CryptographicOperations.FixedTimeEquals(entry.KeyBlob, presentedBlob))
            {
                return new KnownHostsCheckResult(
                    KnownHostsOutcome.Revoked,
                    MatchedSource: entry.SourcePath,
                    MatchedLine: entry.LineNumber,
                    ConflictFingerprintSha256: ComputeFingerprintSha256(entry.KeyBlob),
                    Diagnostic: $"Host key is explicitly @revoked in {SanitizeDiag(entry.SourcePath)}:{entry.LineNumber}.");
            }
        }

        // 2. If a generation pin is required (companion SFTP, pinned retry, or mid-session rekey),
        //    the presented key MUST match that exact pin BEFORE any general store entry can satisfy it!
        if (requiredGenerationPin is not null &&
            !requiredGenerationPin.Matches(host, port, presentedKeyType, presentedBlob))
        {
            return new KnownHostsCheckResult(
                KnownHostsOutcome.Mismatch,
                MatchedSource: "generation-pin",
                ConflictFingerprintSha256: requiredGenerationPin.FingerprintSha256,
                ExistingKeyTypes: [requiredGenerationPin.KeyType],
                Diagnostic: "Server host key does not match the exact key pinned for this SSH connection generation.");
        }

        // 3. Evaluate all non-marker pin entries for this canonical (host, port).
        KnownHostEntry? firstConflict = null;
        var existingKeyTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.Marker != KnownHostMarker.None)
                continue;
            if (!MatchesLookupHostRow(entry.HostPatterns, lookupHosts))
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
                Diagnostic: $"Host key mismatch against {SanitizeDiag(firstConflict.SourcePath)}:{firstConflict.LineNumber}.");
        }

        if (requiredGenerationPin is not null)
        {
            return new KnownHostsCheckResult(KnownHostsOutcome.Trusted, MatchedSource: "generation-pin");
        }

        return new KnownHostsCheckResult(KnownHostsOutcome.Unknown);
    }

    private bool TryEnsureMissingTrustedHomeDirectory(out string? error)
    {
        error = null;
        try
        {
            // Check whether path already exists (without following symlinks) before ever calling CreateDirectory.
            var info = new DirectoryInfo(_trustedHomePath);
            if (info.Exists)
            {
                if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    error = $"Trusted directory '{SanitizeDiag(_trustedHomePath)}' must not be a symlink or junction.";
                    return false;
                }
                return true;
            }
            if (File.Exists(_trustedHomePath))
            {
                error = $"Trusted home path '{SanitizeDiag(_trustedHomePath)}' is a file, not a directory.";
                return false;
            }

            SessionPermissions.CreateDirectory(_trustedHomePath, _trustedHomePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = $"Failed to prepare trusted directory '{SanitizeDiag(_trustedHomePath)}': {SanitizeDiag(ex.Message)}";
            return false;
        }
    }

    private bool TryLoadAllEntries(
        SshResolvedConfig config,
        SessionFileBoundary.OwnedDirectoryHandle? pinnedHomeHandle,
        out List<KnownHostEntry> entries,
        out string? failureDiagnostic)
    {
        entries = [];
        failureDiagnostic = null;
        var totalBytesRead = 0L;

        // 1. System OpenSSH files (read-only)
        if (!config.GlobalKnownHostsDisabled)
        {
            foreach (var sysPath in _systemKnownHostsPaths)
            {
                if (!TryReadExternalKnownHostsFile(sysPath, entries, ref totalBytesRead, out failureDiagnostic))
                    return false;
            }
        }

        // 2. User OpenSSH files (read-only)
        if (!config.KnownHostsDisabled)
        {
            foreach (var userPath in config.KnownHostsPaths)
            {
                if (!TryReadExternalKnownHostsFile(userPath, entries, ref totalBytesRead, out failureDiagnostic))
                    return false;
            }
        }

        // 3. App-owned <home>/ssh_known_hosts (ALWAYS read, even under --no-session-history; never creates dir/lock)
        if (pinnedHomeHandle is not null)
        {
            if (!TryReadAppStoreThroughPinnedHandle(pinnedHomeHandle, entries, ref totalBytesRead, out failureDiagnostic))
                return false;
        }
        else
        {
            if (!TryOpenExistingTrustedHomeForRead(out var readHomeHandle, out var homeMissing, out failureDiagnostic))
                return false;

            if (!homeMissing && readHomeHandle is not null)
            {
                using (readHomeHandle)
                {
                    if (!readHomeHandle.TryVerifyDirectoryOwnershipAndMode(out failureDiagnostic))
                        return false;
                    if (!TryReadAppStoreThroughPinnedHandle(readHomeHandle, entries, ref totalBytesRead, out failureDiagnostic))
                        return false;
                }
            }
        }

        return true;
    }

    private bool TryOpenExistingTrustedHomeForRead(
        out SessionFileBoundary.OwnedDirectoryHandle? handle,
        out bool homeMissing,
        out string? failureDiagnostic)
    {
        handle = null;
        homeMissing = false;
        failureDiagnostic = null;

        try
        {
            var attrs = File.GetAttributes(_trustedHomePath);
            if (attrs.HasFlag(FileAttributes.ReparsePoint))
            {
                failureDiagnostic = $"Trusted home directory '{SanitizeDiag(_trustedHomePath)}' must not be a symlink or junction.";
                return false;
            }
            if (!attrs.HasFlag(FileAttributes.Directory))
            {
                failureDiagnostic = $"Trusted home path '{SanitizeDiag(_trustedHomePath)}' is not a directory.";
                return false;
            }
        }
        catch (FileNotFoundException)
        {
            homeMissing = true;
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            homeMissing = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            failureDiagnostic = $"Unable to inspect trusted home directory '{SanitizeDiag(_trustedHomePath)}': {SanitizeDiag(ex.Message)}";
            return false;
        }

        if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpen(_trustedHomePath, null, out handle) || handle is null)
        {
            failureDiagnostic = $"Trusted home directory '{SanitizeDiag(_trustedHomePath)}' could not be opened safely.";
            return false;
        }

        return true;
    }

    private bool TryReadAppStoreThroughPinnedHandle(
        SessionFileBoundary.OwnedDirectoryHandle dirHandle,
        List<KnownHostEntry> entries,
        ref long totalBytesRead,
        out string? failureDiagnostic)
    {
        failureDiagnostic = null;
        if (!dirHandle.TryOpenRegularFileForRead(StoreFileName, out var stream, out var isMissing) ||
            stream is null)
        {
            if (isMissing)
                return true;
            failureDiagnostic = $"App known_hosts store '{SanitizeDiag(StoreFilePath)}' is unreadable or not a regular file.";
            return false;
        }

        using (stream)
        {
            if (!dirHandle.TryVerifyFileHandleOwnershipAndMode(stream.SafeFileHandle, StoreFilePath, out failureDiagnostic))
                return false;
            return ParseKnownHostsStream(StoreFilePath, stream, entries, ref totalBytesRead, isAppOwnedStore: true, out failureDiagnostic);
        }
    }

    private static bool TryReadExternalKnownHostsFile(
        string path,
        List<KnownHostEntry> entries,
        ref long totalBytesRead,
        out string? failureDiagnostic)
    {
        failureDiagnostic = null;
        FileStream fs;
        try
        {
            // Attempt direct open (do not use File.Exists, which silently masks permission errors as missing!).
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (FileNotFoundException)
        {
            return true; // Optional absent external known_hosts file
        }
        catch (DirectoryNotFoundException)
        {
            return true; // Optional absent parent directory (e.g. ~/.ssh does not exist yet)
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            failureDiagnostic = $"Failed to read known_hosts file '{SanitizeDiag(path)}': {SanitizeDiag(ex.Message)}";
            return false;
        }

        using (fs)
        {
            if (fs.SafeFileHandle.Type != FileHandleType.RegularFile)
            {
                failureDiagnostic = $"known_hosts path '{SanitizeDiag(path)}' is not a regular file.";
                return false;
            }
            return ParseKnownHostsStream(path, fs, entries, ref totalBytesRead, isAppOwnedStore: false, out failureDiagnostic);
        }
    }

    private static bool ParseKnownHostsStream(
        string sourcePath,
        Stream stream,
        List<KnownHostEntry> entries,
        ref long totalBytesRead,
        bool isAppOwnedStore,
        out string? failureDiagnostic)
    {
        failureDiagnostic = null;
        try
        {
            var remainingBudget = (int)Math.Min(MaxSingleFileBytes, MaxAggregateBytes - totalBytesRead);
            if (remainingBudget < 0)
            {
                failureDiagnostic = $"Aggregate known_hosts input exceeded {MaxAggregateBytes} bytes.";
                return false;
            }

            var rawBytes = ReadBoundedBytes(stream, remainingBudget, out var exceeded);
            if (exceeded)
            {
                failureDiagnostic = $"known_hosts file '{SanitizeDiag(sourcePath)}' exceeds byte budget.";
                return false;
            }
            totalBytesRead += rawBytes.Length;

            var text = StrictUtf8.GetString(rawBytes);
            var lines = text.Split('\n');
            for (var idx = 0; idx < lines.Length; idx++)
            {
                var lineNum = idx + 1;
                var line = lines[idx].TrimEnd('\r').Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                    continue;

                if (!TryParseLine(sourcePath, lineNum, line, isAppOwnedStore, out var entry, out var error))
                {
                    failureDiagnostic = error;
                    return false;
                }

                if (entry is not null)
                    entries.Add(entry);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            failureDiagnostic = $"Failed to read known_hosts file '{SanitizeDiag(sourcePath)}': {SanitizeDiag(ex.Message)}";
            return false;
        }
    }

    private static byte[] ReadBoundedBytes(Stream stream, int maxBytes, out bool exceeded)
    {
        exceeded = false;
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        var total = 0;
        while (true)
        {
            var toRead = Math.Min(buf.Length, (maxBytes - total) + 1);
            var n = stream.Read(buf, 0, toRead);
            if (n == 0)
                break;
            total += n;
            if (total > maxBytes)
            {
                exceeded = true;
                return Array.Empty<byte>();
            }
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    private static bool TryParseLine(
        string sourcePath,
        int lineNumber,
        string line,
        bool isAppOwnedStore,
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
                error = $"Unknown marker '{SanitizeDiag(m)}' in {SanitizeDiag(sourcePath)}:{lineNumber}.";
                return false;
            }
        }

        if (parts.Length - idx < 3)
        {
            error = $"Malformed known_hosts line at {SanitizeDiag(sourcePath)}:{lineNumber}.";
            return false;
        }

        var hostPatternField = parts[idx];
        var declaredKeyType = parts[idx + 1];
        var base64Key = parts[idx + 2];

        byte[] keyBlob;
        try
        {
            keyBlob = Convert.FromBase64String(base64Key);
        }
        catch (FormatException)
        {
            error = $"Invalid base64 host key in {SanitizeDiag(sourcePath)}:{lineNumber}.";
            return false;
        }

        // Verify structural validity and declared-vs-embedded key type consistency.
        if (!TryExtractKeyType(keyBlob, out var embeddedKeyType) ||
            !string.Equals(declaredKeyType, embeddedKeyType, StringComparison.Ordinal))
        {
            error = $"Host key blob type mismatch or invalid key structure in {SanitizeDiag(sourcePath)}:{lineNumber}.";
            return false;
        }

        var rawPatterns = hostPatternField.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (rawPatterns.Length == 0)
        {
            error = $"Empty host pattern list in {SanitizeDiag(sourcePath)}:{lineNumber}.";
            return false;
        }

        if (isAppOwnedStore && (marker != KnownHostMarker.None || rawPatterns.Length != 1 ||
            rawPatterns[0].Contains('*', StringComparison.Ordinal) ||
            rawPatterns[0].Contains('?', StringComparison.Ordinal) ||
            rawPatterns[0].StartsWith('!')))
        {
            error = $"App-owned known_hosts store requires one literal endpoint per line ({SanitizeDiag(sourcePath)}:{lineNumber}).";
            return false;
        }

        var parsedPatterns = new ParsedHostPattern[rawPatterns.Length];
        for (var i = 0; i < rawPatterns.Length; i++)
        {
            var raw = rawPatterns[i];
            var negated = raw.StartsWith('!');
            var body = negated ? raw[1..] : raw;
            if (body.Length == 0)
            {
                error = $"Empty host pattern in {SanitizeDiag(sourcePath)}:{lineNumber}.";
                return false;
            }

            if (body.StartsWith("|1|", StringComparison.Ordinal))
            {
                if (!TryParseHashedHost(body, out var salt, out var digest))
                {
                    error = $"Malformed hashed host entry in {SanitizeDiag(sourcePath)}:{lineNumber}.";
                    return false;
                }
                parsedPatterns[i] = new ParsedHostPattern(negated, body, salt, digest);
            }
            else
            {
                parsedPatterns[i] = new ParsedHostPattern(negated, body, null, null);
            }
        }

        entry = new KnownHostEntry(sourcePath, lineNumber, marker, parsedPatterns, declaredKeyType, keyBlob);
        return true;
    }

    private static bool TryParseHashedHost(string pattern, out byte[] salt, out byte[] digest)
    {
        salt = Array.Empty<byte>();
        digest = Array.Empty<byte>();
        var rest = pattern[3..];
        var sep = rest.IndexOf('|', StringComparison.Ordinal);
        if (sep <= 0 || sep >= rest.Length - 1 || rest.IndexOf('|', sep + 1) >= 0)
            return false;

        try
        {
            salt = Convert.FromBase64String(rest[..sep]);
            digest = Convert.FromBase64String(rest[(sep + 1)..]);
            return salt.Length == 20 && digest.Length == 20;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string[] GetLookupCandidates(string host, int port)
    {
        var normalized = NormalizeCanonicalHost(host);
        return port == 22
            ? [normalized, $"[{normalized}]:22"]
            : [$"[{normalized}]:{port}"];
    }

    /// <summary>
    /// Evaluates one known_hosts pattern row against lookup candidates while strictly preserving
    /// negation: if ANY negated pattern matches ANY candidate form (for example <c>!host</c> at
    /// port 22), the entire row is excluded even if <c>[host]:22</c> would have matched a wildcard.
    /// </summary>
    private static bool MatchesLookupHostRow(ParsedHostPattern[] patterns, string[] lookupCandidates)
    {
        foreach (var pat in patterns)
        {
            if (!pat.Negated)
                continue;
            foreach (var candidate in lookupCandidates)
            {
                if (pat.Matches(candidate))
                    return false;
            }
        }

        foreach (var pat in patterns)
        {
            if (pat.Negated)
                continue;
            foreach (var candidate in lookupCandidates)
            {
                if (pat.Matches(candidate))
                    return true;
            }
        }

        return false;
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

    private static async Task<IDisposable?> AcquireCrossProcessStoreLockAsync(
        SessionFileBoundary.OwnedDirectoryHandle dirHandle,
        CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)LockAcquireTimeout.TotalMilliseconds;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (dirHandle.TryAcquireExclusiveLock(LockFileName, out var lockHandle, out var contended))
            {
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

    private static string SanitizeDiag(string text) => TerminalSanitizer.SanitizeSingleLine(text, 160);

    private enum KnownHostMarker
    {
        None,
        Revoked,
        CertAuthority,
    }

    private sealed record ParsedHostPattern(
        bool Negated,
        string RawPattern,
        byte[]? HashSalt,
        byte[]? HashDigest)
    {
        public bool Matches(string normalizedLookupHost)
        {
            if (HashSalt is not null && HashDigest is not null)
            {
                var actualHash = HMACSHA1.HashData(HashSalt, Encoding.UTF8.GetBytes(normalizedLookupHost));
                return CryptographicOperations.FixedTimeEquals(actualHash, HashDigest);
            }
            return SshConfigParser.WildcardMatch(normalizedLookupHost, RawPattern);
        }
    }

    private sealed record KnownHostEntry(
        string SourcePath,
        int LineNumber,
        KnownHostMarker Marker,
        ParsedHostPattern[] HostPatterns,
        string KeyType,
        byte[] KeyBlob);
}
