using System.Collections.Immutable;
using System.Security.Cryptography;

namespace SharpCoder.Cli;

/// <summary>Per-connection SSH tool access ceiling.</summary>
internal enum SshAccessMode
{
    ReadOnly,
    Confirm,
    Full,
}

/// <summary>Shell profile governing how <c>ssh_exec</c> applies a configured remote workdir.</summary>
internal enum SshShellProfile
{
    None,
    Posix,
}

/// <summary>Lifecycle state of the process-wide SSH connection manager.</summary>
internal enum SshConnectionState
{
    Disconnected,
    Connected,
    LostLocked,
}

/// <summary>Effective <c>StrictHostKeyChecking</c> policy parsed from SSH configuration.</summary>
internal enum SshStrictHostKeyChecking
{
    Ask,
    Yes,
    ClampedFromPermissive,
}

/// <summary>
/// Outcome of evaluating a server host key against trust sources. Zero value is non-trusting
/// (<see cref="Unknown"/>) so a default-initialized outcome can never authorize a key.
/// </summary>
internal enum KnownHostsOutcome
{
    Unknown = 0,
    StoreFailure = 1,
    Unsupported = 2,
    Revoked = 3,
    Mismatch = 4,
    Trusted = 5,
}

/// <summary>Side-effect classification for SSH tool authorization.</summary>
internal enum SshOperationSideEffect
{
    ReadOnly,
    RemoteExec,
    RemoteWrite,
    RemoteUpload,
    LocalDownload,
}

/// <summary>Approved write intent for <c>ssh_write_file</c> and <c>ssh_edit_file</c>.</summary>
internal enum SshWriteIntent
{
    None,
    CreateNew,
    OverwriteExisting,
}

/// <summary>Honest execution outcome of an <c>ssh_exec</c> invocation.</summary>
internal enum SshCommandOutcome
{
    Exited,
    UnknownExitStatus,
    TimedOut,
    Cancelled,
    TransportLost,
}

/// <summary>Parsed SSH connection target specification.</summary>
internal sealed record SshTarget(
    string OriginalInput,
    string Host,
    string? User,
    int? Port,
    bool IsAliasCandidate)
{
    public string DisplayTarget
    {
        get
        {
            var hostDisplay = Host.Contains(':', StringComparison.Ordinal) ? $"[{Host}]" : Host;
            var userPrefix = string.IsNullOrEmpty(User) ? string.Empty : $"{User}@";
            var portSuffix = Port is { } p && p != 22 ? $":{p}" : string.Empty;
            return $"{userPrefix}{hostDisplay}{portSuffix}";
        }
    }
}

/// <summary>Resolved OpenSSH configuration for one target.</summary>
internal sealed record SshResolvedConfig(
    string HostName,
    string User,
    int Port,
    IReadOnlyList<string> IdentityFiles,
    bool IdentitiesOnly,
    int ServerAliveIntervalSeconds,
    int ConnectTimeoutSeconds,
    IReadOnlyList<string> KnownHostsPaths,
    bool KnownHostsDisabled,
    bool GlobalKnownHostsDisabled,
    SshStrictHostKeyChecking StrictHostKeyChecking,
    IReadOnlyList<string> Warnings);

/// <summary>One named <c>Host</c> alias entry from <c>~/.ssh/config</c> for <c>/ssh hosts</c>.</summary>
internal sealed record SshHostAliasEntry(
    string Alias,
    string? HostName,
    string? User,
    int? Port,
    string? IdentityFile,
    string? UnsupportedDirective,
    string? UnsupportedReason);

/// <summary>
/// Truly immutable host-key pin bound to one canonical endpoint and SSH connection generation.
/// Key bytes are copied into an <see cref="ImmutableArray{T}"/> so callers cannot mutate the pin.
/// </summary>
internal sealed record SshPinnedHostKey(
    string CanonicalHost,
    int Port,
    string KeyType,
    ImmutableArray<byte> PublicKeyBlob,
    string FingerprintSha256)
{
    public static SshPinnedHostKey Create(
        string host,
        int port,
        string keyType,
        ReadOnlySpan<byte> publicKeyBlob)
    {
        var canonical = AppOwnedKnownHostsStore.NormalizeCanonicalHost(host);
        var copy = ImmutableArray.Create(publicKeyBlob);
        var fp = AppOwnedKnownHostsStore.ComputeFingerprintSha256(publicKeyBlob);
        return new SshPinnedHostKey(canonical, port, keyType, copy, fp);
    }

    public bool Matches(string host, int port, string keyType, ReadOnlySpan<byte> keyBlob)
    {
        if (Port != port)
            return false;
        if (!string.Equals(CanonicalHost, AppOwnedKnownHostsStore.NormalizeCanonicalHost(host), StringComparison.Ordinal))
            return false;
        if (!string.Equals(KeyType, keyType, StringComparison.Ordinal))
            return false;
        var pinnedSpan = PublicKeyBlob.AsSpan();
        return pinnedSpan.Length == keyBlob.Length &&
               CryptographicOperations.FixedTimeEquals(pinnedSpan, keyBlob);
    }
}

/// <summary>Host-key details presented during handshake verification or mismatch reporting.</summary>
internal sealed record SshHostKeyInfo(
    string CanonicalHost,
    string DisplayHost,
    int Port,
    string KeyType,
    string KeyAlgorithm,
    ImmutableArray<byte> PublicKeyBlob,
    int KeyLengthBits,
    string FingerprintSha256,
    string? ConflictSource = null,
    int? ConflictLine = null,
    string? ConflictFingerprintSha256 = null,
    IReadOnlyList<string>? ExistingKeyTypes = null);

/// <summary>Result of checking a presented server host key against trust stores.</summary>
internal sealed record KnownHostsCheckResult(
    KnownHostsOutcome Outcome,
    string? MatchedSource = null,
    int? MatchedLine = null,
    string? ConflictFingerprintSha256 = null,
    IReadOnlyList<string>? ExistingKeyTypes = null,
    string? Diagnostic = null);

/// <summary>Sanitized, immutable SSH summary overlaid into the CLI inline status bar.</summary>
internal sealed record SshStatusBarInfo(
    string Target,
    SshAccessMode Mode,
    bool RemoteOnlyProfile,
    SshConnectionState State);

/// <summary>Metadata for the workspace synced onto the active SSH generation via <c>/ssh push</c>.</summary>
internal sealed record SshSyncedWorkspace(
    string LocalRepoRoot,
    string RemoteDir,
    string WorkspaceId,
    string BaseCommitSha,
    DateTimeOffset PushedAtUtc,
    bool IncludedDirtyChanges);
