using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace SharpCoder.Cli;

/// <summary>
/// CLI-only render summary published by <see cref="UserQuestionTools"/> so
/// <see cref="StructuredToolCallRenderer"/> can render compact question rows without modifying
/// core <see cref="ToolCallFacts"/> or parsing tool result JSON.
/// </summary>
internal sealed record UserQuestionRenderFacts(
    string Subject,
    string AnswerSummary,
    bool Cancelled);

/// <summary>
/// Weakly attaches CLI-only <see cref="UserQuestionRenderFacts"/> to a completed
/// <see cref="ToolCallUpdate"/> instance without retaining updates past rendering.
/// </summary>
internal static class UserQuestionRenderFactsStore
{
    private static readonly ConditionalWeakTable<ToolCallUpdate, UserQuestionRenderFacts> Store = new();

    public static void Attach(ToolCallUpdate update, UserQuestionRenderFacts facts) =>
        Store.AddOrUpdate(update, facts);

    public static bool TryGet(ToolCallUpdate update, out UserQuestionRenderFacts? facts) =>
        Store.TryGetValue(update, out facts);
}

/// <summary>
/// CLI-only render summary published by <see cref="AttachmentTools"/> so
/// <see cref="StructuredToolCallRenderer"/> can render compact <c>inspect_attachment</c> rows
/// without modifying core <see cref="ToolCallFacts"/>.
/// </summary>
internal sealed record AttachmentRenderFacts(
    string DisplayPath,
    string MediaType,
    long Bytes,
    bool Failed = false);

/// <summary>
/// Weakly attaches CLI-only <see cref="AttachmentRenderFacts"/> to a completed
/// <see cref="ToolCallUpdate"/> instance without retaining updates past rendering.
/// </summary>
internal static class AttachmentRenderFactsStore
{
    private static readonly ConditionalWeakTable<ToolCallUpdate, AttachmentRenderFacts> Store = new();

    public static void Attach(ToolCallUpdate update, AttachmentRenderFacts facts) =>
        Store.AddOrUpdate(update, facts);

    public static bool TryGet(ToolCallUpdate update, out AttachmentRenderFacts? facts) =>
        Store.TryGetValue(update, out facts);
}

/// <summary>
/// CLI-only numeric metrics published by <see cref="SessionArtifactTools"/> during a turn so
/// <see cref="StructuredToolCallRenderer"/> can render compact artifact/history lines without
/// adding CLI-specific fields to <see cref="ToolCallFacts"/> or parsing tool output text.
/// </summary>
internal sealed record SessionArtifactRenderFacts(
    int? StartLine = null,
    int? EndLine = null,
    int? CharactersRead = null,
    int? CharactersWritten = null,
    int? OccurrencesReplaced = null,
    int? CharactersRemoved = null,
    int? CharactersAdded = null,
    int? ItemCount = null)
{
    public ToolCallFacts ToToolCallFacts() => new()
    {
        StartLine = StartLine,
        EndLine = EndLine,
        CharactersRead = CharactersRead,
        CharactersWritten = CharactersWritten,
        OccurrencesReplaced = OccurrencesReplaced,
        CharactersRemoved = CharactersRemoved,
        CharactersAdded = CharactersAdded ?? CharactersWritten,
        MatchCount = ItemCount,
    };
}

/// <summary>
/// Mutable per-turn correlation holder mapping an active tool call to the
/// <see cref="SessionArtifactRenderFacts"/> published during its execution.
/// </summary>
internal sealed class SessionArtifactFactsChannel
{
    private readonly ConcurrentDictionary<string, SessionArtifactRenderFacts> _pending =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, UserQuestionRenderFacts> _questionPending =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AttachmentRenderFacts> _attachmentPending =
        new(StringComparer.Ordinal);
    private long _syntheticSequence;
    private string? _currentKey;
    private int _batchImageCount;

    public void ResetBatchAttachmentCount() => Interlocked.Exchange(ref _batchImageCount, 0);

    public bool TryReserveBatchImageSlot(int maxPromptImages)
    {
        if (maxPromptImages <= 0)
            return true;

        while (true)
        {
            var current = Volatile.Read(ref _batchImageCount);
            if (current >= maxPromptImages)
                return false;
            if (Interlocked.CompareExchange(ref _batchImageCount, current + 1, current) == current)
                return true;
        }
    }

    public void ReleaseBatchImageSlot()
    {
        while (true)
        {
            var current = Volatile.Read(ref _batchImageCount);
            if (current <= 0)
                return;
            if (Interlocked.CompareExchange(ref _batchImageCount, current - 1, current) == current)
                return;
        }
    }

    public void BeginToolCall(ToolCallUpdate? detail)
    {
        if (detail is null)
            return;

        var key = !string.IsNullOrEmpty(detail.CallId)
            ? detail.CallId
            : $"__synthetic_{Interlocked.Increment(ref _syntheticSequence)}";
        Volatile.Write(ref _currentKey, key);
        _pending.TryRemove(key, out _);
        _questionPending.TryRemove(key, out _);
        _attachmentPending.TryRemove(key, out _);
    }

    public void Publish(SessionArtifactRenderFacts facts)
    {
        var key = Volatile.Read(ref _currentKey);
        if (key is null)
            return;
        _pending[key] = facts;
    }

    public void PublishQuestion(UserQuestionRenderFacts facts)
    {
        var key = Volatile.Read(ref _currentKey);
        if (key is null)
            return;
        _questionPending[key] = facts;
    }

    public void PublishAttachment(AttachmentRenderFacts facts)
    {
        var key = Volatile.Read(ref _currentKey);
        if (key is null)
            return;
        _attachmentPending[key] = facts;
    }

    public void CompleteToolCall(ToolCallUpdate? detail)
    {
        var current = Interlocked.Exchange(ref _currentKey, null);
        if (detail is null)
            return;

        var lookupKey = !string.IsNullOrEmpty(detail.CallId) ? detail.CallId : current;
        if (lookupKey is null)
            return;

        if (_questionPending.TryRemove(lookupKey, out var questionFacts))
            UserQuestionRenderFactsStore.Attach(detail, questionFacts);

        if (_attachmentPending.TryRemove(lookupKey, out var attachmentFacts))
            AttachmentRenderFactsStore.Attach(detail, attachmentFacts);

        if (!_pending.TryRemove(lookupKey, out var facts))
            return;

        if (!detail.IsError && detail.Facts is null)
            detail.Facts = facts.ToToolCallFacts();
    }
}

/// <summary>
/// Async-local turn scope allowing <see cref="SessionArtifactTools"/> to publish structured render
/// metrics to <see cref="SessionArtifactFactsStream"/> without modifying <c>SharpCoder</c>.
/// </summary>
internal static class SessionArtifactFactsContext
{
    private static readonly AsyncLocal<SessionArtifactFactsChannel?> Current = new();

    internal static SessionArtifactFactsChannel? Active => Current.Value;

    internal static SessionArtifactFactsChannel? BeginTurn(out SessionArtifactFactsChannel channel)
    {
        var previous = Current.Value;
        channel = new SessionArtifactFactsChannel();
        Current.Value = channel;
        return previous;
    }

    internal static SessionArtifactFactsChannel? EnterTurn(SessionArtifactFactsChannel channel)
    {
        var previous = Current.Value;
        Current.Value = channel;
        return previous;
    }

    internal static void ExitTurn(SessionArtifactFactsChannel? previous)
    {
        Current.Value = previous;
    }

    internal static void EndTurn(SessionArtifactFactsChannel? previous)
    {
        Current.Value = previous;
    }

    internal static void Publish(SessionArtifactRenderFacts facts)
    {
        Current.Value?.Publish(facts);
    }

    internal static void PublishQuestion(UserQuestionRenderFacts facts)
    {
        Current.Value?.PublishQuestion(facts);
    }

    internal static void PublishAttachment(AttachmentRenderFacts facts)
    {
        Current.Value?.PublishAttachment(facts);
    }
}
