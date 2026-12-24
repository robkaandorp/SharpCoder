using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder.SubAgents;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Spectre.Console-based renderer for the CLI: banner, configuration summary, streaming
/// responses with a delayed "thinking" spinner, tool-call narration, and result/session summaries.
/// All agent-facing output flows through here so the interactive and one-shot paths share
/// the same look and feel. Every write uses a Spectre.Console <c>IRenderable</c> through
/// <see cref="SpectreWidgets"/>, including blank lines, plain stderr diagnostics and raw
/// terminal-control frames.
///
/// This class is thin composition: real time (the <see cref="IStatusHeartbeat"/> port), the clock,
/// and console capabilities are supplied by the outer CLI composition. Update handling itself is
/// a synchronous <see cref="StreamingUpdateDispatcher"/> with no timer or thread of its own.
/// </summary>
public sealed class ConsoleUi
{
    private const string Accent = "cyan";
    private const string Good = "green";
    private const string Warn = "yellow";
    private const string Bad = "red";

    // Use a subdued navy instead of the bright standard-blue background (ANSI 44). True-colour
    // terminals get a precise dark navy; 8-bit/standard terminals get the 256-colour navy palette.
    // Bright green/white keep the prompt and typed text readable on the darker row.
    private const string TrueColorReplInputBackground = "\x1b[48;2;10;31;58m";
    private const string EightBitReplInputBackground = "\x1b[48;5;17m";
    private const string ReplInputPromptForeground = "\x1b[92m";
    private const string ReplInputTextForeground = "\x1b[97m";
    private const string AnsiReset = "\x1b[0m";
    private const string EraseEntireLine = "\u001b[2K";
    private const string MoveUpOneRow = "\u001b[1A";
    private const string MoveDownOneRow = "\u001b[1B";
    private const string EnableBracketedPaste = "\u001b[?2004h";
    private const string DisableBracketedPaste = "\u001b[?2004l";
    // Erase from the cursor to the end of the row. After Enter the cursor is at column zero,
    // so this clears the terminal's newly created line with the default background.
    private const string EraseToEndOfLine = "\x1b[0K";
    // One blank, default-background row before the next prompt or agent output. Spectre's
    // widget renderer emits line breaks using the host newline, so use Environment.NewLine
    // instead of a hard-coded CRLF: Windows gets CRLF, Linux/macOS get LF.
    private static readonly string ReplInputBlankLine = Environment.NewLine;

    private static string ReplInputBackground(ColorSystem colorSystem) =>
        colorSystem == ColorSystem.TrueColor
            ? TrueColorReplInputBackground
            : EightBitReplInputBackground;

    /// <summary>
    /// Fallback when the effective threshold is not supplied by the caller. Taken from the
    /// library's own defaults rather than duplicating the magic 0.8 in the UI.
    /// </summary>
    internal static readonly double DefaultCompactionThreshold = new SharpCoder.AgentOptions().CompactionThreshold;

    /// <summary>How assistant markdown is rendered. Set by the caller from <c>--markdown</c>.</summary>
    public MarkdownMode MarkdownMode { get; set; } = MarkdownMode.Auto;

    /// <summary>
    /// How tool calls are displayed: compact one-liners (default) or full panels. Controlled by
    /// <c>/verbose</c> and <c>--verbose</c>. Kept as a separate property so the mode can be set
    /// without implying anything about result truncation.
    /// </summary>
    public ToolDisplayMode ToolDisplay { get; set; } = ToolDisplayMode.Compact;

    /// <summary>
    /// Compatibility shim over <see cref="ToolDisplay"/>: the old <c>--verbose</c> flag now selects
    /// the full panel display. Existing callers/tests that set it keep working.
    /// </summary>
    public bool VerboseToolResults
    {
        get => ToolDisplay == ToolDisplayMode.Verbose;
        set => ToolDisplay = value ? ToolDisplayMode.Verbose : ToolDisplayMode.Compact;
    }

    /// <summary>
    /// Console used for rendered widgets such as the startup configuration table. Defaults to
    /// <see cref="AnsiConsole.Console"/>; a host can inject a recording console.
    /// </summary>
    public IAnsiConsole RenderConsole { get; init; } = AnsiConsole.Console;

    /// <summary>
    /// Tick source for status repaints while the stream is idle. The composition root
    /// (<c>Program.Main</c>) supplies a <see cref="PeriodicTimerHeartbeat"/>.
    /// <see cref="RenderStreamAsync"/> never creates a real timer.
    /// </summary>
    internal IStatusHeartbeatFactory? HeartbeatFactory { get; init; }

    /// <summary>Coordinates transient status frames with every other rendered widget.</summary>
    private readonly object _turnOutputGate = new();

    /// <summary>Clock port for status refreshes. Production uses UTC wall-clock time.</summary>
    internal Func<DateTimeOffset>? StatusClock { get; init; }

    /// <summary>Minimum time between status repaints. Production defaults to one second.</summary>
    internal TimeSpan? StatusRefreshInterval { get; init; }

    /// <summary>
    /// Records deterministic progress lines in a non-interactive/recording console. Production
    /// keeps this disabled so redirected and raw stdout stay plain model text.
    /// </summary>
    internal bool EnableGenerationStatus { get; init; }

    /// <summary>Resolved default Bash timeout for the two-line in-flight Bash preview.</summary>
    internal int DefaultBashTimeoutMs { get; init; } = new SharpCoder.AgentOptions().BashTimeoutMs;

    /// <summary>
    /// Lets compaction notices use the injected console even in raw mode. Production raw mode
    /// writes them to stderr instead; recording harnesses can opt into the injected console.
    /// </summary>
    internal bool ForceCompactionNoticesToRenderConsole { get; init; }

    /// <summary>Overrides terminal detection for deterministic transient cursor painting.</summary>
    internal bool? StatusInteractiveOverride { get; init; }

    /// <summary>
    /// User preference for the inline status bar. Production sets this from the parsed CLI/config
    /// option; capability checks still disable the bar in raw, redirected or plain terminals.
    /// </summary>
    internal bool StatusBarEnabled
    {
        get => _statusBarEnabled;
        set => _statusBarEnabled = value;
    }

    /// <summary>
    /// Supplies a fresh, CLI-owned snapshot on each repaint so session switches and token changes
    /// are reflected without exposing rendering hooks in the core library.
    /// </summary>
    internal Func<StatusBarSnapshot?>? StatusBarSnapshotProvider { get; set; }

    /// <summary>
    /// Supplies the live count of staged <c>/attach</c> items so the REPL prompt shows a compact
    /// badge when the inline status bar is unavailable, disabled, or omits the count.
    /// </summary>
    internal Func<int>? StagedAttachmentsProvider { get; set; }

    /// <summary>Exact prompt prefix painted by the most recent <see cref="WriteReplPrompt"/> call.</summary>
    internal string LastReplPromptPrefix { get; private set; } = "❯ ";

    /// <summary>
    /// Optional callback invoked on compaction completion so a cached status-bar baseline can
    /// reflect <see cref="CompactionResult.TokensAfter"/> without enumerating live history.
    /// </summary>
    internal Action<long>? OnCompactedSnapshotUpdate { get; set; }

    /// <summary>Receives raw-mode diagnostics; production uses stderr.</summary>
    internal TextWriter? StatusErrorWriter { get; init; }

    /// <summary>
    /// Terminal-input ownership shared with the REPL, picker, question and confirmation readers.
    /// Set by the composition root. Completion notices arriving while a foreground reader owns
    /// the terminal are queued instead of corrupting the active input row.
    /// </summary>
    internal InputOwnershipGate? InputOwnership { get; set; }

    /// <summary>
    /// Hides the terminal cursor while the agent renders a turn. The REPL prompt and tool
    /// authorization prompts temporarily show it so the user can see where input goes.
    /// Set from <c>--show-cursor</c> at the composition root.
    /// </summary>
    internal bool EnableCursorVisibility { get; init; }

    /// <summary>Overrides the delayed spinner's idle timeout (production uses the default).</summary>
    internal TimeSpan? ThinkingDelay { get; init; }

    /// <summary>Overrides terminal capability detection for cursor-visibility hosts.</summary>
    internal bool? CursorVisibilityOverride { get; init; }

    private TextWriter StatusError => StatusErrorWriter ?? Console.Error;

    private IAnsiConsole StatusConsole => SpectreWidgets.CreatePlainTextConsole(StatusError);

    private TurnStatusIndicator? _status;

    /// <summary>Owns terminal cursor visibility across turns and interactive prompts.</summary>
    internal TerminalCursorVisibilityScope CursorVisibility =>
        _cursorVisibility ??= new TerminalCursorVisibilityScope(RenderConsole, CursorVisibilityOverride);

    private TerminalCursorVisibilityScope? _cursorVisibility;
    private volatile bool _statusBarEnabled;
    private bool _replInputStyled;
    private bool _replPromptHasStatusBar;
    private bool _bracketedPasteEnabled;
    private int _compactionStartCount;
    private readonly Queue<SubAgentInfo> _pendingSubAgentNotices = new();
    private const int MaxPendingSubAgentNotices = 32;

    /// <summary>True when the most recent <see cref="RenderStandaloneCompactionAsync"/> invoked <see cref="Compacting"/>.</summary>
    internal bool LastStandaloneCompactionAttempted { get; private set; }

    /// <summary>Exposes the shared status channel to hosts that drive status explicitly.</summary>
    internal TurnStatusIndicator SharedStatus => Status;

    /// <summary>The status channel shared by compaction callbacks and the streaming render loop.</summary>
    private TurnStatusIndicator Status => _status ??= new TurnStatusIndicator(
        RenderConsole,
        StatusClock,
        StatusRefreshInterval,
        _turnOutputGate,
        ThinkingDelay)
    {
        EnableGenerationStatus = EnableGenerationStatus,
        InteractiveOverride = StatusInteractiveOverride,
        TransientAllowed = () => EffectiveMarkdownMode(RenderConsole) != MarkdownMode.Raw,
        RecordedStatusAllowed = () => EffectiveMarkdownMode(RenderConsole) != MarkdownMode.Raw,
        WriteStartNotice = WriteCompactionStartNotice,
        WriteToolNotice = WriteToolStartNotice,
        StatusBarLine = BuildStatusBarAnsi,
    };

    private void WriteToolStartNotice(string label)
    {
        // Production piped/raw stdout must stay byte-pure, so bounded tool notices go to stderr.
        SpectreWidgets.WriteTextLine(StatusConsole, "🔧 " + label);
    }

    /// <summary>Prints the application banner.</summary>
    public void ShowBanner(string version)
    {
        var grid = new Grid().AddColumn();
        grid.AddRow(new Markup($"[bold {Accent}]SharpCoder.Cli[/] [dim]v{Markup.Escape(version)}[/]"));
        grid.AddRow(new Markup("[dim]An autonomous coding agent for your terminal[/]"));
        SpectreWidgets.WriteWidget(RenderConsole, new Panel(grid)
        {
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(Color.Cyan1),
            Padding = new Padding(1, 0),
            Expand = false,
        });
        SpectreWidgets.WriteBlankLine(RenderConsole);
    }

    private static string ShellDescription(SharpCoder.ShellPreference shell) => shell switch
    {
        SharpCoder.ShellPreference.Auto => IsWindows ? "auto (pwsh → powershell.exe → cmd.exe)" : "auto (bash, then /bin/sh)",
        SharpCoder.ShellPreference.Pwsh => "pwsh (PowerShell 7+)",
        SharpCoder.ShellPreference.PowerShell => "powershell.exe (Windows PowerShell 5.1)",
        SharpCoder.ShellPreference.Cmd => "cmd.exe",
        SharpCoder.ShellPreference.Bash => IsWindows ? "bash (Git for Windows or WSL)" : "bash (or /bin/sh)",
        _ => shell.ToString(),
    };

    private static bool IsWindows => System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows);

    /// <summary>Renders the resolved configuration table after startup.</summary>
    public void Configuration(
        string? model,
        string workDirectory,
        int maxSteps,
        bool enableBash,
        bool readOnly,
        bool noEnvContext,
        ToolConfirmationMode confirmTools,
        ReasoningEffort? reasoning,
        int? contextTokens,
        SharpCoder.ShellPreference shell,
        string? resolvedShell = null,
        double? compactionThreshold = null,
        int? bashTimeoutMs = null,
        bool webToolsEnabled = false,
        string? webBackend = null,
        string? envFilePath = null,
        int envFileAppliedVariables = 0,
        int envFileSkippedVariables = 0,
        string? configPath = null,
        bool configFileLoaded = false,
        ManagedSessionInfo? managedSession = null,
        bool bashHomeGuard = true,
        ContainerSandboxInfo? sandbox = null,
        bool statusBar = true,
        string? subAgents = null,
        string? ssh = null)
    {
        // Read the library's real default instead of duplicating a magic 0.8 here. Callers may
        // pass the effective value when they have one (e.g. the factory's AgentOptions instance).
        var threshold = compactionThreshold ?? DefaultCompactionThreshold;
        var effectiveContext = contextTokens ?? CliOptions.DefaultContextTokens;
        var contextValue = contextTokens is null
            ? $"{effectiveContext:n0} [dim](default)[/]"
            : $"{effectiveContext:n0}";
        var compactAt = (long)(effectiveContext * threshold);
        var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey).AddColumn("[dim]Setting[/]").AddColumn("[dim]Value[/]");
        table.AddRow("Model", Markup.Escape(model ?? $"default ($LLM_PROVIDER → {Environment.GetEnvironmentVariable("LLM_PROVIDER") ?? "copilot"})"));
        table.AddRow("Working directory", Markup.Escape(workDirectory));
        table.AddRow("Max steps", maxSteps.ToString());
        table.AddRow("Context window", $"{contextValue} [dim](compacts at ~{compactAt:n0})[/]");
        table.AddRow("Bash tool", enableBash
            ? sandbox is not null
                ? $"[green]enabled (sandboxed)[/] [dim](commands run inside {Markup.Escape(sandbox.RuntimeName)} container)[/]"
                : $"[{Warn}]enabled[/] [dim](the agent can run arbitrary shell commands)[/]"
            : "[dim]disabled[/]");
        table.AddRow("Sandbox", sandbox is not null
            ? FormatSandboxConfigurationRow(sandbox)
            : "[dim]off (host execution)[/]");
        var effectiveTimeout = bashTimeoutMs ?? new SharpCoder.AgentOptions().BashTimeoutMs;
        table.AddRow("Bash timeout",
            $"[dim]{Markup.Escape(ToolDisplayFormatters.Timeout(effectiveTimeout))}" +
            (bashTimeoutMs is null ? " (default)" : string.Empty) + "[/]");
        table.AddRow("Home guard", !enableBash
            ? "[dim]n/a (bash disabled)[/]"
            : bashHomeGuard
                ? "[green]on[/] [dim]($HOME assignment and destructive home paths are refused)[/]"
                : $"[{Warn}]off[/] [dim](host disabled AgentOptions.BashHomeGuard; $HOME is unprotected)[/]");
        table.AddRow("File writes", readOnly
            ? "[dim]disabled (--read-only)[/]"
            : $"[{Warn}]enabled[/] [dim](write_file/edit_file run without confirmation)[/]");
        table.AddRow("Shell", resolvedShell is not null
            ? $"[dim]{Markup.Escape(resolvedShell)}[/]"
            : $"[dim]{Markup.Escape(ShellDescription(shell))}[/]");
        table.AddRow("Reasoning", reasoning?.ToString() ?? "[dim]provider default[/]");
        table.AddRow("Env context", noEnvContext
            ? "[dim]off (--no-env-context)[/]"
            : "[dim]on (OS, SDK, git, workspace, tools in system prompt)[/]");
        if (configPath is not null)
        {
            table.AddRow("Config file",
                $"[dim]{Markup.Escape(configPath)}[/] [dim]({(configFileLoaded ? "loaded" : "not found")})[/]");
        }
        if (envFilePath is not null)
        {
            var skipped = envFileSkippedVariables == 0
                ? string.Empty
                : $", {envFileSkippedVariables} existing kept";
            table.AddRow("Env file",
                $"[dim]{Markup.Escape(envFilePath)}[/] [dim]({envFileAppliedVariables} applied{skipped})[/]");
        }
        table.AddRow("Web tools", webToolsEnabled
            ? $"[{Warn}]enabled[/] [dim](web_search/web_fetch → {Markup.Escape(webBackend ?? "https://ollama.com")})[/]"
            : "[dim]disabled (no OLLAMA_API_KEY, or --no-web-tools)[/]");
        table.AddRow("Tool confirmation", confirmTools switch
        {
            ToolConfirmationMode.Never => "[dim]off (all guarded calls allowed)[/]",
            ToolConfirmationMode.Always => $"[{Warn}]always[/] [dim](every guarded call)[/]",
            _ => $"[{Warn}]auto[/] [dim](interactive: prompt; piped: allow)[/]",
        });
        table.AddRow("Cursor", EnableCursorVisibility
            ? "[dim]hidden while rendering, shown for input[/]"
            : "[dim]always visible (--show-cursor)[/]");
        table.AddRow("Status bar", statusBar
            ? "[green]on[/] [dim](interactive ANSI terminals)[/]"
            : "[dim]off[/]");
        if (subAgents is not null)
            table.AddRow("Sub-agents", subAgents);
        if (ssh is not null)
            table.AddRow("SSH", ssh);
        if (managedSession is not null)
        {
            table.AddRow("Session home",
                $"[dim]{Markup.Escape(managedSession.HomePath)}[/] [dim]({managedSession.HomeSourceLabel})[/]");
            table.AddRow("Session history", managedSession.HistoryEnabled
                ? managedSession.Restored ? "[green]restored[/]" : "[green]new[/]"
                : "[dim]off (in memory)[/]");
            if (managedSession.Name is not null)
                table.AddRow("Session name", Markup.Escape(managedSession.Name));
            if (managedSession.Directory is not null)
                table.AddRow("Session folder", $"[dim]{Markup.Escape(managedSession.Directory)}[/]");
            if (managedSession.Warning is not null)
                table.AddRow("Session warning", $"[{Warn}]{Markup.Escape(managedSession.Warning)}[/]");
        }
        SpectreWidgets.WriteWidget(RenderConsole, table);
    }

    /// <summary>Notes that a raw session was restored from disk (legacy API).</summary>
    public void SessionRestored(AgentSession session)
    {
        SpectreWidgets.WriteMarkupLine(RenderConsole,
            $"[{Good}]✓[/] Restored session [dim]{Markup.Escape(session.SessionId)}[/] — " +
            $"{session.MessageHistory.Count} message(s), {session.TotalToolCalls} tool call(s), " +
            $"{session.InputTokensUsed + session.OutputTokensUsed:n0} tokens used so far.");
    }

    /// <summary>Reports the active managed session's name, identity and folder through widgets.</summary>
    public void SessionActive(ManagedSessionInfo info, AgentSession session)
    {
        var verb = info.Restored ? "Restored" : "Started";
        var name = info.Name is null ? "in-memory session" : Markup.Escape(info.Name);
        var folder = info.Directory is null ? "no files" : Markup.Escape(info.Directory);
        SpectreWidgets.WriteMarkupLine(RenderConsole,
            $"[{Good}]✓[/] {verb} session [dim]{name}[/] — " +
            $"id [dim]{Markup.Escape(session.SessionId)}[/], folder [dim]{folder}[/]");
    }

    /// <summary>
    /// Replays the trailing viewport (~1.5 screens, always at least the most recent turn) of an
    /// existing session's chat history using the live REPL look (dark-navy <c>❯ </c> user prompt
    /// bars, compact <c>🔧</c> tool lines, rendered Markdown replies, and compaction dividers).
    /// Suppressed in raw/redirected mode and when the session has no displayable turns.
    /// </summary>
    internal void ShowRecentHistory(AgentSession? session, bool leadingBlankLine = false)
    {
        if (session is null || session.MessageHistory.Count == 0)
            return;

        var effectiveMode = EffectiveMarkdownMode(RenderConsole);
        if (effectiveMode == MarkdownMode.Raw)
            return;

        var turns = SessionHistoryReplay.ExtractTurns(session.MessageHistory);
        if (turns.Count == 0)
            return;

        var width = Math.Max(40, RenderConsole.Profile.Width);
        var targetRows = SessionHistoryReplay.ComputeTargetRows(RenderConsole.Profile.Height);
        var plan = SessionHistoryReplay.SelectTurns(turns, width, targetRows);
        if (plan.SelectedTurns.Count == 0)
            return;

        if (leadingBlankLine)
            SpectreWidgets.WriteBlankLine(RenderConsole);

        SessionHistoryReplay.Render(RenderConsole, plan, WriteHistoricalUserPrompt);
    }

    private void WriteHistoricalUserPrompt(IReadOnlyList<SessionHistoryReplay.UserPromptLine> lines)
    {
        if (lines.Count == 0)
            return;

        lock (_turnOutputGate)
        {
            if (CanStyleReplInput)
            {
                var background = ReplInputBackground(RenderConsole.Profile.Capabilities.ColorSystem);
                var rowWidth = Math.Max(1, RenderConsole.Profile.Width - 1);
                var sb = new StringBuilder();
                for (var i = 0; i < lines.Count; i++)
                {
                    var line = lines[i];
                    var prefix = i == 0 ? "❯ " : "  ";
                    var textWidth = ToolDisplayFormatters.CellWidth(prefix) + ToolDisplayFormatters.CellWidth(line.Text);
                    var pad = Math.Max(0, rowWidth - textWidth);

                    sb.Append(background);
                    if (i == 0)
                        sb.Append(ReplInputPromptForeground);
                    sb.Append(prefix);
                    sb.Append(AnsiReset);
                    sb.Append(background);
                    sb.Append(line.IsDimNote ? "\x1b[2;37m" : ReplInputTextForeground);
                    sb.Append(line.Text);
                    if (pad > 0)
                        sb.Append(' ', pad);
                    sb.Append(AnsiReset);
                    sb.Append(Environment.NewLine);
                }

                TerminalStatusWriter.WriteRaw(RenderConsole, sb.ToString());
                SpectreWidgets.WriteBlankLine(RenderConsole);
                return;
            }

            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                var escaped = Markup.Escape(line.Text);
                var body = line.IsDimNote ? $"[dim]{escaped}[/]" : escaped;
                var prefix = i == 0 ? "[green]❯[/] " : "  ";
                SpectreWidgets.WriteMarkupLine(RenderConsole, prefix + body);
            }

            SpectreWidgets.WriteBlankLine(RenderConsole);
        }
    }

    private static string FormatSandboxConfigurationRow(ContainerSandboxInfo sandbox)
    {
        var details = new List<string>
        {
            $"{sandbox.Image} → {sandbox.WorkspaceFolder}{(sandbox.ReadOnlyWorkspace ? ", ro" : string.Empty)}",
            $"mem {sandbox.MemoryLimit}",
        };
        if (sandbox.NuGetAuthProxyFeedCount > 0)
            details.Add($"nuget-auth proxy ({sandbox.NuGetAuthProxyFeedCount} feed{(sandbox.NuGetAuthProxyFeedCount == 1 ? string.Empty : "s")}, ro)");
        if (sandbox.NuGetCacheMounted)
            details.Add("nuget-cache:ro");
        return $"[green]{Markup.Escape(sandbox.RuntimeName)}[/] [dim]({Markup.Escape(string.Join(", ", details))})[/]";
    }

    /// <summary>Reports a new fork, its source, new identity and folder through widgets.</summary>
    public void SessionForked(ManagedSessionInfo info, AgentSession session, string? sourceName)
    {
        var name = info.Name is null ? "in-memory session" : Markup.Escape(info.Name);
        var source = sourceName is null ? "(unknown source)" : Markup.Escape(sourceName);
        var folder = info.Directory is null ? "no files" : Markup.Escape(info.Directory);
        SpectreWidgets.WriteMarkupLine(RenderConsole,
            $"[{Good}]✓[/] Forked session [dim]{name}[/] from [dim]{source}[/] — " +
            $"id [dim]{Markup.Escape(session.SessionId)}[/], folder [dim]{folder}[/]");
    }

    /// <summary>Dim note shown when context compaction starts.</summary>
    public void Compacting()
    {
        // A compaction callback can fire while RenderStreamAsync is awaiting its next update.
        // Compaction status takes priority over any delayed idle spinner. Preserve the original
        // idle deadline when callbacks overlap so a long compaction still shows activity.
        lock (_turnOutputGate)
        {
            _compactionStartCount++;
            var idleSince = Status.IdleSince;
            Status.BeginCompaction();
            Status.RestoreIdle(idleSince);
        }
    }

    /// <summary>
    /// Shows a visually separated compaction summary with before/after message and token counts.
    /// Interactive terminals get a blank line, a cyan horizontal rule and a blank line; raw
    /// output keeps a plain-text notice on stderr.
    /// </summary>
    public void Compacted(CompactionResult result)
    {
        OnCompactedSnapshotUpdate?.Invoke(result.TokensAfter);
        lock (_turnOutputGate)
            Status.EndCompaction();
        WriteCompactionSummary(
            $"↻ compacted {result.MessagesBefore} → {result.MessagesAfter} messages " +
            $"({result.TokensBefore:n0} → {result.TokensAfter:n0} tokens, -{result.ReductionPercent}%)");
    }

    private MarkdownMode EffectiveMarkdownMode(IAnsiConsole console) =>
        MarkdownMode == MarkdownMode.Auto
            ? (console.Profile.Capabilities.Interactive ? MarkdownMode.Live : MarkdownMode.Raw)
            : MarkdownMode;

    private void WriteCompactionStartNotice()
    {
        if (EffectiveMarkdownMode(RenderConsole) == MarkdownMode.Raw &&
            !ForceCompactionNoticesToRenderConsole)
            SpectreWidgets.WriteTextLine(StatusConsole, "↻ compacting context…");
        else
            SpectreWidgets.WriteMarkupLine(RenderConsole, "[dim]↻ compacting context…[/]");
    }

    /// <summary>
    /// Renders the compaction completion as a separated block. Raw/redirected output stays a
    /// plain stderr notice; recording harnesses can opt into the rendered console.
    /// </summary>
    private void WriteCompactionSummary(string text)
    {
        lock (_turnOutputGate)
        {
            if (EffectiveMarkdownMode(RenderConsole) == MarkdownMode.Raw &&
                !ForceCompactionNoticesToRenderConsole)
            {
                var diagnostics = StatusConsole;
                SpectreWidgets.WriteBlankLine(diagnostics);
                SpectreWidgets.WriteTextLine(diagnostics, text);
                SpectreWidgets.WriteBlankLine(diagnostics);
                return;
            }

            SpectreWidgets.WriteBlankLine(RenderConsole);
            SpectreWidgets.WriteWidget(RenderConsole, new Rule
            {
                Title = "[cyan]↻ context compacted[/]",
                Justification = Justify.Center,
                Style = new Style(Color.Cyan1),
            });
            SpectreWidgets.WriteMarkupLine(RenderConsole, $"[dim]{Markup.Escape(text)}[/]");
            SpectreWidgets.WriteBlankLine(RenderConsole);
        }
    }

    /// <summary>
    /// Consumes a streaming execution, rendering deltas as they arrive. A delayed idle spinner
    /// is cleared before new model output, tool status, widgets, and final markdown. Returns the
    /// final result, or <c>null</c> if the stream ended without one.
    /// </summary>
    public async Task<AgentResult?> RenderStreamAsync(IAsyncEnumerable<StreamingUpdate> updates, CancellationToken ct)
    {
        var hideCursor = BeginCursorHiddenTurn();
        try
        {
            return await RenderStreamCoreAsync(updates, ct).ConfigureAwait(false);
        }
        finally
        {
            EndCursorHiddenTurn(hideCursor);
        }
    }

    private async Task<AgentResult?> RenderStreamCoreAsync(
        IAsyncEnumerable<StreamingUpdate> updates, CancellationToken ct)
    {
        var status = Status;
        status.ResetForTurn(CurrentStatusTime(), showStatusBarImmediately: true);
        status.BeginTurnScope();
        var writer = new StreamingMarkdownWriter(
            RenderConsole,
            MarkdownMode,
            () => PauseStatus(status, restartIdle: false));
        var toolRenderer = new StructuredToolCallRenderer(
            RenderConsole,
            ToolDisplay,
            writer.EffectiveMode == MarkdownMode.Raw,
            status,
            DefaultBashTimeoutMs);
        var rawMode = writer.EffectiveMode == MarkdownMode.Raw;
        var dispatcher = new StreamingUpdateDispatcher(
            writer,
            toolRenderer,
            status,
            _turnOutputGate,
            CurrentStatusTime,
            status.Tick);
        if (EnableGenerationStatus)
            TickStatus(status);

        // The heartbeat is a port supplied by the composition root. When no factory is supplied,
        // status is advanced only by explicit stream updates — never by a timer owned here.
        var heartbeat = HeartbeatFactory?.Create() ?? NullStatusHeartbeat.Instance;
        try
        {
            await heartbeat.StartAsync(OnHeartbeatTick, ct).ConfigureAwait(false);
            await foreach (var update in updates.WithCancellation(ct).ConfigureAwait(false))
                dispatcher.Handle(update);
        }
        finally
        {
            // Stop ticks before the final clear/flush, so no background frame can be painted
            // after the turn has completed. Keep terminal cleanup in an inner finally so a
            // heartbeat fault can never leave a transient region or buffered markdown behind.
            try
            {
                await heartbeat.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                PauseStatus(status);
                writer.Flush();
                if (dispatcher.ReceivedText && rawMode)
                    SpectreWidgets.WriteBlankLine(RenderConsole);
                status.EndTurnScope();
            }
        }

        return dispatcher.Result;

        ValueTask OnHeartbeatTick(CancellationToken _)
        {
            // A heartbeat does not restart the host's idle clock. Stream updates and turn
            // boundaries start fresh waits explicitly through the dispatcher.
            TickStatus(status);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Runs a standalone compaction outside a streaming turn while driving the status heartbeat
    /// and cursor visibility. <see cref="Compacting"/> and <see cref="Compacted"/> own the
    /// start indicator and final summary block; <c>finally</c> always stops the heartbeat and
    /// clears any transient status defensively on no-op, error, or cancellation.
    /// </summary>
    internal async Task<bool> RenderStandaloneCompactionAsync(
        Func<Task<bool>> compactAsync,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(compactAsync);
        var hideCursor = BeginCursorHiddenTurn();
        var status = Status;
        int startCountBefore;
        lock (_turnOutputGate)
        {
            startCountBefore = _compactionStartCount;
            LastStandaloneCompactionAttempted = false;
            status.ResetForTurn(CurrentStatusTime());
            status.BeginTurnScope();
        }

        var heartbeat = HeartbeatFactory?.Create() ?? NullStatusHeartbeat.Instance;
        try
        {
            await heartbeat.StartAsync(OnHeartbeatTick, ct).ConfigureAwait(false);
            return await compactAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await heartbeat.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                lock (_turnOutputGate)
                {
                    LastStandaloneCompactionAttempted = _compactionStartCount != startCountBefore;
                    status.EndCompaction();
                    status.Clear();
                    status.EndTurnScope();
                }
                EndCursorHiddenTurn(hideCursor);
            }
        }

        ValueTask OnHeartbeatTick(CancellationToken _)
        {
            TickStatus(status);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Renders the per-turn outcome: status, model, usage and cumulative session totals. The block is
    /// separated from the turn's output above it by a blank line and a dark grey horizontal rule.
    /// </summary>
    public void ShowResult(AgentResult result, AgentSession session)
    {
        var (glyph, color, note) = result.Status switch
        {
            "Success" => ("✓", Good, (string?)null),
            "MaxStepsReached" => ("!", Warn, "max steps reached — raise --max-steps to allow more tool calls"),
            _ => ("✗", Bad, (string?)null),
        };

        SpectreWidgets.WriteBlankLine(RenderConsole);
        SpectreWidgets.WriteWidget(RenderConsole, new Rule { Style = new Style(Color.Grey) });

        var safeStatus = TerminalSanitizer.SanitizeSingleLine(result.Status, 64);
        var safeModelId = result.ModelId is { Length: > 0 } m
            ? TerminalSanitizer.SanitizeSingleLine(m, 128)
            : null;
        SpectreWidgets.WriteMarkupLine(RenderConsole,
            $"[{color}]{glyph} {Markup.Escape(safeStatus)}[/]" +
            (safeModelId is { Length: > 0 } ? $"  [dim]model: {Markup.Escape(safeModelId)}[/]" : string.Empty));

        if (result.Status != "Success" && !string.IsNullOrWhiteSpace(result.Message))
            SpectreWidgets.WriteMarkupLine(RenderConsole, $"[{color}]{Markup.Escape(TerminalSanitizer.SanitizeForDisplay(result.Message, preserveNewlines: false))}[/]");
        if (note is not null)
            SpectreWidgets.WriteMarkupLine(RenderConsole, $"[{Warn}]{note}[/]");

        var turn = result.TokenUsage.Total;
        var cumulativeIn = session.InputTokensUsed;
        var cumulativeOut = session.OutputTokensUsed;
        var cached = turn.CachedInputReportedCalls > 0 ? $" (cached {turn.CachedInputTokens:n0})" : string.Empty;
        var reasoning = turn.ReasoningReportedCalls > 0 ? $" (reasoning {turn.ReasoningTokens:n0})" : string.Empty;
        SpectreWidgets.WriteMarkupLine(RenderConsole,
            $"[dim]turn:[/] in {turn.InputTokens:n0}{cached} / out {turn.OutputTokens:n0}{reasoning} · " +
            $"{result.ToolCallCount} tool call(s)");
        var subAgentEntries = result.TokenUsage.Entries
            .Where(e => e.Source is UsageSource.SubAgent or UsageSource.SubAgentCompaction)
            .ToList();
        if (subAgentEntries.Count > 0)
        {
            var subIn = subAgentEntries.Sum(e => e.Usage.InputTokens);
            var subOut = subAgentEntries.Sum(e => e.Usage.OutputTokens);
            var subCalls = subAgentEntries.Sum(e => e.Usage.Calls);
            SpectreWidgets.WriteMarkupLine(RenderConsole,
                $"[dim]sub-agents:[/] in {subIn:n0} / out {subOut:n0} · {subCalls} call(s) " +
                "[dim](included in turn total)[/]");
        }
        SpectreWidgets.WriteMarkupLine(RenderConsole,
            $"[dim]session:[/] in {cumulativeIn:n0} / out {cumulativeOut:n0} · " +
            $"{session.TotalToolCalls} tool call(s)");
        SpectreWidgets.WriteBlankLine(RenderConsole);
    }

    /// <summary>Prints the result of failing to produce a response (before any agent run happened).</summary>
    public void Error(string message) =>
        SpectreWidgets.WriteMarkupLine(RenderConsole, $"[{Bad}]error:[/] {Markup.Escape(TerminalSanitizer.SanitizeForDisplay(message, preserveNewlines: false))}");

    /// <summary>Prints dim informational text.</summary>
    public void Info(string message) =>
        SpectreWidgets.WriteMarkupLine(RenderConsole, $"[dim]{Markup.Escape(TerminalSanitizer.SanitizeForDisplay(message, preserveNewlines: false))}[/]");

    /// <summary>
    /// Reports a non-fatal diagnostic through plain stderr widgets. Used by session-history I/O
    /// warnings that can fire during a turn: raw/redirected stdout must stay byte-pure.
    /// </summary>
    public void Warning(string message)
    {
        var safe = TerminalSanitizer.SanitizeForDisplay(message, preserveNewlines: false);
        lock (_turnOutputGate)
            SpectreWidgets.WriteTextLine(StatusConsole, $"warning: {safe}");
    }

    /// <summary>
    /// Prints one compact background completion notice for a terminal sub-agent state. Raw,
    /// redirected and non-interactive output suppress it. If a foreground prompt/picker/question
    /// owns terminal input (or status is explicitly paused), the notice is queued and replayed at
    /// the next safe boundary instead of corrupting the interactive region.
    /// </summary>
    public void ShowSubAgentNotice(SubAgentInfo info)
    {
        if (info is null || string.IsNullOrEmpty(info.Id) ||
            info.Status == SubAgentStatus.Running ||
            EffectiveMarkdownMode(RenderConsole) == MarkdownMode.Raw ||
            !CanPromptInteractive)
        {
            return;
        }

        lock (_turnOutputGate)
        {
            if (InputOwnership?.IsOwned == true || Status.IsPromptPaused)
            {
                QueueSubAgentNoticeCore(info);
                return;
            }

            WriteSubAgentNoticeCore(info);
        }
    }

    private void QueueSubAgentNoticeCore(SubAgentInfo info)
    {
        if (_pendingSubAgentNotices.Count >= MaxPendingSubAgentNotices)
            _pendingSubAgentNotices.Dequeue();
        _pendingSubAgentNotices.Enqueue(SnapshotNotice(info));
    }

    private static SubAgentInfo SnapshotNotice(SubAgentInfo info) => new()
    {
        Id = info.Id,
        RunKey = info.RunKey,
        Task = info.Task,
        Status = info.Status,
        StartedAt = info.StartedAt,
        CompletedAt = info.CompletedAt,
        Model = info.Model,
        Summary = info.Summary,
        Error = info.Error,
        InputTokens = info.InputTokens,
        OutputTokens = info.OutputTokens,
        Usage = info.Usage?.Clone(),
    };

    private void WriteSubAgentNoticeCore(SubAgentInfo info)
    {
        Status.Pause();
        var glyph = info.Status == SubAgentStatus.Completed ? "[green]✓[/]" : "[red]✗[/]";
        var elapsed = (info.CompletedAt ?? CurrentStatusTime()) - info.StartedAt;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        var details = new List<string>();
        if (!string.IsNullOrWhiteSpace(info.Model))
            details.Add(Markup.Escape(info.Model));
        if (info.Usage is { } usage && (usage.InputTokens > 0 || usage.OutputTokens > 0))
            details.Add($"{usage.InputTokens:n0} in / {usage.OutputTokens:n0} out");
        details.Add(ToolDisplayFormatters.Elapsed(elapsed));
        var suffix = details.Count == 0 ? string.Empty : " [dim](" + string.Join(" · ", details) + ")[/]";
        var run = string.IsNullOrEmpty(info.RunKey)
            ? string.Empty
            : $" [dim]({ShortRunKey(info.RunKey)})[/]";
        SpectreWidgets.WriteMarkupLine(RenderConsole,
            $"  [dim]↳[/] {glyph} {Markup.Escape(info.Id)} " +
            $"{info.Status.ToString().ToLowerInvariant()}{run}{suffix}");
        // Pair the pause above with a best-effort resume only when a turn is actually active.
        // Painting a thinking row after a one-shot run would leave a spurious status line behind.
        if (Status.IsTurnActive)
            Status.NoteWaiting();
    }

    private static string ShortRunKey(string? runKey)
        => string.IsNullOrEmpty(runKey) ? "-" : runKey.Length <= 8 ? runKey : runKey[..8];

    /// <summary>
    /// Replays completion notices queued while an interactive reader owned terminal input. The
    /// composition root calls this after the foreground reader releases ownership (after the REPL
    /// line is read, a slash command finishes, or a turn completes). Safe to call at any time.
    /// </summary>
    internal void FlushPendingSubAgentNotices()
    {
        lock (_turnOutputGate)
        {
            if (InputOwnership?.IsOwned == true || Status.IsPromptPaused)
                return;

            while (_pendingSubAgentNotices.Count > 0)
                WriteSubAgentNoticeCore(_pendingSubAgentNotices.Dequeue());
        }
    }

    /// <summary>Prints the in-REPL slash-command help.</summary>
    public void ShowReplHelp()
    {
        var table = new Table().Border(TableBorder.Rounded).AddColumn("[dim]Command[/]").AddColumn("[dim]Description[/]");
        table.AddRow("/help", "Show this help");
        table.AddRow("/new [[name]]", "Finalize the current session and start a new managed session");
        table.AddRow("/fork [[name]]", "Copy the current session into a new fork with its own identity");
        table.AddRow("/compact", "Compact the active session history now");
        table.AddRow("/compact clear", "Archive and empty the active context (the session, artifacts and checkpoints stay)");
        table.AddRow("/model [[name]] [[reasoning]]", "Open the model picker (interactive terminals); /model <name> [[reasoning]] switches directly");
        table.AddRow("/models [[provider]] [[all]] [[refresh]] [[text]]", "List the models a provider offers (copilot, ollama-cloud, ollama-local, mistral); an exact id shows its details");
        table.AddRow("/reasoning [[level]]", "Show or set reasoning effort (none, low, medium, high, extra-high, default)");
        table.AddRow("/context-window [[tokens]]", "Show or set the context window in tokens (e.g. 200k, 1m)");
        table.AddRow("/attach [[path... | clipboard | list | remove <n|name> | clear]]", "Stage image/PDF attachments (or drag-drop / Ctrl+V / Alt+V / inline @path)");
        table.AddRow("/session", "Show the active managed session and session statistics");
        table.AddRow("/session open [[name]]", "Switch to an existing managed session");
        table.AddRow("/session rename [[name]]", "Rename the active session folder and update the registry");
        table.AddRow("/session list [[all]]", "List sessions for this workdir (or all workdirs)");
        table.AddRow("/session path", "Print the active session folder");
        table.AddRow("/session artifacts", "List bounded metadata for this session's artifact files");
        table.AddRow("/session checkpoints", "Show numbered checkpoints and compaction metadata");
        table.AddRow("/session prune", "Apply configured session retention after confirmation");
        table.AddRow("/subagents", "Show configured sub-agent models and this session's sub-agent runs");
        table.AddRow("/subagents cancel [[handle|all]]", "Cancel one running sub-agent by run handle or all of them");
        table.AddRow("/ssh [[subcommand]]", "Manage remote SSH connection (connect, status, disconnect, mode, sandbox, workdir, shell, push, pull, hosts)");
        table.AddRow("/markdown [[mode]]", "Show or set markdown rendering (auto, live, full, raw)");
        table.AddRow("/verbose [[on|off]]", "Show or set tool display: compact one-liners (default) or full panels");
        table.AddRow("/statusbar [[on|off]]", "Show or set the inline status bar (default: on)");
        table.AddRow("/edit [[text]]", "Open an external editor ($SHARPCODER_EDITOR/$VISUAL/$EDITOR) to compose a prompt");
        table.AddRow("/code [[path]]", "Open VS Code on the workdir or an existing file/folder in it ($SHARPCODER_CODE overrides)");
        table.AddRow("/config", "Show effective config, sources, and the active config file");
        table.AddRow("/config save [[file]]", "Save non-default settings (optionally to another file)");
        table.AddRow("/clear", "Clear the screen");
        table.AddRow("/exit, /quit", "Save the managed session and exit");
        SpectreWidgets.WriteWidget(RenderConsole, table);
        SpectreWidgets.WriteMarkupLine(RenderConsole,
            "[dim]Prompt keys: Ctrl+E external editor · Shift+Enter / Alt+Enter / \\+Enter newline · " +
            "Ctrl+Left/Right move word · Ctrl+Backspace / Ctrl+W delete word · Up/Down history · Ctrl+V/Alt+V clipboard image · drag-drop & multiline paste[/]");
    }

    /// <summary>
    /// Prints active managed-session details and session statistics. <paramref name="model"/>
    /// and <paramref name="reasoning"/> are the live REPL model settings; a row is shown
    /// only for a value that was supplied.
    /// </summary>
    public void ShowSessionStats(
        AgentSession session,
        int? contextTokens = null,
        double? compactionThreshold = null,
        ManagedSessionInfo? managedSession = null,
        string? model = null,
        string? reasoning = null)
    {
        var threshold = compactionThreshold ?? DefaultCompactionThreshold;
        var effectiveContext = contextTokens ?? CliOptions.DefaultContextTokens;
        var table = new Table().Border(TableBorder.Rounded).AddColumn("[dim]Field[/]").AddColumn("[dim]Value[/]");
        if (managedSession is not null)
        {
            table.AddRow("Session name", Markup.Escape(managedSession.Name ?? "(in memory)"));
            table.AddRow("Session folder", Markup.Escape(managedSession.Directory ?? "(no files)"));
            table.AddRow("Session home", $"[dim]{Markup.Escape(managedSession.HomePath)}[/] [dim]({managedSession.HomeSourceLabel})[/]");
            table.AddRow("History", managedSession.HistoryEnabled ? "on" : "[dim]off[/]");
            if (managedSession.Warning is not null)
                table.AddRow("Warning", $"[{Warn}]{Markup.Escape(managedSession.Warning)}[/]");
        }
        table.AddRow("Session id", Markup.Escape(session.SessionId));
        if (model is not null)
            table.AddRow("Model", Markup.Escape(model));
        if (reasoning is not null)
            table.AddRow("Reasoning", Markup.Escape(reasoning));
        table.AddRow("Messages", session.MessageHistory.Count.ToString());
        table.AddRow("Tool calls", session.TotalToolCalls.ToString());
        table.AddRow("Tokens in / out", $"{session.InputTokensUsed:n0} / {session.OutputTokensUsed:n0}");
        var cumulative = session.Usage.Total;
        if (cumulative.CachedInputReportedCalls > 0)
            table.AddRow("Cached input", $"{cumulative.CachedInputTokens:n0} tokens ({cumulative.CachedInputReportedCalls:n0} call(s) reported)");
        table.AddRow("Context window", $"{effectiveContext:n0} tokens (compacts at ~{(long)(effectiveContext * threshold):n0})");
        table.AddRow("Last known context", session.LastKnownContextTokens > 0 ? $"{session.LastKnownContextTokens:n0} tokens" : "unknown");
        table.AddRow("Created", session.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
        table.AddRow("Last activity", session.LastActivityAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
        SpectreWidgets.WriteWidget(RenderConsole, table);
    }

    /// <summary>Renders metadata-only rows for <c>/session list</c> through a Spectre table.</summary>
    internal void ShowSessionList(SessionListResult result, bool allWorkdirs)
    {
        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("[dim]Session[/]")
            .AddColumn("[dim]Active[/]")
            .AddColumn("[dim]Workdir[/]")
            .AddColumn("[dim]Updated[/]");

        foreach (var entry in result.Sessions)
        {
            var name = string.Equals(entry.DisplayName, entry.Name, StringComparison.Ordinal)
                ? Markup.Escape(entry.DisplayName)
                : $"{Markup.Escape(entry.DisplayName)} [dim]({Markup.Escape(entry.Name)})[/]";
            var workdir = Markup.Escape(entry.WorkDirectory.Length > 0 ? entry.WorkDirectory : "(unknown)");
            if (allWorkdirs && entry.CurrentWorkdir)
                workdir += " [dim](current)[/]";
            table.AddRow(
                name,
                entry.Active ? $"[{Good}]active[/]" : "[dim]-[/]",
                workdir,
                $"[dim]{Markup.Escape(entry.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))}[/]");
        }

        SpectreWidgets.WriteWidget(RenderConsole, table);
        if (result.Sessions.Count == 0)
        {
            Info(allWorkdirs
                ? "No managed sessions were found under the SharpCoder home."
                : "No managed sessions were found for this workdir; try /session list all.");
        }
        if (result.Warning is not null)
            Info(result.Warning);
    }

    /// <summary>Renders the bounded artifact listing used by <c>/session artifacts</c>.</summary>
    internal void ShowSessionArtifacts(SessionArtifactListResult result)
    {
        if (result.Artifacts.Count > 0 || result.AttachmentList.Count == 0)
        {
            var table = new Table().Border(TableBorder.Rounded)
                .AddColumn("[dim]Artifact[/]")
                .AddColumn("[dim]Bytes[/]")
                .AddColumn("[dim]Updated[/]");
            foreach (var entry in result.Artifacts)
            {
                table.AddRow(
                    Markup.Escape(SessionAttachmentOffloader.SanitizeSingleLine(entry.RelativePath, 260)),
                    entry.Bytes.ToString("n0"),
                    $"[dim]{Markup.Escape(entry.UpdatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))}[/]");
            }
            SpectreWidgets.WriteWidget(RenderConsole, table);
            Info("Artifact names are untrusted data; use read_session_artifact to inspect contents.");
        }
        if (result.Artifacts.Count == 0 && result.AttachmentList.Count == 0)
            Info("No session artifacts were found.");
        if (result.Truncated)
            Info($"Artifact list was truncated at {SessionArtifactTools.MaxListEntries} entries.");
        if (result.Warning is not null)
            Info(result.Warning);

        if (result.AttachmentList.Count > 0)
        {
            var attTable = new Table().Border(TableBorder.Rounded)
                .AddColumn("[dim]Attachment[/]")
                .AddColumn("[dim]Type[/]")
                .AddColumn("[dim]Bytes[/]")
                .AddColumn("[dim]Updated[/]");
            foreach (var att in result.AttachmentList)
            {
                attTable.AddRow(
                    Markup.Escape(SessionAttachmentOffloader.SanitizeSingleLine(att.RelativePath, 260)),
                    Markup.Escape(SessionAttachmentOffloader.SanitizeSingleLine(att.MediaType, 64)),
                    att.Bytes.ToString("n0"),
                    $"[dim]{Markup.Escape(att.UpdatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))}[/]");
            }
            SpectreWidgets.WriteWidget(RenderConsole, attTable);
            if (result.AttachmentsTruncated)
                Info($"Attachment list was truncated at {SessionAttachmentStore.MaxListEntries} entries.");
        }
        if (result.AttachmentsWarning is not null)
            Info(result.AttachmentsWarning);
    }

    /// <summary>Renders bounded, metadata-only checkpoint rows for <c>/session checkpoints</c>.</summary>
    internal void ShowSessionCheckpoints(SessionCheckpointListResult result)
    {
        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("[dim]#[/]")
            .AddColumn("[dim]Kind[/]")
            .AddColumn("[dim]Status[/]")
            .AddColumn("[dim]When (UTC)[/]")
            .AddColumn("[dim]File[/]")
            .AddColumn("[dim]Bytes[/]")
            .AddColumn("[dim]Details[/]");

        foreach (var entry in result.Checkpoints)
        {
            var details = BuildCheckpointDetails(entry);
            table.AddRow(
                entry.Number.ToString("D6"),
                Markup.Escape(entry.Kind),
                Markup.Escape(entry.Status),
                entry.TimestampUtc is { } timestamp
                    ? $"[dim]{Markup.Escape(timestamp.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss"))}[/]"
                    : "[dim]unknown[/]",
                Markup.Escape(entry.File ?? "-"),
                entry.Bytes?.ToString("n0") ?? "[dim]-[/]",
                Markup.Escape(details));
        }

        SpectreWidgets.WriteWidget(RenderConsole, table);
        Info("Checkpoint names and metadata are untrusted data; full transcripts are never shown.");
        if (result.Checkpoints.Count == 0)
            Info("No numbered checkpoints were found.");
        if (result.Truncated)
            Info($"Checkpoint listing was truncated at {SessionArtifactTools.MaxListEntries} entries.");
        if (result.Warning is not null)
            Info(result.Warning);
    }

    /// <summary>Renders the bounded result of one <c>/session prune</c> retention pass.</summary>
    internal void ShowSessionPruneResult(SessionPruneResult result)
    {
        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("[dim]Field[/]")
            .AddColumn("[dim]Value[/]");
        table.AddRow("Checkpoint files deleted", result.DeletedCheckpointFiles.ToString("n0"));
        table.AddRow("Checkpoint rows deleted", result.DeletedCheckpointRows.ToString("n0"));
        table.AddRow("Event lines deleted", result.DeletedEventLines.ToString("n0"));
        table.AddRow("Bytes freed", result.FreedBytes.ToString("n0"));
        SpectreWidgets.WriteWidget(RenderConsole, table);
        if (result.DeletedCheckpointFiles == 0 && result.DeletedCheckpointRows == 0 &&
            result.DeletedEventLines == 0)
            Info("Nothing was pruned; the retained history already satisfies the policy.");
        if (result.Warning is not null)
            Info(result.Warning);
    }

    /// <summary>
    /// Writes the destructive prune question without a trailing newline, reads one key, and echoes
    /// yes/no on the same line. Only y/Y accepts; EOF and all other keys keep the default no.
    /// </summary>
    internal static bool AskPruneConfirmation(IAnsiConsole console, Func<char?> readKey) =>
        AskConfirmation(console, "Apply session retention and delete old history?", readKey);

    /// <summary>
    /// Single-key destructive confirmation shared by <c>/session prune</c> and
    /// <c>/compact clear</c> without a snapshot. Only y/Y accepts; EOF and other keys mean no.
    /// </summary>
    internal static bool AskConfirmation(IAnsiConsole console, string question, Func<char?> readKey)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(readKey);
        SpectreWidgets.WriteMarkup(
            console,
            $"[yellow]?[/] {Markup.Escape(question)} " +
            $"[dim]{Markup.Escape("[y/N]")}[/] ");
        var accepted = readKey() is 'y' or 'Y';
        SpectreWidgets.WriteMarkupLine(console, accepted ? "[green]yes[/]" : "[red]no[/]");
        return accepted;
    }

    /// <summary>Reports the outcome of <c>/compact clear</c> as one dim info line.</summary>
    internal void ContextCleared(SessionClearResult result)
    {
        if (!result.Cleared)
        {
            Info("Context is already empty.");
            return;
        }

        Info(result.File is null
            ? $"Context cleared — {result.MessagesBefore:n0} messages dropped (not archived: --no-session-history)."
            : $"Context cleared — {result.MessagesBefore:n0} messages archived as {result.File}.");
    }

    private static string BuildCheckpointDetails(SessionCheckpointEntry entry)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(entry.Reason))
            parts.Add(entry.Reason!);
        if (entry.MessagesBefore is { } before)
            parts.Add($"{before:n0} msgs before");
        if (entry.MessagesAfter is { } after)
            parts.Add($"{after:n0} after");
        if (entry.ReductionPercent is { } reduction)
            parts.Add($"{reduction}% reduced");
        if (!string.IsNullOrWhiteSpace(entry.Error))
            parts.Add(entry.Error!);
        var text = parts.Count == 0 ? "-" : string.Join(" · ", parts);
        return SessionEventLog.Sanitize(text, SessionArtifactTools.MaxSnippetChars);
    }

    /// <summary>Prints the active session folder.</summary>
    public void SessionPath(ManagedSessionInfo info)
    {
        if (info.Directory is null)
        {
            Info("The active session has no folder (session history is disabled).");
            return;
        }
        SpectreWidgets.WriteMarkupLine(RenderConsole,
            $"[{Accent}]Session folder:[/] [dim]{Markup.Escape(info.Directory)}[/]");
    }

    /// <summary>Reports a successful rename through widgets.</summary>
    public void SessionRenamed(ManagedSessionInfo info) =>
        SpectreWidgets.WriteMarkupLine(RenderConsole,
            $"[{Good}]✓[/] Renamed session to [dim]{Markup.Escape(info.Name ?? "(in memory)")}[/] — " +
            $"folder [dim]{Markup.Escape(info.Directory ?? "(no files)")}[/]");

    /// <summary>Clears the terminal.</summary>
    public void Clear() => RenderConsole.Clear();

    private void PauseStatus(TurnStatusIndicator status, bool restartIdle = false)
    {
        lock (_turnOutputGate)
            status.Pause(restartIdle);
    }

    private DateTimeOffset CurrentStatusTime() => StatusClock?.Invoke() ?? DateTimeOffset.UtcNow;

    /// <summary>
    /// Clears transient status before an independently rendered interactive prompt. The prompt
    /// is drawn on the global confirmation console while the streaming loop may still be awaiting
    /// its next update, so its heartbeat must stay silent until the human has answered.
    /// </summary>
    private void BeginInteractivePrompt() => BeginInteractivePrompt(showCursor: true);

    /// <summary>
    /// Clears transient status before an interactive prompt. Rich ANSI regions that draw their own
    /// inline caret pass <paramref name="showCursor"/> as <see langword="false"/> so the terminal's
    /// hardware cursor does not blink at row 0 column 0 alongside the inline caret.
    /// </summary>
    internal void BeginInteractivePrompt(bool showCursor)
    {
        lock (_turnOutputGate)
        {
            if (CanControlCursor)
            {
                if (showCursor)
                    CursorVisibility.ShowForInput(force: true);
                else
                    CursorVisibility.HideAfterInput(force: true);
            }
            Status.BeginPromptPause();
        }
    }

    /// <summary>Toggles hardware cursor visibility during an active prompt (e.g. launching an external editor).</summary>
    internal void SetPromptCursorVisible(bool visible)
    {
        if (!CanControlCursor)
            return;
        lock (_turnOutputGate)
        {
            if (visible)
                CursorVisibility.ShowForInput(force: true);
            else
                CursorVisibility.HideAfterInput(force: true);
        }
    }

    /// <summary>Releases the interactive prompt's status pause.</summary>
    private void EndInteractivePrompt()
    {
        lock (_turnOutputGate)
        {
            Status.EndPromptPause();
            if (CanControlCursor)
                CursorVisibility.HideAfterInput(force: true);
        }
    }

    /// <summary>Action form used by independently rendered confirmation prompts.</summary>
    internal Action BeginInteractivePromptAction => BeginInteractivePrompt;

    /// <summary>Action form used by independently rendered confirmation prompts.</summary>
    internal Action EndInteractivePromptAction => EndInteractivePrompt;

    /// <summary>
    /// Writes the REPL prompt on a dark-navy input row. The background and bright-white text
    /// colour stay active while <c>Console.ReadLine</c> echoes the user's input. An eligible
    /// status bar is painted on the row above the prompt so typed or pasted input wraps downward
    /// without overwriting the bar; <see cref="EndReplInput"/> blanks that bar row on Enter/EOF,
    /// with one blank line before following output after a submitted line. Raw/redirected,
    /// non-interactive, non-ANSI, no-color, narrow, and opted-out consoles get the plain or
    /// legacy styled prompt without a bar.
    /// </summary>
    internal void WriteReplPrompt()
    {
        lock (_turnOutputGate)
        {
            ClearIdleStatusBarForNextPromptCore();
            ResetReplInputStyleCore(clearSubmittedLine: false);
            var stagedCount = StagedAttachmentsProvider?.Invoke() ?? 0;
            if (!CanStyleReplInput)
            {
                var plainPrompt = stagedCount > 0
                    ? $"[{PendingAttachments.FormatCountLabel(stagedCount)}] ❯ "
                    : "❯ ";
                LastReplPromptPrefix = plainPrompt;
                SpectreWidgets.WriteText(RenderConsole, plainPrompt);
                return;
            }

            var bar = CanShowStatusBar ? BuildStatusBarAnsi("idle", null) : null;
            var barShowsAttachments = false;
            if (bar is not null)
            {
                var snapshot = StatusBarSnapshotProvider?.Invoke();
                if (snapshot is not null)
                {
                    barShowsAttachments = InlineStatusBarFormatter.ShowsStagedAttachments(
                        snapshot with { StagedAttachments = stagedCount },
                        RenderConsole.Profile.Width,
                        RenderConsole.Profile.Capabilities.ColorSystem);
                }
                // Paint the idle bar on the row above the input row so wrapped user input always
                // flows downward and never collides with the status bar. Uses only relative cursor
                // movement and leaves no scroll-region state.
                TerminalStatusWriter.WriteRaw(RenderConsole,
                    "\r" + EraseEntireLine + bar + "\n\r");
                _replPromptHasStatusBar = true;
            }

            var background = ReplInputBackground(RenderConsole.Profile.Capabilities.ColorSystem);
            // One space fewer than the console width avoids a deferred wrap at the last column;
            // the carriage return returns to column zero without adding a linefeed.
            var backgroundWidth = Math.Max(1, RenderConsole.Profile.Width - 1);
            TerminalStatusWriter.WriteRaw(RenderConsole,
                background + new string(' ', backgroundWidth) + "\r");
            // When the status bar is hidden or omits the attachment count at a narrow width,
            // show the staged attachment badge inline on the prompt so it is always visible.
            var promptPrefix = !barShowsAttachments && stagedCount > 0
                ? $"[{PendingAttachments.FormatCountLabel(stagedCount)}] ❯ "
                : "❯ ";
            if (ToolDisplayFormatters.CellWidth(promptPrefix) >= Math.Max(3, RenderConsole.Profile.Width - 1) - 1)
                promptPrefix = "❯ ";
            LastReplPromptPrefix = promptPrefix;
            // Reset after the green prompt clears both colours, then re-arm the dark navy and
            // bright white so typed characters remain readable on the same row.
            TerminalStatusWriter.WriteRaw(RenderConsole,
                background + ReplInputPromptForeground + promptPrefix +
                AnsiReset + background + ReplInputTextForeground);
            _replInputStyled = true;
        }
    }

    /// <summary>
    /// Clears the live input style. A submitted line also erases the terminal's newly created row
    /// to the default background, blanks the idle status-bar row above the submitted prompt when
    /// it is still inside the viewport, and can add one blank separator line. Abnormal shutdown
    /// restoration resets styling without moving up or erasing partially typed input.
    /// </summary>
    private void ResetReplInputStyleCore(
        bool clearSubmittedLine,
        bool addBlankLine = false,
        bool lineSubmitted = true,
        string? submittedLine = null,
        bool endedWithNewline = true,
        int? renderedRowCount = null)
    {
        if (!_replInputStyled && !_replPromptHasStatusBar)
            return;

        var payload = clearSubmittedLine
            ? AnsiReset + EraseToEndOfLine
            : AnsiReset;

        if (_replPromptHasStatusBar && clearSubmittedLine)
        {
            var viewportHeight = RenderConsole.Profile.Height;
            if (lineSubmitted && endedWithNewline)
            {
                // Enter moved the cursor to the row immediately below the (possibly wrapped) input.
                // Blank the bar row above the input when it has not scrolled out of the viewport.
                var inputRows = renderedRowCount is > 0
                    ? renderedRowCount.Value
                    : MeasureReplInputRows(submittedLine, RenderConsole.Profile.Width);
                var rowsAbove = inputRows + 1;
                if (viewportHeight <= 0 || rowsAbove < viewportHeight)
                    payload += $"\u001b[{rowsAbove}A\r{EraseEntireLine}\u001b[{rowsAbove}B";
            }
            else if (!lineSubmitted && submittedLine is null && (viewportHeight <= 0 || viewportHeight > 1))
            {
                // EOF at an empty prompt keeps the cursor on the input row right below the bar.
                payload += MoveUpOneRow + "\r" + EraseEntireLine + MoveDownOneRow + "\r";
            }
            // Pending input flushed by EOF/Ctrl+D without a trailing newline (lineSubmitted &&
            // !endedWithNewline) leaves the cursor on the prompt row and may also echo ^D, so
            // avoid upward erasure that could destroy the output row above the status bar.
        }

        if (addBlankLine)
            payload += ReplInputBlankLine;

        TerminalStatusWriter.WriteRaw(RenderConsole, payload);
        _replInputStyled = false;
        _replPromptHasStatusBar = false;
    }

    /// <summary>Removes a stale idle bar above the current prompt row.</summary>
    private void ClearIdleStatusBarForNextPromptCore()
    {
        if (!_replPromptHasStatusBar)
            return;

        TerminalStatusWriter.WriteRaw(RenderConsole,
            AnsiReset + MoveUpOneRow + "\r" + EraseEntireLine + MoveDownOneRow + "\r");
        _replPromptHasStatusBar = false;
    }

    /// <summary>
    /// Computes how many terminal rows <c>"❯ " + submittedLine</c> occupied on a console of
    /// <paramref name="consoleWidth"/> columns, accounting for Spectre cell widths, 8-column tabs,
    /// wide characters wrapping at the right edge, and VT100 pending-wrap on exact full rows.
    /// </summary>
    internal static int MeasureReplInputRows(string? submittedLine, int consoleWidth)
    {
        var width = Math.Max(1, consoleWidth);
        var rows = 1;
        var col = 0;

        AdvanceWrappedText("❯ ", width, ref rows, ref col);
        if (!string.IsNullOrEmpty(submittedLine))
            AdvanceWrappedText(submittedLine, width, ref rows, ref col);

        return rows;
    }

    private static void AdvanceWrappedText(string text, int width, ref int rows, ref int col)
    {
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            if (element == "\t")
            {
                if (col >= width)
                {
                    rows++;
                    col = 0;
                }
                col = Math.Min(width - 1, ((col / 8) + 1) * 8);
                continue;
            }

            var cellWidth = ToolDisplayFormatters.CellWidth(element);
            if (cellWidth <= 0)
                continue;

            if (col >= width || (col > 0 && col + cellWidth > width))
            {
                rows++;
                col = 0;
            }

            col += cellWidth;
        }
    }

    /// <summary>
    /// Reserves the multi-row region of the model picker (one linefeed fewer than rows) and paints it.
    /// The cursor ends on the region's first row. Painting is serialized with the other transient output.
    /// </summary>
    internal void BeginPickerRegion(IReadOnlyList<string> lines)
    {
        lock (_turnOutputGate)
            TerminalStatusWriter.BeginRegion(RenderConsole, lines, RenderConsole.Profile.Capabilities.ColorSystem);
    }

    /// <summary>Repaints every row of an already-reserved picker region in place.</summary>
    internal void RepaintPickerRegion(IReadOnlyList<string> lines)
    {
        lock (_turnOutputGate)
        {
            TerminalStatusWriter.RepaintRegion(
                RenderConsole, lines, RenderConsole.Profile.Width, RenderConsole.Profile.Capabilities.ColorSystem);
        }
    }

    /// <summary>Blanks the picker region and leaves the cursor on its first row, ready for normal output.</summary>
    internal void ClearPickerRegion(int rows)
    {
        lock (_turnOutputGate)
            TerminalStatusWriter.ClearRegion(RenderConsole, rows, RenderConsole.Profile.Width);
    }

    /// <summary>Shows the terminal cursor before the REPL reads a line of user input.</summary>
    internal void BeginReplInput()
    {
        if (!CanControlCursor)
            return;
        lock (_turnOutputGate)
            CursorVisibility.ShowForInput(force: true);
    }

    /// <summary>
    /// Ends one REPL input focus: resets the input background, clears the row created by Enter's
    /// echo back to the default background, blanks any idle status bar above the prompt,
    /// optionally writes one blank separator line, and hides the cursor through any following
    /// slash-command or agent output. <see cref="EndCursorHiddenTurn"/> restores the cursor once
    /// that output is complete.
    /// </summary>
    /// <param name="lineSubmitted">
    /// True when the REPL reader returned a line. EOF at an empty prompt (<c>false</c>) restores
    /// styling and blanks the idle bar without adding a blank line.
    /// </param>
    /// <param name="submittedLine">
    /// The exact line returned by the REPL reader, used to compute wrapped row count so an
    /// above-prompt idle status bar is blanked on the right row without touching user input.
    /// </param>
    /// <param name="endedWithNewline">
    /// True when the line ended with Enter (<c>\n</c>/<c>\r</c>) and the terminal echoed a new row.
    /// False when pending input was flushed by EOF/Ctrl+D without a newline, in which case cleanup
    /// stays non-destructive and never moves upward over prior output.
    /// </param>
    internal void EndReplInput(
        bool lineSubmitted = true,
        string? submittedLine = null,
        bool endedWithNewline = true,
        int? renderedRowCount = null)
    {
        lock (_turnOutputGate)
        {
            ResetReplInputStyleCore(
                clearSubmittedLine: true,
                addBlankLine: lineSubmitted,
                lineSubmitted: lineSubmitted,
                submittedLine: submittedLine,
                endedWithNewline: endedWithNewline,
                renderedRowCount: renderedRowCount);
            if (CanControlCursor)
                CursorVisibility.HideAfterInput(force: true);
        }
    }

    /// <summary>Enables terminal bracketed paste mode (<c>ESC[?2004h</c>) while the interactive prompt owns stdin.</summary>
    internal void BeginBracketedPaste()
    {
        if (!CanUseInteractiveReplEditor)
            return;
        lock (_turnOutputGate)
        {
            if (_bracketedPasteEnabled)
                return;
            TerminalStatusWriter.WriteRaw(RenderConsole, EnableBracketedPaste);
            _bracketedPasteEnabled = true;
        }
    }

    /// <summary>Disables terminal bracketed paste mode (<c>ESC[?2004l</c>) when leaving the prompt or launching an editor.</summary>
    internal void EndBracketedPaste()
    {
        lock (_turnOutputGate)
        {
            if (!_bracketedPasteEnabled)
                return;
            TerminalStatusWriter.WriteRaw(RenderConsole, DisableBracketedPaste);
            _bracketedPasteEnabled = false;
        }
    }

    /// <summary>
    /// Erases the live interactive prompt rows and any above-prompt idle status bar cleanly before
    /// handing the terminal over to an external editor (<c>Ctrl+E</c>).
    /// </summary>
    internal void ClearReplPromptForExternalEditor(int renderedRows, int cursorRow)
    {
        lock (_turnOutputGate)
        {
            var rows = Math.Max(1, renderedRows);
            var sb = new StringBuilder();
            sb.Append(AnsiReset);
            if (cursorRow > 0)
                sb.Append($"\u001b[{cursorRow}A");
            sb.Append('\r');
            for (var r = 0; r < rows; r++)
            {
                if (r > 0)
                    sb.Append("\n\r");
                sb.Append(EraseEntireLine);
            }
            if (rows > 1)
                sb.Append($"\u001b[{rows - 1}A");
            sb.Append('\r');
            if (_replPromptHasStatusBar)
                sb.Append(MoveUpOneRow + "\r" + EraseEntireLine);

            TerminalStatusWriter.WriteRaw(RenderConsole, sb.ToString());
            _replInputStyled = false;
            _replPromptHasStatusBar = false;
        }
    }

    /// <summary>
    /// Non-destructive REPL input cleanup used when reading input fails with an exception and the
    /// cursor position relative to the idle status bar is unknown.
    /// </summary>
    internal void EndReplInputNonDestructively()
    {
        lock (_turnOutputGate)
        {
            ResetReplInputStyleCore(clearSubmittedLine: false, lineSubmitted: false);
            if (CanControlCursor)
                CursorVisibility.HideAfterInput(force: true);
        }
    }

    /// <summary>Hides the cursor for an entire REPL action and its final summary.</summary>
    internal bool BeginCursorHiddenTurn()
    {
        if (!CanControlCursor)
            return false;
        lock (_turnOutputGate)
            CursorVisibility.HideForTurn();
        return true;
    }

    /// <summary>Releases one cursor-hidden action and restores the cursor when none remain.</summary>
    internal void EndCursorHiddenTurn(bool acquired)
    {
        if (!EnableCursorVisibility || !acquired)
            return;
        lock (_turnOutputGate)
            CursorVisibility.ReleaseTurn();
    }

    /// <summary>
    /// True when the interactive REPL line editor (bracketed paste, <c>Ctrl+E</c>, word editing,
    /// prompt history) can own the terminal. Callers also check <c>!Console.IsInputRedirected</c>
    /// and <c>!Console.IsOutputRedirected</c> so piped stdin stays on <c>ReadReplLine</c>.
    /// </summary>
    internal bool CanUseInteractiveReplEditor =>
        EffectiveMarkdownMode(RenderConsole) != MarkdownMode.Raw &&
        (StatusInteractiveOverride ?? RenderConsole.Profile.Capabilities.Interactive) &&
        RenderConsole.Profile.Capabilities.Ansi;

    /// <summary>
    /// True when the console can display interactive mid-turn prompts (including plain/no-ANSI
    /// interactive TTY fallbacks). Callers also verify non-redirected stdin/stdout.
    /// </summary>
    internal bool CanPromptInteractive =>
        EffectiveMarkdownMode(RenderConsole) != MarkdownMode.Raw &&
        (StatusInteractiveOverride ?? RenderConsole.Profile.Capabilities.Interactive);

    /// <summary>
    /// True when the REPL input row can use a dark-navy background. Raw/redirected output,
    /// non-interactive hosts, terminals without ANSI, and no-color profiles stay plain.
    /// </summary>
    private bool CanStyleReplInput =>
        EffectiveMarkdownMode(RenderConsole) != MarkdownMode.Raw &&
        RenderConsole.Profile.Capabilities.Interactive &&
        RenderConsole.Profile.Capabilities.Ansi &&
        RenderConsole.Profile.Capabilities.ColorSystem != ColorSystem.NoColors;

    /// <summary>
    /// True when the inline status bar is enabled and the console supports rendering it (excluding
    /// transient width checks so a narrow interactive terminal can widen mid-turn and still have
    /// a valid baseline). Disabled, raw/redirected, non-interactive, non-ANSI and no-color runs
    /// return <c>false</c> and skip snapshot history scans completely.
    /// </summary>
    internal bool IsStatusBarActive =>
        StatusBarEnabled &&
        StatusBarSnapshotProvider is not null &&
        EffectiveMarkdownMode(RenderConsole) != MarkdownMode.Raw &&
        (StatusInteractiveOverride ?? RenderConsole.Profile.Capabilities.Interactive) &&
        RenderConsole.Profile.Capabilities.Ansi &&
        RenderConsole.Profile.Capabilities.ColorSystem != ColorSystem.NoColors;

    /// <summary>
    /// True when the inline status bar can emit raw ANSI through the injected console. Interactive
    /// detection honors the deterministic test override used by the shared transient status channel.
    /// </summary>
    private bool CanShowStatusBar =>
        IsStatusBarActive &&
        RenderConsole.Profile.Width >= InlineStatusBarFormatter.MinimumWidth;

    /// <summary>Formats one live status-bar row from a fresh CLI-owned snapshot.</summary>
    private string? BuildStatusBarAnsi(string activity, TimeSpan? elapsed)
    {
        if (!CanShowStatusBar)
            return null;
        var snapshot = StatusBarSnapshotProvider?.Invoke();
        return snapshot is null
            ? null
            : InlineStatusBarFormatter.Format(
                snapshot.WithActivity(activity, elapsed),
                RenderConsole.Profile.Width,
                RenderConsole.Profile.Capabilities.ColorSystem);
    }

    private bool CanControlCursor =>
        EnableCursorVisibility &&
        CursorVisibility.Enabled &&
        EffectiveMarkdownMode(RenderConsole) != MarkdownMode.Raw;

    /// <summary>
    /// Restores the terminal on shutdown, even if a turn ended abnormally. Also resets the
    /// REPL input style when shutdown happened while a line was being typed, without erasing
    /// that partially typed line.
    /// </summary>
    internal void RestoreCursor()
    {
        lock (_turnOutputGate)
        {
            if (_bracketedPasteEnabled)
            {
                TerminalStatusWriter.WriteRaw(RenderConsole, DisableBracketedPaste);
                _bracketedPasteEnabled = false;
            }
            ResetReplInputStyleCore(clearSubmittedLine: false, lineSubmitted: false);
            if (EnableCursorVisibility && CursorVisibility.Enabled)
                CursorVisibility.Restore();
        }
    }

    private void TickStatus(TurnStatusIndicator status)
    {
        lock (_turnOutputGate)
        {
            if (!status.IsPromptPaused && !status.BeginGeneration())
                status.Tick();
        }
    }
}
