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
    RuntimeModelSettings? settings = null)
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

    /// <summary>Starts a fresh managed session, optionally with a single-token name.</summary>
    public async Task HandleNewAsync(string? name, CancellationToken ct = default)
    {
        if (!RequireHistory())
            return;

        await RunAsync(async () =>
        {
            await FinalizeCurrentAsync(ct).ConfigureAwait(false);
            var created = await _sessions.NewAsync(name, ct).ConfigureAwait(false);
            _ui.SessionActive(created.Info, created.Session);
        }).ConfigureAwait(false);
    }

    /// <summary>Duplicates the current session into a new branch with a fresh identity.</summary>
    public async Task HandleForkAsync(string? name, CancellationToken ct = default)
    {
        if (!RequireHistory())
            return;

        await RunAsync(async () =>
        {
            await FinalizeCurrentAsync(ct).ConfigureAwait(false);
            var sourceName = _sessions.Active?.Info.Name;
            var forked = await _sessions.ForkAsync(name, ct: ct).ConfigureAwait(false);
            _ui.SessionForked(forked.Info, forked.Session, sourceName);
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

        await RunAsync(() => _sessions.SaveLatestAsync(active.Session, ct)).ConfigureAwait(false);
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
            if (!ConsoleUi.AskConfirmation(
                    _ui.RenderConsole,
                    "Clear the context? It is not archived in --no-session-history mode.",
                    _readPruneKey))
            {
                _ui.Info("Clear cancelled.");
                return;
            }
        }

        SessionClearResult? result = null;
        await RunAsync(async () =>
        {
            result = await _sessions.ClearContextAsync(active.Session, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (result is null)
            return;

        _ui.ContextCleared(result);
        await RunAsync(() => _sessions.SaveLatestAsync(active.Session, ct)).ConfigureAwait(false);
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
                await RunAsync(async () =>
                {
                    await FinalizeCurrentAsync(ct).ConfigureAwait(false);
                    var opened = await _sessions.OpenAsync(rest, ct).ConfigureAwait(false);
                    _ui.SessionActive(opened.Info, opened.Session);
                    _ui.ShowRecentHistory(opened.Session, leadingBlankLine: true);
                }).ConfigureAwait(false);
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
                    var info = await _sessions.RenameAsync(rest, ct).ConfigureAwait(false);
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
                if (!ConsoleUi.AskPruneConfirmation(_ui.RenderConsole, _readPruneKey))
                {
                    _ui.Info("Prune cancelled.");
                    return;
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
