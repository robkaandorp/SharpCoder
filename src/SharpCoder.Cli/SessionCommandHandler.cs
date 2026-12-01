namespace SharpCoder.Cli;

/// <summary>
/// REPL slash commands for managed sessions (<c>/new</c>, <c>/fork</c> and <c>/session ...</c>).
/// A switch finalizes the current transcript first, then replaces the active folder and lock;
/// errors are reported through the injected console so a failed command never terminates the REPL.
/// </summary>
internal sealed class SessionCommandHandler(
    SessionManager sessions,
    ConsoleUi ui,
    int? contextTokens)
{
    private readonly SessionManager _sessions = sessions;
    private readonly ConsoleUi _ui = ui;
    private readonly int? _contextTokens = contextTokens;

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

    /// <summary>Dispatches <c>/session</c> and its <c>open</c>/<c>rename</c>/<c>list</c>/<c>path</c> verbs.</summary>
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
                _ui.ShowSessionStats(
                    active.Session,
                    _contextTokens,
                    ConsoleUi.DefaultCompactionThreshold,
                    active.Info);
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

            default:
                _ui.Error($"unknown /session command '{verb}' — use open, rename, list or path.");
                return;
        }
    }

    private bool RequireHistory()
    {
        if (_sessions.HistoryEnabled)
            return true;
        _ui.Error(
            "managed session commands are unavailable in --no-session-history mode; " +
            "restart without it to use /new, /fork or /session open, rename, list and path.");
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
