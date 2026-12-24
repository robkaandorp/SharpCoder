namespace SharpCoder.Cli;

/// <summary>
/// REPL slash commands for managed sessions (<c>/new</c>, <c>/fork</c>, <c>/compact</c> and
/// <c>/session ...</c>, including checkpoint browsing and retention pruning).
/// A switch finalizes the current transcript first, then replaces the active folder and lock;
/// errors are reported through the injected console so a failed command never terminates the REPL.
/// </summary>
internal sealed class SessionCommandHandler(
    SessionManager sessions,
    ConsoleUi ui,
    int? contextTokens,
    SessionArtifactTools artifactTools,
    Func<char?>? readPruneKey = null,
    Func<bool>? canPromptInteractively = null,
    Func<AgentSession, CancellationToken, Task<bool>>? compactSession = null,
    RuntimeModelSettings? settings = null,
    Func<CancellationToken, Task>? retireSubAgents = null,
    Func<CancellationToken, Task>? rebindAgent = null,
    InputOwnershipGate? inputOwnership = null,
    Func<ManagedSession?, AgentFactory.PreparedAgentRebind>? prepareRebind = null,
    Func<ManagedSession, bool, CancellationToken, Task>? applySessionModelSettings = null,
    Action? onAttachmentsReset = null)
{
    private readonly SessionManager _sessions = sessions;
    private readonly ConsoleUi _ui = ui;
    private readonly int? _contextTokens = contextTokens;
    private readonly RuntimeModelSettings? _settings = settings;
    private readonly SessionArtifactTools _artifactTools = artifactTools;
    private readonly Func<char?> _readPruneKey = readPruneKey ?? (() => ReadPruneKey(ui));
    private readonly Func<bool> _canPromptInteractively = canPromptInteractively ??
        (() => !Console.IsInputRedirected && !Console.IsOutputRedirected);
    private readonly Func<AgentSession, CancellationToken, Task<bool>>? _compactSession = compactSession;
    private readonly Func<CancellationToken, Task>? _retireSubAgents = retireSubAgents;
    private readonly Func<CancellationToken, Task>? _rebindAgent = rebindAgent;
    private readonly InputOwnershipGate? _inputOwnership = inputOwnership;
    private readonly Func<ManagedSession?, AgentFactory.PreparedAgentRebind>? _prepareRebind = prepareRebind;
    private readonly Func<ManagedSession, bool, CancellationToken, Task>? _applySessionModelSettings = applySessionModelSettings;
    private readonly Action? _onAttachmentsReset = onAttachmentsReset;

    private static char? ReadPruneKey(ConsoleUi ui)
    {
        try
        {
            return ui.RenderConsole.Input.ReadKey(intercept: true)?.KeyChar;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            return null; // EOF or a non-interactive console keeps the default no.
        }
    }

    /// <summary>
    /// Ordered session transition used by /new, /fork and /session open. For /session open, the
    /// destination and registry locks are acquired and the replacement agent is constructed BEFORE
    /// children are retired or the active session changes, so any pre-commit failure leaves the
    /// live session, its children and tracker untouched. Once the active session swaps, the
    /// prebuilt replacement agent commits atomically and post-commit housekeeping runs non-fatally.
    /// </summary>
    private async Task SwitchActiveSessionAsync(
        Action preflight,
        Func<Action<ManagedSession>?, Task<ManagedSession>> switchAsync,
        Action<ManagedSession> render,
        CancellationToken ct,
        Func<CancellationToken, Task<SessionManager.PreparedSessionSwitch>>? prepare = null,
        Func<SessionManager.PreparedSessionSwitch, Action?, CancellationToken, Task<ManagedSession>>? commitPrepared = null,
        Func<ManagedSession, Task>? postCommitAsync = null)
    {
        // Validate the destination before touching running children: a missing session, a name
        // collision or a same-session open must leave the current agent/manager untouched.
        preflight();
        ct.ThrowIfCancellationRequested();

        SessionManager.PreparedSessionSwitch? prepared = null;
        AgentFactory.PreparedAgentRebind? preparedAgent = null;
        try
        {
            // Open targets are loaded and locked (along with workspaces.lock) before children are
            // retired, so a destination or registry lock conflict leaves the current session intact.
            if (prepare is not null)
                prepared = await prepare(ct).ConfigureAwait(false);

            // Construct the replacement agent BEFORE retiring children or swapping Active so any
            // construction failure rolls back cleanly without disturbing running children or state.
            if (_prepareRebind is not null)
                preparedAgent = _prepareRebind(prepared?.Session);

            // Quiesce children while the old lock is still owned. Their final usage is forwarded
            // to the old in-memory session, so finalize only AFTER they have terminated.
            await RetireBeforeSwitchAsync(ct).ConfigureAwait(false);
            await FinalizeCurrentAsync(ct).ConfigureAwait(false);

            ManagedSession switched;
            if (prepared is not null)
            {
                switched = await commitPrepared!(
                    prepared,
                    () => preparedAgent?.Commit(prepared.Session),
                    ct).ConfigureAwait(false);
            }
            else
            {
                // Commit Active and the prebuilt replacement agent atomically inside the manager
                // BEFORE any post-commit housekeeping runs.
                switched = await switchAsync(committed => preparedAgent?.Commit(committed))
                    .ConfigureAwait(false);
                preparedAgent?.Commit(switched);
            }

            // Commit point has passed: do not honour cancellation during post-commit housekeeping.
            if (preparedAgent is not null)
                await preparedAgent.FinishHousekeepingAsync().ConfigureAwait(false);
            else
                await RebindAfterSwitchAsync(CancellationToken.None).ConfigureAwait(false);

            if (postCommitAsync is not null)
                await postCommitAsync(switched).ConfigureAwait(false);

            render(switched);
        }
        finally
        {
            if (preparedAgent is not null)
                await preparedAgent.DisposeAsync().ConfigureAwait(false);
            // Committed switches transfer ownership to the active session; uncommitted ones
            // release the destination and registry locks acquired during preparation.
            prepared?.Dispose();
        }
    }

    private async Task RetireBeforeSwitchAsync(CancellationToken ct)
    {
        if (_retireSubAgents is null)
            return;
        await _retireSubAgents(ct).ConfigureAwait(false);
    }

    private async Task RebindAfterSwitchAsync(CancellationToken ct)
    {
        if (_rebindAgent is null)
            return;
        await _rebindAgent(ct).ConfigureAwait(false);
    }

    private void ValidateOpenTarget(string name)
    {
        var requested = SessionNaming.ValidateExplicit(name);
        var active = _sessions.Active;
        if (active?.Manifest is { } manifest &&
            string.Equals(manifest.Name, requested.Canonical, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Session '{requested.DisplayName}' is already active.");
        }

        var directory = WorkspacePaths.GetSessionDirectory(_sessions.SessionsPath, requested.Canonical);
        if (!Directory.Exists(directory))
            throw new InvalidOperationException(
                $"Managed session '{requested.DisplayName}' was not found. " +
                "Use /session list to see available sessions, or --new to start one.");
    }

    private void ValidateNewTarget(string? name)
    {
        if (name is null)
            return;
        var requested = SessionNaming.ValidateExplicit(name);
        var directory = WorkspacePaths.GetSessionDirectory(_sessions.SessionsPath, requested.Canonical);
        if (Directory.Exists(directory))
            throw new InvalidOperationException(
                $"Session '{requested.Canonical}' already exists. Use /session list to choose another name.");
    }

    private void ValidateForkTarget(string? name)
    {
        // The fork source is the active session; validate only the requested destination name.
        if (_sessions.Active is null)
            throw new InvalidOperationException("There is no managed session to fork.");
        ValidateNewTarget(name);
    }

    private IDisposable? EnterInputOwnership(CancellationToken ct = default)
        => _inputOwnership?.EnterForeground(ct);

    /// <summary>Starts a fresh managed session, optionally with a single-token name.</summary>
    public async Task HandleNewAsync(string? name, CancellationToken ct = default)
    {
        if (!RequireHistory())
            return;

        await RunAsync(() => SwitchActiveSessionAsync(
            () => ValidateNewTarget(name),
            onCommitted => _sessions.NewAsync(name, ct, onCommitted),
            created => _ui.SessionActive(created.Info, created.Session),
            ct,
            postCommitAsync: async created =>
            {
                _onAttachmentsReset?.Invoke();
                if (_applySessionModelSettings is not null)
                    await _applySessionModelSettings(created, true, CancellationToken.None).ConfigureAwait(false);
            })).ConfigureAwait(false);
    }

    /// <summary>Duplicates the current session into a new branch with a fresh identity.</summary>
    public async Task HandleForkAsync(string? name, CancellationToken ct = default)
    {
        if (!RequireHistory())
            return;

        await RunAsync(async () =>
        {
            var sourceName = _sessions.Active?.Info.Name;
            await SwitchActiveSessionAsync(
                () => ValidateForkTarget(name),
                onCommitted => _sessions.ForkAsync(name, ct: ct, onCommitted: onCommitted),
                forked => _ui.SessionForked(forked.Info, forked.Session, sourceName),
                ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Manually compacts the active session's conversation history, bypassing threshold and
    /// auto-compaction settings. Works in both managed and in-memory (<c>--no-session-history</c>)
    /// sessions without warning. <c>/compact clear</c> is routed to <see cref="HandleCompactClearAsync"/>.
    /// </summary>
    public async Task HandleCompactAsync(string? arg, CancellationToken ct = default)
    {
        var subcommand = arg?.Trim();
        if (!string.IsNullOrEmpty(subcommand))
        {
            var parts = subcommand.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (!string.Equals(parts[0], "clear", StringComparison.OrdinalIgnoreCase))
            {
                _ui.Error($"unknown /compact subcommand '{parts[0]}' — use /compact or /compact clear.");
                return;
            }
            if (parts.Length > 1)
            {
                _ui.Error("/compact clear takes no arguments.");
                return;
            }
            await HandleCompactClearAsync(ct).ConfigureAwait(false);
            return;
        }

        var active = _sessions.Active;
        if (active is null)
        {
            _ui.Error("there is no active managed session.");
            return;
        }

        if (_compactSession is null)
        {
            _ui.Error("compaction is unavailable in this session.");
            return;
        }

        bool compacted;
        try
        {
            compacted = await _ui.RenderStandaloneCompactionAsync(
                () => _compactSession(active.Session, ct),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SpectreWidgets.WriteBlankLine(_ui.RenderConsole);
            _ui.Info("cancelled.");
            return;
        }
        catch (Exception ex) when (SessionCommandErrors.IsRecoverable(ex) ||
                                   ex is HttpRequestException or TimeoutException)
        {
            _ui.Error(ex.Message);
            return;
        }

        if (!compacted)
        {
            if (_ui.LastStandaloneCompactionAttempted)
                _ui.Error("context compaction failed or produced no summary; session history was left unchanged.");
            else
                _ui.Info("Nothing to compact — not enough messages in the active session.");
            return;
        }

        // Compaction already mutated the in-memory session; persist latest.json without honouring
        // the command cancellation token so disk state stays in sync.
        await RunAsync(() => _sessions.SaveLatestAsync(active.Session, CancellationToken.None)).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>/compact clear</c>: archives the active context as a <c>pre-clear</c> snapshot and empties
    /// it, keeping the managed session, artifacts and checkpoint history. An archive failure
    /// aborts the clear. Without managed history nothing can be archived, so the (irreversible)
    /// clear needs a single-key confirmation.
    /// </summary>
    private async Task HandleCompactClearAsync(CancellationToken ct)
    {
        var active = _sessions.Active;
        if (active is null)
        {
            _ui.Error("there is no active managed session.");
            return;
        }

        if (active.Session.MessageHistory.Count == 0)
        {
            _onAttachmentsReset?.Invoke();
            _ui.ContextCleared(new SessionClearResult(false, 0, 0, null, null));
            return;
        }

        if (!_sessions.HistoryEnabled)
        {
            if (!_canPromptInteractively())
            {
                _ui.Error("/compact clear without session history cannot be undone and requires an interactive terminal for its single-key confirmation.");
                return;
            }
            using (EnterInputOwnership(ct))
            {
                if (!ConsoleUi.AskConfirmation(
                        _ui.RenderConsole,
                        "Clear the context? It is not archived in --no-session-history mode.",
                        _readPruneKey))
                {
                    _ui.Info("Clear cancelled.");
                    return;
                }
            }
        }

        SessionClearResult? result = null;
        await RunAsync(async () =>
        {
            result = await _sessions.ClearContextAsync(active.Session, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (result is null)
            return;

        _onAttachmentsReset?.Invoke();
        _ui.ContextCleared(result);
        // ClearContextAsync already committed the archive and cleared memory; persist latest.json
        // without honouring the command cancellation token so the cleared state is durable on disk.
        await RunAsync(() => _sessions.SaveLatestAsync(active.Session, CancellationToken.None)).ConfigureAwait(false);
    }

    /// <summary>
    /// Dispatches <c>/session</c> and its <c>open</c>, <c>rename</c>, <c>list</c>, <c>path</c>,
    /// <c>artifacts</c>, <c>checkpoints</c> and <c>prune</c> verbs.
    /// </summary>
    public async Task HandleSessionAsync(string? arg, CancellationToken ct = default)
    {
        var parts = arg?.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries) ?? [];
        var verb = parts.Length > 0 ? parts[0].ToLowerInvariant() : null;
        var rest = parts.Length > 1 ? parts[1].Trim() : null;

        switch (verb)
        {
            case null:
                // Bare /session is read-only statistics and stays useful in ephemeral mode.
                var active = _sessions.Active;
                if (active is null)
                {
                    _ui.Error("there is no active managed session.");
                    return;
                }
                var live = _settings?.Current;
                _ui.ShowSessionStats(
                    active.Session,
                    live is { ContextTokensIsDefault: false } ? live.MaxContextTokens : _contextTokens,
                    ConsoleUi.DefaultCompactionThreshold,
                    active.Info,
                    model: live?.DisplayModel,
                    reasoning: live is null ? null : RuntimeModelSettings.FormatReasoning(live.Reasoning));
                return;

            case "open":
                if (!RequireHistory())
                    return;
                if (string.IsNullOrEmpty(rest))
                {
                    _ui.Error("/session open requires a session name; use /session list to choose one.");
                    return;
                }
                await RunAsync(() => SwitchActiveSessionAsync(
                    () => ValidateOpenTarget(rest),
                    _ => _sessions.OpenAsync(rest, ct),
                    opened =>
                    {
                        _ui.SessionActive(opened.Info, opened.Session);
                        _ui.ShowRecentHistory(opened.Session, leadingBlankLine: true);
                    },
                    ct,
                    prepare: token => _sessions.PrepareOpenAsync(rest, token),
                    commitPrepared: (prepared, onCommitted, token) =>
                        _sessions.CommitPreparedOpenAsync(prepared, token, onCommitted),
                    postCommitAsync: async opened =>
                    {
                        _onAttachmentsReset?.Invoke();
                        if (_applySessionModelSettings is not null)
                            await _applySessionModelSettings(opened, false, CancellationToken.None).ConfigureAwait(false);
                    })).ConfigureAwait(false);
                return;

            case "rename":
                if (!RequireHistory())
                    return;
                if (string.IsNullOrEmpty(rest))
                {
                    _ui.Error("/session rename requires a single-token name.");
                    return;
                }
                await RunAsync(async () =>
                {
                    await FinalizeCurrentAsync(ct).ConfigureAwait(false);
                    var origin = _sessions.Active!;
                    using var transition = await _sessions
                        .BeginSessionFolderTransitionAsync(origin, ct).ConfigureAwait(false);
                    var info = await _sessions.RenameAsync(rest, ct).ConfigureAwait(false);
                    await RebindAfterSwitchAsync(CancellationToken.None).ConfigureAwait(false);
                    _ui.SessionRenamed(info);
                }).ConfigureAwait(false);
                return;

            case "list":
                if (!RequireHistory())
                    return;
                var allWorkdirs = string.Equals(rest, "all", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(rest, "--all", StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(rest) && !allWorkdirs)
                {
                    _ui.Error("unknown /session list scope — use /session list [all].");
                    return;
                }
                await RunAsync(async () =>
                {
                    var result = await _sessions.ListAsync(allWorkdirs, ct).ConfigureAwait(false);
                    _ui.ShowSessionList(result, allWorkdirs);
                }).ConfigureAwait(false);
                return;

            case "path":
                if (!RequireHistory())
                    return;
                if (rest is not null)
                {
                    _ui.Error("/session path takes no arguments.");
                    return;
                }
                _ui.SessionPath(_sessions.Active!.Info);
                return;

            case "artifacts":
                if (!RequireHistory())
                    return;
                if (rest is not null)
                {
                    _ui.Error("/session artifacts takes no arguments; use the agent artifact tools for contents.");
                    return;
                }
                await RunAsync(async () =>
                {
                    var result = await _artifactTools.ListAsync(ct).ConfigureAwait(false);
                    _ui.ShowSessionArtifacts(result);
                }).ConfigureAwait(false);
                return;

            case "checkpoints":
                if (!RequireHistory())
                    return;
                if (rest is not null)
                {
                    _ui.Error("/session checkpoints takes no arguments.");
                    return;
                }
                await RunAsync(async () =>
                {
                    var result = await _sessions.ListCheckpointsAsync(ct).ConfigureAwait(false);
                    _ui.ShowSessionCheckpoints(result);
                }).ConfigureAwait(false);
                return;

            case "prune":
                if (!RequireHistory())
                    return;
                if (rest is not null)
                {
                    _ui.Error("/session prune takes no arguments; configure retention in config.yaml, environment or CLI flags.");
                    return;
                }
                if (!_canPromptInteractively())
                {
                    _ui.Error("/session prune requires an interactive terminal for its single-key confirmation.");
                    return;
                }
                using (EnterInputOwnership(ct))
                {
                    if (!ConsoleUi.AskPruneConfirmation(_ui.RenderConsole, _readPruneKey))
                    {
                        _ui.Info("Prune cancelled.");
                        return;
                    }
                }
                await RunAsync(async () =>
                {
                    var result = await _sessions.PruneAsync(ct).ConfigureAwait(false);
                    _ui.ShowSessionPruneResult(result);
                }).ConfigureAwait(false);
                return;

            default:
                _ui.Error($"unknown /session command '{verb}' — use open, rename, list, path, artifacts, checkpoints or prune.");
                return;
        }
    }

    private bool RequireHistory()
    {
        if (_sessions.HistoryEnabled)
            return true;
        _ui.Error(
            "managed session commands are unavailable in --no-session-history mode; " +
            "restart without it to use /new, /fork or /session open, rename, list, path, artifacts, checkpoints and prune.");
        return false;
    }

    private Task FinalizeCurrentAsync(CancellationToken ct) =>
        _sessions.Active is null
            ? Task.CompletedTask
            : _sessions.SaveLatestAsync(_sessions.Active.Session, ct);

    private async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (SessionCommandErrors.IsRecoverable(ex))
        {
            _ui.Error(ex.Message);
        }
    }
}

/// <summary>Recoverable failures from managed-session file operations shown as REPL errors.</summary>
internal static class SessionCommandErrors
{
    public static bool IsRecoverable(Exception ex) =>
        ex is ArgumentException or InvalidOperationException or IOException or
            UnauthorizedAccessException or NotSupportedException or
            System.Text.Json.JsonException or System.Security.SecurityException;
}
