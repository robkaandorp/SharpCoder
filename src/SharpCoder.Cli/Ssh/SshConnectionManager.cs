using System.Collections.Concurrent;

namespace SharpCoder.Cli;

/// <summary>Parameters for establishing an SSH connection through <see cref="SshConnectionManager"/>.</summary>
internal sealed record SshConnectSpec(
    string RawTarget,
    int? PortOverride = null,
    IReadOnlyList<string>? ExplicitIdentityFiles = null,
    SshAccessMode RequestedMode = SshAccessMode.Confirm,
    string? InitialWorkDirectory = null,
    SshShellProfile ShellProfile = SshShellProfile.None,
    bool DisableAgent = false,
    bool RemoteOnlyProfile = false,
    bool IsInteractive = true,
    IReadOnlyList<string>? DefaultIdentityPathsOverride = null,
    Func<SshResolvedConfig, string?>? ValidateResolvedConfig = null);

/// <summary>Result of a <see cref="SshConnectionManager"/> connect or transition operation.</summary>
internal sealed record SshTransitionResult(
    bool Succeeded,
    string? ErrorMessage = null,
    bool IsSecurityFailure = false,
    bool WasCancelled = false,
    IReadOnlyList<string>? Warnings = null,
    string? Notice = null);

/// <summary>One deduplicated unexpected-drop notification awaiting foreground reconciliation.</summary>
internal sealed record SshDropNotice(
    long GenerationId,
    string Target,
    string Reason,
    bool LockedOutLocalTools,
    ManagedSession? OriginSession = null);

/// <summary>Live connection generation bound to one authenticated SSH transport.</summary>
internal sealed class SshConnectionGeneration
{
    private int _revoked;

    public SshConnectionGeneration(
        long generationId,
        ISshSession session,
        string displayTarget,
        SshResolvedConfig config,
        SshAuthMethodKind authMethod,
        DateTimeOffset connectedAtUtc)
    {
        GenerationId = generationId;
        Session = session;
        DisplayTarget = TerminalSanitizer.SanitizeSingleLine(displayTarget, 128);
        Config = config;
        AuthMethod = authMethod;
        ConnectedAtUtc = connectedAtUtc;
        PinnedHostKey = session.PinnedHostKey;
        GenerationCts = new CancellationTokenSource();
    }

    public long GenerationId { get; }
    public ISshSession Session { get; }
    public string DisplayTarget { get; }
    public SshResolvedConfig Config { get; }
    public SshAuthMethodKind AuthMethod { get; }
    public DateTimeOffset ConnectedAtUtc { get; }
    public SshPinnedHostKey PinnedHostKey { get; }
    public CancellationTokenSource GenerationCts { get; }
    public bool IsRevoked => Volatile.Read(ref _revoked) != 0;

    public bool TryRevoke() => Interlocked.CompareExchange(ref _revoked, 1, 0) == 0;

    /// <summary>
    /// Cancels <see cref="GenerationCts"/> off the transport callback thread, isolating any
    /// throwing cancellation-token registrations so the thread pool can never terminate the process.
    /// </summary>
    public void CancelAndDisposeOffThread()
    {
        ThreadPool.UnsafeQueueUserWorkItem(static cts =>
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }, GenerationCts, preferLocal: false);
    }
}

/// <summary>Immutable snapshot of the active SSH profile state.</summary>
internal sealed record SshProfileSnapshot(
    long ProfileRevision,
    SshConnectionState State,
    SshConnectionGeneration? Generation,
    SshAccessMode ConfiguredMode,
    SshAccessMode EffectiveMode,
    SshShellProfile ShellProfile,
    bool RemoteOnlyProfile,
    string? RemoteWorkDirectory,
    bool RemoteWorkDirectoryVerified,
    bool GlobalReadOnly,
    SshStatusBarInfo? StatusBarInfo,
    SshSyncedWorkspace? SyncedWorkspace = null);

/// <summary>
/// Owns the single process-wide SSH connection, monotonic revocable generations,
/// <see cref="SshConnectionState.LostLocked"/> fail-closed latch, and lock-free status bar info.
/// <list type="bullet">
/// <item>Candidate sessions stay in a <c>try/finally</c> scope until atomically published under
/// <c>_snapshotLock</c> after checking disposal, cancellation, and pre-publish transport liveness.</item>
/// <item><see cref="StateChanged"/> is ALWAYS invoked outside <c>_transitionGate</c> and
/// <c>_snapshotLock</c> inside <c>try/catch</c> so reentrant or throwing subscribers can never
/// deadlock transitions or mask committed state.</item>
/// </list>
/// </summary>
internal sealed class SshConnectionManager : IAsyncDisposable
{
    private readonly ISshTransport _transport;
    private readonly SshConfigParser _configParser;
    private readonly IKnownHostsStore _knownHostsStore;
    private readonly ISshAgentClient _agentClient;
    private readonly ISshAuthPrompter _prompter;
    private readonly SemaphoreSlim _transitionGate = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly object _snapshotLock = new();
    private readonly ConcurrentQueue<SshDropNotice> _pendingDrops = new();

    private long _nextGenerationId;
    private long _profileRevision;
    private SshProfileSnapshot _snapshot;
    private volatile SshStatusBarInfo? _volatileStatusBar;
    private int _disposed;

    public SshConnectionManager(
        ISshTransport transport,
        SshConfigParser configParser,
        IKnownHostsStore knownHostsStore,
        ISshAgentClient agentClient,
        ISshAuthPrompter prompter,
        bool globalReadOnly = false)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _configParser = configParser ?? throw new ArgumentNullException(nameof(configParser));
        _knownHostsStore = knownHostsStore ?? throw new ArgumentNullException(nameof(knownHostsStore));
        _agentClient = agentClient ?? throw new ArgumentNullException(nameof(agentClient));
        _prompter = prompter ?? throw new ArgumentNullException(nameof(prompter));

        _snapshot = new SshProfileSnapshot(
            ProfileRevision: 0,
            State: SshConnectionState.Disconnected,
            Generation: null,
            ConfiguredMode: SshAccessMode.Confirm,
            EffectiveMode: globalReadOnly ? SshAccessMode.ReadOnly : SshAccessMode.Confirm,
            ShellProfile: SshShellProfile.None,
            RemoteOnlyProfile: false,
            RemoteWorkDirectory: null,
            RemoteWorkDirectoryVerified: false,
            GlobalReadOnly: globalReadOnly,
            StatusBarInfo: null);
    }

    /// <summary>Current atomic SSH profile snapshot (never blocks on I/O).</summary>
    public SshProfileSnapshot Snapshot
    {
        get
        {
            lock (_snapshotLock)
                return _snapshot;
        }
    }

    /// <summary>Lock-free status bar overlay safe for 80 ms heartbeat repaints.</summary>
    public SshStatusBarInfo? CurrentStatusBarInfo => _volatileStatusBar;

    /// <summary>Raised outside all manager locks when state transitions or drops occur.</summary>
    public event Action<SshProfileSnapshot>? StateChanged;

    /// <summary>Raised outside all manager locks when an unexpected transport drop is observed.</summary>
    public event Action<SshDropNotice>? DropObserved;

    /// <summary>
    /// Optional callback capturing the owning <see cref="ManagedSession"/> at the exact moment a
    /// transport drop is observed, before the notice is enqueued for foreground reconciliation.
    /// </summary>
    public Func<ManagedSession?>? CaptureDropOrigin { get; set; }

    /// <summary>
    /// Executes <paramref name="reader"/> while holding <c>_snapshotLock</c> so callers can
    /// validate <see cref="SshProfileSnapshot.ProfileRevision"/> atomically with profile publication
    /// (deadlock-free because <see cref="SshConnectionManager"/> never calls external delegates under
    /// <c>_snapshotLock</c>).
    /// </summary>
    public T ReadSnapshotUnderLock<T>(Func<SshProfileSnapshot, T> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        lock (_snapshotLock)
            return reader(_snapshot);
    }

    public bool IsGenerationLive(long generationId)
    {
        lock (_snapshotLock)
        {
            return _snapshot.State == SshConnectionState.Connected &&
                   _snapshot.Generation is { } gen &&
                   gen.GenerationId == generationId &&
                   !gen.IsRevoked &&
                   gen.Session.IsConnected;
        }
    }

    public async Task<SshTransitionResult> ConnectAsync(SshConnectSpec spec, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
        var opCt = linkedCts.Token;

        SshProfileSnapshot? publishedToNotify = null;
        await _transitionGate.WaitAsync(opCt).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return new SshTransitionResult(Succeeded: false, ErrorMessage: "SSH connection manager is shutting down.", WasCancelled: true);

            var current = Snapshot;
            if (current.State == SshConnectionState.Connected && current.Generation is not null)
            {
                return new SshTransitionResult(
                    Succeeded: false,
                    ErrorMessage: $"Already connected to '{current.Generation.DisplayTarget}' — run /ssh disconnect first.");
            }

            if (current.GlobalReadOnly && spec.RequestedMode != SshAccessMode.ReadOnly)
            {
                return new SshTransitionResult(
                    Succeeded: false,
                    ErrorMessage: "Cannot connect in 'confirm' or 'full' SSH mode while global --read-only is active; use --ssh-mode read-only.");
            }

            SshTarget parsedTarget;
            SshResolvedConfig resolvedConfig;
            try
            {
                parsedTarget = SshTargetParser.Parse(spec.RawTarget, spec.PortOverride);
                resolvedConfig = _configParser.Resolve(parsedTarget, spec.ExplicitIdentityFiles);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return new SshTransitionResult(Succeeded: false, ErrorMessage: ex.Message);
            }

            if (spec.ValidateResolvedConfig?.Invoke(resolvedConfig) is { } validationError)
            {
                return new SshTransitionResult(Succeeded: false, ErrorMessage: validationError);
            }

            if (!string.IsNullOrEmpty(spec.InitialWorkDirectory) &&
                TerminalSanitizer.ContainsControlOrBidi(spec.InitialWorkDirectory))
            {
                return new SshTransitionResult(
                    Succeeded: false,
                    ErrorMessage: "Remote workdir contains disallowed control or invisible characters.");
            }

            var genId = Interlocked.Increment(ref _nextGenerationId);
            var effectiveRemoteOnly = current.RemoteOnlyProfile || spec.RemoteOnlyProfile;
            var connectReq = new SshConnectRequest(
                resolvedConfig,
                spec.ExplicitIdentityFiles ?? Array.Empty<string>(),
                _agentClient,
                _prompter,
                _knownHostsStore,
                spec.DisableAgent,
                spec.IsInteractive,
                spec.DefaultIdentityPathsOverride,
                TrustedUserProfile: _configParser.UserHome);

            var outcome = await _transport.ConnectAsync(connectReq, genId, opCt).ConfigureAwait(false);
            if (outcome is SshConnectOutcome.Failed failed)
            {
                return new SshTransitionResult(
                    Succeeded: false,
                    ErrorMessage: failed.ErrorMessage,
                    IsSecurityFailure: failed.IsSecurityFailure,
                    WasCancelled: failed.WasCancelled);
            }

            var ok = (SshConnectOutcome.Succeeded)outcome;
            var session = ok.Session;
            var sessionPublished = false;
            var droppedBeforePublish = 0;

            void OnEarlyLoss(long lostGenId, string _)
            {
                if (lostGenId == genId)
                    Volatile.Write(ref droppedBeforePublish, 1);
            }

            session.TransportLost += OnEarlyLoss;
            try
            {
                var warnings = new List<string>(ok.Warnings);
                var workdirVerified = false;
                var initialWorkdir = spec.InitialWorkDirectory?.Trim();
                if (string.IsNullOrEmpty(initialWorkdir))
                    initialWorkdir = null;

                if (initialWorkdir is not null)
                {
                    if (session.SftpAvailable)
                    {
                        try
                        {
                            var stat = await session.SftpStatAsync(initialWorkdir, TimeSpan.FromSeconds(10), opCt).ConfigureAwait(false);
                            if (!stat.IsDirectory)
                            {
                                return new SshTransitionResult(
                                    Succeeded: false,
                                    ErrorMessage: $"Remote workdir '{TerminalSanitizer.SanitizeSingleLine(initialWorkdir, 160)}' is not a directory.");
                            }
                            workdirVerified = true;
                        }
                        catch (SshOperationException ex)
                        {
                            return new SshTransitionResult(
                                Succeeded: false,
                                ErrorMessage: $"Remote workdir '{TerminalSanitizer.SanitizeSingleLine(initialWorkdir, 160)}' could not be verified: {ex.Message}");
                        }
                    }
                    else if (spec.RequestedMode == SshAccessMode.ReadOnly)
                    {
                        return new SshTransitionResult(
                            Succeeded: false,
                            ErrorMessage: "Cannot verify remote workdir in read-only mode when SFTP is unavailable.");
                    }
                    else
                    {
                        warnings.Add($"Remote workdir '{TerminalSanitizer.SanitizeSingleLine(initialWorkdir, 128)}' is unverified because SFTP is unavailable.");
                    }
                }

                var displayTarget = FormatDisplayTarget(resolvedConfig);
                var gen = new SshConnectionGeneration(
                    genId,
                    session,
                    displayTarget,
                    resolvedConfig,
                    ok.AuthMethod,
                    DateTimeOffset.UtcNow);

                var effectiveMode = current.GlobalReadOnly ? SshAccessMode.ReadOnly : spec.RequestedMode;
                var statusInfo = new SshStatusBarInfo(
                    displayTarget,
                    effectiveMode,
                    effectiveRemoteOnly,
                    SshConnectionState.Connected);

                // Atomic handoff check under _snapshotLock: reject if manager disposed, cancelled,
                // or session already died before publication!
                lock (_snapshotLock)
                {
                    if (Volatile.Read(ref _disposed) != 0 || opCt.IsCancellationRequested)
                    {
                        gen.GenerationCts.Dispose();
                        return new SshTransitionResult(Succeeded: false, ErrorMessage: "SSH connection cancelled.", WasCancelled: true);
                    }

                    if (Volatile.Read(ref droppedBeforePublish) != 0 || !session.IsConnected)
                    {
                        gen.GenerationCts.Dispose();
                        return new SshTransitionResult(Succeeded: false, ErrorMessage: "SSH connection dropped before activation completed.");
                    }

                    session.TransportLost += OnSessionTransportLost;
                    session.TransportLost -= OnEarlyLoss;

                    publishedToNotify = new SshProfileSnapshot(
                        ProfileRevision: ++_profileRevision,
                        State: SshConnectionState.Connected,
                        Generation: gen,
                        ConfiguredMode: spec.RequestedMode,
                        EffectiveMode: effectiveMode,
                        ShellProfile: spec.ShellProfile,
                        RemoteOnlyProfile: effectiveRemoteOnly,
                        RemoteWorkDirectory: initialWorkdir,
                        RemoteWorkDirectoryVerified: workdirVerified,
                        GlobalReadOnly: current.GlobalReadOnly,
                        StatusBarInfo: statusInfo);
                    _snapshot = publishedToNotify;
                    _volatileStatusBar = statusInfo;
                    sessionPublished = true;
                }

                return new SshTransitionResult(
                    Succeeded: true,
                    Warnings: warnings,
                    Notice: ok.SftpNotice);
            }
            finally
            {
                if (!sessionPublished)
                {
                    session.TransportLost -= OnEarlyLoss;
                    await SafeDisposeSessionAsync(session).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _transitionGate.Release();
            if (publishedToNotify is not null)
                NotifyStateChangedSafe(publishedToNotify);
        }
    }

    public async Task<SshTransitionResult> DisconnectAsync(string reason = "user", CancellationToken ct = default)
    {
        SshProfileSnapshot? publishedToNotify = null;
        await _transitionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            SshConnectionGeneration? oldGen;
            lock (_snapshotLock)
            {
                if (_snapshot.State == SshConnectionState.Disconnected && !_snapshot.RemoteOnlyProfile && _snapshot.Generation is null)
                    return new SshTransitionResult(Succeeded: true, Notice: "SSH is not connected.");

                oldGen = _snapshot.Generation;
                oldGen?.TryRevoke();
                publishedToNotify = new SshProfileSnapshot(
                    ProfileRevision: ++_profileRevision,
                    State: SshConnectionState.Disconnected,
                    Generation: null,
                    ConfiguredMode: SshAccessMode.Confirm,
                    EffectiveMode: _snapshot.GlobalReadOnly ? SshAccessMode.ReadOnly : SshAccessMode.Confirm,
                    ShellProfile: SshShellProfile.None,
                    RemoteOnlyProfile: false,
                    RemoteWorkDirectory: null,
                    RemoteWorkDirectoryVerified: false,
                    GlobalReadOnly: _snapshot.GlobalReadOnly,
                    StatusBarInfo: null);
                _snapshot = publishedToNotify;
                _volatileStatusBar = null;
            }

            if (oldGen is not null)
            {
                oldGen.Session.TransportLost -= OnSessionTransportLost;
                oldGen.CancelAndDisposeOffThread();
                await SafeDisposeSessionAsync(oldGen.Session).ConfigureAwait(false);
            }

            _ = reason;
            return new SshTransitionResult(Succeeded: true);
        }
        finally
        {
            _transitionGate.Release();
            if (publishedToNotify is not null)
                NotifyStateChangedSafe(publishedToNotify);
        }
    }

    public async Task<SshTransitionResult> SetModeAsync(SshAccessMode newMode, CancellationToken ct = default)
    {
        SshProfileSnapshot? publishedToNotify = null;
        await _transitionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_snapshotLock)
            {
                if (_snapshot.State != SshConnectionState.Connected || _snapshot.Generation is null)
                    return new SshTransitionResult(Succeeded: false, ErrorMessage: "Not connected to an SSH host.");

                if (_snapshot.GlobalReadOnly && newMode != SshAccessMode.ReadOnly)
                {
                    return new SshTransitionResult(
                        Succeeded: false,
                        ErrorMessage: "Cannot switch SSH mode to 'confirm' or 'full' while global --read-only is active.");
                }

                var effectiveMode = _snapshot.GlobalReadOnly ? SshAccessMode.ReadOnly : newMode;
                var statusInfo = new SshStatusBarInfo(
                    _snapshot.Generation.DisplayTarget,
                    effectiveMode,
                    _snapshot.RemoteOnlyProfile,
                    SshConnectionState.Connected);

                publishedToNotify = _snapshot with
                {
                    ProfileRevision = ++_profileRevision,
                    ConfiguredMode = newMode,
                    EffectiveMode = effectiveMode,
                    StatusBarInfo = statusInfo,
                };
                _snapshot = publishedToNotify;
                _volatileStatusBar = statusInfo;
            }

            return new SshTransitionResult(Succeeded: true);
        }
        finally
        {
            _transitionGate.Release();
            if (publishedToNotify is not null)
                NotifyStateChangedSafe(publishedToNotify);
        }
    }

    public async Task<SshTransitionResult> SetRemoteOnlyProfileAsync(bool enabled, CancellationToken ct = default)
    {
        SshProfileSnapshot? publishedToNotify = null;
        await _transitionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_snapshotLock)
            {
                if (enabled && _snapshot.State != SshConnectionState.Connected)
                {
                    return new SshTransitionResult(
                        Succeeded: false,
                        ErrorMessage: "Cannot enable remote-only mode while SSH is not connected.");
                }

                var rev = ++_profileRevision;
                if (!enabled && _snapshot.State == SshConnectionState.LostLocked)
                {
                    publishedToNotify = _snapshot with
                    {
                        ProfileRevision = rev,
                        State = SshConnectionState.Disconnected,
                        RemoteOnlyProfile = false,
                        RemoteWorkDirectory = null,
                        RemoteWorkDirectoryVerified = false,
                        StatusBarInfo = null,
                    };
                    _snapshot = publishedToNotify;
                    _volatileStatusBar = null;
                }
                else
                {
                    var statusInfo = _snapshot.Generation is null
                        ? null
                        : new SshStatusBarInfo(
                            _snapshot.Generation.DisplayTarget,
                            _snapshot.EffectiveMode,
                            enabled,
                            _snapshot.State);

                    publishedToNotify = _snapshot with
                    {
                        ProfileRevision = rev,
                        RemoteOnlyProfile = enabled,
                        StatusBarInfo = statusInfo,
                    };
                    _snapshot = publishedToNotify;
                    _volatileStatusBar = statusInfo;
                }
            }

            return new SshTransitionResult(Succeeded: true);
        }
        finally
        {
            _transitionGate.Release();
            if (publishedToNotify is not null)
                NotifyStateChangedSafe(publishedToNotify);
        }
    }

    public async Task<SshTransitionResult> SetRemoteWorkdirAsync(string? path, CancellationToken ct = default)
    {
        // Validate raw controls BEFORE trimming!
        if (!string.IsNullOrEmpty(path) && TerminalSanitizer.ContainsControlOrBidi(path))
        {
            return new SshTransitionResult(
                Succeeded: false,
                ErrorMessage: "Remote workdir contains disallowed control or invisible characters.");
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
        var opCt = linkedCts.Token;

        SshProfileSnapshot? publishedToNotify = null;
        await _transitionGate.WaitAsync(opCt).ConfigureAwait(false);
        try
        {
            var current = Snapshot;
            if (current.State != SshConnectionState.Connected || current.Generation is null)
                return new SshTransitionResult(Succeeded: false, ErrorMessage: "Not connected to an SSH host.");

            var cleaned = string.IsNullOrWhiteSpace(path) ? null : path.Trim();
            var verified = false;
            var warnings = new List<string>();

            if (cleaned is not null)
            {
                if (current.Generation.Session.SftpAvailable)
                {
                    try
                    {
                        var stat = await current.Generation.Session.SftpStatAsync(cleaned, TimeSpan.FromSeconds(10), opCt)
                            .ConfigureAwait(false);
                        if (!stat.IsDirectory)
                        {
                            return new SshTransitionResult(
                                Succeeded: false,
                                ErrorMessage: $"Remote path '{TerminalSanitizer.SanitizeSingleLine(cleaned, 160)}' is not a directory.");
                        }
                        verified = true;
                    }
                    catch (SshOperationException ex)
                    {
                        return new SshTransitionResult(Succeeded: false, ErrorMessage: $"Remote workdir check failed: {ex.Message}");
                    }
                }
                else if (current.EffectiveMode == SshAccessMode.ReadOnly)
                {
                    return new SshTransitionResult(
                        Succeeded: false,
                        ErrorMessage: "Cannot verify remote workdir in read-only mode while SFTP is unavailable.");
                }
                else
                {
                    warnings.Add("Remote workdir is unverified because SFTP is unavailable.");
                }

                if (current.ShellProfile == SshShellProfile.None)
                    warnings.Add("Shell profile is 'none': remote workdir applies to SFTP tools only, not ssh_exec.");
            }

            opCt.ThrowIfCancellationRequested();

            lock (_snapshotLock)
            {
                if (_snapshot.Generation?.GenerationId != current.Generation.GenerationId || current.Generation.IsRevoked)
                    return new SshTransitionResult(Succeeded: false, ErrorMessage: "SSH connection changed while updating workdir.");

                var clearSync = _snapshot.SyncedWorkspace is { } sw &&
                    !string.Equals(cleaned, sw.RemoteDir, StringComparison.Ordinal);

                publishedToNotify = _snapshot with
                {
                    ProfileRevision = ++_profileRevision,
                    RemoteWorkDirectory = cleaned,
                    RemoteWorkDirectoryVerified = verified,
                    SyncedWorkspace = clearSync ? null : _snapshot.SyncedWorkspace,
                };
                _snapshot = publishedToNotify;
            }

            return new SshTransitionResult(Succeeded: true, Warnings: warnings);
        }
        finally
        {
            _transitionGate.Release();
            if (publishedToNotify is not null)
                NotifyStateChangedSafe(publishedToNotify);
        }
    }

    public async Task<SshTransitionResult> SetShellProfileAsync(SshShellProfile shellProfile, CancellationToken ct = default)
    {
        SshProfileSnapshot? publishedToNotify = null;
        await _transitionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_snapshotLock)
            {
                if (_snapshot.State != SshConnectionState.Connected || _snapshot.Generation is null || _snapshot.Generation.IsRevoked)
                    return new SshTransitionResult(Succeeded: false, ErrorMessage: "Not connected to an SSH host.");

                if (_snapshot.ShellProfile == shellProfile)
                    return new SshTransitionResult(Succeeded: true);

                publishedToNotify = _snapshot with
                {
                    ProfileRevision = ++_profileRevision,
                    ShellProfile = shellProfile,
                };
                _snapshot = publishedToNotify;
            }

            return new SshTransitionResult(Succeeded: true);
        }
        finally
        {
            _transitionGate.Release();
            if (publishedToNotify is not null)
                NotifyStateChangedSafe(publishedToNotify);
        }
    }

    /// <summary>
    /// Atomically publishes <paramref name="remoteDir"/>, verification status, and
    /// <paramref name="syncedWorkspace"/> iff the active connection generation and profile revision
    /// still match the pre-sync snapshot.
    /// </summary>
    public bool TrySetWorkDirectoryAndSyncState(
        long expectedGenerationId,
        long expectedProfileRevision,
        string remoteDir,
        bool verified,
        SshSyncedWorkspace syncedWorkspace)
    {
        ArgumentNullException.ThrowIfNull(syncedWorkspace);
        SshProfileSnapshot? published = null;
        lock (_snapshotLock)
        {
            if (_snapshot.State != SshConnectionState.Connected ||
                _snapshot.Generation is not { } active ||
                active.GenerationId != expectedGenerationId ||
                active.IsRevoked ||
                _snapshot.ProfileRevision != expectedProfileRevision)
            {
                return false;
            }

            published = _snapshot with
            {
                ProfileRevision = ++_profileRevision,
                RemoteWorkDirectory = remoteDir,
                RemoteWorkDirectoryVerified = verified,
                SyncedWorkspace = syncedWorkspace,
            };
            _snapshot = published;
        }

        if (published is not null)
            NotifyStateChangedSafe(published);
        return true;
    }

    /// <summary>
    /// Atomically advances <see cref="SshSyncedWorkspace.BaseCommitSha"/> iff generation, profile
    /// revision, canonical remote directory, workspace ID, and prior base SHA all match.
    /// </summary>
    public bool TryUpdateSyncedBaseSha(
        long expectedGenerationId,
        long expectedProfileRevision,
        string expectedCanonicalRemoteDir,
        string expectedWorkspaceId,
        string expectedPriorBaseSha,
        string newBaseSha)
    {
        SshProfileSnapshot? published = null;
        lock (_snapshotLock)
        {
            if (_snapshot.State != SshConnectionState.Connected ||
                _snapshot.Generation is not { } active ||
                active.GenerationId != expectedGenerationId ||
                active.IsRevoked ||
                _snapshot.ProfileRevision != expectedProfileRevision ||
                _snapshot.SyncedWorkspace is not { } sw ||
                !string.Equals(sw.RemoteDir, expectedCanonicalRemoteDir, StringComparison.Ordinal) ||
                !string.Equals(sw.WorkspaceId, expectedWorkspaceId, StringComparison.Ordinal) ||
                !string.Equals(sw.BaseCommitSha, expectedPriorBaseSha, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            published = _snapshot with
            {
                ProfileRevision = ++_profileRevision,
                SyncedWorkspace = sw with { BaseCommitSha = newBaseSha },
            };
            _snapshot = published;
        }

        if (published is not null)
            NotifyStateChangedSafe(published);
        return true;
    }

    /// <summary>Drains deduplicated unexpected-drop notices for foreground UI/event reconciliation.</summary>
    public IReadOnlyList<SshDropNotice> DrainPendingDropNotices()
    {
        var list = new List<SshDropNotice>();
        while (_pendingDrops.TryDequeue(out var notice))
            list.Add(notice);
        return list;
    }

    private void OnSessionTransportLost(long generationId, string reason)
    {
        SshConnectionGeneration? lostGen = null;
        SshProfileSnapshot? published = null;

        lock (_snapshotLock)
        {
            if (_snapshot.Generation is not { } active || active.GenerationId != generationId)
                return;

            if (!active.TryRevoke())
                return;

            lostGen = active;
            var lockedOut = _snapshot.RemoteOnlyProfile;
            var nextState = lockedOut ? SshConnectionState.LostLocked : SshConnectionState.Disconnected;
            var nextBar = lockedOut
                ? new SshStatusBarInfo(active.DisplayTarget, _snapshot.EffectiveMode, true, SshConnectionState.LostLocked)
                : null;

            published = _snapshot with
            {
                ProfileRevision = ++_profileRevision,
                State = nextState,
                Generation = null,
                StatusBarInfo = nextBar,
                SyncedWorkspace = null,
            };
            _snapshot = published;
            _volatileStatusBar = nextBar;
        }

        if (lostGen is not null && published is not null)
        {
            lostGen.Session.TransportLost -= OnSessionTransportLost;
            lostGen.CancelAndDisposeOffThread();

            ManagedSession? capturedOrigin = null;
            try { capturedOrigin = CaptureDropOrigin?.Invoke(); } catch { }

            var notice = new SshDropNotice(
                generationId,
                lostGen.DisplayTarget,
                TerminalSanitizer.SanitizeSingleLine(reason, 200),
                published.State == SshConnectionState.LostLocked,
                capturedOrigin);
            _pendingDrops.Enqueue(notice);

            _ = Task.Run(() => SafeDisposeSessionAsync(lostGen.Session));
            NotifyDropObservedSafe(notice);
            NotifyStateChangedSafe(published);
        }
    }

    /// <summary>Bounded idempotent abort signal for <see cref="AppDomain.ProcessExit"/>.</summary>
    public void DisposeSyncBestEffort()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _lifetimeCts.Cancel(); } catch { }

        SshConnectionGeneration? gen;
        lock (_snapshotLock)
        {
            gen = _snapshot.Generation;
            gen?.TryRevoke();
            _snapshot = _snapshot with
            {
                ProfileRevision = ++_profileRevision,
                State = SshConnectionState.Disconnected,
                Generation = null,
                StatusBarInfo = null,
                SyncedWorkspace = null,
            };
            _volatileStatusBar = null;
        }

        if (gen is not null)
        {
            gen.Session.TransportLost -= OnSessionTransportLost;
            gen.CancelAndDisposeOffThread();
            try { gen.Session.RevokeAndAbort(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _lifetimeCts.Cancel(); } catch { }

        // Drain any in-flight transition cleanly (bounded wait) before finalizing!
        var acquired = false;
        try
        {
            acquired = await _transitionGate.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch { }

        SshConnectionGeneration? gen;
        lock (_snapshotLock)
        {
            gen = _snapshot.Generation;
            gen?.TryRevoke();
            _snapshot = _snapshot with
            {
                ProfileRevision = ++_profileRevision,
                State = SshConnectionState.Disconnected,
                Generation = null,
                RemoteOnlyProfile = false,
                StatusBarInfo = null,
                SyncedWorkspace = null,
            };
            _volatileStatusBar = null;
        }

        if (gen is not null)
        {
            gen.Session.TransportLost -= OnSessionTransportLost;
            gen.CancelAndDisposeOffThread();
            await SafeDisposeSessionAsync(gen.Session).ConfigureAwait(false);
        }

        if (acquired)
            _transitionGate.Release();

        _lifetimeCts.Dispose();
    }

    private void NotifyStateChangedSafe(SshProfileSnapshot snapshot)
    {
        var handler = StateChanged;
        if (handler is null)
            return;
        foreach (Action<SshProfileSnapshot> subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber(snapshot);
            }
            catch
            {
                // Subscriber faults must never mask committed transitions or crash transport callbacks.
            }
        }
    }

    private void NotifyDropObservedSafe(SshDropNotice notice)
    {
        var handler = DropObserved;
        if (handler is null)
            return;
        foreach (Action<SshDropNotice> subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber(notice);
            }
            catch
            {
                // Subscriber faults must never crash transport callbacks.
            }
        }
    }

    private static string FormatDisplayTarget(SshResolvedConfig cfg)
    {
        var hostDisplay = cfg.HostName.Contains(':', StringComparison.Ordinal) ? $"[{cfg.HostName}]" : cfg.HostName;
        var portSuffix = cfg.Port != 22 ? $":{cfg.Port}" : string.Empty;
        return $"{cfg.User}@{hostDisplay}{portSuffix}";
    }

    private static async Task SafeDisposeSessionAsync(ISshSession session)
    {
        try
        {
            await Task.Run(() => session.DisposeAsync().AsTask())
                .WaitAsync(TimeSpan.FromSeconds(3))
                .ConfigureAwait(false);
        }
        catch
        {
            try { session.RevokeAndAbort(); } catch { }
        }
    }
}
