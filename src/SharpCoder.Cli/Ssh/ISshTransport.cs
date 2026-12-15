namespace SharpCoder.Cli;

/// <summary>Primary SSH authentication mechanism that succeeded for a connection.</summary>
internal enum SshAuthMethodKind
{
    None,
    SshAgent,
    PublicKey,
    MultiFactor,
    Password,
    KeyboardInteractive,
}

/// <summary>Inputs for establishing one SSH + optional companion SFTP connection.</summary>
internal sealed record SshConnectRequest(
    SshResolvedConfig ResolvedConfig,
    IReadOnlyList<string> ExplicitIdentityFiles,
    ISshAgentClient AgentClient,
    ISshAuthPrompter Prompter,
    IKnownHostsStore KnownHostsStore,
    bool DisableAgent,
    bool IsInteractive,
    IReadOnlyList<string>? DefaultIdentityPathsOverride = null,
    string? TrustedUserProfile = null);

/// <summary>Outcome of <see cref="ISshTransport.ConnectAsync"/>.</summary>
internal abstract record SshConnectOutcome
{
    public sealed record Succeeded(
        ISshSession Session,
        SshAuthMethodKind AuthMethod,
        bool SftpAvailable,
        string? SftpNotice,
        IReadOnlyList<string> Warnings) : SshConnectOutcome;

    public sealed record Failed(
        string ErrorMessage,
        bool IsSecurityFailure = false,
        bool WasCancelled = false,
        SshHostKeyInfo? SecurityFailureInfo = null) : SshConnectOutcome;
}

/// <summary>Result of a single non-interactive <c>ssh_exec</c> command execution.</summary>
internal sealed record SshExecResult(
    SshCommandOutcome Outcome,
    int? ExitCode,
    string Stdout,
    string Stderr,
    int StdoutLines,
    int StderrLines,
    bool StdoutCapped,
    bool StderrCapped,
    bool RawCapTriggered,
    string? Signal = null,
    string? Diagnostic = null);

/// <summary>Sanitized metadata for one remote SFTP entry.</summary>
internal sealed record SshDirectoryEntry(
    string Name,
    bool IsDirectory,
    bool IsSymbolicLink,
    long Size,
    string Permissions,
    DateTime LastWriteTimeUtc,
    short RawUnixMode = 0,
    bool IsRegularFile = true);

/// <summary>Outcome classification for streaming SFTP upload/download operations.</summary>
internal enum SshStreamTransferOutcome
{
    Succeeded,
    PreCommitFailed,
    CancelledBeforeCommit,
    CommitOutcomeUnknown,
}

/// <summary>Result of a bounded streaming SFTP upload or download.</summary>
internal sealed record SshStreamTransferResult(
    SshStreamTransferOutcome Outcome,
    long BytesTransferred,
    string? Diagnostic = null,
    string? CleanupWarning = null,
    bool IsTransportLost = false);

/// <summary>
/// Control-sanitized transport exception for locally authored SSH diagnostics. Callers must pass
/// locally authored messages at user/model/history boundaries rather than echoing raw credentials.
/// </summary>
internal sealed class SshOperationException : Exception
{
    public bool IsTransportLost { get; }
    public bool IsUnsupportedOperation { get; }

    public SshOperationException(string message, bool isTransportLost = false, bool isUnsupportedOperation = false, Exception? inner = null)
        : base(TerminalSanitizer.SanitizeSingleLine(message, 400), inner)
    {
        IsTransportLost = isTransportLost;
        IsUnsupportedOperation = isUnsupportedOperation;
    }
}

/// <summary>Active authenticated SSH session (and optional companion SFTP session) bound to one generation.</summary>
internal interface ISshSession : IAsyncDisposable
{
    long GenerationId { get; }
    SshPinnedHostKey PinnedHostKey { get; }
    SshResolvedConfig Config { get; }
    SshAuthMethodKind AuthMethod { get; }
    bool IsConnected { get; }
    bool SftpAvailable { get; }
    bool SftpSupportsPosixRename { get; }

    /// <summary>Fired when the underlying SSH transport drops or fails a mid-session rekey.</summary>
    event Action<long, string>? TransportLost;

    Task<SshExecResult> ExecuteAsync(
        string command,
        TimeSpan timeout,
        int maxCharsPerStream,
        int maxRawBytesPerStream,
        CancellationToken ct);

    Task<byte[]> SftpReadBytesAsync(string remotePath, int maxBytes, TimeSpan timeout, CancellationToken ct);
    Task<SshDirectoryEntry> SftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct);
    Task<SshDirectoryEntry?> TrySftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct);
    Task<SshDirectoryEntry> SftpStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct);
    Task<(IReadOnlyList<SshDirectoryEntry> Entries, bool Truncated)> SftpListDirectoryAsync(
        string remotePath,
        int maxRawEntries,
        TimeSpan timeout,
        CancellationToken ct);

    Task SftpCreateNewAndRenameAsync(
        string tempPath,
        string finalPath,
        byte[] bytes,
        TimeSpan timeout,
        CancellationToken ct);

    Task SftpOverwriteViaPosixRenameAsync(
        string tempPath,
        string finalPath,
        byte[] bytes,
        short? preserveUnixMode,
        TimeSpan timeout,
        CancellationToken ct);

    Task<SshStreamTransferResult> SftpUploadFileToTempAsync(
        string localSourcePath,
        string remoteTempPath,
        long maxBytes,
        Func<long, bool>? reserveBytesBeforeChunk,
        TimeSpan timeout,
        CancellationToken ct);

    Task<SshStreamTransferResult> SftpUploadFileToTempAndRenameAsync(
        string localSourcePath,
        string remoteTempPath,
        string remoteFinalPath,
        long maxBytes,
        bool overwriteExisting,
        short? preserveUnixMode,
        Func<long, bool>? reserveBytesBeforeChunk,
        Func<SshDirectoryEntry?, CancellationToken, Task<string?>>? beforeRenameCheck,
        TimeSpan timeout,
        CancellationToken ct);

    Task<SshStreamTransferResult> SftpDownloadToPrivateTempFileAsync(
        string remotePath,
        string localTempPath,
        long maxBytes,
        Func<long, bool>? reserveBytesBeforeChunk,
        TimeSpan timeout,
        CancellationToken ct,
        Action<long>? refundUnusedBytes = null);

    Task SftpDeleteFileBestEffortAsync(
        string remotePath,
        TimeSpan timeout,
        CancellationToken ct);

    /// <summary>Immediately closes/aborts the underlying transport on hung cleanup or security fault.</summary>
    void RevokeAndAbort();
}

/// <summary>Test-injectable SSH transport factory seam.</summary>
internal interface ISshTransport
{
    Task<SshConnectOutcome> ConnectAsync(SshConnectRequest request, long generationId, CancellationToken ct);
}
