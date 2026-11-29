using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Spectre.Console-based renderer for the CLI: banner, configuration summary, streaming
/// responses with a "thinking" spinner, tool-call narration, and result/session summaries.
/// All agent-facing output flows through here so the interactive and one-shot paths share
/// the same look and feel.
/// </summary>
public sealed class ConsoleUi
{
    private const string Accent = "cyan";
    private const string Good = "green";
    private const string Warn = "yellow";
    private const string Bad = "red";

    /// <summary>
    /// Fallback when the effective threshold is not supplied by the caller. Taken from the
    /// library's own defaults rather than duplicating the magic 0.8 in the UI.
    /// </summary>
    internal static readonly double DefaultCompactionThreshold = new SharpCoder.AgentOptions().CompactionThreshold;

    // Braille spinner frames used while waiting for the first token.
    private static readonly string[] SpinnerFrames =
        { "⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏" };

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
    /// <see cref="AnsiConsole.Console"/>; test hosts can inject a recording console.
    /// </summary>
    public IAnsiConsole RenderConsole { get; init; } = AnsiConsole.Console;

    /// <summary>Consumed by the injected-console spinner and status channel shared by one turn.</summary>
    private readonly object _turnOutputGate = new();
    private CancellationTokenSource? _spinnerCts;
    private Task? _spinnerTask;
    private bool _spinnerStopped;

    /// <summary>Deterministic clock for status refreshes. Production uses UTC wall-clock time.</summary>
    internal Func<DateTimeOffset>? StatusClock { get; init; }

    /// <summary>Minimum time between status repaints. Production defaults to one second.</summary>
    internal TimeSpan? StatusRefreshInterval { get; init; }

    /// <summary>
    /// Records deterministic progress lines in a non-interactive/recording console. This test seam
    /// is disabled in production so redirected and raw stdout stay plain model text.
    /// </summary>
    internal bool EnableGenerationStatus { get; init; }

    /// <summary>Resolved default Bash timeout for the two-line in-flight Bash preview.</summary>
    internal int DefaultBashTimeoutMs { get; init; } = new SharpCoder.AgentOptions().BashTimeoutMs;

    /// <summary>
    /// Lets compaction notices use the injected console even in raw mode. Production raw mode
    /// writes them to stderr instead; this seam is only for the recorded-console regression test.
    /// </summary>
    internal bool ForceCompactionNoticesToRenderConsole { get; init; }

    /// <summary>
    /// Overrides terminal detection for deterministic tests of transient cursor painting.
    /// </summary>
    internal bool? StatusInteractiveOverride { get; init; }

    /// <summary>Receives raw-mode diagnostics; production uses stderr. Tests can suppress it.</summary>
    internal TextWriter? StatusErrorWriter { get; init; }

    /// <summary>Enables bounded in-flight tool notices in tests using a recorded console.</summary>
    internal bool EnableRecordedToolNotices { get; init; }

    /// <summary>
    /// Opts into hiding the terminal cursor while the agent renders a turn. The REPL prompt and
    /// tool authorization prompts temporarily show it so the user can see where input goes.
    /// </summary>
    internal bool EnableCursorVisibility { get; init; }

    /// <summary>Overrides terminal capability detection for deterministic cursor tests.</summary>
    internal bool? CursorVisibilityOverride { get; init; }

    private TextWriter StatusError => StatusErrorWriter ?? Console.Error;

    private TurnStatusIndicator? _status;

    /// <summary>Owns terminal cursor visibility across turns and interactive prompts.</summary>
    internal TerminalCursorVisibilityScope CursorVisibility =>
        _cursorVisibility ??= new TerminalCursorVisibilityScope(RenderConsole, CursorVisibilityOverride);

    private TerminalCursorVisibilityScope? _cursorVisibility;

    /// <summary>Deterministic test seam for the shared status channel.</summary>
    internal TurnStatusIndicator StatusForTests => Status;

    /// <summary>The status channel shared by compaction callbacks and the streaming render loop.</summary>
    private TurnStatusIndicator Status => _status ??= new TurnStatusIndicator(
        RenderConsole,
        StatusClock,
        StatusRefreshInterval,
        _turnOutputGate)
    {
        EnableGenerationStatus = EnableGenerationStatus,
        InteractiveOverride = StatusInteractiveOverride,
        TransientAllowed = () => EffectiveMarkdownMode(RenderConsole) != MarkdownMode.Raw,
        RecordedStatusAllowed = () => EffectiveMarkdownMode(RenderConsole) != MarkdownMode.Raw,
        WriteStartNotice = WriteCompactionStartNotice,
        WriteToolNotice = WriteToolStartNotice,
    };

    private void WriteToolStartNotice(string label)
    {
        // Production piped/raw stdout must stay byte-pure, so these bounded notices go to stderr.
        // Recorded-console tests can opt into the injected console explicitly.
        var text = "🔧 " + label;
        if (EnableRecordedToolNotices)
            RenderConsole.MarkupLine($"[dim]{Markup.Escape(text)}[/]");
        else
            StatusError.WriteLine(text);
    }

    /// <summary>Prints the application banner.</summary>
    public void ShowBanner(string version)
    {
        var grid = new Grid().AddColumn();
        grid.AddRow(new Markup($"[bold {Accent}]SharpCoder.Cli[/] [dim]v{Markup.Escape(version)}[/]"));
        grid.AddRow(new Markup("[dim]An autonomous coding agent for your terminal[/]"));
        AnsiConsole.Write(new Panel(grid)
        {
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(Color.Cyan1),
            Padding = new Padding(1, 0),
            Expand = false,
        });
        AnsiConsole.WriteLine();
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
        string? savePath,
        string? resolvedShell = null,
        double? compactionThreshold = null,
        int? bashTimeoutMs = null,
        bool webToolsEnabled = false,
        string? webBackend = null)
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
            ? $"[{Warn}]enabled[/] [dim](the agent can run arbitrary shell commands)[/]"
            : "[dim]disabled[/]");
        var effectiveTimeout = bashTimeoutMs ?? new SharpCoder.AgentOptions().BashTimeoutMs;
        table.AddRow("Bash timeout",
            $"[dim]{Markup.Escape(ToolDisplayFormatters.Timeout(effectiveTimeout))}" +
            (bashTimeoutMs is null ? " (default)" : string.Empty) + "[/]");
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
        if (savePath is not null)
            table.AddRow("Session file", Markup.Escape(savePath));
        RenderConsole.Write(table);
    }

    /// <summary>Notes that a session was restored from disk.</summary>
    public void SessionRestored(AgentSession session)
    {
        AnsiConsole.MarkupLine($"[{Good}]✓[/] Restored session [dim]{Markup.Escape(session.SessionId)}[/] — " +
            $"{session.MessageHistory.Count} message(s), {session.TotalToolCalls} tool call(s), " +
            $"{session.InputTokensUsed + session.OutputTokensUsed:n0} tokens used so far.");
    }

    /// <summary>Dim note shown when context compaction starts.</summary>
    public void Compacting()
    {
        // A compaction callback can fire while RenderStreamAsync is awaiting its next update.
        // Stop the pre-token spinner before painting compaction status.
        StopSpinner();
        lock (_turnOutputGate)
            Status.BeginCompaction();
    }

    /// <summary>Dim note shown when compaction finishes.</summary>
    public void Compacted(CompactionResult result)
    {
        lock (_turnOutputGate)
            Status.EndCompaction();
        WriteStatusNotice(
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
            StatusError.WriteLine("↻ compacting context…");
        else
            RenderConsole.MarkupLine("[dim]↻ compacting context…[/]");
    }

    private void WriteStatusNotice(string text)
    {
        lock (_turnOutputGate)
        {
            if (EffectiveMarkdownMode(RenderConsole) == MarkdownMode.Raw &&
                !ForceCompactionNoticesToRenderConsole)
                StatusError.WriteLine(text);
            else
                RenderConsole.MarkupLine($"[dim]{Markup.Escape(text)}[/]");
        }
    }

    /// <summary>
    /// Consumes a streaming execution, rendering deltas as they arrive. A transient spinner or
    /// generation/compaction status is cleared before widgets and final markdown. Returns the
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
        var receivedText = false;
        var status = Status;
        var writer = new StreamingMarkdownWriter(
            RenderConsole,
            MarkdownMode,
            () => PauseStatus(status));
        var toolRenderer = new StructuredToolCallRenderer(
            RenderConsole,
            ToolDisplay,
            writer.EffectiveMode == MarkdownMode.Raw,
            status,
            DefaultBashTimeoutMs);
        using var spinnerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_turnOutputGate)
        {
            _spinnerStopped = false;
            _spinnerCts = spinnerCts;
            _spinnerTask = Task.Run(
                () => Spin(spinnerCts.Token, RenderConsole, status),
                CancellationToken.None);
        }
        var rawMode = writer.EffectiveMode == MarkdownMode.Raw;
        var structuredSeen = false;
        var expectingLegacyResultLine = false;
        AgentResult? result = null;
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeat = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TurnStatusIndicator.SpinnerFrameInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(heartbeatCts.Token).ConfigureAwait(false))
                    TickStatus(status);
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);
        // Paint "generating 0 chars" immediately when configured, before the first provider
        // token arrives. Otherwise a long prefill/reasoning wait is indistinguishable from a hang.
        if (EnableGenerationStatus)
            TickStatus(status);
        try
        {
            await foreach (var update in updates.WithCancellation(ct).ConfigureAwait(false))
            {
                switch (update.Kind)
                {
                    case StreamingUpdateKind.TextDelta when update.Text is { Length: > 0 } text:
                        // Count every generated delta, including legacy narration that is dropped
                        // below. This is a generation counter, not a rendered-character counter.
                        // Raw mode suppresses both transient and recorded status through the
                        // indicator's dynamic gates, so stdout remains plain model text.
                        status.NoteText(text.Length);
                        // Once structured tool updates are in play, drop the legacy markdown
                        // narration for those calls so they are not rendered twice. Other hosts
                        // still receive the original text deltas unchanged.
                        if (structuredSeen && IsLegacyToolCallLine(text))
                        {
                            expectingLegacyResultLine = true;
                            status.Tick();
                            break;
                        }
                        if (structuredSeen && expectingLegacyResultLine && IsLegacyToolResultLine(text))
                        {
                            expectingLegacyResultLine = false;
                            status.Tick();
                            break;
                        }
                        expectingLegacyResultLine = false;
                        status.Tick();
                        var recreateAfterSpinnerClear = status.IsTransient && !_spinnerStopped;
                        StopSpinner();
                        receivedText = true;
                        // A buffering markdown writer may emit no widget for this delta; recreate
                        // the transient status after the spinner's clear sequence.
                        writer.Append(text);
                        if (recreateAfterSpinnerClear)
                            status.NoteText(0);
                        status.Tick();
                        break;
                    case StreamingUpdateKind.ToolCallStarted when update.ToolCall is { } started:
                        structuredSeen = true;
                        PauseStatus(status);
                        StopSpinner();
                        // The markdown writer buffers prose until a complete block. Flush it here so
                        // the tool line appears after the reasoning that preceded the call, not before.
                        writer.FlushPending();
                        toolRenderer.Started(started);
                        break;
                    case StreamingUpdateKind.ToolCallCompleted when update.ToolCall is { } finished:
                        structuredSeen = true;
                        status.Tick();
                        PauseStatus(status);
                        writer.FlushPending();
                        toolRenderer.Finished(finished);
                        break;
                    case StreamingUpdateKind.RoundProgress when update.Progress is { } progress:
                        structuredSeen = true;
                        status.Tick();
                        PauseStatus(status);
                        writer.FlushPending();
                        toolRenderer.Progress(progress);
                        break;
                    case StreamingUpdateKind.Completed:
                        result = update.Result;
                        status.Tick();
                        break;
                }
            }
        }
        finally
        {
            heartbeatCts.Cancel();
            try { await heartbeat.ConfigureAwait(false); } catch (OperationCanceledException) { }
            StopSpinner();
            PauseStatus(status);
            writer.Flush();
            if (receivedText && rawMode)
                RenderConsole.WriteLine();
        }

        return result;
    }

    /// <summary>
    /// Recognizes the two whole-delta markdown narration lines <c>CodingAgent</c> emits for a tool
    /// call. Only used to suppress them when their structured equivalents have been rendered.
    /// </summary>
    private static bool IsLegacyToolCallLine(string text) =>
        text.StartsWith("\n\n`🔧 ", StringComparison.Ordinal) && text.EndsWith("`\n", StringComparison.Ordinal);

    private static bool IsLegacyToolResultLine(string text) =>
        text.StartsWith("> ", StringComparison.Ordinal) && text.EndsWith('\n');

    /// <summary>Renders the per-turn outcome: status, model, usage and cumulative session totals.</summary>
    public void ShowResult(AgentResult result, AgentSession session)
    {
        var (glyph, color, note) = result.Status switch
        {
            "Success" => ("✓", Good, (string?)null),
            "MaxStepsReached" => ("!", Warn, "max steps reached — raise --max-steps to allow more tool calls"),
            _ => ("✗", Bad, (string?)null),
        };

        AnsiConsole.MarkupLine($"[{color}]{glyph} {Markup.Escape(result.Status)}[/]" +
            (result.ModelId is { Length: > 0 } m ? $"  [dim]model: {Markup.Escape(m)}[/]" : string.Empty));

        if (result.Status != "Success" && !string.IsNullOrWhiteSpace(result.Message))
            AnsiConsole.MarkupLine($"[{color}]{Markup.Escape(result.Message)}[/]");
        if (note is not null)
            AnsiConsole.MarkupLine($"[{Warn}]{note}[/]");

        var turn = result.TokenUsage.Total;
        var cumulativeIn = session.InputTokensUsed;
        var cumulativeOut = session.OutputTokensUsed;
        var cached = turn.CachedInputReportedCalls > 0 ? $" (cached {turn.CachedInputTokens:n0})" : string.Empty;
        var reasoning = turn.ReasoningReportedCalls > 0 ? $" (reasoning {turn.ReasoningTokens:n0})" : string.Empty;
        AnsiConsole.MarkupLine(
            $"[dim]turn:[/] in {turn.InputTokens:n0}{cached} / out {turn.OutputTokens:n0}{reasoning} · " +
            $"{result.ToolCallCount} tool call(s)");
        AnsiConsole.MarkupLine(
            $"[dim]session:[/] in {cumulativeIn:n0} / out {cumulativeOut:n0} · " +
            $"{session.TotalToolCalls} tool call(s)");
        AnsiConsole.WriteLine();
    }

    /// <summary>Prints the result of failing to produce a response (before any agent run happened).</summary>
    public void Error(string message) => AnsiConsole.MarkupLine($"[{Bad}]error:[/] {Markup.Escape(message)}");

    /// <summary>Prints dim informational text.</summary>
    public void Info(string message) => AnsiConsole.MarkupLine($"[dim]{Markup.Escape(message)}[/]");

    /// <summary>Prints the in-REPL slash-command help.</summary>
    public void ShowReplHelp()
    {
        var table = new Table().Border(TableBorder.Rounded).AddColumn("[dim]Command[/]").AddColumn("[dim]Description[/]");
        table.AddRow("/help", "Show this help");
        table.AddRow("/save [[path]]", "Save the session (defaults to --save path)");
        table.AddRow("/session", "Show session statistics");
        table.AddRow("/markdown [[mode]]", "Show or set markdown rendering (auto, live, full, raw)");
        table.AddRow("/verbose [[on|off]]", "Show or set tool display: compact one-liners (default) or full panels");
        table.AddRow("/clear", "Clear the screen");
        table.AddRow("/exit, /quit", "Save (if --save) and exit");
        AnsiConsole.Write(table);
    }

    /// <summary>Prints session statistics.</summary>
    public void ShowSessionStats(AgentSession session, int? contextTokens = null, double? compactionThreshold = null)
    {
        var threshold = compactionThreshold ?? DefaultCompactionThreshold;
        var effectiveContext = contextTokens ?? CliOptions.DefaultContextTokens;
        var table = new Table().Border(TableBorder.Rounded).AddColumn("[dim]Field[/]").AddColumn("[dim]Value[/]");
        table.AddRow("Session id", Markup.Escape(session.SessionId));
        table.AddRow("Messages", session.MessageHistory.Count.ToString());
        table.AddRow("Tool calls", session.TotalToolCalls.ToString());
        table.AddRow("Tokens in / out", $"{session.InputTokensUsed:n0} / {session.OutputTokensUsed:n0}");
        table.AddRow("Context window", $"{effectiveContext:n0} tokens (compacts at ~{(long)(effectiveContext * threshold):n0})");
        table.AddRow("Last known context", session.LastKnownContextTokens > 0 ? $"{session.LastKnownContextTokens:n0} tokens" : "unknown");
        table.AddRow("Created", session.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
        table.AddRow("Last activity", session.LastActivityAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
        RenderConsole.Write(table);
    }

    /// <summary>Clears the terminal.</summary>
    public void Clear() => AnsiConsole.Clear();

    private static void ClearSpinnerLine(IAnsiConsole console)
    {
        // Overwrite whatever the spinner drew with spaces, then return to column 0.
        TerminalStatusWriter.ClearLine(console, length: 40);
    }

    private async Task Spin(CancellationToken ct, IAnsiConsole console, TurnStatusIndicator status)
    {
        // No animation when output is redirected — raw frames would just be log noise.
        if (!status.IsInteractive)
            return;
        var i = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = SpinnerFrames[i++ % SpinnerFrames.Length];
                lock (_turnOutputGate)
                {
                    if (ct.IsCancellationRequested)
                        break;
                    TerminalStatusWriter.WriteFrame(console, $"{frame} thinking…");
                }
                await Task.Delay(TurnStatusIndicator.SpinnerFrameInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal: spinner stopped because output started or the turn ended.
        }
    }

    private void PauseStatus(TurnStatusIndicator status)
    {
        lock (_turnOutputGate)
            status.Pause();
    }

    /// <summary>
    /// Clears transient status before an independently rendered interactive prompt. The prompt
    /// is drawn on the global confirmation console while the streaming loop may still be awaiting
    /// its next update, so its heartbeat must stay silent until the human has answered.
    /// </summary>
    private void BeginInteractivePrompt()
    {
        StopSpinner();
        lock (_turnOutputGate)
        {
            // The authorization prompt is a direct input request; force the cursor visible even
            // if an earlier REPL-input ownership counter was not perfectly balanced.
            if (CanControlCursor)
                CursorVisibility.ShowForInput(force: true);
            Status.BeginPromptPause();
            // The heartbeat can be waiting on this lock; stop it before another tick is released.
            _spinnerCts?.Cancel();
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

    /// <summary>Shows the terminal cursor before the REPL reads a line of user input.</summary>
    internal void BeginReplInput()
    {
        if (!CanControlCursor)
            return;
        lock (_turnOutputGate)
            CursorVisibility.ShowForInput(force: true);
    }

    /// <summary>
    /// Ends one REPL input focus. The cursor stays hidden through any following slash-command or
    /// agent output; <see cref="EndCursorHiddenTurn"/> restores it once that output is complete.
    /// </summary>
    internal void EndReplInput()
    {
        if (!CanControlCursor)
            return;
        lock (_turnOutputGate)
            CursorVisibility.HideAfterInput(force: true);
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

    private bool CanControlCursor =>
        EnableCursorVisibility &&
        CursorVisibility.Enabled &&
        EffectiveMarkdownMode(RenderConsole) != MarkdownMode.Raw;

    /// <summary>Restores the terminal cursor on shutdown, even if a turn ended abnormally.</summary>
    internal void RestoreCursor()
    {
        if (!EnableCursorVisibility || !CursorVisibility.Enabled)
            return;
        lock (_turnOutputGate)
            CursorVisibility.Restore();
    }

    private void TickStatus(TurnStatusIndicator status)
    {
        lock (_turnOutputGate)
        {
            if (!status.IsPromptPaused && !status.BeginGeneration())
                status.Tick();
        }
    }

    private void StopSpinner()
    {
        if (_spinnerCts is null)
            return;

        IAnsiConsole console;
        lock (_turnOutputGate)
        {
            // Idempotent: the spinner line is cleared exactly once — either when the first
            // delta arrives, or here in the finally block for spinner-only (no text) runs.
            console = RenderConsole;
            if (_spinnerCts is null)
                return;
            _spinnerCts.Cancel();
            _spinnerCts = null;
            _spinnerStopped = true;
        }

        try
        {
            _spinnerTask?.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
            // Spinner faults are cosmetic and must never fail a turn.
        }

        lock (_turnOutputGate)
        {
            Status.Pause();
            if (Status.IsInteractive && !Status.IsPromptPaused)
                ClearSpinnerLine(console);
            _spinnerTask = null;
        }
    }
}
