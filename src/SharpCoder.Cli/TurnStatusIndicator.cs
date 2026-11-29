using System;
using System.Globalization;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// A small, thread-safe status channel for a single streaming turn.
///
/// In an interactive terminal it paints transient one-line frames, or a two-row transient
/// region for compact Bash tool calls, with raw cursor control. It clears that region before
/// the next rendered widget. In redirected/non-interactive output it stays quiet except for
/// bounded start/finish notices written through the host's notice callbacks, so piped stdout
/// remains plain model text. Tests can opt into deterministic generation-status lines through
/// <see cref="EnableGenerationStatus"/> and simulate a terminal through <see cref="InteractiveOverride"/>.
///
/// Callbacks may arrive from inside the streaming agent's async enumerator while the render
/// loop is awaiting the next update. All mutable state is protected by a short lock; the helper
/// is intended for one active turn at a time and never starts a background task of its own.
/// </summary>
internal sealed class TurnStatusIndicator
{
    private const string CompactingLabel = "↻ compacting context…";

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
    private readonly object _gate;

    private StatusKind _kind;
    private DateTimeOffset _startedAt;
    private DateTimeOffset _lastPaintAt;
    private long _chars;
    private long _lastChars;
    private int _lastSeconds = -1;
    private int _lastLength;
    private bool _linePainted;
    private bool _paused;
    private int _promptPauseCount;
    private string? _toolLabel;
    private BashToolStart? _bash;
    private int _toolFrame;
    private bool _toolNoticeWritten;
    private int _regionRows = 1;
    private int _regionWidth;

    public TurnStatusIndicator(
        IAnsiConsole console,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? refreshInterval = null,
        object? outputGate = null)
    {
        _console = console ?? throw new ArgumentNullException(nameof(console));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _refreshInterval = refreshInterval ?? TimeSpan.FromSeconds(1);
        _gate = outputGate ?? new object();
    }

    /// <summary>
    /// Records generation status in non-interactive/recorded output. Production never enables
    /// this: it exists so a deterministic test can observe the status without a timer.
    /// </summary>
    public bool EnableGenerationStatus { get; init; }

    /// <summary>Overrides terminal detection for deterministic tests.</summary>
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

    /// <summary>True while an independently rendered interactive prompt owns the terminal.</summary>
    public bool IsPromptPaused
    {
        get { lock (_gate) return _promptPauseCount > 0; }
    }

    private bool PromptPaused => _promptPauseCount > 0;

    /// <summary>Shows an elapsed compaction indicator, taking priority over generation progress.</summary>
    public void BeginCompaction()
    {
        lock (_gate)
        {
            var now = _clock();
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
            Reset();
        }
    }

    /// <summary>
    /// Shows an in-flight tool call immediately and starts the shared 80 ms spinner. No
    /// permanent line is written for compact/raw output; only transient cursor output is used.
    /// </summary>
    public void BeginToolCall(string label) => BeginToolCall(label, null);

    /// <summary>
    /// Shows an in-flight tool call. A compact Bash call can reserve a two-row preview that
    /// mirrors its final two-line result; all other tools use the bounded one-line spinner.
    /// </summary>
    public void BeginToolCall(string label, BashToolStart? bash)
    {
        lock (_gate)
        {
            var now = _clock();
            _toolLabel = TruncateToolLabel(label, _console.Profile.Width);
            _bash = bash;
            _toolFrame = 0;
            _toolNoticeWritten = false;
            _kind = StatusKind.ToolCall;
            _startedAt = now;
            _lastPaintAt = DateTimeOffset.MinValue;
            _lastSeconds = -1;
            _lastChars = -1;
            _regionRows = UseBashRegion(bash) ? 2 : 1;
            _regionWidth = 0;
            if (PromptPaused)
                return; // An interactive prompt owns the terminal; do not paint a tool frame.
            _paused = false;
            Paint(now, force: true);
        }
    }

    /// <summary>Clears the in-flight tool status without discarding generation progress.</summary>
    public void EndToolCall()
    {
        lock (_gate)
        {
            if (_kind != StatusKind.ToolCall)
                return;
            if (IsTransient)
                ClearTransientRegion();
            // Restore the cumulative generation counter after the tool line is erased.
            _kind = _chars > 0 ? StatusKind.Generating : StatusKind.None;
            _toolLabel = null;
            _bash = null;
            _toolNoticeWritten = false;
            _regionRows = 1;
            _regionWidth = 0;
            _lastPaintAt = _clock();
        }
    }

    /// <summary>
    /// Starts a zero-character generation status at turn start, so a provider that has not yet
    /// streamed its first token still shows elapsed time. Returns whether a status was started.
    /// </summary>
    public bool BeginGeneration()
    {
        if (!EnableGenerationStatus)
            return false;
        lock (_gate)
        {
            if (PromptPaused || _kind != StatusKind.None)
                return false;
            _kind = StatusKind.Generating;
            _startedAt = _clock();
            _lastPaintAt = DateTimeOffset.MinValue;
            _lastSeconds = -1;
            _lastChars = -1;
            _paused = false;
            Paint(_startedAt, force: true);
            return true;
        }
    }

    /// <summary>
    /// Counts a generated text delta, even when its markdown is buffered. A zero-length call
    /// repaints an existing status after another output channel has cleared the line.
    /// </summary>
    public void NoteText(int chars)
    {
        if (!EnableGenerationStatus || chars < 0)
            return;

        lock (_gate)
        {
            if (PromptPaused)
            {
                // Count text that arrives while a prompt owns the screen, but never repaint it.
                _chars += chars;
                _paused = true;
                return;
            }
            if (_kind is StatusKind.Compacting or StatusKind.ToolCall)
                return; // Compaction and tool execution keep priority until their end callbacks.
            if (_kind == StatusKind.None)
                BeginGeneration();
            _chars += chars;
            _paused = false;
            Paint(_clock(), force: true);
        }
    }

    /// <summary>Repaints at most once per refresh interval, without a background timer.</summary>
    public void Tick()
    {
        lock (_gate)
        {
            if (_kind == StatusKind.None || _paused || PromptPaused)
                return;
            var now = _clock();
            if (_kind == StatusKind.ToolCall)
                _toolFrame++;
            Paint(now, force: false,
                intervalOverride: _kind == StatusKind.ToolCall ? SpinnerFrameInterval : null);
        }
    }

    /// <summary>
    /// Hides the transient line before a structured tool widget or final markdown block, while
    /// preserving the cumulative character count so subsequent text can recreate the status.
    /// </summary>
    public void Pause()
    {
        lock (_gate)
        {
            if (IsTransient)
                ClearTransientRegion();
            _paused = true;
            _lastPaintAt = _clock();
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
                // The prompt erased the live region. Recreate the colored two-row preview as soon
                // as "yes"/"all" is answered, without waiting for the next heartbeat.
                if (_kind == StatusKind.ToolCall && _bash is not null && IsTransient)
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
        // pause is only released by a subsequent explicit status update, not by a heartbeat.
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
            else
                PaintOneLine(now, seconds);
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
            _console.MarkupLine($"[dim]{Markup.Escape(StatusLabel(now, seconds))}[/]");
        }

        _lastPaintAt = now;
        _lastSeconds = seconds;
        _lastChars = _chars;
    }

    private void PaintOneLine(DateTimeOffset now, int seconds)
    {
        var label = StatusLabel(now, seconds);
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

    private string StatusLabel(DateTimeOffset now, int seconds) => _kind switch
    {
        StatusKind.Compacting => $"{CompactingLabel} {seconds.ToString(CultureInfo.InvariantCulture)}s",
        StatusKind.ToolCall => $"{SpinnerFrames[_toolFrame % SpinnerFrames.Length]} {_toolLabel}",
        _ => $"… generating {_chars:n0} chars · {seconds.ToString(CultureInfo.InvariantCulture)}s",
    };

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
        _toolNoticeWritten = false;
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
