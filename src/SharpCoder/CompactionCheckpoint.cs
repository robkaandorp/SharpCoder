using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace SharpCoder;

/// <summary>Which side of a compaction operation a <see cref="CompactionCheckpoint"/> describes.</summary>
public enum CompactionCheckpointPhase
{
    /// <summary>Fired before the summarization call (or before elision-only compaction is applied).</summary>
    Before,

    /// <summary>
    /// Fired after compaction succeeded — or after it failed/was cancelled, in which case
    /// <see cref="CompactionCheckpoint.Result"/> is <see langword="null"/> and
    /// <see cref="CompactionCheckpoint.Error"/> is set.
    /// </summary>
    After,
}

/// <summary>Why a compaction was attempted.</summary>
public enum CompactionCheckpointReason
{
    /// <summary>The automatic token threshold was reached before or between turns.</summary>
    Threshold,

    /// <summary>Compaction inside a streaming tool loop, where the live message list is authoritative.</summary>
    MidLoop,

    /// <summary>Context-overflow recovery (<c>ForceCompactAsync</c> from the agent's retry path).</summary>
    Overflow,

    /// <summary>A host explicitly requested compaction.</summary>
    Manual,

    /// <summary>Tool-result/attachment elision alone produced enough headroom; no summary call was needed.</summary>
    Elision,
}

/// <summary>
/// An immutable snapshot delivered to <see cref="AgentOptions.OnCompactionCheckpointAsync"/>.
/// <para>
/// <see cref="Messages"/> is a deep copy of the authoritative history with any leading system
/// prompt stripped, matching <see cref="AgentSession.MessageHistory"/> semantics. On the live-list
/// (mid-loop) path this includes messages that have not yet been written back to the session.
/// <see cref="SessionSnapshot"/> is a detached <see cref="AgentSession"/> carrying the same history
/// plus the cumulative counters, usage summary and timestamps, so a host can persist a directly
/// loadable pre- or post-compaction state.
/// </para>
/// <para>
/// An <see cref="CompactionCheckpointPhase.After"/> checkpoint with a non-null <see cref="Result"/>
/// means the compaction succeeded; a null result marks an aborted/failed/cancelled attempt.
/// </para>
/// </summary>
public sealed class CompactionCheckpoint
{
    /// <summary>Whether this is the pre- or post-compaction snapshot.</summary>
    public required CompactionCheckpointPhase Phase { get; init; }

    /// <summary>Why the compaction was attempted.</summary>
    public required CompactionCheckpointReason Reason { get; init; }

    /// <summary>Immutable identity of the session being compacted; empty when there is no session.</summary>
    public required string SessionId { get; init; }

    /// <summary>UTC time the snapshot was taken.</summary>
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Deep copy of the authoritative, system-prompt-free message history.</summary>
    public required IReadOnlyList<ChatMessage> Messages { get; init; }

    /// <summary>Detached session state (identity, counters, usage, timestamps and <see cref="Messages"/>).</summary>
    public required AgentSession SessionSnapshot { get; init; }

    /// <summary>Compaction statistics. Null for <c>Before</c> and for an aborted <c>After</c>.</summary>
    public CompactionResult? Result { get; init; }

    /// <summary>Bounded diagnostic for a failed or cancelled compaction.</summary>
    public string? Error { get; init; }

    /// <summary>True only for a successful <c>After</c> checkpoint.</summary>
    public bool Succeeded => Phase == CompactionCheckpointPhase.After && Result is not null;

    /// <summary>True for an <c>After</c> checkpoint that reports a failed/cancelled compaction.</summary>
    public bool Aborted => Phase == CompactionCheckpointPhase.After && Result is null;
}

/// <summary>
/// Internal helper that deep-copies chat histories and builds detached session snapshots using
/// <see cref="AIJsonUtilities.DefaultOptions"/> (which carries the <c>ChatMessage</c>/<c>AIContent</c>
/// converters). Used exclusively for compaction checkpoints.
/// </summary>
internal static class CompactionSnapshot
{
    private static readonly JsonSerializerOptions Options = new(AIJsonUtilities.DefaultOptions)
    {
        WriteIndented = true,
    };

    /// <summary>
    /// Strips leading system messages so the result matches <c>AgentSession.MessageHistory</c>.
    /// </summary>
    public static IList<ChatMessage> StripSystemPrefix(IList<ChatMessage> messages)
    {
        var index = 0;
        while (index < messages.Count && messages[index].Role == ChatRole.System)
            index++;
        return messages.Skip(index).ToList();
    }

    /// <summary>Deep-copies a message list through the AI JSON converters.</summary>
    public static IList<ChatMessage> DeepCopy(IList<ChatMessage> messages)
    {
        if (messages.Count == 0)
            return new List<ChatMessage>();

        var json = JsonSerializer.Serialize(messages, Options);
        return JsonSerializer.Deserialize<IList<ChatMessage>>(json, Options)
            ?? new List<ChatMessage>();
    }

    /// <summary>
    /// Builds a detached <see cref="AgentSession"/> whose <c>MessageHistory</c> is a deep copy of
    /// <paramref name="authoritativeMessages"/> (system prompt stripped) and whose counters, usage
    /// and timestamps come from <paramref name="source"/>.
    /// </summary>
    public static AgentSession Create(AgentSession? source, IList<ChatMessage> authoritativeMessages)
    {
        var copy = DeepCopy(StripSystemPrefix(authoritativeMessages));
        return new AgentSession
        {
            SessionId = source?.SessionId ?? string.Empty,
            MessageHistory = copy,
            TotalToolCalls = source?.TotalToolCalls ?? 0,
            InputTokensUsed = source?.InputTokensUsed ?? 0,
            OutputTokensUsed = source?.OutputTokensUsed ?? 0,
            Usage = source?.Usage.Snapshot() ?? new UsageSummary(),
            CreatedAt = source?.CreatedAt ?? DateTimeOffset.UtcNow,
            LastActivityAt = source?.LastActivityAt ?? DateTimeOffset.UtcNow,
            LastTurnStartedAt = source?.LastTurnStartedAt,
            LastKnownContextTokens = source?.LastKnownContextTokens ?? 0,
            LastKnownContextMessageCount = source?.LastKnownContextMessageCount ?? 0,
        };
    }
}
