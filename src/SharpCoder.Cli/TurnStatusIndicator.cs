using System;
using System.Collections.Generic;
using System.Globalization;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// A small, thread-safe status channel for a single streaming turn.
///
/// In an interactive terminal it paints a delayed thinking spinner while the provider is
/// idle, a two-row transient region for compact Bash tool calls, or a styled one-row preview
/// for other compact tools, with raw cursor control. The optional inline status bar is
/// appended as the final row of these regions; row-count changes clear first so the cursor
/// never drifts.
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
    /// Shared frame interval for the legacy thinking spinner, streaming heartbeat, and in-flight
    /// tool spinner. The solid inline status bar and compaction use their one-second refresh.
    /// </summary>
    internal static readonly TimeSpan SpinnerFrameInterval = TimeSpan.FromMilliseconds(80);

    /// <summary>
    /// Refresh interval for the solid 1-row thinking status bar (no spinner glyph) so elapsed time
    /// ticks cleanly once per second without terminal flicker.
    /// </summary>
    internal static readonly TimeSpan ThinkingBarRefreshInterval = TimeSpan.FromSeconds(1);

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
    private DateTimeOffset _preservedIdleSince = DateTimeOffset.MaxValue;
    private long _chars;
    private long _lastChars;
    private int _lastSeconds = -1;
    private int _lastLength;
    private bool _linePainted;
    private bool _paused;
    private bool _thinking;
    private int _promptPauseCount;
    private string? _toolLabel;
    private string? _rawToolLabel;
    private BashToolStart? _bash;
    private CompactToolStart? _compact;
    private int _toolFrame;
    private int _thinkingFrame;
    private bool _toolNoticeWritten;
    private int _regionRows = 1;
    private int _regionWidth;
    private bool _statusBarRegion;
    private string? _lastSingleBarPayload;
    private int _lastBarWidth;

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

    /// <summary>
    /// Optional formatter for the inline status bar. The arguments are the live activity label and
    /// elapsed time; returning <c>null</c> falls back to the legacy 1/2-row transient behavior.
    /// </summary>
    public Func<string, TimeSpan?, string?>? StatusBarLine { get; init; }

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

    /// <summary>True when the terminal is eligible for the optional inline status-bar footer.</summary>
    private bool CanUseStatusBar =>
        IsTransient &&
        _console.Profile.Capabilities.Ansi &&
        _console.Profile.Capabilities.ColorSystem != ColorSystem.NoColors &&
        _console.Profile.Width >= InlineStatusBarFormatter.MinimumWidth &&
        StatusBarLine is not null;

    /// <summary>True while an independently rendered interactive prompt owns the terminal.</summary>
    public bool IsPromptPaused
    {
        get { lock (_gate) return _promptPauseCount > 0; }
    }

    private bool PromptPaused => _promptPauseCount > 0;

    /// <summary>
    /// True while a streaming turn (or standalone compaction) owns the status channel. A completion
    /// notice rendered after the turn must not call <see cref="NoteWaiting"/> and paint a spurious
    /// thinking row for an idle prompt.
    /// </summary>
    public bool IsTurnActive
    {
        get { lock (_gate) return _turnActive; }
    }

    private bool _turnActive;

    /// <summary>Marks the start of a turn-owned status scope.</summary>
    public void BeginTurnScope()
    {
        lock (_gate) _turnActive = true;
    }

    /// <summary>Marks the end of a turn-owned status scope.</summary>
    public void EndTurnScope()
    {
        lock (_gate) _turnActive = false;
    }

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

    /// <summary>
    /// Prepares a fresh turn. When <paramref name="showStatusBarImmediately"/> is true and the
    /// inline status bar is active, paints the solid 1-row <c>thinking</c> bar right away instead
    /// of waiting for the legacy 2-second spinner delay.
    /// </summary>
    public void ResetForTurn(DateTimeOffset now, bool showStatusBarImmediately = false)
    {
        lock (_gate)
        {
            ClearTransientRegion();
            Reset();
            StartIdleCore(now, preserveElapsed: false);
            if (showStatusBarImmediately && IsTransient && !PromptPaused)
                TryPaintThinkingBar(now);
        }
    }

    /// <summary>
    /// Starts/restarts the waiting timer after rendered output or a tool round, while a provider
    /// request is outstanding. When the inline status bar is active and no tool/compaction owns
    /// the region, immediately paints the solid 1-row <c>thinking</c> bar so it never disappears
    /// between output blocks or tool calls.
    /// </summary>
    public void NoteWaiting(DateTimeOffset? now = null, bool preserveElapsed = false)
    {
        lock (_gate)
        {
            var timestamp = now ?? _clock();
            StartIdleCore(timestamp, preserveElapsed);
            if (IsTransient && !PromptPaused && _kind == StatusKind.None &&
                !(EnableGenerationStatus && _kind != StatusKind.None) &&
                (!_thinking || !_statusBarRegion))
            {
                TryPaintThinkingBar(timestamp);
            }
        }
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
            StartIdleCore(now, preserveElapsed: false);
        else
            _idleSince = DateTimeOffset.MaxValue;
    }

    private void StartIdleCore(DateTimeOffset now, bool preserveElapsed)
    {
        if (!IsTransient || PromptPaused || _thinking)
            return;
        _idleSince = preserveElapsed && _preservedIdleSince != DateTimeOffset.MaxValue
            ? _preservedIdleSince
            : now;
        _preservedIdleSince = DateTimeOffset.MaxValue;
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
            _rawToolLabel = NormalizeToolLabel(label);
            _toolLabel = TruncateToolLabel(_rawToolLabel, _console.Profile.Width);
            _bash = start as BashToolStart;
            _compact = start as CompactToolStart;
            _toolFrame = 0;
            _toolNoticeWritten = false;
            _kind = StatusKind.ToolCall;
            _startedAt = now;
            _lastPaintAt = DateTimeOffset.MinValue;
            _lastSeconds = -1;
            _lastChars = -1;
            // The painted row count is owned by the region painter. Do not overwrite it here:
            // an optional status-bar footer can make a Bash preview three rows tall.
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
            _rawToolLabel = null;
            _bash = null;
            _compact = null;
            _toolNoticeWritten = false;
            _regionRows = 1;
            _regionWidth = 0;
            _statusBarRegion = false;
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
            var now = _clock();
            // When the solid 1-row thinking status bar is active (and recorded generation status
            // is off), keep the bar solid while markdown tokens buffer; it is only cleared right
            // before a rendered markdown block or tool widget writes to the terminal.
            if (!EnableGenerationStatus && _thinking && _statusBarRegion && CanUseStatusBar)
                return;

            // Legacy spinner path (bar disabled) or recording harness: clear the idle spinner and
            // start its delay again on each delta.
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
            if (_kind == StatusKind.ToolCall)
            {
                _toolFrame++;
                Paint(now, force: false, intervalOverride: SpinnerFrameInterval);
                return;
            }
            if (_kind == StatusKind.Compacting)
            {
                // Compaction has no animated spinner; refresh on the 1-second interval to avoid flicker.
                Paint(now, force: false);
                return;
            }
            // The deterministic, recorded generation counter still uses its one-second refresh.
            if (_kind == StatusKind.Generating && EnableGenerationStatus)
            {
                Paint(now, force: false);
                return;
            }
            var idleElapsed = _idleSince == DateTimeOffset.MaxValue
                ? TimeSpan.Zero
                : now - _idleSince;
            if (!IsTransient || _idleSince == DateTimeOffset.MaxValue ||
                (_kind != StatusKind.None && EnableGenerationStatus))
                return;

            if (CanUseStatusBar)
            {
                // Solid 1-row thinking bar: no 2-second delay and no 80 ms spinner — refresh at
                // 1-second cadence (or immediately on first paint / width change) to avoid flicker.
                if (_thinking && _statusBarRegion &&
                    _lastBarWidth == _console.Profile.Width &&
                    now - _lastPaintAt < ThinkingBarRefreshInterval)
                    return;
                if (TryPaintThinkingBar(now))
                {
                    _paused = false;
                    return;
                }
            }

            if (idleElapsed < _thinkingDelay)
                return;
            _paused = false;
            _thinkingFrame++;
            if (now - _lastPaintAt < SpinnerFrameInterval && _thinking &&
                idleElapsed >= _thinkingDelay + SpinnerFrameInterval)
                return;
            PaintLegacyThinkingSpinner(now);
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
            _preservedIdleSince = _idleSince;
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
                var now = _clock();
                _paused = false;
                _idleSince = now;
                // The prompt erased the live region. Recreate the styled preview (or solid
                // thinking bar) as soon as "yes"/"all" is answered, without waiting for a tick.
                if (_kind == StatusKind.ToolCall && IsTransient &&
                    (_bash is not null || _compact is not null))
                    Paint(now, force: true);
                else if (_kind == StatusKind.None && IsTransient)
                    TryPaintThinkingBar(now);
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
            if (_kind == StatusKind.ToolCall && UseBashRegion(_bash))
                PaintBashRegion(elapsed);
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

    /// <summary>
    /// Paints the solid 1-row <c>thinking</c> status bar (suppressing the separate
    /// <c>⠋ thinking…</c> spinner). Returns <c>false</c> without writing anything when the status
    /// bar is disabled or ineligible so callers fall back to the legacy 2-second spinner.
    /// </summary>
    private bool TryPaintThinkingBar(DateTimeOffset now)
    {
        var elapsed = _idleSince == DateTimeOffset.MaxValue
            ? TimeSpan.Zero
            : now - _idleSince;
        if (elapsed < TimeSpan.Zero)
            elapsed = TimeSpan.Zero;
        TimeSpan? barElapsed = elapsed.TotalSeconds >= 1.0
            ? TimeSpan.FromSeconds((int)elapsed.TotalSeconds)
            : null;
        var bar = BuildStatusBar(barElapsed, "thinking");
        if (bar is null)
            return false;

        PaintStatusBarRegion([], bar, 0);
        _thinking = true;
        _lastPaintAt = now;
        return true;
    }

    private void PaintLegacyThinkingSpinner(DateTimeOffset now)
    {
        var maxCells = Math.Max(1, _console.Profile.Width - 1);
        var label = InlineStatusBarFormatter.ClipEnd(
            $"{SpinnerFrames[_thinkingFrame % SpinnerFrames.Length]} {ThinkingLabel}",
            maxCells);
        var labelCells = ToolDisplayFormatters.CellWidth(label);
        PrepareRegionTransition(targetRows: 1, targetStatusBar: false);
        var frame = BuildOneLineFrame(label, labelCells, maxCells);
        TerminalStatusWriter.WriteFrame(_console, frame);
        _thinking = true;
        _lastPaintAt = now;
        _linePainted = true;
        _regionRows = 1;
        _statusBarRegion = false;
        _lastSingleBarPayload = null;
        _regionWidth = Math.Max(_regionWidth, labelCells);
        _lastLength = Math.Max(_lastLength, labelCells);
    }

    private void PaintOneLine(TimeSpan elapsed)
    {
        var maxCells = Math.Max(1, _console.Profile.Width - 1);
        var bar = BuildStatusBar(elapsed);
        if (bar is not null)
        {
            // The bar already reports `compacting · <elapsed>`, so compaction paints the bar alone
            // instead of duplicating the same state in a `↻ compacting context…` row above it.
            if (_kind == StatusKind.Compacting)
            {
                PaintStatusBarRegion([], bar, 0);
                return;
            }

            var label = FitTransientOneLineStatus(elapsed, maxCells);
            PaintStatusBarRegion([label], bar, ToolDisplayFormatters.CellWidth(label));
            return;
        }

        var oneLine = FitTransientOneLineStatus(elapsed, maxCells);
        var labelCells = ToolDisplayFormatters.CellWidth(oneLine);
        PrepareRegionTransition(targetRows: 1, targetStatusBar: false);
        // label contains only fixed text and invariant numbers — no markup injection surface.
        TerminalStatusWriter.WriteFrame(_console, BuildOneLineFrame(oneLine, labelCells, maxCells));
        _linePainted = true;
        _regionRows = 1;
        _statusBarRegion = false;
        _regionWidth = Math.Max(_regionWidth, labelCells);
        _lastLength = Math.Max(_lastLength, labelCells);
    }

    private string BuildOneLineFrame(string label, int labelCells, int maxCells)
    {
        if (_console.Profile.Capabilities.Ansi)
            return label; // TerminalStatusWriter.WriteFrame erases with ESC[2K, so no padding is needed.

        var targetWidth = Math.Min(_lastLength, maxCells);
        return targetWidth > labelCells
            ? label + new string(' ', targetWidth - labelCells)
            : label;
    }

    private void PaintBashRegion(TimeSpan elapsed)
    {
        var lines = BashToolLineFormatter.Busy(
            elapsed,
            _bash!.TimeoutMs,
            _bash.TimeoutIsDefault,
            _bash.Command,
            _console.Profile.Width,
            SpinnerFrames[_toolFrame % SpinnerFrames.Length]);
        var region = new[] { lines.SummaryAnsi, lines.CommandAnsi };
        var lineWidth = Math.Max(
            ToolDisplayFormatters.CellWidth(lines.SummaryPlain),
            ToolDisplayFormatters.CellWidth(lines.CommandPlain));
        var bar = BuildStatusBar(elapsed);
        if (bar is not null)
        {
            PaintStatusBarRegion(region, bar, lineWidth);
            return;
        }

        PrepareRegionTransition(targetRows: 2, targetStatusBar: false);
        var first = !_linePainted;
        if (first)
        {
            TerminalStatusWriter.BeginRegion(_console, region, _console.Profile.Capabilities.ColorSystem);
            _regionWidth = lineWidth;
        }
        else
        {
            TerminalStatusWriter.RepaintRegion(
                _console, region, _regionWidth, _console.Profile.Capabilities.ColorSystem);
            _regionWidth = Math.Max(_regionWidth, lineWidth);
        }
        _linePainted = true;
        _regionRows = 2;
        _statusBarRegion = false;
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
        var width = ToolDisplayFormatters.CellWidth(line.Plain);
        var bar = BuildStatusBar(elapsed);
        if (bar is not null)
        {
            PaintStatusBarRegion([line.Ansi], bar, width);
            return;
        }

        PrepareRegionTransition(targetRows: 1, targetStatusBar: false);
        TerminalStatusWriter.WriteFrame(
            _console, line.Ansi, _console.Profile.Capabilities.ColorSystem);
        _linePainted = true;
        _regionRows = 1;
        _statusBarRegion = false;
        _regionWidth = Math.Max(_regionWidth, width);
        _lastLength = Math.Max(_lastLength, width);
    }

    /// <summary>Builds the current live status-bar row, or <c>null</c> when disabled.</summary>
    private string? BuildStatusBar(TimeSpan? elapsed, string? activityOverride = null) =>
        CanUseStatusBar
            ? StatusBarLine?.Invoke(activityOverride ?? ActivityLabel(), elapsed)
            : null;

    /// <summary>
    /// Clears the active transient region whenever the target row count or status-bar state
    /// changes (including width-resize transitions with the status bar disabled), so stale rows
    /// are never orphaned and row reservations never drift.
    /// </summary>
    private void PrepareRegionTransition(int targetRows, bool targetStatusBar)
    {
        if (_linePainted && (_regionRows != targetRows || _statusBarRegion != targetStatusBar))
            ClearTransientRegion();
    }

    /// <summary>
    /// Live activity label for the inline status bar. Production CLI turns emit <c>idle</c>,
    /// <c>thinking</c>, <c>tool: &lt;Label&gt;</c>, and <c>compacting</c>; <c>generating</c> is
    /// only reached when a recording harness enables <see cref="EnableGenerationStatus"/>.
    /// </summary>
    private string ActivityLabel()
    {
        if (PromptPaused)
            return "confirming";
        return _kind switch
        {
            StatusKind.Compacting => "compacting",
            StatusKind.Generating => "generating",
            StatusKind.ToolCall => "tool: " + ToolLabelForBar(),
            _ => _thinking ? "thinking" : "idle",
        };
    }

    private string ToolLabelForBar()
    {
        if (_compact is not null)
            return _compact.Label;
        if (_bash is not null)
            return "Bash";

        var label = _toolLabel ?? "tool";
        var separator = label.IndexOf(':');
        var name = separator > 0 ? label[..separator] : label;
        return ToolDisplayLabels.Plain(name);
    }

    /// <summary>
    /// Paints an arbitrary N-row transient region with the status bar as its final row. A changed
    /// row count or bar state clears the old region before reserving the new one. Single-row bar
    /// repaints skip identical payloads and overwrite in place without a leading <c>ESC[2K</c>
    /// flash-to-black, keeping the bar visually solid.
    /// </summary>
    private void PaintStatusBarRegion(IReadOnlyList<string> lines, string bar, int maxPlainWidth)
    {
        var region = new List<string>(lines.Count + 1);
        for (var i = 0; i < lines.Count; i++)
            region.Add(lines[i]);
        region.Add(bar);

        var rows = region.Count;
        PrepareRegionTransition(targetRows: rows, targetStatusBar: true);

        var colorSystem = _console.Profile.Capabilities.ColorSystem;
        if (rows == 1)
        {
            if (_linePainted && _statusBarRegion && _regionRows == 1)
            {
                if (string.Equals(bar, _lastSingleBarPayload, StringComparison.Ordinal))
                {
                    _lastBarWidth = _console.Profile.Width;
                    return;
                }
                // The formatted bar paints from column 0 and finishes with ESC[0K + reset, so
                // overwriting directly from column 0 avoids a flash-to-black ESC[2K flicker.
                TerminalStatusWriter.WriteRaw(_console, "\r" + bar + "\r");
            }
            else
            {
                TerminalStatusWriter.BeginRegion(_console, region, colorSystem);
            }
            _lastSingleBarPayload = bar;
        }
        else
        {
            _lastSingleBarPayload = null;
            if (!_linePainted)
                TerminalStatusWriter.BeginRegion(_console, region, colorSystem);
            else
                TerminalStatusWriter.RepaintRegion(
                    _console, region, Math.Max(_lastLength, _regionWidth), colorSystem);
        }

        _linePainted = true;
        _regionRows = rows;
        _statusBarRegion = true;
        _lastBarWidth = _console.Profile.Width;
        var barWidth = Math.Max(1, _console.Profile.Width - 1);
        _regionWidth = Math.Max(_regionWidth, Math.Max(maxPlainWidth, barWidth));
        _lastLength = Math.Max(_lastLength, Math.Max(maxPlainWidth, barWidth));
    }

    /// <summary>
    /// Formats a transient single-row status frame fitted to <paramref name="maxCells"/> visible
    /// cells on every repaint so width shrinks never wrap the fallback row before cursor moves.
    /// </summary>
    private string FitTransientOneLineStatus(TimeSpan elapsed, int maxCells)
    {
        if (_kind != StatusKind.ToolCall)
            return InlineStatusBarFormatter.ClipEnd(StatusLabel(elapsed), maxCells);

        var prefix = $"{SpinnerFrames[_toolFrame % SpinnerFrames.Length]} ";
        var suffix = $" · {ToolDisplayFormatters.Elapsed(elapsed)}";
        var fixedCells = ToolDisplayFormatters.CellWidth(prefix) + ToolDisplayFormatters.CellWidth(suffix);
        var labelBudget = Math.Min(MaxToolLabelLength, maxCells - fixedCells);
        var raw = _rawToolLabel ?? _toolLabel ?? string.Empty;
        var fitted = labelBudget >= 2
            ? prefix + InlineStatusBarFormatter.ClipEnd(raw, labelBudget) + suffix
            : prefix + raw + suffix;
        return InlineStatusBarFormatter.ClipEnd(fitted, maxCells);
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
        TerminalStatusWriter.ClearRegion(
            _console, rows, Math.Max(_lastLength, _regionWidth), _statusBarRegion);
        _linePainted = false;
        _statusBarRegion = false;
        _lastSingleBarPayload = null;
        _lastBarWidth = 0;
        _lastLength = 0;
        _regionWidth = 0;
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
        _rawToolLabel = null;
        _bash = null;
        _compact = null;
        _toolNoticeWritten = false;
        _thinking = false;
        _thinkingFrame = 0;
        _idleSince = DateTimeOffset.MaxValue;
        _preservedIdleSince = DateTimeOffset.MaxValue;
        _regionRows = 1;
        _regionWidth = 0;
        _statusBarRegion = false;
        _lastSingleBarPayload = null;
        _lastBarWidth = 0;
        if (!_linePainted)
            _lastLength = 0;
    }

    private bool UseBashRegion(BashToolStart? bash) =>
        bash is not null && IsTransient && CanUseMultiRowRegion;

    private static string NormalizeToolLabel(string? label) =>
        (label ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string TruncateToolLabel(string label, int consoleWidth)
    {
        var text = NormalizeToolLabel(label);
        // Reserve room for the spinner frame, elapsed counter and padding. A frame that exceeds
        // one terminal row wraps: every heartbeat then appears to print another spinner line.
        var width = Math.Max(20, consoleWidth - StatusFramePrefixWidth);
        var max = Math.Min(MaxToolLabelLength, width);
        return InlineStatusBarFormatter.ClipEnd(text, max);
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
