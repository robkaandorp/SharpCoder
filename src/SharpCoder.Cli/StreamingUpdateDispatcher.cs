using System;
using SharpCoder;

namespace SharpCoder.Cli;

/// <summary>
/// Pure-ish, synchronous dispatcher for one streaming turn. It owns the small amount of
/// per-turn state that decides which renderer handles an update, while the composition root
/// (<see cref="ConsoleUi.RenderStreamAsync"/>) owns iteration, the heartbeat port, and cursor
/// visibility. No timers, threads, or wall-clock waits live here; the clock is injected.
/// </summary>
internal sealed class StreamingUpdateDispatcher
{
    private readonly StreamingMarkdownWriter _writer;
    private readonly StructuredToolCallRenderer _toolRenderer;
    private readonly TurnStatusIndicator _status;
    private readonly object _outputGate;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Action _heartbeatTick;

    private bool _structuredSeen;
    private bool _expectingLegacyResultLine;

    public StreamingUpdateDispatcher(
        StreamingMarkdownWriter writer,
        StructuredToolCallRenderer toolRenderer,
        TurnStatusIndicator status,
        object outputGate,
        Func<DateTimeOffset> clock,
        Action heartbeatTick)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _toolRenderer = toolRenderer ?? throw new ArgumentNullException(nameof(toolRenderer));
        _status = status ?? throw new ArgumentNullException(nameof(status));
        _outputGate = outputGate ?? throw new ArgumentNullException(nameof(outputGate));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _heartbeatTick = heartbeatTick ?? throw new ArgumentNullException(nameof(heartbeatTick));
    }

    /// <summary>True once any non-suppressed text delta has been handed to the markdown writer.</summary>
    public bool ReceivedText { get; private set; }

    /// <summary>The final result, if the stream emitted a <c>Completed</c> update.</summary>
    public AgentResult? Result { get; private set; }

    /// <summary>Handles one streaming update in the order the agent produced it.</summary>
    public void Handle(StreamingUpdate update)
    {
        if (update is null) throw new ArgumentNullException(nameof(update));

        // Provider waits, compaction, and tool execution can all happen between stream
        // updates. Start a fresh idle period for the next wait; each event-specific case
        // below clears an active spinner before rendering its own output.
        NoteWaiting(_clock());
        switch (update.Kind)
        {
            case StreamingUpdateKind.TextDelta when update.Text is { Length: > 0 } text:
                HandleText(text);
                break;
            case StreamingUpdateKind.ToolCallStarted when update.ToolCall is { } started:
                _structuredSeen = true;
                PauseStatus();
                // The markdown writer buffers prose until a complete block. Flush it here so
                // the tool line appears after the reasoning that preceded the call, not before.
                _writer.FlushPending();
                _toolRenderer.Started(started);
                break;
            case StreamingUpdateKind.ToolCallCompleted when update.ToolCall is { } finished:
                _structuredSeen = true;
                _heartbeatTick();
                PauseStatus();
                _writer.FlushPending();
                _toolRenderer.Finished(finished);
                // After the completed tool widget, the agent sends results back to the
                // provider without emitting stream updates. Start the next idle wait now.
                NoteWaiting(_clock());
                break;
            case StreamingUpdateKind.RoundProgress when update.Progress is { } progress:
                _structuredSeen = true;
                _heartbeatTick();
                PauseStatus();
                _writer.FlushPending();
                _toolRenderer.Progress(progress);
                NoteWaiting(_clock());
                break;
            case StreamingUpdateKind.Completed:
                Result = update.Result;
                PauseStatus();
                break;
            default:
                PauseStatus();
                break;
        }
    }

    private void HandleText(string text)
    {
        // Count every generated delta, including legacy narration that is dropped
        // below. This is a generation counter, not a rendered-character counter.
        // Raw mode suppresses both transient and recorded status through the
        // indicator's dynamic gates, so stdout remains plain model text.
        _status.NoteText(text.Length);
        // Once structured tool updates are in play, drop the legacy markdown
        // narration for those calls so they are not rendered twice. Other hosts
        // still receive the original text deltas unchanged.
        if (_structuredSeen && IsLegacyToolCallLine(text))
        {
            _expectingLegacyResultLine = true;
            _heartbeatTick();
            return;
        }
        if (_structuredSeen && _expectingLegacyResultLine && IsLegacyToolResultLine(text))
        {
            _expectingLegacyResultLine = false;
            _heartbeatTick();
            return;
        }
        _expectingLegacyResultLine = false;
        ReceivedText = true;
        _writer.Append(text);
        // A buffering markdown writer may emit no widget for this delta. Retire
        // any pause it caused, preserving the idle timer started by NoteText.
        NoteWaiting();
    }

    private void NoteWaiting(DateTimeOffset? now = null)
    {
        lock (_outputGate)
            _status.NoteWaiting(now);
    }

    private void PauseStatus(bool restartIdle = false)
    {
        lock (_outputGate)
            _status.Pause(restartIdle);
    }

    /// <summary>
    /// Recognizes the two whole-delta markdown narration lines <c>CodingAgent</c> emits for a tool
    /// call. Only used to suppress them when their structured equivalents have been rendered.
    /// </summary>
    private static bool IsLegacyToolCallLine(string text) =>
        text.StartsWith("\n\n`🔧 ", StringComparison.Ordinal) && text.EndsWith("`\n", StringComparison.Ordinal);

    private static bool IsLegacyToolResultLine(string text) =>
        text.StartsWith("> ", StringComparison.Ordinal) && text.EndsWith('\n');
}
