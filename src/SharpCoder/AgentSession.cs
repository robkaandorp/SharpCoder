using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace SharpCoder;

/// <summary>
/// Represents a persistent, resumable conversation session with accumulated context.
/// Sessions can be saved to and loaded from disk for crash recovery.
/// </summary>
public sealed class AgentSession
{
    /// <summary>Unique identifier for this session.</summary>
    public string SessionId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Full conversation history (excludes system prompt — that's rebuilt each call).
    /// Contains User, Assistant, Tool messages from all turns.
    /// </summary>
    public IList<ChatMessage> MessageHistory { get; set; } = new List<ChatMessage>();

    /// <summary>Total tool calls across all turns in this session.</summary>
    public int TotalToolCalls { get; set; }

    /// <summary>
    /// Cumulative input tokens used across all turns.
    /// Increases by the input tokens of every recorded model call (including calls that reported no
    /// usage, which contribute zero), so it is the sum over calls — never the last round's value.
    /// </summary>
    public long InputTokensUsed { get; set; }

    /// <summary>
    /// Cumulative output tokens used across all turns.
    /// Increases by the output tokens of every recorded model call (including calls that reported no
    /// usage, which contribute zero), so it is the sum over calls — never the last round's value.
    /// </summary>
    public long OutputTokensUsed { get; set; }

    /// <summary>
    /// The synchronisation root guarding this session's cumulative usage state — the
    /// <see cref="InputTokensUsed"/> / <see cref="OutputTokensUsed"/> counters and the
    /// <see cref="Usage"/> summary. <see cref="UsageRecorder.Record"/> holds it while it applies a
    /// recorded call, because a sub-agent forwards its model calls to the recorder of the execution
    /// that started it from the sub-agent's OWN thread, so one session can be updated from two
    /// threads at once.
    /// </summary>
    internal object UsageSyncRoot { get; } = new object();

    /// <summary>
    /// Cumulative per-call usage of this session, grouped by source and model, over every recorded
    /// model call. Updated as each call ends, so a host polling the session mid-run sees current
    /// totals. Persisted by <see cref="SaveAsync"/> and restored by <see cref="LoadAsync"/>; session
    /// files written before this property existed load with an empty summary; <see cref="Fork"/>
    /// resets it, like the token counters.
    /// </summary>
    public UsageSummary Usage { get; set; } = new UsageSummary();

    /// <summary>When this session was created.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When the last message was sent/received.</summary>
    public DateTimeOffset LastActivityAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// UTC timestamp when the most recent completed (including <c>MaxStepsReached</c>) turn started,
    /// or <c>null</c> when no turn has completed under runtime-context tracking yet (for example a
    /// new, cleared, or pre-feature legacy session). Used to compute the <c>since last turn</c>
    /// elapsed gap on the next turn.
    /// </summary>
    public DateTimeOffset? LastTurnStartedAt { get; set; }

    private long _lastKnownContextTokens;

    /// <summary>
    /// Exact input token count from the most recent API response that reported a positive input
    /// token count (responses with missing or zero usage preserve the last positive value).
    /// Represents the actual context size the model processed, including system prompt,
    /// message history, tool definitions, and all overhead. Zero until a positive count is reported
    /// or after compaction/history clear.
    /// </summary>
    public long LastKnownContextTokens
    {
        get => _lastKnownContextTokens;
        set
        {
            _lastKnownContextTokens = value;
            if (value <= 0)
                LastKnownContextMessageCount = 0;
        }
    }

    /// <summary>
    /// Non-system message count covered by <see cref="LastKnownContextTokens"/> at the moment it was
    /// recorded, or <c>0</c> when unknown (e.g. loaded from disk or set manually by a host). Used by
    /// runtime-context pressure estimates so intermediate rounds with missing/zero usage do not hide
    /// newly appended tool results.
    /// </summary>
    internal int LastKnownContextMessageCount { get; set; }

    /// <summary>
    /// Flat per-image token estimate added to the text-based estimate.
    /// Heuristic: images consume roughly 1500 tokens regardless of size.
    /// </summary>
    internal const long ImageTokenEstimate = 1500;

    /// <summary>
    /// Estimated token count of the current message history.
    /// Uses a rough heuristic (~4 chars per token, plus a flat allowance per image attachment and
    /// a byte-scaled allowance with floor <see cref="ImageTokenEstimate"/> per PDF attachment);
    /// includes reasoning content.
    /// </summary>
    public long EstimatedContextTokens => UsageEstimator.EstimateMessagesTokens(MessageHistory); // ~4 chars per token heuristic

    /// <summary>Save session state to a JSON file.</summary>
    /// <param name="filePath">Destination JSON file path; missing parent directories are created.</param>
    /// <param name="ct">Cancels the asynchronous file write.</param>
    /// <exception cref="OperationCanceledException">Propagated through the returned task when <paramref name="ct"/> is cancelled during the write.</exception>
    public async Task SaveAsync(string filePath, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(filePath);
        // A bare filename (no directory component) yields "" — creating that throws.
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var data = new SessionData
        {
            SessionId = SessionId,
            TotalToolCalls = TotalToolCalls,
            InputTokensUsed = InputTokensUsed,
            OutputTokensUsed = OutputTokensUsed,
            CreatedAt = CreatedAt,
            LastActivityAt = LastActivityAt,
            LastTurnStartedAt = LastTurnStartedAt,
            Messages = MessageHistory,
            LastKnownContextTokens = LastKnownContextTokens,
            Usage = Usage.Snapshot()
        };

        var json = JsonSerializer.Serialize(data, SerializerOptions);
        await File.WriteAllTextAsync(filePath, json, ct);
    }

    /// <summary>Load session state from a JSON file.</summary>
    /// <param name="filePath">Path of the JSON session file to load.</param>
    /// <param name="ct">Cancels the asynchronous file read.</param>
    /// <returns>The session restored from the file.</returns>
    /// <exception cref="FileNotFoundException">Propagated through the returned task when the file does not exist.</exception>
    /// <exception cref="InvalidOperationException">Propagated through the returned task when deserialization produces no session data.</exception>
    /// <exception cref="OperationCanceledException">Propagated through the returned task when <paramref name="ct"/> is cancelled during the read.</exception>
    public static async Task<AgentSession> LoadAsync(string filePath, CancellationToken ct = default)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"Session file not found: {filePath}", filePath);

        var json = await File.ReadAllTextAsync(filePath, ct);
        var data = JsonSerializer.Deserialize<SessionData>(json, SerializerOptions)
            ?? throw new InvalidOperationException("Failed to deserialize session data.");

        return new AgentSession
        {
            SessionId = data.SessionId ?? Guid.NewGuid().ToString("N"),
            MessageHistory = data.Messages ?? new List<ChatMessage>(),
            TotalToolCalls = data.TotalToolCalls,
            InputTokensUsed = data.InputTokensUsed,
            OutputTokensUsed = data.OutputTokensUsed,
            CreatedAt = data.CreatedAt,
            LastActivityAt = data.LastActivityAt,
            LastTurnStartedAt = data.LastTurnStartedAt,
            LastKnownContextTokens = data.LastKnownContextTokens,
            // Session files written before Usage existed have no such field: they load with an
            // empty summary (their stored token counters are preserved above).
            Usage = data.Usage is null ? new UsageSummary() : new UsageSummary(data.Usage.Entries)
        };
    }

    /// <summary>Create a new empty session.</summary>
    /// <param name="sessionId">Optional session identifier; null generates a new GUID in compact form.</param>
    /// <returns>A new empty session with the specified or generated identifier.</returns>
    public static AgentSession Create(string? sessionId = null)
    {
        return new AgentSession
        {
            SessionId = sessionId ?? Guid.NewGuid().ToString("N")
        };
    }

    /// <summary>
    /// Creates a deep copy of this session with a new session ID, zeroed token counters,
    /// a reset <see cref="Usage"/> summary, and fresh timestamps. The message history is
    /// deep-copied via JSON serialization so mutations to either session's history do not affect
    /// the other. <c>LastKnownContextTokens</c> is copied from the original.
    /// </summary>
    /// <param name="sessionId">Optional custom session ID for the forked session. If null, a new GUID is generated.</param>
    /// <returns>A new <see cref="AgentSession"/> branched from the current state.</returns>
    public AgentSession Fork(string? sessionId = null)
    {
        // Deep-copy MessageHistory via JSON round-trip using the same options that handle
        // ChatMessage / AIContent polymorphism (TextContent, FunctionCallContent, etc.).
        var json = JsonSerializer.Serialize(MessageHistory, SerializerOptions);
        var clonedHistory = JsonSerializer.Deserialize<IList<ChatMessage>>(json, SerializerOptions)
            ?? new List<ChatMessage>();

        var now = DateTimeOffset.UtcNow;
        return new AgentSession
        {
            SessionId = sessionId ?? Guid.NewGuid().ToString("N"),
            MessageHistory = clonedHistory,
            TotalToolCalls = 0,
            InputTokensUsed = 0,
            OutputTokensUsed = 0,
            Usage = new UsageSummary(),
            LastKnownContextTokens = LastKnownContextTokens,
            LastKnownContextMessageCount = LastKnownContextMessageCount,
            CreatedAt = now,
            LastActivityAt = now,
            LastTurnStartedAt = clonedHistory.Count > 0 ? LastTurnStartedAt : null
        };
    }

    /// <summary>Reset conversation history while preserving identity and counters.</summary>
    public void ClearHistory()
    {
        MessageHistory.Clear();
        LastKnownContextTokens = 0;
        LastKnownContextMessageCount = 0;
        LastTurnStartedAt = null;
    }

    // Use AIJsonUtilities.DefaultOptions which has built-in converters for
    // ChatMessage, AIContent polymorphism (TextContent, FunctionCallContent, etc.)
    private static readonly JsonSerializerOptions SerializerOptions = new(AIJsonUtilities.DefaultOptions)
    {
        WriteIndented = true
    };

    /// <summary>Internal DTO for JSON serialization.</summary>
    private sealed class SessionData
    {
        public string? SessionId { get; set; }
        public IList<ChatMessage>? Messages { get; set; }
        public int TotalToolCalls { get; set; }
        public long InputTokensUsed { get; set; }
        public long OutputTokensUsed { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset LastActivityAt { get; set; }
        public DateTimeOffset? LastTurnStartedAt { get; set; }
        public long LastKnownContextTokens { get; set; }

        /// <summary>
        /// Cumulative per-call usage. Absent (<c>null</c>) in session files written before the
        /// field existed; such files load with an empty summary.
        /// </summary>
        public UsageSummary? Usage { get; set; }
    }
}
