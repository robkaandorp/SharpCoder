using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Entry point for the SharpCoder.Cli command-line tool. Two modes:
/// <list type="bullet">
/// <item><c>run &lt;task&gt;</c> — execute one task, print the result, exit with a status code.</item>
/// <item><c>chat</c> (default) — an interactive session with slash commands (<c>/help</c>).</item>
/// </list>
/// </summary>
internal static class Program
{
    // CTS of the turn currently in flight, or null when idle. Ctrl+C cancels the active turn,
    // or exits the process when at the prompt.
    private static CancellationTokenSource? _activeTurn;

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var console = AnsiConsole.Console;

        CliOptions options;
        ConfigLoadResult? config = null;
        SharpCoderHome home = new(SharpCoderHome.DefaultPath, SharpCoderHomeSource.Default);
        try
        {
            // A command-line env file can supply SHARPCODER_HOME, so apply it before resolving
            // the home and loading the default YAML config. Config env files are loaded below.
            var cliEnvPath = EnvFile.FindCommandLinePath(args);
            var cliEnvFile = cliEnvPath is null ? null : EnvFile.Load(cliEnvPath);
            home = SharpCoderHome.Resolve(args);
            config = ConfigFile.LoadFromCommandLine(
                args,
                path => ConfigFile.ResolveConfigPath(path, home.Path));

            // Config values become CLI defaults; explicit command-line flags later in the array win.
            var envFile = cliEnvFile ?? ConfigFile.LoadEnvironment(args, config);
            var noSessionHistory = SharpCoderHome.IsTruthy(
                Environment.GetEnvironmentVariable(SharpCoderHome.NoSessionHistoryVariable));
            var configArgs = config?.File?.ToCliArgs() ?? Array.Empty<string>();
            var combinedArgs = configArgs.Concat(args).ToArray();
            var parsed = CliOptions.Parse(
                combinedArgs,
                Environment.GetEnvironmentVariable(OllamaWebToolBundle.ApiKeyVariable),
                envFile,
                config,
                home,
                noSessionHistory,
                Environment.GetEnvironmentVariable(SharpCoderHome.SessionRetentionDaysVariable),
                Environment.GetEnvironmentVariable(SharpCoderHome.SessionMaxCheckpointsVariable));
            if (parsed is null)
            {
                SpectreWidgets.WriteTextLine(console, CliOptions.HelpText);
                return 0;
            }
            options = parsed;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or
                                       UnauthorizedAccessException or NotSupportedException or
                                       System.Security.SecurityException)
        {
            SpectreWidgets.WriteMarkupLine(console, $"[red]error:[/] {Markup.Escape(ex.Message)}");
            if (StartupErrorHints.For(ex.Message) is { } hint)
                SpectreWidgets.WriteMarkupLine(console, $"[dim]hint: {Markup.Escape(hint)}[/]");
            SpectreWidgets.WriteMarkupLine(console, "[dim]Try 'SharpCoder.Cli --help'.[/]");
            return 2;
        }

        if (options.ShowVersion)
        {
            SpectreWidgets.WriteTextLine(console, $"SharpCoder.Cli {Version}");
            return 0;
        }

        var ui = new ConsoleUi
        {
            RenderConsole = console,
            MarkdownMode = options.Markdown,
            VerboseToolResults = options.VerboseToolResults,
            DefaultBashTimeoutMs = options.BashTimeoutMs ?? new SharpCoder.AgentOptions().BashTimeoutMs,
            EnableCursorVisibility = options.HideCursor,
            StatusBarEnabled = options.ShowStatusBar,
            // Only the outer composition owns real time: each turn gets a PeriodicTimer port.
            HeartbeatFactory = new PeriodicTimerHeartbeatFactory(TurnStatusIndicator.SpinnerFrameInterval),
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ui.RestoreCursor();
        ui.ShowBanner(Version);

        var configManager = new ConfigManager(
            options,
            ui,
            config,
            args,
            path => ConfigFile.ResolveConfigPath(path, home.Path));
        using var sessions = new SessionManager(home, options, Version)
        {
            WarningSink = ui.Warning,
        };
        var artifactTools = new SessionArtifactTools(sessions, options);
        // Publish immutable baselines on the session-owning thread so 80 ms heartbeat repaints
        // never enumerate AgentSession.MessageHistory; live LastKnownContextTokens updates and
        // compaction summaries are folded in without locking the session.
        var statusBarCache = new StatusBarSnapshotCache();
        ui.StatusBarSnapshotProvider = statusBarCache.Current;
        ui.OnCompactedSnapshotUpdate = statusBarCache.UpdateAfterCompaction;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => sessions.Dispose();
        await using var factory = new AgentFactory(options, ui)
        {
            // The manager reads its active session on every notification, so REPL switches are
            // never followed by a checkpoint written into the previous session's folder.
            CompactionCheckpointHook = sessions.WriteCompactionCheckpointAsync,
            ArtifactTools = artifactTools,
        };
        var sessionCommands = new SessionCommandHandler(
            sessions,
            ui,
            options.ContextTokens,
            artifactTools,
            compactSession: (activeSession, ct) => factory.CompactAsync(activeSession, ct));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => factory.DisposeSandboxSyncBestEffort();

        CodingAgent agent;
        AgentSession session;
        ManagedSession active;
        try
        {
            // Resolve managed state before any provider credentials or clients are touched.
            active = await sessions.LoadOrCreateAsync().ConfigureAwait(false);
            (agent, session) = await factory.CreateAsync(active.Session).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ui.Error(ex.Message);
            if (StartupErrorHints.For(ex.Message) is { } hint)
                ui.Info($"hint: {hint}");
            return 1;
        }

        factory.ShowConfiguration(active.Info);
        ui.SessionActive(active.Info, session);
        SpectreWidgets.WriteBlankLine(ui.RenderConsole);

        // Ctrl+C cancels the in-flight turn; at an idle prompt it finalizes latest.json and exits.
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true; // never let the runtime kill us mid-write
            var turn = _activeTurn;
            if (turn is { IsCancellationRequested: false })
            {
                // Show the cursor while cancellation is reported; the turn's finally and the
                // normal process-exit hook restore it again if control returns to the REPL.
                ui.RestoreCursor();
                ui.Info("cancelling…");
                turn.Cancel();
            }
            else
            {
                SaveLatestToDisk(ui, sessions);
                ui.RestoreCursor();
                factory.DisposeSandboxSyncBestEffort();
                sessions.Dispose();
                Environment.Exit(0);
            }
        };

        int exitCode;
        try
        {
            exitCode = options.Command == Command.Run
                ? await RunOnceAsync(agent, options, ui, sessions, factory, statusBarCache).ConfigureAwait(false)
                : await ChatAsync(agent, options, ui, configManager, sessions, sessionCommands, factory, statusBarCache)
                    .ConfigureAwait(false);
        }
        finally
        {
            SaveLatestToDisk(ui, sessions);
            ui.RestoreCursor();
        }
        return exitCode;
    }

    private static readonly string Version = (
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(Program).Assembly.GetName().Version?.ToString()
        ?? "0.0.0").Split('+')[0];

    /// <summary>Executes a single task (the <c>run</c> command). Returns the process exit code.</summary>
    private static async Task<int> RunOnceAsync(
        CodingAgent agent,
        CliOptions options,
        ConsoleUi ui,
        SessionManager sessions,
        AgentFactory factory,
        StatusBarSnapshotCache statusBarCache)
    {
        var hideCursor = ui.BeginCursorHiddenTurn();
        int exitCode;
        try
        {
            factory.RefreshCustomInstructions();
            statusBarCache.RefreshIfEligible(
                ui.IsStatusBarActive, options, sessions.Active?.Session, sessions.Active?.Info, factory.ResolvedModel);
            exitCode = await ExecuteTurnAsync(agent, sessions.Active!.Session, options.Task!, ui).ConfigureAwait(false);
            // Managed per-turn saves are silent; latest.json remains loadable if the run is interrupted.
            await SaveLatestAsync(ui, sessions, options.Task).ConfigureAwait(false);
        }
        finally
        {
            ui.EndCursorHiddenTurn(hideCursor);
        }
        return exitCode;
    }

    /// <summary>The interactive REPL.</summary>
    private static async Task<int> ChatAsync(
        CodingAgent agent,
        CliOptions options,
        ConsoleUi ui,
        ConfigManager config,
        SessionManager sessions,
        SessionCommandHandler sessionCommands,
        AgentFactory factory,
        StatusBarSnapshotCache statusBarCache)
    {
        // A bare `chat` with an initial task runs it first, then drops into the prompt.
        if (options.Task is { Length: > 0 } initial)
        {
            var hideCursor = ui.BeginCursorHiddenTurn();
            try
            {
                factory.RefreshCustomInstructions();
                statusBarCache.RefreshIfEligible(
                    ui.IsStatusBarActive, options, sessions.Active?.Session, sessions.Active?.Info, factory.ResolvedModel);
                await ExecuteTurnAsync(agent, sessions.Active!.Session, initial, ui).ConfigureAwait(false);
                statusBarCache.MarkDirty();
                await SaveLatestAsync(ui, sessions, initial).ConfigureAwait(false);
            }
            finally
            {
                ui.EndCursorHiddenTurn(hideCursor);
            }
        }

        ui.Info("Interactive session — /help for commands, /exit to quit.");
        SpectreWidgets.WriteBlankLine(ui.RenderConsole);

        while (true)
        {
            statusBarCache.RefreshIfEligible(
                ui.IsStatusBarActive, options, sessions.Active?.Session, sessions.Active?.Info, factory.ResolvedModel);
            ui.WriteReplPrompt();
            ui.BeginReplInput();
            string? line = null;
            var endedWithNewline = false;
            var readSucceeded = false;
            try
            {
                // High-level Spectre prompts repaint their own prompt line and reprompt on
                // invalid input; the REPL needs piped stdin/EOF and the custom ANSI input row.
                // Reading through Console.In preserves canonical line editing while distinguishing
                // Enter-terminated lines from pending input flushed by Ctrl+D/EOF without a newline.
                (line, endedWithNewline) = ReadReplLine(Console.In);
                readSucceeded = true;
            }
            finally
            {
                // Only Enter creates a new echoed row; EOF at an empty prompt blanks the bar 1 row
                // above without a blank separator, while EOF after pending text stays non-destructive
                // so upward erasure can never delete the preceding output row.
                if (readSucceeded)
                    ui.EndReplInput(line is not null, line, endedWithNewline);
                else
                    ui.EndReplInputNonDestructively();
            }
            if (line is null) // Ctrl+D / end of redirected input
            {
                SpectreWidgets.WriteBlankLine(ui.RenderConsole);
                break;
            }

            var input = line.Trim();
            var hideCursor = ui.BeginCursorHiddenTurn();
            try
            {
                if (input.Length == 0)
                    continue;

                if (input.StartsWith('/'))
                {
                    if (await HandleSlashCommandAsync(input, ui, config, sessionCommands)
                            .ConfigureAwait(false))
                        break;
                    if (SlashCommandMayAffectStatusBar(input))
                        statusBarCache.MarkDirty();
                    continue;
                }

                // Session switches replace the active AgentSession and artifact folder; refresh
                // both before the next model turn.
                factory.RefreshCustomInstructions();
                statusBarCache.RefreshIfEligible(
                    ui.IsStatusBarActive, options, sessions.Active?.Session, sessions.Active?.Info, factory.ResolvedModel);
                await ExecuteTurnAsync(agent, sessions.Active!.Session, input, ui).ConfigureAwait(false);
                statusBarCache.MarkDirty();
                // Managed per-turn saves are silent; /save is gone because persistence is automatic.
                await SaveLatestAsync(ui, sessions, input).ConfigureAwait(false);
            }
            finally
            {
                ui.EndCursorHiddenTurn(hideCursor);
            }
        }

        await SaveLatestAsync(ui, sessions).ConfigureAwait(false);
        return 0;
    }

    /// <summary>Runs one agent turn with streaming output. Returns a process exit code (0 success, 1 error, 2 max steps, 130 cancelled).</summary>
    private static async Task<int> ExecuteTurnAsync(CodingAgent agent, AgentSession session, string input, ConsoleUi ui)
    {
        using var turnCts = new CancellationTokenSource();
        _activeTurn = turnCts;
        try
        {
            var stream = SessionArtifactFactsStream.Wrap(
                agent.ExecuteStreamingAsync(session, input, turnCts.Token),
                turnCts.Token);
            var result = await ui.RenderStreamAsync(stream, turnCts.Token).ConfigureAwait(false);
            if (result is null)
            {
                ui.Error("the agent produced no result.");
                return 1;
            }

            ui.ShowResult(result, session);
            return result.Status switch
            {
                "Success" => 0,
                "MaxStepsReached" => 2,
                _ => 1,
            };
        }
        catch (OperationCanceledException)
        {
            SpectreWidgets.WriteBlankLine(ui.RenderConsole);
            ui.Info("cancelled.");
            return 130;
        }
        catch (Exception ex)
        {
            ui.Error(ex.Message);
            return 1;
        }
        finally
        {
            _activeTurn = null;
        }
    }

    /// <summary>Handles a /command. Returns true when the REPL should exit.</summary>
    private static async Task<bool> HandleSlashCommandAsync(
        string input,
        ConsoleUi ui,
        ConfigManager config,
        SessionCommandHandler sessionCommands)
    {
        var parts = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var cmd = parts[0].ToLowerInvariant();
        var arg = parts.Length > 1 ? parts[1].Trim() : null;

        switch (cmd)
        {
            case "/exit":
            case "/quit":
            case "/q":
                return true;

            case "/help":
                ui.ShowReplHelp();
                return false;

            case "/clear":
                ui.Clear();
                return false;

            case "/new":
                await sessionCommands.HandleNewAsync(arg).ConfigureAwait(false);
                return false;

            case "/fork":
                await sessionCommands.HandleForkAsync(arg).ConfigureAwait(false);
                return false;

            case "/compact":
            {
                using var compactCts = new CancellationTokenSource();
                _activeTurn = compactCts;
                try
                {
                    await sessionCommands.HandleCompactAsync(arg, compactCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    _activeTurn = null;
                }
                return false;
            }

            case "/session":
                await sessionCommands.HandleSessionAsync(arg).ConfigureAwait(false);
                return false;

            case "/config":
                return HandleConfigCommand(arg, ui, config);

            case "/markdown":
                return HandleMarkdownCommand(arg, ui, config);

            case "/verbose":
                return HandleVerboseCommand(arg, ui, config);

            case "/statusbar":
                return HandleStatusBarCommand(arg, ui, config);

            case "/save":
                ui.Error("/save was removed — managed sessions are saved automatically; see /session");
                return false;

            default:
                ui.Error($"unknown command '{cmd}' — /help lists available commands");
                return false;
        }
    }

    /// <summary>Handles /config and /config save [file].</summary>
    private static bool HandleConfigCommand(string? arg, ConsoleUi ui, ConfigManager config)
    {
        var parts = arg?.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries) ?? [];
        var verb = parts.Length > 0 ? parts[0].ToLowerInvariant() : null;
        var filename = parts.Length > 1 ? parts[1].Trim() : null;
        try
        {
            if (verb is null)
            {
                config.Show();
                return false;
            }
            if (verb == "save")
            {
                config.Save(string.IsNullOrWhiteSpace(filename) ? null : filename);
                return false;
            }
            ui.Error($"unknown /config command '{verb}' — use /config or /config save [file]");
            return false;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
                                   IOException or UnauthorizedAccessException or NotSupportedException or
                                   YamlDotNet.Core.YamlException)
        {
            ui.Error(ex.Message);
            return false;
        }
    }

    /// <summary>Handles /markdown [auto|live|full|raw].</summary>
    private static bool HandleMarkdownCommand(string? arg, ConsoleUi ui, ConfigManager config)
    {
        if (string.IsNullOrWhiteSpace(arg))
        {
            ui.Info($"markdown mode: {ui.MarkdownMode.ToString().ToLowerInvariant()} (auto|live|full|raw)");
            return false;
        }

        switch (arg.Trim().ToLowerInvariant())
        {
            case "auto": ui.MarkdownMode = MarkdownMode.Auto; break;
            case "live": ui.MarkdownMode = MarkdownMode.Live; break;
            case "full": ui.MarkdownMode = MarkdownMode.Full; break;
            case "raw":
            case "off":
            case "none": ui.MarkdownMode = MarkdownMode.Raw; break;
            default:
                ui.Error($"unknown markdown mode '{arg}' — use auto, live, full or raw");
                return false;
        }

        config.MarkLive("markdown");
        ui.Info($"markdown mode: {ui.MarkdownMode.ToString().ToLowerInvariant()}");
        return false;
    }

    /// <summary>Handles /verbose [on|off]: compact one-liners vs full tool-call panels.</summary>
    private static bool HandleVerboseCommand(string? arg, ConsoleUi ui, ConfigManager config)
    {
        if (string.IsNullOrWhiteSpace(arg))
        {
            ui.Info($"tool display: {(ui.VerboseToolResults ? "verbose" : "compact")} (on|off)");
            return false;
        }

        switch (arg.Trim().ToLowerInvariant())
        {
            case "on" or "true" or "yes":
                ui.ToolDisplay = ToolDisplayMode.Verbose;
                break;
            case "off" or "false" or "no":
                ui.ToolDisplay = ToolDisplayMode.Compact;
                break;
            default:
                ui.Error($"unknown verbose setting '{arg}' — use on or off");
                return false;
        }

        config.MarkLive("verbose");
        ui.Info($"tool display: {(ui.VerboseToolResults ? "verbose (full panels)" : "compact (one line)")}");
        return false;
    }

    /// <summary>Handles /statusbar [on|off]: the inline status bar toggle.</summary>
    private static bool HandleStatusBarCommand(string? arg, ConsoleUi ui, ConfigManager? config)
    {
        if (string.IsNullOrWhiteSpace(arg))
        {
            ui.Info($"status bar: {(ui.StatusBarEnabled ? "on" : "off")} (on|off)");
            return false;
        }

        switch (arg.Trim().ToLowerInvariant())
        {
            case "on" or "true" or "yes":
                ui.StatusBarEnabled = true;
                break;
            case "off" or "false" or "no":
                ui.StatusBarEnabled = false;
                break;
            default:
                ui.Error($"unknown status bar setting '{arg}' — use on or off");
                return false;
        }

        config?.MarkLive("status-bar");
        ui.Info($"status bar: {(ui.StatusBarEnabled ? "on" : "off")} (interactive ANSI terminals only)");
        return false;
    }

    /// <summary>
    /// Reads one line from <paramref name="reader"/> while distinguishing Enter-terminated lines
    /// (<c>\n</c>, <c>\r\n</c>, or <c>\r</c>) from pending input flushed by EOF/Ctrl+D without a
    /// trailing newline.
    /// </summary>
    internal static (string? Line, bool EndedWithNewline) ReadReplLine(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        StringBuilder? sb = null;
        while (true)
        {
            var ch = reader.Read();
            if (ch == -1)
                return sb is null ? (null, false) : (sb.ToString(), false);

            if (ch == '\n')
                return (sb?.ToString() ?? string.Empty, true);

            if (ch == '\r')
            {
                if (reader.Peek() == '\n')
                    reader.Read();
                return (sb?.ToString() ?? string.Empty, true);
            }

            sb ??= new StringBuilder();
            sb.Append((char)ch);
        }
    }

    private static bool SlashCommandMayAffectStatusBar(string input)
    {
        var space = input.IndexOf(' ');
        var cmd = (space < 0 ? input : input[..space]).ToLowerInvariant();
        return cmd is "/new" or "/fork" or "/compact" or "/session" or "/statusbar" or "/markdown";
    }

    /// <summary>Builds a fresh CLI-only snapshot for the inline status bar.</summary>
    internal static StatusBarSnapshot BuildStatusBarSnapshot(
        CliOptions options,
        AgentSession? session,
        ManagedSessionInfo? info,
        string? resolvedModel = null)
    {
        var contextTokens = session is null
            ? 0
            : Math.Max(session.LastKnownContextTokens, session.EstimatedContextTokens);
        return BuildStatusBarSnapshot(options, session, info, contextTokens, resolvedModel);
    }

    /// <summary>Builds a fresh CLI-only snapshot using a precomputed context token count.</summary>
    internal static StatusBarSnapshot BuildStatusBarSnapshot(
        CliOptions options,
        AgentSession? session,
        ManagedSessionInfo? info,
        long contextTokens,
        string? resolvedModel = null)
    {
        _ = session;
        var provider = Environment.GetEnvironmentVariable("LLM_PROVIDER");
        var model = !string.IsNullOrWhiteSpace(resolvedModel)
            ? resolvedModel.Trim()
            : !string.IsNullOrWhiteSpace(options.Model)
                ? options.Model.Trim()
                : string.IsNullOrWhiteSpace(provider) ? "default" : provider.Trim() + "/default";
        var sessionName = info?.HistoryEnabled == true
            ? info?.Name ?? "session"
            : "ephemeral";
        return new StatusBarSnapshot(
            model,
            options.ReasoningEffort?.ToString().ToLowerInvariant(),
            sessionName,
            Math.Max(0, contextTokens),
            options.ContextTokens ?? CliOptions.DefaultContextTokens,
            ConsoleUi.DefaultCompactionThreshold);
    }

    /// <summary>
    /// Silently replaces the managed session's <c>latest.json</c> after a completed turn and
    /// appends a bounded turn event. Errors are reported through widgets but never turn a
    /// successful agent response into a crash. Finalizers pass no user input and only save state.
    /// </summary>
    private static async Task SaveLatestAsync(
        ConsoleUi ui,
        SessionManager sessions,
        string? userInput = null)
    {
        var session = sessions.Active?.Session;
        if (session is null)
            return;
        try
        {
            await sessions.SaveLatestAsync(session).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsSessionWriteError(ex))
        {
            ui.Error($"failed to save managed session: {ex.Message}");
        }

        if (userInput is not null)
        {
            // RecordTurnAsync reports its own non-fatal event I/O warnings through the UI.
            await sessions.RecordTurnAsync(session, userInput).ConfigureAwait(false);
        }
    }

    /// <summary>Synchronous variant used from the Ctrl+C handler and process-exit finalizer.</summary>
    private static void SaveLatestToDisk(ConsoleUi ui, SessionManager sessions)
    {
        var session = sessions.Active?.Session;
        if (session is null)
            return;
        try
        {
            sessions.SaveLatestAsync(session).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (IsSessionWriteError(ex))
        {
            ui.Error($"failed to save managed session: {ex.Message}");
        }
    }

    private static bool IsSessionWriteError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or
            InvalidOperationException or ArgumentException or System.Text.Json.JsonException or
            System.Security.SecurityException;
}
