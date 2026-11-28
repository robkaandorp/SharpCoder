using System;
using System.Globalization;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// A small, thread-safe, one-line status channel for a single streaming turn.
///
/// In an interactive terminal it paints a transient line with <c>\r</c> and clears it before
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

    /// <summary>Whether transient cursor painting is allowed in production.</summary>
    public bool InteractiveOnly { get; init; } = true;

    /// <summary>Overrides terminal detection for deterministic tests.</summary>
    public bool? InteractiveOverride { get; init; }

    /// <summary>
    /// Writes the bounded, plain-text compaction start notice; the host decides whether it
    /// belongs on its injected console or on stderr in redirected/raw mode.
    /// </summary>
    public Action? WriteStartNotice { get; init; }

    /// <summary>Optional dynamic gate for transient output, e.g. disabled in raw markdown mode.</summary>
    public Func<bool>? TransientAllowed { get; init; }

    /// <summary>Optional dynamic gate for recorded generation and compaction progress.</summary>
    public Func<bool>? RecordedStatusAllowed { get; init; }

    /// <summary>True when this indicator paints and erases a transient terminal line.</summary>
    public bool IsTransient =>
        InteractiveOnly && IsInteractive && (TransientAllowed?.Invoke() ?? true);

    /// <summary>Effective interactive-terminal detection.</summary>
    public bool IsInteractive =>
        InteractiveOverride ??
        (_console.Profile.Capabilities.Interactive && !Console.IsOutputRedirected);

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
                ClearTransientLine();
            Reset();
        }
    }

    /// <summary>
    /// Counts a generated text delta, even when its markdown is buffered. A zero-length call
    /// repaints an existing status after another output channel has cleared the line.
    /// </summary>
    public void NoteText(int chars)
    {
        if (chars < 0)
            return;

        lock (_gate)
        {
            if (_kind == StatusKind.Compacting)
                return; // Compaction keeps priority until its completion callback arrives.
            if (_kind == StatusKind.None && chars == 0)
                return; // Nothing to recreate after another output channel cleared the line.

            var now = _clock();
            if (_kind == StatusKind.Generating)
            {
                _chars += chars;
            }
            else
            {
                _kind = StatusKind.Generating;
                _startedAt = now;
                _lastPaintAt = DateTimeOffset.MinValue;
                _lastChars = -1;
                _chars += chars;
            }
            _paused = false;
            Paint(now, force: true);
        }
    }

    /// <summary>Repaints at most once per refresh interval, without a background timer.</summary>
    public void Tick()
    {
        lock (_gate)
        {
            if (_kind == StatusKind.None || _paused)
                return;
            Paint(_clock(), force: false);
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
                ClearTransientLine();
            _paused = true;
            _lastPaintAt = _clock();
        }
    }

    /// <summary>Erases any transient line and resets all per-turn state.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            if (IsTransient)
                ClearTransientLine();
            Reset();
        }
    }

    private void Paint(DateTimeOffset now, bool force)
    {
        var elapsed = now - _startedAt;
        if (elapsed < TimeSpan.Zero)
            elapsed = TimeSpan.Zero;
        var seconds = (int)elapsed.TotalSeconds;

        // Repaint only when a visible value changed and the refresh interval has elapsed.
        if (!force && (now - _lastPaintAt < _refreshInterval ||
                      (seconds == _lastSeconds && _chars == _lastChars)))
            return;

        var label = _kind == StatusKind.Compacting
            ? $"{CompactingLabel} {seconds.ToString(CultureInfo.InvariantCulture)}s"
            : $"… generating {_chars:n0} chars · {seconds.ToString(CultureInfo.InvariantCulture)}s";

        if (IsTransient)
        {
            var clear = _lastLength > label.Length
                ? new string(' ', _lastLength - label.Length)
                : string.Empty;
            // label contains only fixed text and invariant numbers — no markup injection surface.
            TerminalStatusWriter.WriteFrame(_console, $"{label}{clear}\r");
            _linePainted = true;
            _lastLength = Math.Max(_lastLength, label.Length);
        }
        else if (EnableGenerationStatus && (RecordedStatusAllowed?.Invoke() ?? true))
        {
            _console.MarkupLine($"[dim]{Markup.Escape(label)}[/]");
        }

        _lastPaintAt = now;
        _lastSeconds = seconds;
        _lastChars = _chars;
    }

    private void ClearTransientLine()
    {
        if (!_linePainted)
            return;

        TerminalStatusWriter.ClearLine(_console, _lastLength);
        _linePainted = false;
        _lastLength = 0;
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
        if (!_linePainted)
            _lastLength = 0;
    }

    private enum StatusKind
    {
        None,
        Generating,
        Compacting,
    }
}
