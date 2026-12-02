using System.Collections.Concurrent;

namespace SharpCoder.Cli;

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
    private long _syntheticSequence;
    private string? _currentKey;

    public void BeginToolCall(ToolCallUpdate? detail)
    {
        if (detail is null)
            return;

        var key = !string.IsNullOrEmpty(detail.CallId)
            ? detail.CallId
            : $"__synthetic_{Interlocked.Increment(ref _syntheticSequence)}";
        Volatile.Write(ref _currentKey, key);
        _pending.TryRemove(key, out _);
    }

    public void Publish(SessionArtifactRenderFacts facts)
    {
        var key = Volatile.Read(ref _currentKey);
        if (key is null)
            return;
        _pending[key] = facts;
    }

    public void CompleteToolCall(ToolCallUpdate? detail)
    {
        var current = Interlocked.Exchange(ref _currentKey, null);
        if (detail is null)
            return;

        var lookupKey = !string.IsNullOrEmpty(detail.CallId) ? detail.CallId : current;
        if (lookupKey is null)
            return;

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
}
