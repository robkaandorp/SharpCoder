using System;
using System.Globalization;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// A small, thread-safe status channel for a single streaming turn.
///
/// In an interactive terminal it paints a delayed thinking spinner while the provider is
/// idle, a two-row transient region for compact Bash tool calls, or a styled one-row preview
/// for other compact tools, with raw cursor control.
/// It clears that region before the next rendered widget. In redirected/non-interactive output
/// it stays quiet except for bounded start/finish notices written through the host's notice
/// callbacks, so piped stdout remains plain model text. Recording hosts can enable deterministic
/// generation-status lines through <see cref="EnableGenerationStatus"/> and supply a terminal
/// profile through <see cref="InteractiveOverride"/>.
///
/// Callbacks may arrive from inside the streaming agent's async enumerator while the render
/// loop is awaiting the next update. All mutable state is protected by a short lock; ticks are
/// explicit calls (from the injected heartbeat port or the update dispatcher) — the indicator
/// never starts a background task or timer of its own.
/// </summary>
internal sealed class TurnStatusIndicator
{
    private const string CompactingLabel = "↻ compacting context…";
    private const string ThinkingLabel = "thinking…";

    /// <summary>Wait before painting a spinner while the agent is waiting or generating.</summary>
    internal static readonly TimeSpan DefaultThinkingDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Shared frame interval for the thinking spinner, streaming heartbeat, and in-flight tool
    /// spinner. Generation/compaction elapsed counters still use their one-second refresh.
    /// </summary>
    internal static readonly TimeSpan SpinnerFrameInterval = TimeSpan.FromMilliseconds(80);

    private const int MaxToolLabelLength = 120;
    private const int StatusFramePrefixWidth = 20;
    private const int MinTwoRowWidth = 60;

    private readonly IAnsiConsole _console;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _refreshInterval;
    private readonly TimeSpan _thinkingDelay;
    private readonly object _gate;

    private StatusKind _kind;
    private DateTimeOffset _startedAt;
    private DateTimeOffset _lastPaintAt;
    private DateTimeOffset _idleSince;
    private long _chars;
    private long _lastChars;
    private int _lastSeconds = -1;
    private int _lastLength;
    private bool _linePainted;
    private bool _paused;
    private bool _thinking;
    private int _promptPauseCount;
    private string? _toolLabel;
    private BashToolStart? _bash;
    private CompactToolStart? _compact;
    private int _toolFrame;
    private int _thinkingFrame;
    private bool _toolNoticeWritten;
    private int _regionRows = 1;
    private int _regionWidth;

    public TurnStatusIndicator(
        IAnsiConsole console,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? refreshInterval = null,
        object? outputGate = null,
        TimeSpan? thinkingDelay = null)
    {
        _console = console ?? throw new ArgumentNullException(nameof(console));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _refreshInterval = refreshInterval ?? TimeSpan.FromSeconds(1);
        _thinkingDelay = thinkingDelay ?? DefaultThinkingDelay;
        _gate = outputGate ?? new object();
    }

    /// <summary>
    /// Records generation status in non-interactive/recorded output. The production CLI never
    /// enables it; a recording harness can observe status without any timer.
    /// </summary>
    public bool EnableGenerationStatus { get; init; }

    /// <summary>Overrides terminal capability detection at the composition boundary.</summary>
    public bool? InteractiveOverride { get; init; }

    /// <summary>
    /// Writes the bounded, plain-text compaction start notice; the host decides whether it
    /// belongs on its injected console or on stderr in redirected/raw mode.
    /// </summary>
    public Action? WriteStartNotice { get; init; }

    /// <summary>Writes a one-line, non-transient notice for a tool call in piped/raw output.</summary>
    public Action<string>? WriteToolNotice { get; init; }

    /// <summary>Optional dynamic gate for transient output, e.g. disabled in raw markdown mode.</summary>
    public Func<bool>? TransientAllowed { get; init; }

    /// <summary>Optional dynamic gate for recorded generation and compaction progress.</summary>
    public Func<bool>? RecordedStatusAllowed { get; init; }

    /// <summary>True when this indicator paints and erases a transient terminal line.</summary>
    public bool IsTransient =>
        IsInteractive && (TransientAllowed?.Invoke() ?? true);

    /// <summary>
    /// Effective interactive-terminal detection. The injected console's own capabilities are
    /// authoritative: harnesses may supply a terminal-backed writer while the process's global
    /// <see cref="Console.IsOutputRedirected"/> is true.
    /// </summary>
    public bool IsInteractive =>
        InteractiveOverride ?? _console.Profile.Capabilities.Interactive;

    /// <summary>
    /// True when compact Bash calls may reserve a two-row transient region. The injected console's
    /// interactive/ANSI capabilities are authoritative: they work when a PTY-backed console is
    /// supplied even if the process's global stdout is redirected by a host or test runner.
    /// </summary>
    private bool CanUseMultiRowRegion =>
        IsInteractive &&
        _console.Profile.Capabilities.Ansi &&
        _console.Profile.Width >= MinTwoRowWidth;

    /// <summary>True when a one-row compact tool preview can use ANSI colors and cursor repaints.</summary>
    private bool CanUseStyledToolRegion =>
        IsTransient &&
        _console.Profile.Capabilities.Ansi &&
        _console.Profile.Width >= 40;

    /// <summary>True while an independently rendered interactive prompt owns the terminal.</summary>
    public bool IsPromptPaused
    {
        get { lock (_gate) return _promptPauseCount > 0; }
    }

    private bool PromptPaused => _promptPauseCount > 0;

    /// <summary>The start of the current eligible idle period, or MaxValue when none exists.</summary>
    internal DateTimeOffset IdleSince
    {
        get { lock (_gate) return _idleSince; }
    }

    /// <summary>Preserves an idle deadline across overlapping priority-status callbacks.</summary>
    internal void RestoreIdle(DateTimeOffset idleSince)
    {
        lock (_gate)
        {
            if (idleSince < _idleSince)
                _idleSince = idleSince;
        }
    }

    /// <summary>Prepares a fresh turn without emitting any transient output.</summary>
    public void ResetForTurn(DateTimeOffset now)
    {
        lock (_gate)
        {
            ClearTransientRegion();
            Reset();
            StartIdleCore(now);
        }
    }

    /// <summary>
    /// Starts/restarts the idle timer after rendered output or a tool round, while a provider
    /// request is outstanding. An active spinner is left alone so repaints do not reset its delay.
    /// </summary>
    public void NoteWaiting(DateTimeOffset? now = null)
    {
        lock (_gate)
            StartIdleCore(now ?? _clock());
    }

    /// <summary>
    /// Erases the transient spinner and optionally starts the idle timer again before a newly
    /// rendered widget, text block, or tool-call status takes ownership of the terminal.
    /// </summary>
    private void ClearThinkingCore(DateTimeOffset now, bool restartIdle)
    {
        if (_thinking)
        {
            _thinking = false;
            if (IsTransient)
                ClearTransientRegion();
        }
        if (restartIdle)
            StartIdleCore(now);
        else
            _idleSince = DateTimeOffset.MaxValue;
    }

    private void StartIdleCore(DateTimeOffset now)
    {
        if (!IsTransient || PromptPaused || _thinking)
            return;
        _idleSince = now;
        _paused = false;
    }

    /// <summary>Shows an elapsed compaction indicator, taking priority over generation progress.</summary>
    public void BeginCompaction()
    {
        lock (_gate)
        {
            var now = _clock();
            ClearThinkingCore(now, restartIdle: false);
            _kind = StatusKind.Compacting;
            _startedAt = now;
            _lastPaintAt = DateTimeOffset.MinValue;
            _chars = 0;
            _lastSeconds = -1;
            _lastChars = -1;
            if (!PromptPaused)
                _paused = false;
            if (!IsTransient)
                WriteStartNotice?.Invoke();
            if (IsTransient || (RecordedStatusAllowed?.Invoke() ?? true))
                Paint(now, force: true);
        }
    }

    /// <summary>Clears the transient line and resets status; the host writes the final summary.</summary>
    public void EndCompaction()
    {
        lock (_gate)
        {
            if (IsTransient)
                ClearTransientRegion();
            var idleSince = _idleSince;
            Reset();
            _idleSince = idleSince;
            _paused = false;
        }
    }

    /// <summary>
    /// Shows an in-flight tool call immediately and starts the shared 80 ms spinner. No
    /// permanent line is written for compact/raw output; only transient cursor output is used.
    /// </summary>
    public void BeginToolCall(string label) => BeginToolCall(label, null);

    /// <summary>
    /// Shows an in-flight tool call. A compact Bash call can reserve a two-row preview that
    /// mirrors its final two-line result; other compact tools reserve a styled one-row preview
    /// shaped like their finished result. Callers without a preview use the bounded plain-text
    /// spinner.
    /// </summary>
    public void BeginToolCall(string label, ToolCallStart? start)
    {
        lock (_gate)
        {
            var now = _clock();
            ClearThinkingCore(now, restartIdle: false);
            _toolLabel = TruncateToolLabel(label, _console.Profile.Width);
            _bash = start as BashToolStart;
            _compact = start as CompactToolStart;
            _toolFrame = 0;
            _toolNoticeWritten = false;
            _kind = StatusKind.ToolCall;
            _startedAt = now;
            _lastPaintAt = DateTimeOffset.MinValue;
            _lastSeconds = -1;
            _lastChars = -1;
            _regionRows = UseBashRegion(_bash) ? 2 : 1;
            _regionWidth = 0;
            if (PromptPaused)
                return; // An interactive prompt owns the terminal; do not paint a tool frame.
            _paused = false;
            Paint(now, force: true);
        }
    }

    /// <summary>Clears the in-flight tool status and suppresses the idle spinner until re-armed.</summary>
    public void EndToolCall()
    {
        lock (_gate)
        {
            if (_kind != StatusKind.ToolCall)
                return;
            if (IsTransient)
                ClearTransientRegion();
            _kind = StatusKind.None;
            _toolLabel = null;
            _bash = null;
            _compact = null;
            _toolNoticeWritten = false;
            _regionRows = 1;
            _regionWidth = 0;
            var now = _clock();
            _lastPaintAt = now;
            _idleSince = DateTimeOffset.MaxValue;
        }
    }

    /// <summary>
    /// Starts the recorded generation status (enabled only by a recording harness). Returns
    /// whether a status was started; the recorded channel uses a one-second refresh interval.
    /// </summary>
    public bool BeginGeneration()
    {
        if (!EnableGenerationStatus)
            return false;
        lock (_gate)
        {
            if (PromptPaused || _kind != StatusKind.None)
                return false;
            var now = _clock();
            ClearThinkingCore(now, restartIdle: true);
            _kind = StatusKind.Generating;
            _startedAt = now;
            _lastPaintAt = DateTimeOffset.MinValue;
            _lastSeconds = -1;
            _lastChars = -1;
            _paused = false;
            Paint(now, force: true);
            return true;
        }
    }

    /// <summary>
    /// Counts a generated text delta, even when its markdown is buffered, and clears/re-arms
    /// the transient idle spinner. Zero-length calls are ignored.
    /// </summary>
    public void NoteText(int chars)
    {
        if (chars <= 0)
            return;

        lock (_gate)
        {
            // Every generated delta is new work. Clear the idle spinner and start its delay again,
            // even when recorded generation progress is disabled in production.
            var now = _clock();
            ClearThinkingCore(now, restartIdle: true);
            if (PromptPaused)
            {
                if (EnableGenerationStatus)
                    _chars += chars;
                _paused = true;
                return;
            }
            if (!EnableGenerationStatus)
                return;
            if (_kind is StatusKind.Compacting or StatusKind.ToolCall)
                return; // Compaction and tool execution keep priority until their end callbacks.
            if (_kind == StatusKind.None)
                BeginGeneration();
            _chars += chars;
            _idleSince = now;
            Paint(now, force: true);
        }
    }

    /// <summary>Repaints at most once per refresh interval, without a background timer.</summary>
    public void Tick()
    {
        lock (_gate)
        {
            if (PromptPaused)
                return;
            var now = _clock();
            var toolOrCompaction = _kind is StatusKind.Compacting or StatusKind.ToolCall;
            if (toolOrCompaction)
            {
                if (_kind == StatusKind.ToolCall)
                    _toolFrame++;
                Paint(now, force: false, intervalOverride: SpinnerFrameInterval);
            }
            // The deterministic, recorded generation counter still uses its one-second refresh.
            else if (_kind == StatusKind.Generating && EnableGenerationStatus)
            {
                Paint(now, force: false);
                return;
            }
            if (toolOrCompaction)
                return;
            var idleElapsed = _idleSince == DateTimeOffset.MaxValue
                ? TimeSpan.Zero
                : now - _idleSince;
            if (!IsTransient || _idleSince == DateTimeOffset.MaxValue ||
                idleElapsed < _thinkingDelay ||
                (_kind != StatusKind.None && EnableGenerationStatus))
                return;
            _paused = false;
            _thinkingFrame++;
            if (now - _lastPaintAt < SpinnerFrameInterval && _thinking &&
                idleElapsed >= _thinkingDelay + SpinnerFrameInterval)
                return;
            PaintThinkingFrame(now);
        }
    }

    /// <summary>
    /// Hides the transient line before a structured tool widget or final markdown block while
    /// preserving the cumulative character count. Optionally re-arms a fresh idle delay.
    /// </summary>
    public void Pause(bool restartIdle = false)
    {
        lock (_gate)
        {
            var now = _clock();
            var hadThinkingFrame = _thinking;
            ClearThinkingCore(now, restartIdle: false);
            if (!hadThinkingFrame && IsTransient)
                ClearTransientRegion();
            _idleSince = restartIdle ? now : DateTimeOffset.MaxValue;
            _paused = true;
            _lastPaintAt = now;
        }
    }

    /// <summary>
    /// Pauses status repaints while an independently rendered interactive prompt owns the screen.
    /// Calls nest; every <see cref="BeginPromptPause"/> must be paired with <see cref="EndPromptPause"/>.
    /// </summary>
    public void BeginPromptPause()
    {
        lock (_gate)
        {
            var now = _clock();
            ClearThinkingCore(now, restartIdle: false);
            if (_promptPauseCount == 0 && IsTransient)
                ClearTransientRegion();
            _promptPauseCount++;
            _paused = true;
        }
    }

    /// <summary>Releases one interactive prompt pause.</summary>
    public void EndPromptPause()
    {
        lock (_gate)
        {
            if (_promptPauseCount > 0)
                _promptPauseCount--;
            if (_promptPauseCount == 0)
            {
                _paused = false;
                _idleSince = _clock();
                // The prompt erased the live region. Recreate the styled preview as soon as
                // "yes"/"all" is answered, without waiting for the next heartbeat.
                if (_kind == StatusKind.ToolCall && IsTransient &&
                    (_bash is not null || _compact is not null))
                    Paint(_clock(), force: true);
            }
        }
    }

    /// <summary>Erases any transient line and resets all per-turn state.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            // Clear is an end-of-turn operation: no independently rendered prompt may still own
            // the terminal. Restore the normal clear semantics even if a callback was unbalanced.
            _promptPauseCount = 0;
            _thinking = false;
            if (IsTransient)
                ClearTransientRegion();
            Reset();
        }
    }

    private void Paint(DateTimeOffset now, bool force, TimeSpan? intervalOverride = null)
    {
        if (PromptPaused || _paused)
            return;
        // Callers use force for freshly started state and text-count changes. An ordinary
        // pause is released by NoteWaiting when it starts the next idle period.
        var elapsed = now - _startedAt;
        if (elapsed < TimeSpan.Zero)
            elapsed = TimeSpan.Zero;
        var seconds = (int)elapsed.TotalSeconds;

        // Repaint only when a visible value changed and the refresh interval has elapsed.
        // A force paint is used for freshly started status and for text-count changes, so a
        // buffered delta is visible immediately even inside the clock's refresh window.
        var refresh = intervalOverride ?? _refreshInterval;
        if (!force && (now - _lastPaintAt < refresh ||
                      (seconds == _lastSeconds && _chars == _lastChars &&
                       _kind != StatusKind.ToolCall)))
            return;

        if (IsTransient)
        {
            if (_kind == StatusKind.ToolCall && _bash is not null && _regionRows == 2)
                PaintBashRegion(elapsed, first: !_linePainted);
            else if (_kind == StatusKind.ToolCall && _compact is not null && CanUseStyledToolRegion)
                PaintCompactToolRegion(elapsed);
            else
                PaintOneLine(elapsed);
        }
        else if (_kind == StatusKind.ToolCall && !_toolNoticeWritten)
        {
            // A recording/redirected console has no cursor to repaint. Write at most one notice
            // per tool call through the host; heartbeats must never add another permanent line.
            WriteToolNotice?.Invoke(_toolLabel ?? string.Empty);
            _toolNoticeWritten = true;
        }
        else if (_kind != StatusKind.ToolCall &&
                 EnableGenerationStatus && (RecordedStatusAllowed?.Invoke() ?? true))
        {
            SpectreWidgets.WriteMarkupLine(_console, $"[dim]{Markup.Escape(StatusLabel(elapsed))}[/]");
        }

        _lastPaintAt = now;
        _lastSeconds = seconds;
        _lastChars = _chars;
    }

    private void PaintThinkingFrame(DateTimeOffset now)
    {
        var label = $"{SpinnerFrames[_thinkingFrame % SpinnerFrames.Length]} {ThinkingLabel}";
        var clear = _lastLength > label.Length
            ? new string(' ', _lastLength - label.Length)
            : string.Empty;
        TerminalStatusWriter.WriteFrame(_console, $"{label}{clear}");
        _thinking = true;
        _lastPaintAt = now;
        _linePainted = true;
        _regionRows = 1;
        _regionWidth = Math.Max(_regionWidth, label.Length);
        _lastLength = Math.Max(_lastLength, label.Length);
    }

    private void PaintOneLine(TimeSpan elapsed)
    {
        var label = StatusLabel(elapsed);
        var clear = _lastLength > label.Length
            ? new string(' ', _lastLength - label.Length)
            : string.Empty;
        // label contains only fixed text and invariant numbers — no markup injection surface.
        TerminalStatusWriter.WriteFrame(_console, $"{label}{clear}");
        _linePainted = true;
        _regionRows = 1;
        _regionWidth = Math.Max(_regionWidth, label.Length);
        _lastLength = Math.Max(_lastLength, label.Length);
    }

    private void PaintBashRegion(TimeSpan elapsed, bool first)
    {
        var lines = BashToolLineFormatter.Busy(
            elapsed,
            _bash!.TimeoutMs,
            _bash.TimeoutIsDefault,
            _bash.Command,
            _console.Profile.Width,
            SpinnerFrames[_toolFrame % SpinnerFrames.Length]);
        var region = new[] { lines.SummaryAnsi, lines.CommandAnsi };
        if (first)
        {
            TerminalStatusWriter.BeginRegion(_console, region, _console.Profile.Capabilities.ColorSystem);
            _regionWidth = Math.Max(
                ToolDisplayFormatters.CellWidth(lines.SummaryPlain),
                ToolDisplayFormatters.CellWidth(lines.CommandPlain));
        }
        else
        {
            TerminalStatusWriter.RepaintRegion(
                _console, region, _regionWidth, _console.Profile.Capabilities.ColorSystem);
            _regionWidth = Math.Max(_regionWidth, Math.Max(
                ToolDisplayFormatters.CellWidth(lines.SummaryPlain),
                ToolDisplayFormatters.CellWidth(lines.CommandPlain)));
        }
        _linePainted = true;
        _lastLength = _regionWidth;
    }

    /// <summary>
    /// Repaints one transient compact tool line with the same two-column layout and colors as
    /// the permanent result, using raw ANSI frames so heartbeats never add a linefeed.
    /// </summary>
    private void PaintCompactToolRegion(TimeSpan elapsed)
    {
        var line = CompactToolLineFormatter.Busy(
            elapsed,
            _compact!,
            _console.Profile.Width,
            SpinnerFrames[_toolFrame % SpinnerFrames.Length]);
        TerminalStatusWriter.WriteFrame(
            _console, line.Ansi, _console.Profile.Capabilities.ColorSystem);
        _linePainted = true;
        _regionRows = 1;
        var width = ToolDisplayFormatters.CellWidth(line.Plain);
        _regionWidth = Math.Max(_regionWidth, width);
        _lastLength = Math.Max(_lastLength, width);
    }

    private string StatusLabel(TimeSpan elapsed)
    {
        var formattedElapsed = ToolDisplayFormatters.Elapsed(elapsed);
        return _kind switch
        {
            StatusKind.Compacting => $"{CompactingLabel} {formattedElapsed}",
            StatusKind.ToolCall => $"{SpinnerFrames[_toolFrame % SpinnerFrames.Length]} {_toolLabel} · {formattedElapsed}",
            _ => $"… generating {_chars:n0} chars · {formattedElapsed}",
        };
    }

    private void ClearTransientRegion()
    {
        if (!_linePainted || PromptPaused)
            return;

        var rows = _regionRows;
        TerminalStatusWriter.ClearRegion(_console, rows, Math.Max(_lastLength, _regionWidth));
        _linePainted = false;
        _lastLength = 0;
        _regionWidth = 0;
        // Preserve the active Bash region's row count: a prompt can clear and repaint it during
        // authorization without downgrading later heartbeats to the generic one-line spinner.
        // Compact previews always use one row, so the same reset is harmless for them.
        if (_kind != StatusKind.ToolCall || _bash is null)
            _regionRows = 1;
    }

    private void Reset()
    {
        _kind = StatusKind.None;
        _startedAt = default;
        _lastPaintAt = default;
        _chars = 0;
        _lastChars = -1;
        _lastSeconds = -1;
        _paused = false;
        _toolLabel = null;
        _bash = null;
        _compact = null;
        _toolNoticeWritten = false;
        _thinking = false;
        _thinkingFrame = 0;
        _idleSince = DateTimeOffset.MaxValue;
        _regionRows = 1;
        _regionWidth = 0;
        if (!_linePainted)
            _lastLength = 0;
    }

    private bool UseBashRegion(BashToolStart? bash) =>
        bash is not null && IsTransient && CanUseMultiRowRegion;

    private static string TruncateToolLabel(string label, int consoleWidth)
    {
        var text = (label ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        // Reserve room for the spinner frame, elapsed counter and padding. A frame that exceeds
        // one terminal row wraps: every heartbeat then appears to print another spinner line.
        var width = Math.Max(20, consoleWidth - StatusFramePrefixWidth);
        var max = Math.Min(MaxToolLabelLength, width);
        return text.Length <= max
            ? text
            : text[..Math.Max(1, max - 1)] + "…";
    }

    private static readonly string[] SpinnerFrames =
        { "⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏" };

    private enum StatusKind
    {
        None,
        Generating,
        Compacting,
        ToolCall,
    }
}
