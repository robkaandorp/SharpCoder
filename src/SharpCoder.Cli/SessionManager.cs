using System.Text.Json;
using SharpCoder.SubAgents;

namespace SharpCoder.Cli;

/// <summary>
/// Foundation for automatic, managed sessions: resolves the current workdir's session from the
/// workspace registry, creates the folder layout, owns its single-writer lock, and atomically
/// maintains <c>latest.json</c>, compaction checkpoints, bounded event records and the metadata
/// manifest. Lifecycle commands (new, fork, open, rename and list) are implemented here;
/// artifact tools resolve their private <c>artifacts/</c> root through this class.
/// </summary>
internal sealed class SessionManager : IDisposable
{
    private readonly SharpCoderHome _home;
    private readonly CliOptions _options;
    private readonly string _cliVersion;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<DateTimeOffset> _localNow;
    private readonly string _workDirectory;
    private readonly string _workDirectoryKey;

    private readonly SemaphoreSlim _checkpointGate = new(1, 1);
    private readonly object _eventWritesLock = new();
    private readonly HashSet<Task> _pendingEventWrites = [];
    private ManagedSession? _active;
    private int? _pendingCheckpointNumber;
    private string? _pendingCheckpointFile;
    private int _lastRecordedMessageCount;
    private bool _disposed;

    /// <summary>
    /// Receives non-fatal checkpoint/event I/O warnings. The CLI wires this to its injected
    /// <c>ConsoleUi</c> so a failed checkpoint never fails an agent turn.
    /// </summary>
    public Action<string>? WarningSink { get; set; }

    /// <summary>
    /// Supplies the model currently selected in the REPL (which <c>/model</c> may have
    /// changed after startup). Prefer <see cref="LiveModelSettings"/> when all three model
    /// settings (model, reasoning, context window) are available.
    /// </summary>
    public Func<string?>? LiveModel { get; set; }

    /// <summary>
    /// Supplies the full live model settings snapshot (<c>/model</c>, <c>/reasoning</c>,
    /// <c>/context-window</c>) currently active in the REPL. Recorded into <c>session.json</c>
    /// on turns, compactions and REPL forks.
    /// </summary>
    public Func<ModelSettingsSnapshot>? LiveModelSettings { get; set; }

    /// <summary>
    /// Records one REPL model-settings change (<c>/model</c>, <c>/reasoning</c>,
    /// <c>/context-window</c>) as a bounded <c>settings_changed</c> row in
    /// <c>events.jsonl</c> and updates <c>session.json</c> so reopening the session restores
    /// the last model, reasoning level and context window that were in use. No-op without
    /// managed history; I/O failures only warn.
    /// </summary>
    public async Task RecordSettingsChangeAsync(
        string setting, string? previous, string? current, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(setting);
        var active = _active;
        if (!HistoryEnabled || active?.Manifest is null || active.Info.Directory is null)
            return;

        await TryAppendEventAsync(new SessionEventRecord
        {
            Kind = "settings_changed",
            TimestampUtc = _utcNow(),
            SessionId = active.Session.SessionId,
            Name = active.Manifest.DisplayName,
            Detail = SessionEventLog.Sanitize(
                $"{setting}: {previous ?? "default"} → {current ?? "default"}", SessionEventLog.MaxDetailChars),
        }, active.EventsPath).ConfigureAwait(false);

        var manifest = active.Manifest;
        var manifestUpdated = false;
        if (string.Equals(setting, "model", StringComparison.Ordinal))
        {
            manifest.Model = string.IsNullOrWhiteSpace(current) ? null : current.Trim();
            manifestUpdated = true;
        }
        else if (string.Equals(setting, "reasoning", StringComparison.Ordinal))
        {
            manifest.Reasoning = SessionModelSettings.NormalizeManifestReasoning(current);
            manifestUpdated = true;
        }
        else if (string.Equals(setting, "context-window", StringComparison.Ordinal) &&
                 int.TryParse(current, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var tokens) &&
                 tokens > 0)
        {
            manifest.ContextTokens = tokens;
            manifestUpdated = true;
        }

        if (manifestUpdated)
        {
            manifest.UpdatedAt = _utcNow();
            try
            {
                await AtomicFile.WriteJsonAsync(active.ManifestPath!, manifest, SessionJson.Options, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (IsMetadataError(ex))
            {
                TryWarn($"failed to record the session model settings: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Records the provider-resolved initial model into a newly created session's manifest when
    /// no explicit model was configured before client construction. Non-fatal on I/O errors.
    /// </summary>
    public async Task RecordInitialModelAsync(
        ManagedSession session, string? resolvedModel, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!HistoryEnabled ||
            session.Manifest is null ||
            session.ManifestPath is null ||
            !string.IsNullOrWhiteSpace(session.Manifest.Model) ||
            string.IsNullOrWhiteSpace(resolvedModel))
        {
            return;
        }

        session.Manifest.Model = resolvedModel.Trim();
        session.Manifest.UpdatedAt = _utcNow();
        try
        {
            await AtomicFile.WriteJsonAsync(session.ManifestPath, session.Manifest, SessionJson.Options, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsMetadataError(ex))
        {
            TryWarn($"failed to record the session model: {ex.Message}");
        }
    }

    public SessionManager(
        SharpCoderHome home,
        CliOptions options,
        string cliVersion,
        Func<DateTimeOffset>? utcNow = null,
        Func<DateTimeOffset>? localNow = null)
    {
        _home = home;
        _options = options;
        _cliVersion = cliVersion;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _localNow = localNow ?? (() => DateTimeOffset.Now);
        _workDirectory = Path.GetFullPath(options.WorkDirectory);
        _workDirectoryKey = WorkspacePaths.Canonicalize(_workDirectory);
    }

    /// <summary>True when registry/session files may be read and written.</summary>
    public bool HistoryEnabled => !_options.NoSessionHistory;

    /// <summary>The session loaded or created by <see cref="LoadOrCreateAsync"/>.</summary>
    public ManagedSession? Active => _active;

    /// <summary>Resolved SharpCoder home, used as the private root for new session directories.</summary>
    public string HomePath => _home.Path;

    /// <summary>The directory that contains all managed session folders.</summary>
    public string SessionsPath => _home.SessionsPath;

    /// <summary>Name of the active managed session, or null in ephemeral mode.</summary>
    public string? ActiveSessionName => _active?.Info.Name;

    /// <summary>Folder of the active managed session, or null in ephemeral mode.</summary>
    public string? ActiveSessionDirectory => _active?.Directory;

    /// <summary>Private artifact root exposed to the CLI-only session tools.</summary>
    public string? ActiveArtifactsDirectory => _active?.ArtifactsDirectory;

    /// <summary>Numbered checkpoint/snapshot folder used by bounded history search.</summary>
    public string? ActiveContextDirectory => _active?.ContextDirectory;

    /// <summary>Checkpoint metadata JSONL path used by bounded history search.</summary>
    public string? ActiveCheckpointsPath => _active?.CheckpointsPath;

    /// <summary>Event metadata JSONL path used by bounded history search.</summary>
    public string? ActiveEventsPath => _active?.EventsPath;

    /// <summary>Resumes the workdir's latest session, or creates one while preserving old files.</summary>
    public async Task<ManagedSession> LoadOrCreateAsync(CancellationToken ct = default)
    {
        if (_active is not null)
            return _active;

        if (!HistoryEnabled)
        {
            _active = ManagedSession.Ephemeral(_home, AgentSession.Create());
            return _active;
        }

        // --fork branches from the workdir's current session or the --open source. --new
        // deliberately skips the resume path (and --open), while --open alone selects a named
        // folder instead of the registry's current pointer. All own their own registry lock.
        if (_options.ForkSessionRequested)
            return await ForkAsync(_options.ForkSessionName, _options.OpenSessionName, ct)
                .ConfigureAwait(false);
        if (_options.NewSessionRequested)
            return await NewAsync(_options.NewSessionName, ct).ConfigureAwait(false);
        if (_options.OpenSessionName is { } openName)
            return await OpenAsync(openName, ct).ConfigureAwait(false);

        EnsureDirectories();

        // Serialize registry reads/creation and session creation across CLI processes. The active
        // process releases this short-lived registry lock and keeps only its session .lock.
        using var registryLock = SessionLock.Acquire(_home.Path, "workspaces.lock");
        var (registry, registryWarning) = await LoadRegistryAsync(ct).ConfigureAwait(false);
        var warning = registryWarning;

        if (registry.Entries.TryGetValue(_workDirectoryKey, out var entry))
        {
            var (resumed, resumeWarning) = await TryLoadExistingAsync(entry.SessionName, warning, ct)
                .ConfigureAwait(false);
            if (resumed is not null)
            {
                try
                {
                    registry.Entries[_workDirectoryKey] = new WorkspaceRegistryEntry
                    {
                        SessionName = entry.SessionName,
                        UpdatedAt = _utcNow(),
                    };
                    await WriteRegistryAsync(registry, ct).ConfigureAwait(false);
                    _active = resumed;
                    _lastRecordedMessageCount = resumed.Session.MessageHistory.Count;
                    await RecordLifecycleEventAsync("session_restored", resumed, null, ct).ConfigureAwait(false);
                    await MaybePruneAsync(ct).ConfigureAwait(false);
                    return resumed;
                }
                catch
                {
                    if (ReferenceEquals(_active, resumed))
                        _active = null;
                    resumed.Dispose();
                    throw;
                }
            }
            warning = resumeWarning;
        }

        var created = await CreateSessionAsync(registry, explicitName: null, warning, ct)
            .ConfigureAwait(false);
        try
        {
            _active = created;
            _lastRecordedMessageCount = created.Session.MessageHistory.Count;
            await RecordLifecycleEventAsync("session_created", created, null, ct).ConfigureAwait(false);
            await MaybePruneAsync(ct).ConfigureAwait(false);
            return created;
        }
        catch
        {
            if (ReferenceEquals(_active, created))
                _active = null;
            created.Dispose();
            throw;
        }
    }

    /// <summary>Atomically replaces the current transcript and updates the manifest timestamp.</summary>
    /// <param name="recordLiveModel">
    /// Pass <see langword="true"/> after the session used the live model for a turn. The model
    /// setting is process-wide, so a session opened or resumed while another model was selected
    /// must record the model it actually ran with; <c>false</c> (a plain finalize) keeps the
    /// recorded model unchanged.
    /// </param>
    public async Task SaveLatestAsync(AgentSession session, CancellationToken ct = default, bool recordLiveModel = false)
    {
        if (!HistoryEnabled || _active?.LatestPath is null || _active.Manifest is null)
            return;
        if (!string.Equals(session.SessionId, _active.Session.SessionId, StringComparison.Ordinal))
            throw new InvalidOperationException("The active managed session no longer matches the agent session.");

        await SessionFileWriter.SaveAtomicAsync(session, _active.LatestPath, ct).ConfigureAwait(false);
        if (recordLiveModel)
            StampLiveModel(_active.Manifest);
        _active.Manifest.UpdatedAt = _utcNow();
        await AtomicFile.WriteJsonAsync(_active.ManifestPath!, _active.Manifest, SessionJson.Options, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Atomically replaces <c>latest.json</c> and updates the manifest timestamp on an explicit
    /// <paramref name="origin"/> session without re-reading <see cref="Active"/> across awaits.
    /// </summary>
    internal async Task SaveLatestForOriginAsync(
        ManagedSession origin,
        AgentSession session,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(session);
        if (!HistoryEnabled || origin.LatestPath is null || origin.Manifest is null || origin.ManifestPath is null)
            return;
        if (!string.Equals(session.SessionId, origin.Session.SessionId, StringComparison.Ordinal))
            throw new InvalidOperationException("The target AgentSession does not match the bound ManagedSession origin.");

        await SessionFileWriter.SaveAtomicAsync(session, origin.LatestPath, ct).ConfigureAwait(false);
        origin.Manifest.UpdatedAt = _utcNow();
        await AtomicFile.WriteJsonAsync(origin.ManifestPath, origin.Manifest, SessionJson.Options, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Resolves a model-supplied relative artifact path inside the active session folder.</summary>
    public string ResolveArtifactPath(string? relativePath) =>
        SessionArtifactPaths.Resolve(RequireArtifactsRoot(), relativePath);

    /// <summary>
    /// Resolves an artifact path inside an explicit session's folder. This is the origin-bound
    /// counterpart used by sub-agent tools, which must not follow a later REPL session switch.
    /// </summary>
    public string ResolveArtifactPath(ManagedSession session, string? relativePath)
    {
        ArgumentNullException.ThrowIfNull(session);
        var root = session.ArtifactsDirectory
                   ?? throw new InvalidOperationException("The session has no artifacts folder.");
        return SessionArtifactPaths.Resolve(Path.GetFullPath(root), relativePath);
    }

    /// <summary>
    /// Creates the private parent directories for an already-resolved artifact path and rechecks
    /// that no symlink/reparse point was introduced before the atomic write.
    /// </summary>
    public void EnsureArtifactParentDirectory(string artifactPath)
    {
        var root = EnsureArtifactsDirectory();
        EnsureArtifactParentDirectory(root, artifactPath);
    }

    /// <summary>
    /// Creates artifact parent directories under an explicit origin session's root, without
    /// consulting the live active session.
    /// </summary>
    public void EnsureArtifactParentDirectory(ManagedSession session, string artifactPath)
    {
        ArgumentNullException.ThrowIfNull(session);
        var root = session.ArtifactsDirectory
                   ?? throw new InvalidOperationException("The session has no artifacts folder.");
        root = Path.GetFullPath(root);
        SessionPermissions.CreateDirectory(root, _home.Path);
        EnsureArtifactParentDirectory(root, artifactPath);
    }

    private void EnsureArtifactParentDirectory(string root, string artifactPath)
    {
        var fullPath = Path.GetFullPath(artifactPath);
        if (!WorkspacePaths.IsAtOrUnder(fullPath, root))
            throw new ArgumentException("The artifact path escapes the session artifacts directory.");
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
            SessionPermissions.CreateDirectory(parent, _home.Path);
        if (!SessionArtifactPaths.HasNoReparsePoints(root, fullPath))
            throw new ArgumentException("The artifact path contains a symlink or reparse point.");
    }

    /// <summary>Appends a bounded, non-fatal artifact-write record to the active session's event log.</summary>
    public Task RecordArtifactWriteAsync(string relativePath, long bytes, CancellationToken ct = default)
    {
        _ = ct;
        if (!CanWriteMetadata())
            return Task.CompletedTask;
        return TryAppendEventAsync(new SessionEventRecord
        {
            Kind = "artifact_written",
            TimestampUtc = _utcNow(),
            SessionId = _active!.Session.SessionId,
            Name = _active.Manifest?.DisplayName,
            Detail = SessionEventLog.Sanitize(
                $"{relativePath} ({bytes} bytes)", SessionEventLog.MaxDetailChars),
        });
    }

    /// <summary>
    /// Appends a bounded, non-fatal artifact-write record to an explicit origin session's event
    /// log. A sub-agent started before a session switch keeps its event in that session.
    /// </summary>
    public Task RecordArtifactWriteAsync(
        ManagedSession origin, string relativePath, long bytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(origin);
        _ = ct;
        if (!CanWriteOriginMetadata(origin))
            return Task.CompletedTask;
        return TryAppendEventAsync(new SessionEventRecord
        {
            Kind = "artifact_written",
            TimestampUtc = _utcNow(),
            SessionId = origin.Session.SessionId,
            Name = origin.Manifest?.DisplayName,
            Detail = SessionEventLog.Sanitize(
                $"{relativePath} ({bytes} bytes)", SessionEventLog.MaxDetailChars),
        }, origin.EventsPath);
    }

    /// <summary>Appends a bounded, non-fatal artifact-deletion record to the active session's event log.</summary>
    public Task RecordArtifactDeletedAsync(string relativePath, long bytes, CancellationToken ct = default)
    {
        _ = ct;
        if (!CanWriteMetadata())
            return Task.CompletedTask;
        return TryAppendEventAsync(new SessionEventRecord
        {
            Kind = "artifact_deleted",
            TimestampUtc = _utcNow(),
            SessionId = _active!.Session.SessionId,
            Name = _active.Manifest?.DisplayName,
            Detail = SessionEventLog.Sanitize(
                $"{relativePath} ({bytes} bytes)", SessionEventLog.MaxDetailChars),
        });
    }

    /// <summary>
    /// Appends a bounded, non-fatal artifact-deletion record to an explicit origin session.
    /// </summary>
    public Task RecordArtifactDeletedAsync(
        ManagedSession origin, string relativePath, long bytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(origin);
        _ = ct;
        if (!CanWriteOriginMetadata(origin))
            return Task.CompletedTask;
        return TryAppendEventAsync(new SessionEventRecord
        {
            Kind = "artifact_deleted",
            TimestampUtc = _utcNow(),
            SessionId = origin.Session.SessionId,
            Name = origin.Manifest?.DisplayName,
            Detail = SessionEventLog.Sanitize(
                $"{relativePath} ({bytes} bytes)", SessionEventLog.MaxDetailChars),
        }, origin.EventsPath);
    }

    /// <summary>
    /// Quiesces child-originated writes before a session-folder operation that must not race an
    /// artifact operation or lifecycle append. The caller holds the old owner lock; this awaits
    /// in-flight event writes and waits for artifact mutations already admitted by the origin to
    /// finish. New operations fail closed while the transition flag is set.
    /// </summary>
    public async Task<IDisposable> BeginSessionFolderTransitionAsync(
        ManagedSession origin, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(origin);

        lock (origin.TransitionSync)
        {
            if (origin.IsTransitioning)
                throw new InvalidOperationException("The session folder is already changing.");
        }

        // Let writes that began under the old folder state finish before blocking new ones.
        // This is done BEFORE setting IsTransitioning: a lifecycle write that arrives later
        // would wait for the transition and must not be part of this drain set.
        await DrainPendingEventWritesAsync(ct).ConfigureAwait(false);

        lock (origin.TransitionSync)
        {
            if (origin.IsTransitioning)
                throw new InvalidOperationException("The session folder is already changing.");
            origin.IsTransitioning = true;
            origin.TransitionReleasedSignal = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }

        var entered = false;
        try
        {
            // The transition flag is observed under the same lock used by both artifact and
            // lifecycle write admission, so no new write can slip in after this point. Writes
            // that were already admitted are counted by ActiveFolderWrites and must finish before
            // the move; lifecycle writes that arrive later wait for the transition to end, then
            // resolve their path against the committed folder.
            await WaitForOriginFolderWritesAsync(origin, ct).ConfigureAwait(false);
            entered = true;
            return new TransitionScope(origin);
        }
        finally
        {
            if (!entered)
                EndSessionFolderTransition(origin);
        }
    }

    /// <summary>Releases the transition gate after a successful folder operation.</summary>
    public static void EndSessionFolderTransition(ManagedSession origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        TaskCompletionSource? released;
        lock (origin.TransitionSync)
        {
            if (!origin.IsTransitioning)
                return;
            origin.IsTransitioning = false;
            released = origin.TransitionReleasedSignal;
            origin.TransitionReleasedSignal = null;
        }
        released?.TrySetResult();
    }

    /// <summary>
    /// Admits an artifact mutation against <paramref name="origin"/> under the same per-session
    /// transition lock used by lifecycle writes. Fails closed when the session is retired, no
    /// longer owns its lock, or is transitioning its folder; callers must resolve artifact paths
    /// only AFTER acquiring this lease.
    /// </summary>
    internal static IDisposable EnterOriginArtifactWrite(ManagedSession origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        lock (origin.TransitionSync)
        {
            if (origin.IsRetired || origin.Lock is null)
            {
                throw new InvalidOperationException(
                    "the session is no longer active or owned by this CLI.");
            }
            if (origin.IsTransitioning)
            {
                throw new InvalidOperationException(
                    "the session folder is changing; retry the artifact operation after it completes.");
            }

            origin.ActiveFolderWrites++;
            return new FolderWriteScope(origin);
        }
    }

    private static async Task WaitForOriginFolderWritesAsync(ManagedSession origin, CancellationToken ct)
    {
        while (true)
        {
            TaskCompletionSource? idle;
            lock (origin.TransitionSync)
            {
                if (origin.ActiveFolderWrites == 0)
                    return;
                idle = origin.FolderWritesIdleSignal;
                if (idle is null)
                {
                    idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    origin.FolderWritesIdleSignal = idle;
                }
            }
            await idle.Task.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task<IDisposable?> EnterOriginLifecycleWriteAsync(
        ManagedSession origin, CancellationToken ct)
    {
        while (true)
        {
            TaskCompletionSource? released;
            lock (origin.TransitionSync)
            {
                if (origin.IsRetired || origin.Lock is null)
                    return null;
                if (!origin.IsTransitioning)
                {
                    origin.ActiveFolderWrites++;
                    return new FolderWriteScope(origin);
                }
                released = origin.TransitionReleasedSignal;
                if (released is null)
                {
                    released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    origin.TransitionReleasedSignal = released;
                }
            }
            await released.Task.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private sealed class FolderWriteScope(ManagedSession origin) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            TaskCompletionSource? idle = null;
            lock (origin.TransitionSync)
            {
                origin.ActiveFolderWrites--;
                if (origin.ActiveFolderWrites == 0)
                {
                    idle = origin.FolderWritesIdleSignal;
                    origin.FolderWritesIdleSignal = null;
                }
            }
            idle?.TrySetResult();
        }
    }

    private sealed class TransitionScope(ManagedSession origin) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            EndSessionFolderTransition(origin);
        }
    }

    /// <summary>Appends a bounded, non-fatal user-question record to the active session's event log.</summary>
    public Task RecordUserQuestionAsync(
        UserQuestionRequest request,
        UserQuestionResult result,
        CancellationToken ct = default)
    {
        _ = ct;
        if (!CanWriteMetadata())
            return Task.CompletedTask;
        var status = result.Status == UserQuestionStatus.Cancelled ? "cancelled" : "answered";
        return TryAppendEventAsync(new SessionEventRecord
        {
            Kind = "user_question",
            TimestampUtc = _utcNow(),
            SessionId = _active!.Session.SessionId,
            Name = SessionEventLog.Sanitize(request.DisplaySubject, QuestionRequestValidator.MaxTitleChars),
            Detail = SessionEventLog.Sanitize(
                $"{request.KindWireName}:{status}", SessionEventLog.MaxDetailChars),
            UserInput = SessionEventLog.Sanitize(
                result.ToCompactSummary(SessionEventLog.MaxPreviewChars), SessionEventLog.MaxPreviewChars),
        });
    }

    /// <summary>
    /// Appends a bounded, non-fatal sub-agent lifecycle record (<c>sub_agent_started</c> or
    /// <c>sub_agent_completed</c>) to the active session's event log.
    /// </summary>
    public Task RecordSubAgentEventAsync(SubAgentInfo info, CancellationToken ct = default)
    {
        _ = ct;
        if (!CanWriteMetadata() || info is null || string.IsNullOrEmpty(info.Id))
            return Task.CompletedTask;
        return TryAppendEventAsync(BuildSubAgentEvent(_active!, info, _utcNow()), _active!.EventsPath);
    }

    /// <summary>
    /// Appends a bounded, non-fatal sub-agent lifecycle record to the session that was active
    /// when the sub-agent started, even if the REPL switched to another session while it ran.
    /// Returns the actual append task so callers can observe/drain it before releasing the
    /// origin session's lock.
    /// </summary>
    public async Task RecordSubAgentEventAsync(
        ManagedSession origin, SubAgentInfo info, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (!CanWriteOriginMetadata(origin) || info is null || string.IsNullOrEmpty(info.Id))
            return;

        // Wait out a rename/switch instead of capturing a path that is about to move. Once the
        // transition ends, origin.Info points at the committed folder, so a queued completion
        // lands in the renamed/new session rather than recreating the old directory. If the origin
        // was retired and its lock released, skip writing so we never touch an unowned session.
        using var writeLease = await EnterOriginLifecycleWriteAsync(origin, ct).ConfigureAwait(false);
        if (writeLease is null || !CanWriteOriginMetadata(origin))
            return;
        var path = origin.EventsPath;
        var record = BuildSubAgentEvent(origin, info, _utcNow());
        await TryAppendEventAsync(record, path).ConfigureAwait(false);
    }

    private SessionEventRecord BuildSubAgentEvent(ManagedSession session, SubAgentInfo info, DateTimeOffset now)
    {
        var started = info.Status == SubAgentStatus.Running;
        var elapsed = (info.CompletedAt ?? now) - info.StartedAt;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        var detail = $"{(started ? "running" : info.Status.ToString().ToLowerInvariant())} · " +
                     $"{SessionEventLog.Sanitize(info.Model, 60)} · {elapsed.TotalSeconds:0.0}s · " +
                     $"in={info.InputTokens ?? 0}/out={info.OutputTokens ?? 0}";
        var userInput = started ? info.Task : info.Error;
        return new SessionEventRecord
        {
            Kind = started ? "sub_agent_started" : "sub_agent_completed",
            TimestampUtc = now,
            SessionId = session.Session.SessionId,
            Name = SessionEventLog.Sanitize(info.Id, 60),
            RunKey = string.IsNullOrWhiteSpace(info.RunKey) ? null : SessionEventLog.Sanitize(info.RunKey, 64),
            Detail = SessionEventLog.Sanitize(detail, SessionEventLog.MaxDetailChars),
            UserInput = string.IsNullOrWhiteSpace(userInput)
                ? null
                : SessionEventLog.Sanitize(userInput, SessionEventLog.MaxPreviewChars),
        };
    }

    /// <summary>
    /// Appends a bounded, non-fatal SSH lifecycle record to the currently active session's
    /// <c>events.jsonl</c>. Used by synchronous foreground <c>/ssh</c> commands.
    /// </summary>
    public Task RecordSshEventAsync(
        string kind,
        string target,
        string? detail = null,
        string? reason = null,
        CancellationToken ct = default)
    {
        var active = _active;
        return active is null
            ? Task.CompletedTask
            : RecordSshEventAsync(active, kind, target, detail, reason, ct);
    }

    /// <summary>
    /// Appends a bounded, non-fatal SSH lifecycle record (<c>ssh_connected</c>,
    /// <c>ssh_disconnected</c>, <c>ssh_lost</c>, <c>ssh_mode_changed</c>,
    /// <c>ssh_sandbox_changed</c>, <c>ssh_workdir_changed</c>) to an explicit <paramref name="origin"/>
    /// session's <c>events.jsonl</c> (skipping retired/unowned origins and never falling back to
    /// <see cref="Active"/>).
    /// </summary>
    public async Task RecordSshEventAsync(
        ManagedSession origin,
        string kind,
        string target,
        string? detail = null,
        string? reason = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        if (!HistoryEnabled)
            return;

        if (!CanWriteOriginMetadata(origin))
            return;

        using var writeLease = await EnterOriginLifecycleWriteAsync(origin, ct).ConfigureAwait(false);
        if (writeLease is null || !CanWriteOriginMetadata(origin))
            return;

        var safeTarget = TerminalSanitizer.SanitizeSingleLine(target, 128);
        var safeDetail = string.IsNullOrWhiteSpace(detail)
            ? null
            : SessionEventLog.Sanitize(TerminalSanitizer.SanitizeSingleLine(detail, SessionEventLog.MaxDetailChars), SessionEventLog.MaxDetailChars);
        var safeReason = string.IsNullOrWhiteSpace(reason)
            ? null
            : SessionEventLog.Sanitize(TerminalSanitizer.SanitizeSingleLine(reason, 128), 128);

        await TryAppendEventAsync(new SessionEventRecord
        {
            Kind = kind,
            TimestampUtc = _utcNow(),
            SessionId = origin.Session.SessionId,
            Name = SessionEventLog.Sanitize(safeTarget, 128),
            Reason = safeReason,
            Detail = safeDetail,
        }, origin.EventsPath).ConfigureAwait(false);
    }

    private bool CanWriteOriginMetadata(ManagedSession session) =>
        HistoryEnabled &&
        !session.IsRetired &&
        session.Lock is not null &&
        session.Manifest is not null &&
        session.Info.Directory is not null;

    /// <summary>
    /// Tracks an event-write task started by a lifecycle observer. Session switches call
    /// <see cref="DrainPendingEventWritesAsync"/> before releasing the old session lock so a
    /// late append cannot race the transition.
    /// </summary>
    public void TrackBackgroundEventWrite(Task task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.IsCompleted)
            return;
        lock (_eventWritesLock)
            _pendingEventWrites.Add(task);

        // Observe faults immediately and remove completed entries, so a long-lived session does
        // not retain every event write forever. Drain still picks up anything still in flight.
        _ = task.ContinueWith(
            static (completed, state) =>
            {
                var (owner, tracked) = ((SessionManager, Task))state!;
                lock (owner._eventWritesLock)
                    owner._pendingEventWrites.Remove(tracked);
                _ = completed.Exception; // observed; writes are non-fatal by contract
            },
            (this, task),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Awaits all event writes accepted so far. Each observer uses an origin-bound session, so
    /// draining here cannot redirect a write to whichever session happens to be active later.
    /// </summary>
    public async Task DrainPendingEventWritesAsync(CancellationToken ct = default)
    {
        while (true)
        {
            Task[] pending;
            lock (_eventWritesLock)
                pending = _pendingEventWrites.ToArray();
            if (pending.Length == 0)
                return;
            try
            {
                await Task.WhenAll(pending).WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Event writes are non-fatal by contract; a fault here must not block a switch.
            }
            lock (_eventWritesLock)
            {
                foreach (var done in pending)
                    _pendingEventWrites.Remove(done);
            }
        }
    }

    private string RequireArtifactsRoot()
    {
        if (!HistoryEnabled || _active?.ArtifactsDirectory is not { } root)
            throw new InvalidOperationException("Session artifact tools are disabled for this run.");
        return Path.GetFullPath(root);
    }

    private string EnsureArtifactsDirectory()
    {
        var root = RequireArtifactsRoot();
        SessionPermissions.CreateDirectory(root, _home.Path);
        return root;
    }

    /// <summary>
    /// Ensures <c>&lt;session&gt;/artifacts/attachments/</c> exists for <paramref name="session"/>
    /// through the pinned no-follow boundary while holding the session's transition write lease.
    /// </summary>
    internal string? EnsureAttachmentsDirectory(ManagedSession? session)
    {
        if (!HistoryEnabled || session?.Directory is null)
            return null;
        using var lease = EnterOriginArtifactWrite(session);
        return SessionAttachmentStore.EnsureDirectory(session, _home.Path);
    }

    /// <summary>
    /// Persists an attachment offloaded during compaction into an explicit <paramref name="origin"/>
    /// session's <c>artifacts/attachments/</c> folder after verifying session identity. Returns
    /// <see langword="null"/> when history is disabled or the compacting session does not match
    /// <paramref name="origin"/>.
    /// </summary>
    internal async Task<string?> SaveOffloadedAttachmentAsync(
        ManagedSession origin,
        string? expectedSessionId,
        Microsoft.Extensions.AI.DataContent dataContent,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (!HistoryEnabled || origin.Directory is null || origin.ArtifactsDirectory is null)
            return null;

        if (!string.IsNullOrWhiteSpace(expectedSessionId) &&
            !string.Equals(origin.Session.SessionId, expectedSessionId, StringComparison.Ordinal))
        {
            // Never write an attachment from one AgentSession into a different session's folder.
            return null;
        }

        var bytes = dataContent.Data.ToArray();
        if (bytes.Length == 0 || bytes.Length > SessionAttachmentStore.MaxAttachmentBytes)
            return null;

        using var lease = EnterOriginArtifactWrite(origin);
        var stored = await SessionAttachmentStore.SaveAsync(
            origin,
            _home.Path,
            bytes,
            dataContent.MediaType,
            dataContent.Name,
            ct).ConfigureAwait(false);
        return stored.RelativePath;
    }

    /// <summary>
    /// Loads a <c>artifacts/attachments/&lt;file&gt;</c> selector from <paramref name="origin"/>
    /// through the pinned no-follow boundary while holding a folder transition lease.
    /// </summary>
    /// <summary>
    /// Loads a <c>artifacts/attachments/&lt;file&gt;</c> selector from <paramref name="origin"/>
    /// through the pinned no-follow boundary while holding a folder transition lease, returning a
    /// typed outcome status.
    /// </summary>
    internal async Task<SessionAttachmentLoadResult> LoadOriginAttachmentSelectorDetailedAsync(
        ManagedSession origin,
        string selector,
        bool includeHeif,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (!HistoryEnabled || origin.Directory is null)
        {
            if (SessionAttachmentStore.TryExtractSelectorLeaf(selector, out _, out var err))
                return new SessionAttachmentLoadResult(
                    SessionAttachmentLoadStatus.UnsafeOrInvalid,
                    null,
                    "Session attachments are unavailable in --no-session-history mode.");
            if (err is not null)
                return new SessionAttachmentLoadResult(SessionAttachmentLoadStatus.UnsafeOrInvalid, null, err);
            return new SessionAttachmentLoadResult(SessionAttachmentLoadStatus.NotFound, null, null);
        }

        using var lease = EnterOriginArtifactWrite(origin);
        return await SessionAttachmentStore.TryLoadSelectorDetailedAsync(
            origin,
            _home.Path,
            selector,
            includeHeif,
            ct).ConfigureAwait(false);
    }

    internal async Task<ImageAttachment?> LoadOriginAttachmentSelectorAsync(
        ManagedSession origin,
        string selector,
        bool includeHeif,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (!HistoryEnabled || origin.Directory is null)
        {
            if (SessionAttachmentStore.TryExtractSelectorLeaf(selector, out _, out var err))
                throw new InvalidOperationException("Session attachments are unavailable in --no-session-history mode.");
            if (err is not null)
                throw new InvalidOperationException(err);
            return null;
        }

        using var lease = EnterOriginArtifactWrite(origin);
        return await SessionAttachmentStore.TryLoadSelectorAsync(
            origin,
            _home.Path,
            selector,
            includeHeif,
            ct).ConfigureAwait(false);
    }

    /// <summary>Appends a bounded, non-fatal <c>attachments_offloaded</c> record to the session event log.</summary>
    public Task RecordAttachmentsOffloadedAsync(
        ManagedSession origin,
        int savedCount,
        int failedCount,
        string targetModel,
        IReadOnlyList<string> mediaTypes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(origin);
        _ = ct;
        if (!CanWriteOriginMetadata(origin))
            return Task.CompletedTask;

        var safeModel = SessionAttachmentOffloader.SanitizeSingleLine(targetModel, 100);
        if (safeModel.Length == 0)
            safeModel = "active model";
        var normalizedTypes = mediaTypes
            .Select(ImageAttachmentValidation.NormalizeBaseMediaType)
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var types = normalizedTypes.Count == 0 ? "unknown" : string.Join(",", normalizedTypes);
        var failPart = failedCount > 0 ? $", {failedCount} failed" : string.Empty;
        var detail = SessionAttachmentOffloader.SanitizeSingleLine(
            $"{savedCount} moved{failPart} for {safeModel} ({types})",
            SessionEventLog.MaxDetailChars);
        return TryAppendEventAsync(new SessionEventRecord
        {
            Kind = "attachments_offloaded",
            TimestampUtc = _utcNow(),
            SessionId = origin.Session.SessionId,
            Name = origin.Manifest?.DisplayName,
            Detail = detail,
        }, origin.EventsPath);
    }

    /// <summary>
    /// Prepared destination for a two-phase session open. Owns both the registry lock and the
    /// destination session lock until the caller commits it or disposes the preparation, so a
    /// concurrent rename or registry writer cannot race between preparation and commit.
    /// </summary>
    internal sealed class PreparedSessionSwitch(
        SessionManager owner,
        ManagedSession session,
        SessionLock? registryLock = null) : IDisposable
    {
        private SessionLock? _registryLock = registryLock;
        private int _disposed;

        internal SessionManager Owner { get; } = owner;
        internal ManagedSession Session { get; } = session;
        internal SessionLock? RegistryLock => _registryLock;
        internal bool Committed { get; set; }

        internal void ReleaseRegistryLock()
        {
            Interlocked.Exchange(ref _registryLock, null)?.Dispose();
        }

        public void Dispose()
        {
            ReleaseRegistryLock();
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            if (!Committed)
                Session.Dispose();
        }
    }

    /// <summary>
    /// Creates a fresh managed session and points this workdir at it. A live session is finalized
    /// by the caller first; its owner lock is released only after the new folder is complete.
    /// </summary>
    public async Task<ManagedSession> NewAsync(
        string? explicitName,
        CancellationToken ct = default,
        Action<ManagedSession>? onCommitted = null)
    {
        RequireHistory();
        EnsureDirectories();

        ManagedSession created;
        using (var registryLock = SessionLock.Acquire(_home.Path, "workspaces.lock"))
        {
            var (registry, warning) = await LoadRegistryAsync(ct).ConfigureAwait(false);
            created = await CreateSessionAsync(registry, explicitName, warning, ct).ConfigureAwait(false);
            ReplaceActive(created, () => onCommitted?.Invoke(created));
            _lastRecordedMessageCount = 0;
        }

        // Post-commit bookkeeping must never honour the command's cancellation token or invalidate
        // the already-committed session/agent swap.
        try
        {
            await RecordLifecycleEventAsync("session_created", created, null, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            TryWarn($"failed to record session-created event: {ex.Message}");
        }
        await MaybePruneAsync(CancellationToken.None).ConfigureAwait(false);
        return created;
    }

    /// <summary>
    /// Branches a managed session into a new folder and <see cref="AgentSession"/> identity while
    /// preserving every regular source file as history. The workdir registry is pointed at the
    /// fork; the source folder and its identity remain unchanged. A <paramref name="sourceName"/>
    /// selects a named source (used by <c>--fork --open &lt;name&gt;</c>); otherwise the active
    /// REPL session or the workdir's registry entry is used.
    /// </summary>
    public async Task<ManagedSession> ForkAsync(
        string? explicitName,
        string? sourceName = null,
        CancellationToken ct = default,
        Action<ManagedSession>? onCommitted = null)
    {
        RequireHistory();
        EnsureDirectories();

        using var registryLock = SessionLock.Acquire(_home.Path, "workspaces.lock");
        var (registry, _) = await LoadRegistryAsync(ct).ConfigureAwait(false);
        ManagedSession? source = null;
        ManagedSession? created = null;
        var sourceIsExternal = false;
        var committed = false;
        try
        {
            source = await ResolveForkSourceAsync(sourceName, registry, ct).ConfigureAwait(false);
            sourceIsExternal = !ReferenceEquals(source, _active);
            created = await CreateForkFolderAsync(source, explicitName, ct).ConfigureAwait(false);

            registry.Entries[_workDirectoryKey] = new WorkspaceRegistryEntry
            {
                SessionName = created.Manifest!.Name,
                UpdatedAt = _utcNow(),
            };
            await WriteRegistryAsync(registry, ct).ConfigureAwait(false);

            // Commit point: publish Active + agent swap atomically before releasing the source lock.
            ReplaceActive(created, () =>
            {
                committed = true;
                onCommitted?.Invoke(created);
            });
            return created;
        }
        catch
        {
            if (!committed)
            {
                created?.Dispose();
                if (created?.Info.Directory is { } directory && Directory.Exists(directory))
                    TryDeleteTempDirectory(directory);
            }
            throw;
        }
        finally
        {
            if (sourceIsExternal)
                source?.Dispose();
        }
    }

    private async Task<ManagedSession> ResolveForkSourceAsync(
        string? sourceName,
        WorkspaceRegistry registry,
        CancellationToken ct)
    {
        if (sourceName is { } explicitSource)
        {
            var requested = SessionNaming.ValidateExplicit(explicitSource);
            if (_active?.Manifest is { } activeManifest &&
                string.Equals(activeManifest.Name, requested.Canonical, StringComparison.Ordinal))
            {
                return _active;
            }

            var directory = WorkspacePaths.GetSessionDirectory(_home.SessionsPath, requested.Canonical);
            if (!Directory.Exists(directory))
            {
                throw new ArgumentException(
                    $"Managed session '{requested.DisplayName}' was not found. " +
                    "Use /session list to see available sessions, or --new to start one.");
            }

            var (namedSource, _) = await TryLoadExistingAsync(requested.Canonical, null, ct)
                .ConfigureAwait(false);
            return namedSource ?? throw new InvalidOperationException(
                $"Managed session '{requested.DisplayName}' is missing or unreadable; its files were preserved. " +
                "Use --new to start one, or /session list to choose another source.");
        }

        if (_active is not null)
            return _active;

        if (!registry.Entries.TryGetValue(_workDirectoryKey, out var entry) ||
            string.IsNullOrWhiteSpace(entry.SessionName))
        {
            throw new InvalidOperationException(
                "There is no managed session to fork for this workdir. " +
                "Use --new to start one, or --open <name> to choose a fork source.");
        }

        var (source, _) = await TryLoadExistingAsync(entry.SessionName, null, ct)
            .ConfigureAwait(false);
        return source ?? throw new InvalidOperationException(
            "The current managed session is missing or unreadable; its files were preserved. " +
            "Use --new to start one, or --open <name> to choose another source.");
    }

    private async Task<ManagedSession> CreateForkFolderAsync(
        ManagedSession source,
        string? explicitName,
        CancellationToken ct)
    {
        if (source.Info.Directory is not { } sourceDirectory ||
            source.Manifest is not { } sourceManifest ||
            source.LatestPath is not { } sourceLatestPath)
        {
            throw new InvalidOperationException("The fork source has no managed-session folder to copy.");
        }
        if (!File.Exists(sourceLatestPath))
            throw new InvalidOperationException("The fork source's latest.json is missing; its files were preserved.");

        var name = AllocateName(explicitName);
        var directory = WorkspacePaths.GetSessionDirectory(_home.SessionsPath, name.Canonical);
        var tempDirectory = Path.Combine(
            _home.SessionsPath,
            $".{name.Canonical}.{Guid.NewGuid():N}.tmp");
        SessionLock? targetLock = null;
        var moved = false;
        try
        {
            SessionPermissions.CreateDirectory(tempDirectory, _home.Path);
            CopyRegularSessionFiles(sourceDirectory, tempDirectory);

            var contextDirectory = Path.Combine(tempDirectory, "context");
            SessionPermissions.CreateDirectory(contextDirectory, _home.Path);
            var checkpointNumber = Math.Max(1, sourceManifest.NextCheckpoint);
            var forkSourceFileName = SessionNaming.FormatCheckpoint(checkpointNumber, "fork-source");
            var forkSourcePath = Path.Combine(contextDirectory, forkSourceFileName);
            File.Copy(sourceLatestPath, forkSourcePath, overwrite: false);
            SessionPermissions.SetUserOnlyFile(forkSourcePath);
            PreserveFileTimestamps(sourceLatestPath, forkSourcePath);

            var sourceSession = await AgentSession.LoadAsync(sourceLatestPath, ct).ConfigureAwait(false);
            var forkedSession = sourceSession.Fork();
            await SessionFileWriter.SaveAtomicAsync(
                forkedSession,
                Path.Combine(tempDirectory, "latest.json"),
                ct).ConfigureAwait(false);

            var manifestPath = Path.Combine(tempDirectory, "session.json");
            var manifestJson = await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<SessionManifest>(manifestJson, SessionJson.Options)
                ?? throw new InvalidDataException("The copied session manifest is empty.");
            var now = _utcNow();
            var sourceName = sourceManifest.Name.Length > 0 ? sourceManifest.Name : source.Info.Name ?? string.Empty;
            var sourceSessionId = sourceSession.SessionId;
            manifest.SchemaVersion = 1;
            manifest.Name = name.Canonical;
            manifest.DisplayName = name.DisplayName;
            manifest.SessionId = forkedSession.SessionId;
            manifest.CreatedAt = forkedSession.CreatedAt;
            manifest.UpdatedAt = now;
            manifest.WorkDirectory = _workDirectory;
            manifest.WorkDirectoryKey = _workDirectoryKey;
            if (ReferenceEquals(source, _active))
            {
                if (LiveModelSettings is { } liveSettings)
                {
                    var snap = liveSettings();
                    manifest.Model = snap.DisplayModel ?? _options.Model;
                    manifest.Reasoning = SessionModelSettings.FormatManifestReasoning(snap.Reasoning);
                    manifest.ContextTokens = snap.MaxContextTokens;
                }
                else if (LiveModel is { } live)
                {
                    manifest.Model = live() ?? _options.Model;
                }
            }
            else
            {
                // Startup --fork preserves the source session's model settings unless overridden
                // by explicit CLI flags, falling back to config/defaults for legacy manifests.
                var inherited = SessionModelSettings.ResolveForStartup(_options, sourceManifest, restoreFromSession: true);
                manifest.Model = inherited.Model;
                manifest.Reasoning = SessionModelSettings.FormatManifestReasoning(inherited.Reasoning);
                manifest.ContextTokens = inherited.MaxContextTokens;
            }
            manifest.CliVersion = _cliVersion;
            manifest.Latest = "latest.json";
            manifest.NextCheckpoint = checkpointNumber + 1;
            manifest.Retention = new SessionRetentionSnapshot
            {
                RetentionDays = _options.SessionRetentionDays,
                MaxCheckpoints = _options.SessionMaxCheckpoints,
            };
            manifest.Lineage = new SessionLineage
            {
                ForkedFromName = sourceName,
                ForkedFromSessionId = sourceSessionId,
                ForkedAt = now,
            };
            await AtomicFile.WriteJsonAsync(manifestPath, manifest, SessionJson.Options, ct)
                .ConfigureAwait(false);

            var relativeSnapshot = $"context/{forkSourceFileName}";
            await SessionEventLog.AppendAsync(
                Path.Combine(tempDirectory, "checkpoints.jsonl"),
                new CheckpointRecord
                {
                    Kind = "fork-source",
                    TimestampUtc = now,
                    Number = checkpointNumber,
                    File = relativeSnapshot,
                    Reason = "Fork",
                    Model = manifest.Model,
                    WorkDirectoryKey = manifest.WorkDirectoryKey,
                    SessionId = forkedSession.SessionId,
                    FromName = sourceName,
                    FromSessionId = sourceSessionId,
                    MessagesBefore = sourceSession.MessageHistory.Count,
                    TokensBefore = sourceSession.EstimatedContextTokens,
                },
                ct).ConfigureAwait(false);
            await SessionEventLog.AppendAsync(
                Path.Combine(tempDirectory, "events.jsonl"),
                new SessionEventRecord
                {
                    Kind = "session_forked",
                    TimestampUtc = now,
                    SessionId = forkedSession.SessionId,
                    Name = name.DisplayName,
                    Reason = "Fork",
                    Checkpoint = checkpointNumber,
                    File = relativeSnapshot,
                    Detail = SessionEventLog.Sanitize(
                        $"from {sourceName} ({sourceSessionId})", SessionEventLog.MaxDetailChars),
                    TotalMessages = forkedSession.MessageHistory.Count,
                },
                ct).ConfigureAwait(false);

            // A directory move is atomic and fails if another writer won the same name race.
            Directory.Move(tempDirectory, directory);
            moved = true;
            targetLock = SessionLock.Acquire(directory);
            var info = new ManagedSessionInfo(
                Name: name.DisplayName,
                Directory: directory,
                HomePath: _home.Path,
                HomeSource: _home.Source,
                HistoryEnabled: true,
                Restored: false,
                Warning: null);
            var managed = new ManagedSession
            {
                Session = forkedSession,
                Info = info,
                Manifest = manifest,
                Lock = targetLock,
            };
            targetLock = null;
            return managed;
        }
        catch
        {
            targetLock?.Dispose();
            if (moved)
                TryDeleteTempDirectory(directory);
            TryDeleteTempDirectory(tempDirectory);
            throw;
        }
    }

    /// <summary>
    /// Recursively copies regular files from a source session folder into a hidden target sibling.
    /// Transient <c>.lock</c>/<c>*.tmp</c> files and reparse points are excluded; relative paths,
    /// user-only modes and timestamps are preserved. The source folder is only read.
    /// </summary>
    private void CopyRegularSessionFiles(string sourceRoot, string targetRoot)
    {
        CopyDirectory([], targetRoot);

        void CopyDirectory(List<string> childSegments, string targetDirectory)
        {
            if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpenNested(
                    sourceRoot,
                    childSegments,
                    out var sourceDir,
                    createMissing: false,
                    trustedHomePath: _home.Path))
            {
                return;
            }

            using (sourceDir!)
            {
                SessionPermissions.CreateDirectory(targetDirectory, _home.Path);
                foreach (var entryPath in Directory.EnumerateFileSystemEntries(sourceDir.FullPath))
                {
                    var name = Path.GetFileName(entryPath);
                    if (string.IsNullOrWhiteSpace(name) ||
                        name.Equals(".lock", StringComparison.Ordinal) ||
                        name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // Open regular files strictly through the pinned no-follow handle so symlinks,
                    // dangling links, FIFOs, sockets, and device nodes are rejected at open time.
                    if (sourceDir.TryOpenRegularFileForRead(name, out var srcStream, out _))
                    {
                        using (srcStream!)
                        {
                            var destination = Path.Combine(targetDirectory, name);
                            var lastWriteUtc = File.GetLastWriteTimeUtc(srcStream.SafeFileHandle);
                            using (var dstStream = new FileStream(
                                       destination,
                                       FileMode.CreateNew,
                                       FileAccess.Write,
                                       FileShare.None,
                                       bufferSize: 16384))
                            {
                                srcStream.CopyTo(dstStream);
                            }
                            SessionPermissions.SetUserOnlyFile(destination);
                            try { File.SetLastWriteTimeUtc(destination, lastWriteUtc); } catch { }
                        }
                        continue;
                    }

                    // Recurse only into non-reparse-point child directories (verified again by
                    // TryOpenNested with O_DIRECTORY | O_NOFOLLOW).
                    if (Directory.Exists(entryPath) && !IsReparsePoint(entryPath))
                    {
                        var nextSegments = new List<string>(childSegments) { name };
                        CopyDirectory(nextSegments, Path.Combine(targetDirectory, name));
                    }
                }

                PreserveDirectoryTimestamps(sourceDir.FullPath, targetDirectory);
            }
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (IsMetadataError(ex))
        {
            return true; // Unreadable special entries are not regular files.
        }
    }

    private static void PreserveFileTimestamps(string source, string destination)
    {
        try
        {
            File.SetCreationTimeUtc(destination, File.GetCreationTimeUtc(source));
            File.SetLastAccessTimeUtc(destination, File.GetLastAccessTimeUtc(source));
            File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
        }
        catch (Exception ex) when (IsMetadataError(ex))
        {
            // Some filesystems do not expose creation/access times; the file contents are intact.
        }
    }

    private static void PreserveDirectoryTimestamps(string source, string destination)
    {
        try
        {
            Directory.SetCreationTimeUtc(destination, Directory.GetCreationTimeUtc(source));
            Directory.SetLastAccessTimeUtc(destination, Directory.GetLastAccessTimeUtc(source));
            Directory.SetLastWriteTimeUtc(destination, Directory.GetLastWriteTimeUtc(source));
        }
        catch (Exception ex) when (IsMetadataError(ex))
        {
            // Best effort: relative paths and regular file contents are the durable requirements.
        }
    }

    /// <summary>
    /// Opens an existing managed session by name (never a file path) and makes it current for
    /// this workdir. Missing or unreadable sessions fail with an actionable error; their files
    /// are never deleted or silently replaced.
    /// </summary>
    public async Task<ManagedSession> OpenAsync(string name, CancellationToken ct = default)
    {
        RequireHistory();
        EnsureDirectories();
        var requested = SessionNaming.ValidateExplicit(name);
        var directory = WorkspacePaths.GetSessionDirectory(_home.SessionsPath, requested.Canonical);
        if (!Directory.Exists(directory))
        {
            throw new ArgumentException(
                $"Managed session '{requested.DisplayName}' was not found. " +
                "Use /session list to see available sessions, or --new to start one.");
        }

        using var registryLock = SessionLock.Acquire(_home.Path, "workspaces.lock");
        var alreadyActive = _active is not null &&
            string.Equals(_active.Manifest?.Name, requested.Canonical, StringComparison.Ordinal);
        ManagedSession opened;
        if (alreadyActive)
        {
            // Re-opening the live session must not contend with our own owner lock.
            opened = _active!;
        }
        else
        {
            var (loaded, _) = await TryLoadExistingAsync(requested.Canonical, null, ct).ConfigureAwait(false);
            if (loaded is null)
            {
                throw new ArgumentException(
                    $"Managed session '{requested.DisplayName}' is missing or unreadable; its files were preserved. " +
                    "Use /session list to see available sessions, or --new to start one.");
            }
            opened = loaded;
        }

        try
        {
            var (registry, _) = await LoadRegistryAsync(ct).ConfigureAwait(false);
            registry.Entries[_workDirectoryKey] = new WorkspaceRegistryEntry
            {
                SessionName = requested.Canonical,
                UpdatedAt = _utcNow(),
            };
            await WriteRegistryAsync(registry, ct).ConfigureAwait(false);
            if (!alreadyActive)
            {
                ReplaceActive(opened, () =>
                {
                    _lastRecordedMessageCount = opened.Session.MessageHistory.Count;
                });
            }

            try
            {
                await RecordLifecycleEventAsync("session_opened", opened, null, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                TryWarn($"failed to record session-open event: {ex.Message}");
            }
            await MaybePruneAsync(CancellationToken.None).ConfigureAwait(false);
            return opened;
        }
        catch
        {
            if (!alreadyActive && !ReferenceEquals(_active, opened))
                opened.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Prepares a managed session switch by serializing named lookup and destination lock
    /// acquisition under <c>workspaces.lock</c> before the caller retires sub-agents or finalizes
    /// the current transcript. The returned prepared switch owns both <c>workspaces.lock</c> and
    /// the destination session lock until it is committed or disposed.
    /// </summary>
    internal async Task<PreparedSessionSwitch> PrepareOpenAsync(string name, CancellationToken ct = default)
    {
        RequireHistory();
        EnsureDirectories();
        var requested = SessionNaming.ValidateExplicit(name);
        var active = _active;
        if (active?.Manifest is { } manifest &&
            string.Equals(manifest.Name, requested.Canonical, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Session '{requested.DisplayName}' is already active.");
        }

        SessionLock? registryLock = null;
        try
        {
            registryLock = SessionLock.Acquire(_home.Path, "workspaces.lock");
            var directory = WorkspacePaths.GetSessionDirectory(_home.SessionsPath, requested.Canonical);
            if (!Directory.Exists(directory))
            {
                throw new ArgumentException(
                    $"Managed session '{requested.DisplayName}' was not found. " +
                    "Use /session list to see available sessions, or --new to start one.");
            }

            var (loaded, _) = await TryLoadExistingAsync(requested.Canonical, null, ct).ConfigureAwait(false);
            if (loaded is null)
            {
                throw new ArgumentException(
                    $"Managed session '{requested.DisplayName}' is missing or unreadable; its files were preserved. " +
                    "Use /session list to see available sessions, or --new to start one.");
            }

            var prepared = new PreparedSessionSwitch(this, loaded, registryLock);
            registryLock = null; // owned by prepared
            return prepared;
        }
        finally
        {
            registryLock?.Dispose();
        }
    }

    /// <summary>
    /// Commits a destination prepared by <see cref="PrepareOpenAsync"/>. Both the registry lock and
    /// destination lock were acquired during preparation; ownership and on-disk identity are
    /// revalidated before writing the registry and atomically swapping the active session (and
    /// invoking <paramref name="onCommitted"/>). Post-commit bookkeeping is nonessential and never
    /// invalidates the open session.
    /// </summary>
    internal async Task<ManagedSession> CommitPreparedOpenAsync(
        PreparedSessionSwitch prepared,
        CancellationToken ct = default,
        Action? onCommitted = null)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        if (!ReferenceEquals(prepared.Owner, this))
            throw new InvalidOperationException("The prepared session belongs to another manager.");
        if (prepared.Committed)
            throw new InvalidOperationException("The prepared session was already committed.");

        var opened = prepared.Session;
        var name = opened.Manifest?.Name
                   ?? throw new InvalidOperationException("The prepared session has no manifest.");
        SessionLock? fallbackRegistryLock = null;
        try
        {
            if (prepared.RegistryLock is { } heldRegistryLock)
            {
                if (!heldRegistryLock.VerifyOwnership())
                {
                    throw new SessionLockConflictException(
                        "The workspace registry lock is no longer owned by this CLI process.");
                }
            }
            else
            {
                fallbackRegistryLock = SessionLock.Acquire(_home.Path, "workspaces.lock");
            }

            // Revalidate destination ownership and folder identity at commit time.
            if (opened.Lock is null || !opened.Lock.VerifyOwnership())
            {
                throw new SessionLockConflictException(
                    $"Session lock for '{name}' is no longer owned by this CLI process.");
            }
            var expectedDirectory = WorkspacePaths.GetSessionDirectory(_home.SessionsPath, name);
            if (!Directory.Exists(expectedDirectory) ||
                !WorkspacePaths.Comparer.Equals(Path.GetFullPath(opened.Info.Directory ?? string.Empty), expectedDirectory))
            {
                throw new InvalidOperationException(
                    $"Managed session '{name}' moved or disappeared before commit.");
            }
            var manifestPath = Path.Combine(expectedDirectory, "session.json");
            if (!SessionFileBoundary.IsOwnedRegularFile(expectedDirectory, manifestPath))
            {
                throw new InvalidOperationException(
                    $"Managed session '{name}' manifest is missing or invalid before commit.");
            }
            var manifestJson = await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false);
            var diskManifest = JsonSerializer.Deserialize<SessionManifest>(manifestJson, SessionJson.Options);
            if (diskManifest is null ||
                !string.Equals(diskManifest.Name, name, StringComparison.Ordinal) ||
                !string.Equals(diskManifest.SessionId, opened.Session.SessionId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Managed session '{name}' changed on disk before commit.");
            }

            var (registry, _) = await LoadRegistryAsync(ct).ConfigureAwait(false);
            registry.Entries[_workDirectoryKey] = new WorkspaceRegistryEntry
            {
                SessionName = name,
                UpdatedAt = _utcNow(),
            };
            await WriteRegistryAsync(registry, ct).ConfigureAwait(false);

            // Commit point: publish Active, mark prepared.Committed and commit the prebuilt
            // replacement agent atomically BEFORE disposing the previous session's lock, so a
            // disposal failure can never trigger rollback of the committed destination.
            ReplaceActive(opened, () =>
            {
                _lastRecordedMessageCount = opened.Session.MessageHistory.Count;
                prepared.Committed = true;
                onCommitted?.Invoke();
            });
            return opened;
        }
        catch
        {
            if (!prepared.Committed)
                prepared.Dispose();
            throw;
        }
        finally
        {
            fallbackRegistryLock?.Dispose();
            prepared.ReleaseRegistryLock();
            if (prepared.Committed)
            {
                // The session is already open. Post-commit bookkeeping must never throw into
                // the caller and skip the agent rebind that completes the switch.
                try
                {
                    await RecordLifecycleEventAsync("session_opened", opened, null, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    TryWarn($"failed to record session-open event: {ex.Message}");
                }
                await MaybePruneAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Renames/moves the active session folder, updates <c>session.json</c> and every registry
    /// entry that pointed at the old name, and leaves the immutable
    /// <see cref="AgentSession.SessionId"/> and transcript untouched.
    /// </summary>
    public async Task<ManagedSessionInfo> RenameAsync(string newName, CancellationToken ct = default)
    {
        RequireHistory();
        var current = _active ?? throw new InvalidOperationException("There is no active managed session to rename.");
        if (current.Manifest is null || current.Info.Directory is null)
            throw new InvalidOperationException("The active in-memory session has no folder to rename.");

        var requested = SessionNaming.ValidateExplicit(newName);
        var oldName = current.Manifest.Name;
        var oldDisplayName = current.Manifest.DisplayName;
        var oldUpdatedAt = current.Manifest.UpdatedAt;
        var oldInfo = current.Info;
        var oldDirectory = current.Info.Directory!;
        var newDirectory = WorkspacePaths.GetSessionDirectory(_home.SessionsPath, requested.Canonical);
        if (string.Equals(requested.Canonical, oldName, StringComparison.Ordinal))
            throw new ArgumentException($"The session is already named '{oldDisplayName}'.");
        if (Directory.Exists(newDirectory))
        {
            throw new ArgumentException(
                $"Session '{requested.DisplayName}' already exists. Use /session list to choose another name.");
        }

        using var registryLock = SessionLock.Acquire(_home.Path, "workspaces.lock");
        if (Directory.Exists(newDirectory))
        {
            throw new ArgumentException(
                $"Session '{requested.DisplayName}' already exists. Use /session list to choose another name.");
        }
        var (registry, _) = await LoadRegistryAsync(ct).ConfigureAwait(false);
        var originalEntries = registry.Entries.ToDictionary(
            kvp => kvp.Key,
            kvp => new WorkspaceRegistryEntry
            {
                SessionName = kvp.Value.SessionName,
                UpdatedAt = kvp.Value.UpdatedAt,
            },
            WorkspacePaths.Comparer);

        var now = _utcNow();
        foreach (var key in originalEntries
                     .Where(kvp => string.Equals(kvp.Value.SessionName, oldName, StringComparison.Ordinal))
                     .Select(kvp => kvp.Key)
                     .ToArray())
        {
            registry.Entries[key] = new WorkspaceRegistryEntry
            {
                SessionName = requested.Canonical,
                UpdatedAt = now,
            };
        }

        // Windows will not move a directory while its .lock file is open, so release the owner
        // lock first and re-acquire it at the new path once the move and metadata writes succeed.
        // We hold workspaces.lock across the entire move, so no other process can concurrently
        // look up and lock either folder.
        var oldLock = current.Lock;
        oldLock?.Dispose();
        current.Lock = null;

        var moved = false;
        SessionLock? newLock = null;
        try
        {
            Directory.Move(oldDirectory, newDirectory);
            moved = true;
            current.Manifest.Name = requested.Canonical;
            current.Manifest.DisplayName = requested.DisplayName;
            current.Manifest.UpdatedAt = now;
            await AtomicFile.WriteJsonAsync(
                Path.Combine(newDirectory, "session.json"),
                current.Manifest,
                SessionJson.Options,
                ct).ConfigureAwait(false);
            await WriteRegistryAsync(registry, ct).ConfigureAwait(false);

            newLock = SessionLock.Acquire(newDirectory);
            var info = current.Info with { Name = requested.DisplayName, Directory = newDirectory };
            current.Info = info;
            current.Lock = newLock;
            newLock = null; // owned by current
            await RecordLifecycleEventAsync("session_renamed", current, requested.DisplayName, CancellationToken.None)
                .ConfigureAwait(false);
            return info;
        }
        catch
        {
            // Best-effort rollback: release only our own newly acquired lock (with its exact
            // acquisition token via Dispose), never delete another owner's lock, and restore the
            // old session folder and registry.
            try
            {
                newLock?.Dispose();
                if (moved && Directory.Exists(newDirectory) && !Directory.Exists(oldDirectory))
                    Directory.Move(newDirectory, oldDirectory);
                current.Manifest.Name = oldName;
                current.Manifest.DisplayName = oldDisplayName;
                current.Manifest.UpdatedAt = oldUpdatedAt;
                current.Info = oldInfo;
                await AtomicFile.WriteJsonAsync(
                    Path.Combine(oldDirectory, "session.json"),
                    current.Manifest,
                    SessionJson.Options,
                    CancellationToken.None).ConfigureAwait(false);
                await WriteRegistryAsync(
                    new WorkspaceRegistry { Entries = originalEntries },
                    CancellationToken.None).ConfigureAwait(false);
                current.Lock = SessionLock.Acquire(oldDirectory);
            }
            catch (Exception ex) when (IsMetadataError(ex))
            {
                // Never mask the original failure with a rollback failure.
            }
            throw;
        }
    }

    /// <summary>
    /// Lists metadata for sessions of the current workdir, or for every workdir with
    /// <paramref name="allWorkdirs"/>. Unreadable folders are skipped with a bounded warning;
    /// transcript contents are never read.
    /// </summary>
    public async Task<SessionListResult> ListAsync(bool allWorkdirs = false, CancellationToken ct = default)
    {
        RequireHistory();
        if (!Directory.Exists(_home.SessionsPath))
            return new SessionListResult(Array.Empty<SessionListEntry>(), null);

        var activeName = _active?.Manifest?.Name;
        var entries = new List<SessionListEntry>();
        var skipped = 0;
        foreach (var directory in Directory.EnumerateDirectories(_home.SessionsPath))
        {
            var name = Path.GetFileName(directory);
            if (!SessionNaming.IsValidFolderName(name, out _))
                continue; // hidden temp folders from an interrupted create are not sessions.

            try
            {
                var manifestPath = Path.Combine(directory, "session.json");
                if (!File.Exists(manifestPath))
                {
                    skipped++;
                    continue;
                }
                var json = await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false);
                var manifest = JsonSerializer.Deserialize<SessionManifest>(json, SessionJson.Options);
                if (manifest is null || manifest.SchemaVersion != 1 ||
                    !string.Equals(manifest.Name, name, StringComparison.Ordinal))
                {
                    skipped++;
                    continue;
                }

                var rawKey = string.IsNullOrWhiteSpace(manifest.WorkDirectoryKey)
                    ? manifest.WorkDirectory
                    : manifest.WorkDirectoryKey;
                var key = string.IsNullOrWhiteSpace(rawKey) ? string.Empty : WorkspacePaths.Canonicalize(rawKey);
                var currentWorkdir = key.Length > 0 && WorkspacePaths.Comparer.Equals(key, _workDirectoryKey);
                var isActive = string.Equals(name, activeName, StringComparison.Ordinal);
                if (!allWorkdirs && !currentWorkdir && !isActive)
                    continue;

                entries.Add(new SessionListEntry(
                    Name: manifest.Name,
                    DisplayName: string.IsNullOrEmpty(manifest.DisplayName) ? manifest.Name : manifest.DisplayName,
                    Directory: directory,
                    WorkDirectory: manifest.WorkDirectory,
                    CurrentWorkdir: currentWorkdir,
                    UpdatedAt: manifest.UpdatedAt,
                    SessionId: manifest.SessionId,
                    Active: isActive));
            }
            catch (Exception ex) when (IsMetadataError(ex))
            {
                skipped++;
            }
        }

        var ordered = entries
            .OrderByDescending(entry => entry.UpdatedAt)
            .ThenBy(entry => entry.Name, StringComparer.Ordinal)
            .ToArray();
        var warning = skipped > 0
            ? $"{skipped} session folder(s) had unreadable metadata and were omitted."
            : null;
        return new SessionListResult(ordered, warning);
    }

    /// <summary>
    /// Lists bounded, metadata-only rows for the active session's numbered context snapshots and
    /// compaction index. Transcript contents are never read or included.
    /// </summary>
    public async Task<SessionCheckpointListResult> ListCheckpointsAsync(CancellationToken ct = default)
    {
        RequireHistory();
        var active = _active ?? throw new InvalidOperationException("There is no active managed session.");
        if (active.Info.Directory is null || active.CheckpointsPath is null)
            return new SessionCheckpointListResult(Array.Empty<SessionCheckpointEntry>(), false, null);

        if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpen(active.Info.Directory, "context", out var contextDir))
            return new SessionCheckpointListResult(Array.Empty<SessionCheckpointEntry>(), false, null);

        using (contextDir!)
        {
            var (lines, metadataTruncated) = await SessionEventLog.ReadBoundedLinesAsync(
                active.CheckpointsPath,
                SessionArtifactTools.MaxHistoryLines,
                SessionEventLog.MaxMetadataReadBytes,
                ct).ConfigureAwait(false);
            var latestByNumber = new Dictionary<int, CheckpointRecord>();
            var malformed = 0;
            foreach (var line in lines)
            {
                if (!TryDeserializeCheckpoint(line, out var record) || record is null)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                        malformed++;
                    continue;
                }
                latestByNumber[record.Number] = record;
            }

            var warning = malformed > 0
                ? $"{malformed} checkpoint metadata row(s) were unreadable and omitted."
                : null;
            if (metadataTruncated)
                warning = AppendWarning(warning,
                    $"checkpoint metadata was bounded to {SessionArtifactTools.MaxHistoryLines} rows.");

            var entries = new List<SessionCheckpointEntry>();
            var scanned = 0;
            var scanTruncated = false;
            foreach (var path in Directory.EnumerateFileSystemEntries(contextDir!.FullPath))
            {
                if (++scanned > SessionArtifactTools.MaxContextScanEntries)
                {
                    scanTruncated = true;
                    break;
                }
                var fileName = Path.GetFileName(path);
                if (!fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!SessionNaming.TryParseCheckpoint(fileName, out var number, out var kind))
                    continue;
                if (kind is not ("initial" or "fork-source" or "pre-compaction" or "pre-clear"))
                    continue;
                if (!contextDir.TryOpenRegularFileForRead(fileName, out var snapshotStream, out _))
                    continue;
                long snapshotBytes;
                using (snapshotStream!)
                    snapshotBytes = snapshotStream!.Length;

                latestByNumber.TryGetValue(number, out var record);
                var timestamp = record is { TimestampUtc: var recorded } && recorded != default
                    ? recorded
                    : new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
                entries.Add(new SessionCheckpointEntry(
                    number,
                    kind,
                    record?.Kind ?? "unknown",
                    timestamp,
                    fileName,
                    snapshotBytes,
                    record?.Reason,
                    record?.MessagesBefore,
                    record?.MessagesAfter,
                    record?.ReductionPercent,
                    record?.Error));
            }

            var ordered = entries.OrderByDescending(entry => entry.Number).ToArray();
            var truncated = scanTruncated || ordered.Length > SessionArtifactTools.MaxListEntries;
            if (ordered.Length > SessionArtifactTools.MaxListEntries)
                ordered = ordered.Take(SessionArtifactTools.MaxListEntries).ToArray();
            if (truncated)
                warning = AppendWarning(warning,
                    $"checkpoint listing was truncated at {SessionArtifactTools.MaxListEntries} entries.");
            return new SessionCheckpointListResult(ordered, truncated, warning);
        }
    }

    /// <summary>
    /// Applies the effective system-wide retention policy to the active session. Age pruning removes
    /// completed/aborted pre-compaction snapshots and old event records; count pruning keeps only the
    /// newest N completed pre-compaction snapshots. Initial, fork-source and pending snapshots are
    /// protected, and metadata rows are rewritten atomically alongside their deleted files.
    /// </summary>
    public async Task<SessionPruneResult> PruneAsync(CancellationToken ct = default)
    {
        RequireHistory();
        var active = _active ?? throw new InvalidOperationException("There is no active managed session.");
        if (active.Info.Directory is null || active.CheckpointsPath is null || active.EventsPath is null)
            return new SessionPruneResult(0, 0, 0, 0, "There is no managed session folder to prune.");

        var retentionDays = _options.SessionRetentionDays ?? 0;
        var maxCheckpoints = _options.SessionMaxCheckpoints ?? 0;
        if (retentionDays <= 0 && maxCheckpoints <= 0)
            return new SessionPruneResult(0, 0, 0, 0,
                "No retention policy is configured; set session-retention-days or session-max-checkpoints.");

        await _checkpointGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpen(active.Info.Directory, "context", out var contextDir))
                return new SessionPruneResult(0, 0, 0, 0, null);

            using (contextDir!)
            {
                var (checkpointLines, metadataTruncated) = await SessionEventLog
                    .ReadBoundedLinesAsync(
                        active.CheckpointsPath,
                        SessionArtifactTools.MaxHistoryLines,
                        SessionEventLog.MaxMetadataReadBytes,
                        ct).ConfigureAwait(false);
                if (metadataTruncated)
                {
                    return new SessionPruneResult(
                        0, 0, 0, 0,
                        "Retention pruning skipped because checkpoint metadata exceeded safety bounds; no snapshots were deleted.");
                }

                // Pre-check events.jsonl BEFORE deleting any snapshots so an oversized or poisoned
                // events log can never abort retention after snapshots have already been deleted.
                if (SessionFileBoundary.TryOpenRegularFileForRead(
                        active.Info.Directory, active.EventsPath, out var eventsStream, out var eventsMissing))
                {
                    using (eventsStream!)
                    {
                        if (eventsStream!.Length > SessionEventLog.MaxLogBytes)
                        {
                            return new SessionPruneResult(
                                0, 0, 0, 0,
                                "Retention pruning skipped because events.jsonl exceeded safety bounds; no snapshots were deleted.");
                        }
                    }
                }
                else if (!eventsMissing)
                {
                    return new SessionPruneResult(
                        0, 0, 0, 0,
                        "Retention pruning skipped because events.jsonl is not a regular session file; no snapshots were deleted.");
                }

                var rows = new List<CheckpointRecord>();
                var malformed = 0;
                foreach (var line in checkpointLines)
                {
                    if (!TryDeserializeCheckpoint(line, out var record) || record is null)
                    {
                        if (!string.IsNullOrWhiteSpace(line))
                            malformed++;
                        continue;
                    }
                    rows.Add(record);
                }

                var recordsByFile = rows
                    .Where(record => !string.IsNullOrWhiteSpace(record.File))
                    .GroupBy(record => Path.GetFileName(record.File!), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(
                        group => group.Key,
                        group => group.ToArray(),
                        StringComparer.OrdinalIgnoreCase);

                var candidates = new List<RetentionCandidate>();
                var scanned = 0;
                foreach (var path in Directory.EnumerateFileSystemEntries(contextDir!.FullPath))
                {
                    if (++scanned > SessionArtifactTools.MaxContextScanEntries)
                    {
                        return new SessionPruneResult(
                            0, 0, 0, 0,
                            "Retention pruning skipped because the context directory exceeded the scan cap; no snapshots were deleted.");
                    }

                    var fileName = Path.GetFileName(path);
                    if (!fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!SessionNaming.TryParseCheckpoint(fileName, out var number, out var kind) ||
                        kind is not ("pre-compaction" or "pre-clear"))
                        continue;
                    if (!recordsByFile.TryGetValue(fileName, out var fileRows))
                        continue; // Orphan snapshots are preserved rather than guessed at.
                    var latest = fileRows[^1];
                    if (string.Equals(latest.Kind, "pending", StringComparison.Ordinal) ||
                        latest.Kind is not ("compacted" or "aborted" or "cleared"))
                        continue; // In-flight and unknown states are never pruned.

                    if (!contextDir.TryOpenRegularFileForRead(fileName, out var candidateStream, out _))
                        continue;
                    long length;
                    using (candidateStream!)
                        length = candidateStream!.Length;

                    var timestamp = latest.TimestampUtc != default
                        ? latest.TimestampUtc
                        : new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
                    candidates.Add(new RetentionCandidate(path, fileName, number, length, timestamp));
                }

                var deletedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var cutoff = retentionDays > 0
                    ? _utcNow().AddDays(-retentionDays)
                    : (DateTimeOffset?)null;
                if (cutoff is { } ageCutoff)
                {
                    foreach (var candidate in candidates.Where(c => c.TimestampUtc < ageCutoff))
                        deletedNames.Add(candidate.Name);
                }
                if (maxCheckpoints > 0 && candidates.Count > maxCheckpoints)
                {
                    foreach (var candidate in candidates
                                 .OrderBy(c => c.Number)
                                 .Take(candidates.Count - maxCheckpoints))
                        deletedNames.Add(candidate.Name);
                }

                ct.ThrowIfCancellationRequested();

                // Mutation commit point: delete snapshots through the pinned directory handle, and
                // once any deletion occurs ignore command cancellation for the matching metadata
                // rewrites so Ctrl+C cannot leave stale checkpoint rows on disk.
                long freedBytes = 0;
                var actuallyDeleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in deletedNames)
                {
                    if (contextDir.TryDeleteRegularFile(name, out var bytesFreed))
                    {
                        freedBytes += bytesFreed;
                        actuallyDeleted.Add(name);
                    }
                }

                var persistenceCt = actuallyDeleted.Count > 0 ? CancellationToken.None : ct;

                var deletedRows = await SessionEventLog.TransformAsync(
                    active.CheckpointsPath,
                    lines =>
                    {
                        var kept = new List<string>(lines.Count);
                        foreach (var line in lines)
                        {
                            if (!TryDeserializeCheckpoint(line, out var record) || record is null)
                            {
                                kept.Add(line);
                                continue;
                            }
                            if (record.File is { } file && actuallyDeleted.Contains(Path.GetFileName(file)))
                                continue;
                            if (cutoff is { } rowCutoff &&
                                record.TimestampUtc != default &&
                                record.TimestampUtc < rowCutoff &&
                                string.IsNullOrWhiteSpace(record.File) &&
                                !string.Equals(record.Kind, "pending", StringComparison.Ordinal))
                                continue;
                            kept.Add(line);
                        }
                        return kept;
                    },
                    persistenceCt).ConfigureAwait(false);

                var maxEventLines = maxCheckpoints > 0
                    ? Math.Max(SessionArtifactTools.MaxHistoryLines, maxCheckpoints * 50)
                    : SessionArtifactTools.MaxHistoryLines;
                var deletedEventLines = await SessionEventLog.TransformAsync(
                    active.EventsPath,
                    lines =>
                    {
                        var kept = new List<string>(lines.Count);
                        foreach (var line in lines)
                        {
                            if (cutoff is { } eventCutoff &&
                                TryGetEventTimestamp(line, out var timestamp) &&
                                timestamp < eventCutoff)
                                continue;
                            kept.Add(line);
                        }
                        if (kept.Count > maxEventLines)
                            kept = kept.Skip(kept.Count - maxEventLines).ToList();
                        return kept;
                    },
                    CancellationToken.None).ConfigureAwait(false);

                if (active.Manifest is not null)
                {
                    active.Manifest.Retention = new SessionRetentionSnapshot
                    {
                        RetentionDays = _options.SessionRetentionDays,
                        MaxCheckpoints = _options.SessionMaxCheckpoints,
                    };
                    active.Manifest.UpdatedAt = _utcNow();
                    await AtomicFile.WriteJsonAsync(
                        active.ManifestPath!, active.Manifest, SessionJson.Options, CancellationToken.None).ConfigureAwait(false);
                }

                if (actuallyDeleted.Count > 0 || deletedRows > 0 || deletedEventLines > 0)
                {
                    await TryAppendEventAsync(new SessionEventRecord
                    {
                        Kind = "retention_pruned",
                        TimestampUtc = _utcNow(),
                        SessionId = active.Session.SessionId,
                        Name = active.Manifest?.DisplayName,
                        Detail = SessionEventLog.Sanitize(
                            $"files={actuallyDeleted.Count} rows={deletedRows} events={deletedEventLines} bytes={freedBytes}",
                            SessionEventLog.MaxDetailChars),
                    }, active.EventsPath).ConfigureAwait(false);
                }

                var warning = malformed > 0
                    ? $"{malformed} checkpoint metadata row(s) were unreadable and left untouched."
                    : null;
                return new SessionPruneResult(
                    actuallyDeleted.Count, deletedRows, deletedEventLines, freedBytes, warning);
            }
        }
        finally
        {
            _checkpointGate.Release();
        }
    }

    private sealed record RetentionCandidate(
        string Path,
        string Name,
        int Number,
        long Bytes,
        DateTimeOffset TimestampUtc);

    private static bool TryDeserializeCheckpoint(string line, out CheckpointRecord? record)
    {
        record = null;
        if (string.IsNullOrWhiteSpace(line))
            return false;
        try
        {
            record = JsonSerializer.Deserialize<CheckpointRecord>(line, SessionJson.Options);
            return record is not null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryGetEventTimestamp(string line, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (string.IsNullOrWhiteSpace(line))
            return false;
        try
        {
            var record = JsonSerializer.Deserialize<SessionEventRecord>(line, SessionJson.Options);
            if (record is null || record.TimestampUtc == default)
                return false;
            timestamp = record.TimestampUtc;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return false;
        }
    }

    private async Task MaybePruneAsync(CancellationToken ct)
    {
        if (!HistoryEnabled || _active?.Info.Directory is null)
            return;
        if ((_options.SessionRetentionDays ?? 0) <= 0 && (_options.SessionMaxCheckpoints ?? 0) <= 0)
            return;
        try
        {
            await PruneAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsMetadataError(ex))
        {
            TryWarn($"session retention prune failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Host hook for <c>AgentOptions.OnCompactionCheckpointAsync</c>. A <c>Before</c> checkpoint
    /// writes one numbered pre-compaction snapshot and a <c>pending</c> metadata record; a
    /// successful <c>After</c> replaces <c>latest.json</c> atomically and appends <c>compacted</c>
    /// metadata (never a numbered post-compaction file); an aborted <c>After</c> appends
    /// <c>aborted</c> and leaves <c>latest.json</c> untouched. Numbering comes from
    /// <c>session.json.nextCheckpoint</c> and is monotonic across repeated mid-loop compactions.
    /// All checkpoint I/O failures are reported through <see cref="WarningSink"/> and never fail
    /// the agent turn.
    /// </summary>
    public async ValueTask WriteCompactionCheckpointAsync(
        CompactionCheckpoint checkpoint,
        CancellationToken ct)
    {
        // Checkpoint I/O deliberately does not observe the turn's cancellation token: an aborted
        // record must still be durable when a compaction was cancelled.
        _ = ct;
        if (!CanWriteMetadata())
            return;
        if (!string.Equals(checkpoint.SessionId, _active!.Session.SessionId, StringComparison.Ordinal))
        {
            TryWarn("compaction checkpoint ignored: it belongs to a different session.");
            return;
        }

        await _checkpointGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (checkpoint.Phase == CompactionCheckpointPhase.Before)
                await WritePendingCheckpointAsync(checkpoint).ConfigureAwait(false);
            else
                await ClosePendingCheckpointAsync(checkpoint).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsMetadataError(ex))
        {
            TryWarn($"compaction checkpoint failed: {ex.Message}");
        }
        finally
        {
            _checkpointGate.Release();
        }
    }

    /// <summary>
    /// Implements <c>/compact clear</c>: archives the live context as a numbered
    /// <c>NNNNNN-pre-clear.json</c> snapshot, then empties <paramref name="session"/>'s history.
    /// <para>
    /// The archive is <b>fail-closed</b>: when the snapshot or the monotonic checkpoint number cannot
    /// be written, the exception propagates and the history is left untouched. The
    /// <c>cleared</c> checkpoint row and <c>context_cleared</c> event are non-essential and only
    /// warn. Cumulative counters, usage and identity are preserved; <c>MessageHistory</c> and
    /// <c>LastKnownContextTokens</c> are reset. The caller persists <c>latest.json</c>
    /// afterwards. With history disabled nothing is archived and only memory is cleared.
    /// </para>
    /// </summary>
    public async Task<SessionClearResult> ClearContextAsync(AgentSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var messagesBefore = session.MessageHistory.Count;
        if (messagesBefore == 0)
            return new SessionClearResult(false, 0, 0, null, null);
        var tokensBefore = session.EstimatedContextTokens;

        if (!HistoryEnabled)
        {
            session.ClearHistory();
            return new SessionClearResult(true, messagesBefore, tokensBefore, null, null);
        }

        var active = _active;
        if (active?.Manifest is null || active.Info.Directory is null)
            throw new InvalidOperationException("There is no managed session folder to archive the context into.");
        if (!string.Equals(session.SessionId, active.Session.SessionId, StringComparison.Ordinal))
            throw new InvalidOperationException("The active managed session no longer matches the agent session.");

        await _checkpointGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var manifest = active.Manifest;
            var number = manifest.NextCheckpoint;
            var fileName = SessionNaming.FormatCheckpoint(number, "pre-clear");
            var relativeFile = $"context/{fileName}";
            var contextDirectory = Path.Combine(active.Info.Directory, "context");
            var snapshotPath = Path.Combine(contextDirectory, fileName);

            // Fail closed: nothing below may run unless the archive and its number are durable.
            SessionPermissions.CreateDirectory(contextDirectory, _home.Path);
            await SessionFileWriter.SaveAtomicAsync(session, snapshotPath, ct).ConfigureAwait(false);
            manifest.NextCheckpoint = number + 1;
            manifest.UpdatedAt = _utcNow();
            try
            {
                await AtomicFile.WriteJsonAsync(
                    active.ManifestPath!, manifest, SessionJson.Options, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                manifest.NextCheckpoint = number;
                TryDeleteQuietly(snapshotPath);
                throw;
            }

            // The archive is durable: from here on the clear always completes, so a cancellation
            // or a metadata failure can no longer leave a snapshot without the matching clear.
            try
            {
                await SessionEventLog.AppendAsync(active.CheckpointsPath!, new CheckpointRecord
                {
                    Kind = "cleared",
                    TimestampUtc = _utcNow(),
                    Number = number,
                    File = relativeFile,
                    Reason = "Clear",
                    Model = manifest.Model ?? _options.Model,
                    WorkDirectoryKey = manifest.WorkDirectoryKey,
                    SessionId = session.SessionId,
                    MessagesBefore = messagesBefore,
                    TokensBefore = tokensBefore,
                    MessagesAfter = 0,
                    TokensAfter = 0,
                }, CancellationToken.None).ConfigureAwait(false);
                await RecordEventAsync(
                    "context_cleared", "Clear", number, relativeFile,
                    $"{messagesBefore} messages, ~{tokensBefore:n0} tokens").ConfigureAwait(false);
            }
            catch (Exception ex) when (IsMetadataError(ex))
            {
                TryWarn($"context clear metadata failed: {ex.Message}");
            }

            session.ClearHistory();
            _lastRecordedMessageCount = 0;
            return new SessionClearResult(true, messagesBefore, tokensBefore, number, relativeFile);
        }
        finally
        {
            _checkpointGate.Release();
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: an orphan snapshot is harmless and is overwritten by the next number.
        }
    }

    /// <summary>
    /// Appends bounded, sanitized message-level records for the messages added since the previous
    /// turn. Compaction (which rebuilds history) is described by its own events instead.
    /// </summary>
    public async Task RecordTurnAsync(
        AgentSession session,
        string? userInput,
        CancellationToken ct = default)
    {
        _ = ct;
        if (!CanWriteMetadata() ||
            !string.Equals(session.SessionId, _active!.Session.SessionId, StringComparison.Ordinal))
            return;

        var count = session.MessageHistory.Count;
        if (count == _lastRecordedMessageCount)
            return;
        if (count < _lastRecordedMessageCount)
        {
            // Compaction shortened the history; its own events and pre-compaction snapshot
            // already describe the messages that were summarized away.
            _lastRecordedMessageCount = count;
            return;
        }

        var messages = session.MessageHistory
            .Skip(_lastRecordedMessageCount)
            .Take(SessionEventLog.MaxMessagesPerTurn)
            .Select(message =>
            {
                var text = message.Text ?? string.Join(", ", message.Contents.Select(c => c.GetType().Name));
                return new SessionMessageRecord
                {
                    Role = message.Role.ToString(),
                    Chars = text.Length,
                    Preview = SessionEventLog.Sanitize(text, SessionEventLog.MaxPreviewChars),
                };
            })
            .ToArray();

        await TryAppendEventAsync(new SessionEventRecord
        {
            Kind = "turn",
            TimestampUtc = _utcNow(),
            SessionId = session.SessionId,
            Name = _active.Manifest?.DisplayName,
            UserInput = userInput is null
                ? null
                : SessionEventLog.Sanitize(userInput, SessionEventLog.MaxPreviewChars),
            TotalMessages = count,
            Messages = messages,
        }).ConfigureAwait(false);
        _lastRecordedMessageCount = count;
    }

    private bool CanWriteMetadata() =>
        HistoryEnabled && _active?.Manifest is not null && _active.Info.Directory is not null;

    /// <summary>
    /// Stamps the live REPL model settings (model, reasoning level and context window) into the
    /// manifest. Falls back to <see cref="LiveModel"/> when only a model supplier is configured.
    /// </summary>
    private void StampLiveModel(SessionManifest manifest)
    {
        if (LiveModelSettings is { } liveSettings)
        {
            var snap = liveSettings();
            manifest.Model = snap.DisplayModel ?? _options.Model;
            manifest.Reasoning = SessionModelSettings.FormatManifestReasoning(snap.Reasoning);
            manifest.ContextTokens = snap.MaxContextTokens;
            return;
        }

        if (LiveModel is { } live)
            manifest.Model = live() ?? _options.Model;
    }

    private async Task WritePendingCheckpointAsync(CompactionCheckpoint checkpoint)
    {
        var active = _active!;
        var manifest = active.Manifest!;
        // Compaction runs on the live model; stamp it first so the pending/compacted rows below
        // and the manifest write that follows name the model that performed the compaction.
        StampLiveModel(manifest);
        if (_pendingCheckpointNumber is { } stale)
        {
            await AppendAbortedAsync(
                stale, _pendingCheckpointFile,
                "A new compaction started before the previous one finished.").ConfigureAwait(false);
        }

        var number = manifest.NextCheckpoint;
        var fileName = SessionNaming.FormatCheckpoint(number, "pre-compaction");
        var relativeFile = $"context/{fileName}";
        var contextDirectory = Path.Combine(active.Info.Directory!, "context");
        SessionPermissions.CreateDirectory(contextDirectory, _home.Path);
        await SessionFileWriter.SaveAtomicAsync(
            checkpoint.SessionSnapshot,
            Path.Combine(contextDirectory, fileName),
            CancellationToken.None).ConfigureAwait(false);

        manifest.NextCheckpoint = number + 1;
        manifest.UpdatedAt = _utcNow();
        await AtomicFile.WriteJsonAsync(
            active.ManifestPath!, manifest, SessionJson.Options, CancellationToken.None)
            .ConfigureAwait(false);

        // The snapshot and monotonic manifest number are durable before metadata logging. Keep
        // the pending pair even if an events/checkpoints append fails, so the matching After can
        // still close this compaction instead of fabricating a different checkpoint number.
        _pendingCheckpointNumber = number;
        _pendingCheckpointFile = fileName;

        await SessionEventLog.AppendAsync(active.CheckpointsPath!, new CheckpointRecord
        {
            Kind = "pending",
            TimestampUtc = _utcNow(),
            Number = number,
            File = relativeFile,
            Reason = checkpoint.Reason.ToString(),
            Model = manifest.Model ?? _options.Model,
            WorkDirectoryKey = manifest.WorkDirectoryKey,
            SessionId = checkpoint.SessionId,
            MessagesBefore = checkpoint.Messages.Count,
            TokensBefore = checkpoint.SessionSnapshot.EstimatedContextTokens,
        }, CancellationToken.None).ConfigureAwait(false);

        await RecordEventAsync(
            "compaction_pending", checkpoint.Reason.ToString(), number, relativeFile, null)
            .ConfigureAwait(false);
    }

    private async Task ClosePendingCheckpointAsync(CompactionCheckpoint checkpoint)
    {
        var active = _active!;
        var manifest = active.Manifest!;
        if (_pendingCheckpointNumber is not { } number)
        {
            // A failed Before write must not invent a numbered snapshot. The turn can still
            // persist its compacted state; the warning sink already explained the missing index.
            if (checkpoint.Succeeded)
            {
                await SessionFileWriter.SaveAtomicAsync(
                    checkpoint.SessionSnapshot, active.LatestPath!, CancellationToken.None)
                    .ConfigureAwait(false);
                manifest.UpdatedAt = _utcNow();
                await AtomicFile.WriteJsonAsync(
                    active.ManifestPath!, manifest, SessionJson.Options, CancellationToken.None)
                    .ConfigureAwait(false);
                _lastRecordedMessageCount = checkpoint.SessionSnapshot.MessageHistory.Count;
            }
            return;
        }
        var file = _pendingCheckpointFile;

        if (checkpoint.Succeeded && checkpoint.Result is { } result)
        {
            // latest.json becomes the post-compaction state. No numbered post-compaction file.
            await SessionFileWriter.SaveAtomicAsync(
                checkpoint.SessionSnapshot, active.LatestPath!, CancellationToken.None)
                .ConfigureAwait(false);
            _lastRecordedMessageCount = checkpoint.SessionSnapshot.MessageHistory.Count;
            manifest.UpdatedAt = _utcNow();
            await AtomicFile.WriteJsonAsync(
                active.ManifestPath!, manifest, SessionJson.Options, CancellationToken.None)
                .ConfigureAwait(false);

            await SessionEventLog.AppendAsync(active.CheckpointsPath!, new CheckpointRecord
            {
                Kind = "compacted",
                TimestampUtc = _utcNow(),
                Number = number,
                File = file is null ? null : $"context/{file}",
                Reason = checkpoint.Reason.ToString(),
                Model = manifest.Model ?? _options.Model,
                WorkDirectoryKey = manifest.WorkDirectoryKey,
                SessionId = checkpoint.SessionId,
                MessagesBefore = result.MessagesBefore,
                TokensBefore = result.TokensBefore,
                MessagesAfter = result.MessagesAfter,
                TokensAfter = result.TokensAfter,
                TokensElided = result.TokensElided,
                ReductionPercent = result.ReductionPercent,
            }, CancellationToken.None).ConfigureAwait(false);
            await RecordEventAsync(
                "compaction_completed", checkpoint.Reason.ToString(), number,
                file is null ? null : $"context/{file}", null).ConfigureAwait(false);
        }
        else
        {
            await AppendAbortedAsync(
                number, file, checkpoint.Error ?? "Compaction failed or was cancelled.")
                .ConfigureAwait(false);
        }

        _pendingCheckpointNumber = null;
        _pendingCheckpointFile = null;
    }

    private async Task AppendAbortedAsync(int number, string? file, string error)
    {
        await SessionEventLog.AppendAsync(_active!.CheckpointsPath!, new CheckpointRecord
        {
            Kind = "aborted",
            TimestampUtc = _utcNow(),
            Number = number,
            File = file is null ? null : $"context/{file}",
            Error = SessionEventLog.Sanitize(error, SessionEventLog.MaxDetailChars),
        }, CancellationToken.None).ConfigureAwait(false);
        await RecordEventAsync("compaction_aborted", null, number, null, error).ConfigureAwait(false);
    }

    private Task RecordEventAsync(
        string kind, string? reason, int? checkpoint, string? file, string? detail) =>
        SessionEventLog.AppendAsync(_active!.EventsPath!, new SessionEventRecord
        {
            Kind = kind,
            TimestampUtc = _utcNow(),
            SessionId = _active.Session.SessionId,
            Name = _active.Manifest?.DisplayName,
            Reason = reason,
            Checkpoint = checkpoint,
            File = file,
            Detail = detail is null
                ? null
                : SessionEventLog.Sanitize(detail, SessionEventLog.MaxDetailChars),
        }, CancellationToken.None);

    private Task RecordLifecycleEventAsync(
        string kind, ManagedSession active, string? detail, CancellationToken ct)
    {
        _ = ct;
        if (!HistoryEnabled || active.Info.Directory is null)
            return Task.CompletedTask;
        return TryAppendEventAsync(new SessionEventRecord
        {
            Kind = kind,
            TimestampUtc = _utcNow(),
            SessionId = active.Session.SessionId,
            Name = active.Manifest?.DisplayName,
            Detail = detail is null
                ? null
                : SessionEventLog.Sanitize(detail, SessionEventLog.MaxDetailChars),
        }, active.EventsPath!);
    }

    /// <summary>
    /// Appends a nonessential event record. A broken events log must never abort startup, a
    /// lifecycle command or an agent turn; <c>checkpoints.jsonl</c> and the numbered snapshots
    /// remain the durable compaction index.
    /// </summary>
    private async Task TryAppendEventAsync(SessionEventRecord record, string? path = null)
    {
        var target = path ?? _active?.EventsPath;
        if (!HistoryEnabled || target is null)
            return;
        try
        {
            var directory = Path.GetDirectoryName(target);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                return;
            await SessionEventLog.AppendAsync(target, record, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsMetadataError(ex))
        {
            TryWarn($"failed to append session event '{record.Kind}': {ex.Message}");
        }
    }

    private void TryWarn(string message)
    {
        try
        {
            WarningSink?.Invoke(message);
        }
        catch (Exception)
        {
            // A diagnostic sink must never turn a checkpoint warning into an agent failure.
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        var active = _active;
        if (active is not null && HistoryEnabled && active.Info.Directory is not null)
        {
            try
            {
                SessionEventLog.Append(active.EventsPath!, new SessionEventRecord
                {
                    Kind = "session_end",
                    TimestampUtc = _utcNow(),
                    SessionId = active.Session.SessionId,
                    Name = active.Manifest?.DisplayName,
                    TotalMessages = active.Session.MessageHistory.Count,
                });
            }
            catch (Exception ex) when (IsMetadataError(ex))
            {
                TryWarn($"failed to append session-end event: {ex.Message}");
            }
        }
        active?.Dispose();
    }

    private void RequireHistory()
    {
        if (!HistoryEnabled)
        {
            throw new InvalidOperationException(
                "Session history is disabled for this run (--no-session-history); " +
                "restart without it to use managed-session commands.");
        }
    }

    private void EnsureDirectories()
    {
        SessionPermissions.CreateDirectory(_home.Path, _home.Path);
        SessionPermissions.CreateDirectory(_home.SessionsPath, _home.Path);
    }

    private void ReplaceActive(ManagedSession replacement, Action? onPublished = null)
    {
        var previous = _active;
        _active = replacement;
        _pendingCheckpointNumber = null;
        _pendingCheckpointFile = null;
        _lastRecordedMessageCount = replacement.Session.MessageHistory.Count;
        onPublished?.Invoke();
        try
        {
            previous?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Disposal of the retired session must never throw after the new session is published.
            TryWarn($"failed to release previous session lock: {ex.Message}");
        }
    }

    private static bool IsMetadataError(Exception ex) =>
        ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or
            NotSupportedException or ArgumentException or InvalidOperationException or
            System.Security.SecurityException;

    private async Task<(WorkspaceRegistry Registry, string? Warning)> LoadRegistryAsync(CancellationToken ct)
    {
        if (!File.Exists(_home.RegistryPath))
            return (NewRegistry(), null);

        try
        {
            var json = await File.ReadAllTextAsync(_home.RegistryPath, ct).ConfigureAwait(false);
            var registry = JsonSerializer.Deserialize<WorkspaceRegistry>(json, SessionJson.Options)
                ?? throw new JsonException("The workspace registry is empty.");
            if (registry.SchemaVersion != 1)
                throw new InvalidDataException("Unsupported workspace registry schema version.");
            registry.Entries = NormalizeEntries(registry.Entries);
            return (registry, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or
                                       UnauthorizedAccessException or NotSupportedException or
                                       ArgumentException or InvalidOperationException)
        {
            var backup = PreserveCorruptRegistry();
            var suffix = backup is null ? string.Empty : "; the original was copied to a backup";
            return (NewRegistry(), $"workspace registry was unreadable{suffix}; started a new session and preserved old files.");
        }
    }

    private static WorkspaceRegistry NewRegistry() => new()
    {
        SchemaVersion = 1,
        Entries = new Dictionary<string, WorkspaceRegistryEntry>(WorkspacePaths.Comparer),
    };

    private static Dictionary<string, WorkspaceRegistryEntry> NormalizeEntries(
        Dictionary<string, WorkspaceRegistryEntry>? entries)
    {
        var normalized = new Dictionary<string, WorkspaceRegistryEntry>(WorkspacePaths.Comparer);
        if (entries is null)
            return normalized;
        foreach (var (key, value) in entries)
        {
            if (string.IsNullOrWhiteSpace(key) || value is null || string.IsNullOrWhiteSpace(value.SessionName))
                continue;
            normalized[WorkspacePaths.Canonicalize(key)] = value;
        }
        return normalized;
    }

    private string? PreserveCorruptRegistry()
    {
        var backup = $"{_home.RegistryPath}.corrupt-{_utcNow():yyyyMMddHHmmssfffffff}-{Guid.NewGuid():N}.json";
        try
        {
            File.Copy(_home.RegistryPath, backup, overwrite: false);
            SessionPermissions.SetUserOnlyFile(backup);
            return backup;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task WriteRegistryAsync(WorkspaceRegistry registry, CancellationToken ct)
    {
        registry.SchemaVersion = 1;
        await AtomicFile.WriteJsonAsync(_home.RegistryPath, registry, SessionJson.Options, ct)
            .ConfigureAwait(false);
    }

    private async Task<(ManagedSession? Session, string? Warning)> TryLoadExistingAsync(
        string sessionName,
        string? priorWarning,
        CancellationToken ct)
    {
        string directory;
        try
        {
            directory = WorkspacePaths.GetSessionDirectory(_home.SessionsPath, sessionName);
        }
        catch (InvalidOperationException)
        {
            return (null, AppendWarning(priorWarning,
                "the workspace registry contained an unsafe session name; started a new session."));
        }

        var latestPath = Path.Combine(directory, "latest.json");
        var manifestPath = Path.Combine(directory, "session.json");
        if (!File.Exists(latestPath) || !File.Exists(manifestPath))
            return (null, AppendWarning(priorWarning,
                "the previous session's state was missing; preserved its files and started a new session."));

        SessionLock? sessionLock = null;
        try
        {
            sessionLock = SessionLock.Acquire(directory);
            var session = await AgentSession.LoadAsync(latestPath, ct).ConfigureAwait(false);
            var manifestJson = await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<SessionManifest>(manifestJson, SessionJson.Options);
            if (manifest is null || manifest.SchemaVersion != 1 ||
                !string.Equals(manifest.SessionId, session.SessionId, StringComparison.Ordinal) ||
                !string.Equals(manifest.Name, sessionName, StringComparison.Ordinal) ||
                !string.Equals(manifest.Latest, "latest.json", StringComparison.OrdinalIgnoreCase))
            {
                sessionLock.Dispose();
                sessionLock = null;
                return (null, AppendWarning(priorWarning,
                    "the previous session's metadata did not match latest.json; preserved its files and started a new session."));
            }

            var info = new ManagedSessionInfo(
                Name: manifest.DisplayName.Length > 0 ? manifest.DisplayName : manifest.Name,
                Directory: directory,
                HomePath: _home.Path,
                HomeSource: _home.Source,
                HistoryEnabled: true,
                Restored: true,
                Warning: priorWarning);
            var managed = new ManagedSession
            {
                Session = session,
                Info = info,
                Manifest = manifest,
                Lock = sessionLock,
            };
            sessionLock = null;
            return (managed, priorWarning);
        }
        catch (SessionLockConflictException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or
                                       UnauthorizedAccessException or NotSupportedException or
                                       ArgumentException or InvalidOperationException)
        {
            return (null, AppendWarning(priorWarning,
                "the previous session's latest.json was unreadable; preserved its files and started a new session."));
        }
        finally
        {
            sessionLock?.Dispose();
        }
    }

    private async Task<ManagedSession> CreateSessionAsync(
        WorkspaceRegistry registry,
        string? explicitName,
        string? warning,
        CancellationToken ct)
    {
        var name = AllocateName(explicitName);
        var directory = WorkspacePaths.GetSessionDirectory(_home.SessionsPath, name.Canonical);
        var tempDirectory = Path.Combine(
            _home.SessionsPath,
            $".{name.Canonical}.{Guid.NewGuid():N}.tmp");

        SessionLock? sessionLock = null;
        try
        {
            SessionPermissions.CreateDirectory(tempDirectory, _home.Path);
            var latestPath = Path.Combine(tempDirectory, "latest.json");
            var contextDirectory = Path.Combine(tempDirectory, "context");
            var artifactsDirectory = Path.Combine(tempDirectory, "artifacts");
            SessionPermissions.CreateDirectory(contextDirectory, _home.Path);
            SessionPermissions.CreateDirectory(artifactsDirectory, _home.Path);

            var session = AgentSession.Create();
            var now = _utcNow();
            var manifest = new SessionManifest
            {
                Name = name.Canonical,
                DisplayName = name.DisplayName,
                SessionId = session.SessionId,
                CreatedAt = now,
                UpdatedAt = now,
                WorkDirectory = _workDirectory,
                WorkDirectoryKey = _workDirectoryKey,
                Model = _options.Model,
                Reasoning = SessionModelSettings.FormatManifestReasoning(_options.ReasoningEffort),
                ContextTokens = _options.ContextTokens ?? CliOptions.DefaultContextTokens,
                CliVersion = _cliVersion,
                Latest = "latest.json",
                NextCheckpoint = 1,
                Retention = new SessionRetentionSnapshot
                {
                    RetentionDays = _options.SessionRetentionDays,
                    MaxCheckpoints = _options.SessionMaxCheckpoints,
                },
            };

            await SessionFileWriter.SaveAtomicAsync(session, latestPath, ct).ConfigureAwait(false);
            await SessionFileWriter.SaveAtomicAsync(
                session,
                Path.Combine(contextDirectory, SessionNaming.InitialSnapshotName),
                ct).ConfigureAwait(false);
            await AtomicFile.WriteJsonAsync(
                Path.Combine(tempDirectory, "session.json"),
                manifest,
                SessionJson.Options,
                ct).ConfigureAwait(false);
            await SessionEventLog.AppendAsync(
                Path.Combine(tempDirectory, "checkpoints.jsonl"),
                new CheckpointRecord
                {
                    Kind = "initial",
                    TimestampUtc = now,
                    Number = 0,
                    File = $"context/{SessionNaming.InitialSnapshotName}",
                    Reason = "SessionCreated",
                    Model = manifest.Model ?? _options.Model,
                    WorkDirectoryKey = manifest.WorkDirectoryKey,
                    SessionId = session.SessionId,
                    MessagesBefore = session.MessageHistory.Count,
                    TokensBefore = session.EstimatedContextTokens,
                },
                ct).ConfigureAwait(false);
            await AtomicFile.WriteTextAsync(
                Path.Combine(tempDirectory, "events.jsonl"),
                string.Empty,
                ct).ConfigureAwait(false);

            // A directory move is atomic and fails if another writer won the same name race.
            Directory.Move(tempDirectory, directory);
            sessionLock = SessionLock.Acquire(directory);

            registry.Entries[_workDirectoryKey] = new WorkspaceRegistryEntry
            {
                SessionName = name.Canonical,
                UpdatedAt = now,
            };
            await WriteRegistryAsync(registry, ct).ConfigureAwait(false);

            var info = new ManagedSessionInfo(
                Name: name.DisplayName,
                Directory: directory,
                HomePath: _home.Path,
                HomeSource: _home.Source,
                HistoryEnabled: true,
                Restored: false,
                Warning: warning);
            var managed = new ManagedSession
            {
                Session = session,
                Info = info,
                Manifest = manifest,
                Lock = sessionLock,
            };
            sessionLock = null;
            return managed;
        }
        catch
        {
            sessionLock?.Dispose();
            TryDeleteTempDirectory(tempDirectory);
            throw;
        }
    }

    private SessionName AllocateName(string? explicitName)
    {
        if (explicitName is not null)
        {
            var name = SessionNaming.ValidateExplicit(explicitName);
            var directory = WorkspacePaths.GetSessionDirectory(_home.SessionsPath, name.Canonical);
            if (Directory.Exists(directory))
                throw new ArgumentException(
                    $"Session '{name.Canonical}' already exists. Use /session list to choose another name.");
            return name;
        }

        var baseName = SessionNaming.Generate(_localNow());
        for (var suffix = 1; suffix <= 1_000; suffix++)
        {
            var candidate = suffix == 1 ? baseName : $"{baseName}-{suffix}";
            if (!SessionNaming.IsValidFolderName(candidate, out _))
                continue;
            var directory = WorkspacePaths.GetSessionDirectory(_home.SessionsPath, candidate);
            if (!Directory.Exists(directory))
                return new SessionName(candidate, candidate);
        }
        throw new InvalidOperationException("Could not allocate an unused managed session name.");
    }

    private static void TryDeleteTempDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // A hidden temp folder is ignored by future startups and copy operations.
        }
    }

    private static string? AppendWarning(string? existing, string message) =>
        existing is null ? message : $"{existing} {message}";
}
