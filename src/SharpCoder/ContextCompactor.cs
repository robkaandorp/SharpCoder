using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace SharpCoder;

/// <summary>
/// Compacts conversation history when context approaches token limits.
/// <para>
/// When attached to an agent loop with no dedicated compaction model (the default), the session
/// is replayed verbatim as the provider's cached prompt prefix and the model's summary replaces the
/// whole history (preserving only an explicitly protected active user turn during mid-loop
/// compaction). When a dedicated compaction client is used — or when a host constructs this
/// compactor directly — the bounded path summarizes old messages into a flattened prompt and
/// preserves the system prompt and recent messages instead.
/// </para>
/// </summary>
public sealed class ContextCompactor
{
    private readonly IChatClient _client;
    private readonly ILogger _logger;

    /// <summary>
    /// True when this compactor uses the same client as the agent loop, so its requests can reuse
    /// the provider's cached prompt prefix. Set by <see cref="CodingAgent"/> only when no dedicated
    /// <see cref="AgentOptions.CompactionClient"/> was configured — in that case cache-friendly
    /// compaction is the ONLY mode, not an option.
    /// </summary>
    private readonly bool _sharesClientWithAgent;

    /// <summary>Prefix identifying an assistant message that replaces compacted history.</summary>
    private const string SummaryHeaderPrefix = "[CONTEXT SUMMARY";

    /// <summary>Instruction appended after the replayed history on the cache-friendly path.</summary>
    private const string CacheFriendlyInstruction =
        "Replace the conversation above with a compact summary of it. " +
        "Preserve key decisions and their rationale, important findings, the current state and progress, " +
        "unresolved issues and pending work, and any file paths or code changes mentioned. " +
        "Ignore tool call mechanics (names, arguments, raw results) except where the outcome matters. " +
        "Omit bracketed runtime status footers from the summary. " +
        "Reply with the summary only — no preamble, no headings, no meta-commentary.";

    /// <summary>Creates a compactor that uses the specified chat client for summaries.</summary>
    /// <param name="client">The chat client used to generate summaries.</param>
    /// <param name="logger">Optional logger for compaction diagnostics; when <see langword="null"/>, logging is disabled.</param>
    public ContextCompactor(IChatClient client, ILogger? logger = null)
        : this(client, logger, sharesClientWithAgent: false)
    {
    }

    /// <summary>
    /// Creates a compactor that uses the specified chat client for summaries and records whether
    /// that client is shared with the agent loop. A shared client always uses cache-friendly
    /// auto-compaction; a dedicated or host-supplied client uses the bounded summarization path.
    /// </summary>
    /// <param name="client">The chat client used to generate summaries.</param>
    /// <param name="logger">Optional logger for compaction diagnostics.</param>
    /// <param name="sharesClientWithAgent">
    /// True when <paramref name="client"/> is the main agent client, i.e. no dedicated compaction
    /// client was configured. Direct/host-initiated constructions leave this <c>false</c>.
    /// </param>
    internal ContextCompactor(IChatClient client, ILogger? logger, bool sharesClientWithAgent)
    {
        _client = client;
        _logger = logger ?? NullLogger.Instance;
        _sharesClientWithAgent = sharesClientWithAgent;
    }

    /// <summary>
    /// Routes a compaction operation's summary calls through the single shared recording mechanism:
    /// every call the compaction model answers — or fails — is recorded exactly once with
    /// <see cref="UsageSource.Compaction"/> and the compaction client's model.
    /// </summary>
    /// <param name="recorder">
    /// The execution-local recorder of the <see cref="CodingAgent"/> execution that triggered this
    /// compaction, when there is one, so the compaction shows up in that execution's
    /// <see cref="AgentResult.TokenUsage"/>. <c>null</c> (host-initiated or direct compaction) makes
    /// the compactor report through its own recorder instead. A recorder supplied by the caller
    /// already carries that execution's session, so it decides where the calls are recorded; the
    /// <paramref name="session"/> parameter only matters for the compactor's own fallback recorder.
    /// </param>
    /// <param name="session">The session being compacted, so its cumulative usage is updated per call; may be <c>null</c>.</param>
    /// <param name="options">Agent options supplying the host's <see cref="AgentOptions.OnUsage"/> callback.</param>
    /// <returns>The recorder that receives this operation's compaction calls.</returns>
    private UsageRecorder ResolveRecorder(UsageRecorder? recorder, AgentSession? session, AgentOptions options)
        => recorder ?? new UsageRecorder(options, session, _logger);

    /// <summary>
    /// Wraps the compaction client in the shared recording wrapper, so every summary call of one
    /// compaction operation is recorded at call end — completion, failure, or no usage reported at
    /// all (which still counts as a call with zero tokens).
    /// </summary>
    /// <param name="recorder">The recorder that receives the compaction calls.</param>
    private IChatClient CreateRecordingClient(UsageRecorder recorder)
        => new UsageRecordingChatClient(_client, recorder, UsageSource.Compaction);

    /// <summary>
    /// Delivers one <see cref="CompactionCheckpoint"/> to the host's additive async hook. A hook
    /// failure is logged and never fails the agent turn; abort notifications pass
    /// <see cref="CancellationToken.None"/> so a cancelled compaction still leaves a durable
    /// <c>aborted</c> record.
    /// </summary>
    private async ValueTask NotifyCheckpointAsync(
        CompactionCheckpoint checkpoint,
        AgentOptions options,
        CancellationToken ct)
    {
        var hook = options.OnCompactionCheckpointAsync;
        if (hook is null)
            return;

        try
        {
            await hook(checkpoint, ct).ConfigureAwait(false);
        }
        catch (System.Exception ex)
        {
            _logger.LogWarning(ex, "Compaction checkpoint hook failed; continuing compaction");
        }
    }

    private CompactionCheckpointScope CreateCheckpointScope(
        AgentSession? session,
        AgentOptions options,
        CompactionCheckpointReason reason)
        => new(this, session, options, reason);

    /// <summary>
    /// Compact message history if estimated tokens exceed the threshold.
    /// Returns true if compaction was performed.
    /// <para>
    /// On a compactor created by <see cref="CodingAgent"/> without a dedicated compaction model,
    /// this uses the cache-friendly replay path (one summary call, whole history replaced). A
    /// directly constructed compactor, or one with a dedicated client, uses the bounded path
    /// described below.
    /// </para>
    /// <para>
    /// The summarisation call (or calls, when the old history is summarized in chunks) is recorded
    /// with <see cref="UsageSource.Compaction"/> into <paramref name="session"/>'s cumulative usage
    /// and the host's <see cref="AgentOptions.OnUsage"/> callback.
    /// </para>
    /// <para>
    /// A single-call summarization failure is logged as a warning and gives <c>false</c>, leaving
    /// the history unchanged. For chunked summarization, behavior depends on
    /// <c>substituteNullSummary</c>: when <c>true</c>, a failed chunk is logged and its section is
    /// replaced with the fallback text "No summary available for this section." before continuing;
    /// the history may include that fallback. When <c>false</c>, a failed chunk gives <c>false</c>
    /// without substituting a fallback.
    /// </para>
    /// </summary>
    /// <param name="session">The session whose history should be compacted.</param>
    /// <param name="options">Agent options governing thresholds and callbacks.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>true</c> if compaction was performed; otherwise <c>false</c>.</returns>
    /// <exception cref="OperationCanceledException">
    /// Rethrown when a summarization call throws while <paramref name="ct"/> is cancelled. In that
    /// case, history, <see cref="AgentSession.LastKnownContextTokens"/> and
    /// <see cref="AgentOptions.OnCompacted"/> are untouched; the attempted call is still recorded
    /// in usage. No-op paths may return <c>false</c> with an already-cancelled token. Exceptions
    /// from <see cref="AgentOptions.OnCompacting"/> or <see cref="AgentOptions.OnCompacted"/> are
    /// not covered by this guarantee. A client-originated <see cref="OperationCanceledException"/>
    /// while <paramref name="ct"/> is not cancelled retains the existing summarization-failure handling.
    /// </exception>
    public Task<bool> CompactIfNeededAsync(
        AgentSession session,
        AgentOptions options,
        CancellationToken ct = default)
        => CompactIfNeededAsync(session, options, recorder: null, ct);

    /// <summary>
    /// Overload of <see cref="CompactIfNeededAsync(AgentSession, AgentOptions, CancellationToken)"/>
    /// that reports this operation's compaction calls to the supplied execution-local
    /// <paramref name="recorder"/> (creating its own when <c>null</c>), so compaction performed
    /// during an agent execution also appears in that execution's <see cref="AgentResult.TokenUsage"/>.
    /// </summary>
    internal Task<bool> CompactIfNeededAsync(
        AgentSession session,
        AgentOptions options,
        UsageRecorder? recorder,
        CancellationToken ct)
        => CompactIfNeededAsync(session, options, recorder, chatOptions: null, ct);

    /// <summary>
    /// Internal compaction entry point that additionally carries the agent execution's
    /// <see cref="ChatOptions"/>, so the cache-friendly path can reproduce the exact cached prefix
    /// (tool definitions and instructions included).
    /// </summary>
    internal Task<bool> CompactIfNeededAsync(
        AgentSession session,
        AgentOptions options,
        UsageRecorder? recorder,
        ChatOptions? chatOptions,
        CancellationToken ct)
        => CompactIfNeededAsync(session, options, recorder, chatOptions, systemPrompt: null, ct);

    /// <summary>
    /// Internal compaction entry point carrying both the execution's <see cref="ChatOptions"/> and
    /// its built system prompt, so the cache-friendly path can reproduce the exact cached prefix.
    /// </summary>
    internal Task<bool> CompactIfNeededAsync(
        AgentSession session,
        AgentOptions options,
        UsageRecorder? recorder,
        ChatOptions? chatOptions,
        string? systemPrompt,
        CancellationToken ct)
        => CompactIfNeededAsync(
            session, options, recorder, chatOptions, systemPrompt,
            force: false, CompactionCheckpointReason.Threshold, ct);

    /// <summary>
    /// Internal compaction entry point carrying the execution's <see cref="ChatOptions"/>, built
    /// system prompt, whether threshold/auto-compaction guards are bypassed, and the
    /// <see cref="CompactionCheckpointReason"/> recorded on checkpoints.
    /// </summary>
    internal async Task<bool> CompactIfNeededAsync(
        AgentSession session,
        AgentOptions options,
        UsageRecorder? recorder,
        ChatOptions? chatOptions,
        string? systemPrompt,
        bool force,
        CompactionCheckpointReason reason,
        CancellationToken ct)
    {
        if (!force && !options.EnableAutoCompaction) return false;

        var threshold = (long)(options.MaxContextTokens * options.CompactionThreshold);
        var estimated = session.LastKnownContextTokens > 0
            ? session.LastKnownContextTokens
            : session.EstimatedContextTokens;

        if (!force && estimated < threshold) return false;

        if (UseProviderCache())
            return await CompactWithProviderCacheAsync(
                session, options, recorder, chatOptions, null, systemPrompt,
                reason, ct);

        var startIndex = FindStartIndex(session.MessageHistory);
        if (session.MessageHistory.Count - startIndex <= options.CompactionRetainRecent)
            return false; // Not enough messages to compact beyond the retained floor

        var tokensBefore = estimated;
        var messagesBefore = session.MessageHistory.Count - startIndex;

        if (force)
        {
            _logger.LogInformation(
                "Manual context compaction triggered: ~{Tokens} tokens, {Messages} messages",
                estimated, messagesBefore);
        }
        else
        {
            _logger.LogInformation(
                "Context compaction triggered: ~{Tokens} tokens (threshold: {Threshold}), {Messages} messages",
                estimated, threshold, messagesBefore);
        }

        var checkpoint = CreateCheckpointScope(session, options, reason);
        try
        {
            var (compacted, compactedMessages, oldCount, tokensElided) = await CompactMessageSliceAsync(
                session.MessageHistory, startIndex, null, options,
                substituteNullSummary: !force, ResolveRecorder(recorder, session, options),
                protectedMessages: null, session.SessionId, ct, checkpoint);

            if (!compacted)
            {
                await checkpoint.AbortAsync("Compaction produced no summary.").ConfigureAwait(false);
                return false;
            }

            ct.ThrowIfCancellationRequested();

            var systemPrefix = session.MessageHistory.Take(startIndex).ToList();
            session.MessageHistory = new List<ChatMessage>(systemPrefix.Concat(compactedMessages));

            _logger.LogInformation(
                "Compacted {OldCount} messages into summary. {NewCount} messages remaining (~{Tokens} tokens)",
                oldCount, session.MessageHistory.Count - startIndex, session.EstimatedContextTokens);

            var result = new CompactionResult(
                tokensBefore, session.EstimatedContextTokens,
                messagesBefore, session.MessageHistory.Count - startIndex)
                { TokensElided = tokensElided };

            session.LastKnownContextTokens = 0;
            await checkpoint.CompleteAsync(session.MessageHistory, result, ct).ConfigureAwait(false);
            options.OnCompacted?.Invoke(result);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancellation during summarization is not a compaction failure: propagate it.
            // For summary-call cancellation, history has not been mutated; callback exceptions
            // are not covered by that guarantee.
            await checkpoint.AbortAsync("Compaction cancelled.").ConfigureAwait(false);
            throw;
        }
        catch (System.Exception ex)
        {
            await checkpoint.AbortAsync(ex.Message).ConfigureAwait(false);
            _logger.LogWarning(ex, "Context compaction failed, continuing with full history");
            return false;
        }
    }

    /// <summary>
    /// Returns <c>true</c> if the exception (or any inner exception in its chain)
    /// contains a string indicating the context window was exceeded, such as
    /// "model_max_prompt_tokens_exceeded", "context window exceeds limit",
    /// "maximum context length", "max prompt tokens", "prompt too long", or
    /// "invalid_request_prompt_too_long".
    /// </summary>
    /// <param name="ex">The exception to inspect.</param>
    /// <returns><c>true</c> if a context-overflow error was found; otherwise <c>false</c>.</returns>
    public static bool IsContextOverflowError(Exception? ex)
    {
        while (ex != null)
        {
            var msg = ex.Message;
            if (msg.Contains("model_max_prompt_tokens_exceeded", StringComparison.OrdinalIgnoreCase) ||
                (msg.Contains("context window exceeds", StringComparison.OrdinalIgnoreCase) && msg.Contains("limit", StringComparison.OrdinalIgnoreCase)) ||
                msg.Contains("maximum context length", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("max prompt tokens", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("prompt too long", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("invalid_request_prompt_too_long", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            ex = ex.InnerException;
        }
        return false;
    }

    private static int FindStartIndex(IList<ChatMessage> messages)
    {
        int i = 0;
        while (i < messages.Count && messages[i].Role == ChatRole.System)
            i++;
        return i;
    }

    /// <summary>
    /// Compacts the oldest <paramref name="percent"/> percent of the non-system message history,
    /// preserving the remaining recent messages verbatim. Unlike <see cref="ForceCompactAsync(AgentSession, AgentOptions, CancellationToken)"/>,
    /// this method determines the split point by token-weighted percentage rather than by a fixed
    /// recent-message count. This is useful for callers (such as CopilotHive) that want to trim
    /// the oldest portion of the conversation without knowing the model's exact context budget.
    /// </summary>
    /// <param name="session">The session whose history should be compacted.</param>
    /// <param name="options">Agent options (callback, retain-recent safety minimum, etc.).</param>
    /// <param name="percent">Percentage of non-system messages to compact, in the range 1–95.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// <c>true</c> if compaction succeeded; otherwise <c>false</c> when there are too few messages
    /// to compact, summarization produced no content, or summarization failed. A single-call
    /// summarization failure is logged as a warning. For chunked summarization, behavior depends
    /// on <c>substituteNullSummary</c>: when <c>false</c>, a failed chunk returns <c>false</c>
    /// without logging or substituting a fallback; when <c>true</c>, the failed chunk is logged,
    /// its section is replaced with the fallback text "No summary available for this section.",
    /// and processing continues.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="percent"/> is less than 1 or greater than 95.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Rethrown when a summarization call throws while <paramref name="ct"/> is cancelled. In that
    /// case, history, <see cref="AgentSession.LastKnownContextTokens"/> and
    /// <see cref="AgentOptions.OnCompacted"/> are untouched; the attempted call is still recorded
    /// in usage. No-op paths may return <c>false</c> with an already-cancelled token. Exceptions
    /// from <see cref="AgentOptions.OnCompacting"/> or <see cref="AgentOptions.OnCompacted"/> are
    /// not covered by this guarantee. A client-originated <see cref="OperationCanceledException"/>
    /// while <paramref name="ct"/> is not cancelled retains the existing summarization-failure handling.
    /// </exception>
    public Task<bool> CompactOldestPercentAsync(
        AgentSession session,
        AgentOptions options,
        int percent,
        CancellationToken ct = default)
        => CompactOldestPercentAsync(session, options, percent, recorder: null, ct);

    /// <summary>
    /// Overload of <see cref="CompactOldestPercentAsync(AgentSession, AgentOptions, int, CancellationToken)"/>
    /// that reports this operation's compaction calls to the supplied execution-local
    /// <paramref name="recorder"/> (creating its own when <c>null</c>), so compaction performed
    /// during an agent execution also appears in that execution's <see cref="AgentResult.TokenUsage"/>.
    /// </summary>
    internal async Task<bool> CompactOldestPercentAsync(
        AgentSession session,
        AgentOptions options,
        int percent,
        UsageRecorder? recorder,
        CancellationToken ct)
    {
        if (percent < 1 || percent > 95)
            throw new ArgumentOutOfRangeException(nameof(percent), percent, "Percent must be between 1 and 95.");

        var messages = session.MessageHistory;
        var startIndex = FindStartIndex(messages);

        if (messages.Count - startIndex <= options.CompactionRetainRecent)
            return false; // Not enough messages to compact beyond the retained floor

        var tokensBefore = session.EstimatedContextTokens;
        var messagesBefore = messages.Count - startIndex;

        // Estimate per-message tokens for non-system messages
        var perMessageTokens = new List<(int index, long tokens)>();
        long totalTokens = 0;
        for (int i = startIndex; i < messages.Count; i++)
        {
            var estimate = EstimateMessageTokens(messages[i]);
            perMessageTokens.Add((i, estimate));
            totalTokens += estimate;
        }

        // Find the split point where the accumulated token count reaches the requested percentage
        long targetTokens = totalTokens * percent / 100;
        long accumulated = 0;
        int splitPoint = startIndex;
        for (int i = 0; i < perMessageTokens.Count; i++)
        {
            accumulated += perMessageTokens[i].tokens;
            if (accumulated >= targetTokens)
            {
                splitPoint = perMessageTokens[i].index + 1;
                break;
            }
        }

        // Guard (NOT a clamp): if the percent-derived old portion is too small to be
        // worth compacting, return false. We do NOT expand the old portion to satisfy
        // a recent-message minimum — the split point stays purely percent-derived.
        var oldCount = splitPoint - startIndex;
        if (oldCount <= 0 || oldCount < options.CompactionRetainRecent + 1)
            return false;

        _logger.LogInformation(
            "Compacting oldest {Percent}% of context: ~{Tokens} tokens, {Messages} messages, split at index {Split}",
            percent, tokensBefore, messagesBefore, splitPoint);

        var checkpoint = CreateCheckpointScope(session, options, CompactionCheckpointReason.Manual);
        try
        {
            var (compacted, compactedMessages, summaryOldCount, tokensElided) = await CompactMessageSliceAsync(
                messages, startIndex, messages.Count - splitPoint, options,
                substituteNullSummary: false, ResolveRecorder(recorder, session, options),
                protectedMessages: null, session.SessionId, ct, checkpoint);

            if (!compacted)
            {
                await checkpoint.AbortAsync("Compaction produced no summary.").ConfigureAwait(false);
                return false;
            }

            ct.ThrowIfCancellationRequested();

            var systemPrefix = messages.Take(startIndex).ToList();
            session.MessageHistory = new List<ChatMessage>(systemPrefix.Concat(compactedMessages));

            _logger.LogInformation(
                "Compacted oldest {OldCount} messages into summary. {NewCount} messages remaining (~{Tokens} tokens)",
                summaryOldCount, session.MessageHistory.Count - startIndex, session.EstimatedContextTokens);

            var result = new CompactionResult(
                tokensBefore, session.EstimatedContextTokens,
                messagesBefore, session.MessageHistory.Count - startIndex)
                { TokensElided = tokensElided };

            session.LastKnownContextTokens = 0;
            await checkpoint.CompleteAsync(session.MessageHistory, result, ct).ConfigureAwait(false);
            options.OnCompacted?.Invoke(result);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancellation during summarization is not a compaction failure: propagate it.
            // For summary-call cancellation, history has not been mutated; callback exceptions
            // are not covered by that guarantee.
            await checkpoint.AbortAsync("Compaction cancelled.").ConfigureAwait(false);
            throw;
        }
        catch (System.Exception ex)
        {
            await checkpoint.AbortAsync(ex.Message).ConfigureAwait(false);
            _logger.LogWarning(ex, "Oldest-percent context compaction failed, returning false");
            return false;
        }
    }

    private static long EstimateMessageTokens(ChatMessage message)
        => UsageEstimator.EstimateMessagesTokens(new[] { message });

    /// <summary>
    /// Compacts the session unconditionally, regardless of whether the token threshold
    /// has been reached. Useful when the API has already rejected the request due to
    /// context overflow. Respects <see cref="AgentOptions.CompactionRetainRecent"/>.
    /// Invokes the <see cref="AgentOptions.OnCompacted"/> callback on success.
    /// </summary>
    /// <param name="session">The session whose history should be compacted.</param>
    /// <param name="options">Agent options (retain-recent count, callback, etc.).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// <c>true</c> if compaction succeeded (summarization returned content);
    /// <c>false</c> if there was nothing to compact, summarization produced no content, or
    /// summarization failed. A single-call summarization exception is caught, logged as a warning,
    /// and gives <c>false</c>; a failed chunked summarization call (with
    /// <c>substituteNullSummary</c> set to <c>false</c>) is caught and gives <c>false</c> without
    /// logging.
    /// </returns>
    /// <exception cref="OperationCanceledException">
    /// Rethrown when a summarization call throws while <paramref name="ct"/> is cancelled. In that
    /// case, history, <see cref="AgentSession.LastKnownContextTokens"/> and
    /// <see cref="AgentOptions.OnCompacted"/> are untouched; the attempted call is still recorded
    /// in usage. No-op paths may return <c>false</c> with an already-cancelled token. Exceptions
    /// from <see cref="AgentOptions.OnCompacting"/> or <see cref="AgentOptions.OnCompacted"/> are
    /// not covered by this guarantee. A client-originated <see cref="OperationCanceledException"/>
    /// while <paramref name="ct"/> is not cancelled retains the existing summarization-failure handling.
    /// </exception>
    public Task<bool> ForceCompactAsync(
        AgentSession session,
        AgentOptions options,
        CancellationToken ct = default)
        => ForceCompactAsync(session, options, recorder: null, ct);

    /// <summary>
    /// Overload of <see cref="ForceCompactAsync(AgentSession, AgentOptions, CancellationToken)"/>
    /// that reports this operation's compaction calls to the supplied execution-local
    /// <paramref name="recorder"/> (creating its own when <c>null</c>), so the force-compaction of a
    /// context-overflow retry appears in the triggering execution's <see cref="AgentResult.TokenUsage"/>.
    /// </summary>
    internal Task<bool> ForceCompactAsync(
        AgentSession session,
        AgentOptions options,
        UsageRecorder? recorder,
        CancellationToken ct)
        => ForceCompactAsync(session, options, recorder, CompactionCheckpointReason.Manual, ct);

    /// <summary>
    /// Overload used by <see cref="CodingAgent"/>'s context-overflow retry, so checkpoint records
    /// can distinguish an overflow recovery from a host-triggered manual compaction.
    /// </summary>
    internal async Task<bool> ForceCompactAsync(
        AgentSession session,
        AgentOptions options,
        UsageRecorder? recorder,
        CompactionCheckpointReason reason,
        CancellationToken ct)
    {
        var messages = session.MessageHistory;

        var startIndex = FindStartIndex(messages);
        if (messages.Count - startIndex <= options.CompactionRetainRecent)
            return false; // Not enough messages to compact beyond the retained floor

        var tokensBefore = session.EstimatedContextTokens;
        var messagesBefore = messages.Count - startIndex;

        _logger.LogInformation(
            "Force context compaction: ~{Tokens} tokens, {Messages} messages",
            tokensBefore, messagesBefore);

        var checkpoint = CreateCheckpointScope(session, options, reason);
        try
        {
            // Single-call summarization exceptions are caught and logged instead of
            // propagating to the caller. A failed chunk returns false without logging;
            // an OperationCanceledException while ct is cancelled is rethrown by the
            // filtered catch below.
            var (compacted, compactedMessages, oldCount, tokensElided) = await CompactMessageSliceAsync(
                messages, startIndex, null, options,
                substituteNullSummary: false, ResolveRecorder(recorder, session, options),
                protectedMessages: null, session.SessionId, ct, checkpoint);

            if (!compacted)
            {
                await checkpoint.AbortAsync("Compaction produced no summary.").ConfigureAwait(false);
                return false;
            }

            ct.ThrowIfCancellationRequested();

            var compactableTokensBefore = EstimateTokens(messages.Skip(startIndex).ToList());
            var compactableTokensAfter = EstimateTokens(compactedMessages);
            if (reason == CompactionCheckpointReason.Overflow && compactableTokensAfter >= compactableTokensBefore)
            {
                _logger.LogWarning(
                    "Overflow compaction candidate did not reduce context size ({Before} -> {After} estimated tokens); leaving history unchanged.",
                    compactableTokensBefore, compactableTokensAfter);
                await checkpoint.AbortAsync("Overflow compaction did not reduce context size.").ConfigureAwait(false);
                return false;
            }

            session.MessageHistory = new List<ChatMessage>(messages.Take(startIndex).Concat(compactedMessages));

            _logger.LogInformation(
                "Force-compacted {OldCount} messages into summary. {NewCount} messages remaining (~{Tokens} tokens)",
                oldCount, session.MessageHistory.Count - startIndex, session.EstimatedContextTokens);

            var result = new CompactionResult(
                tokensBefore, session.EstimatedContextTokens,
                messagesBefore, session.MessageHistory.Count - startIndex)
                { TokensElided = tokensElided };

            session.LastKnownContextTokens = 0;
            await checkpoint.CompleteAsync(session.MessageHistory, result, ct).ConfigureAwait(false);
            options.OnCompacted?.Invoke(result);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancellation during summarization is not a compaction failure: propagate it.
            // For summary-call cancellation, history has not been mutated; callback exceptions
            // are not covered by that guarantee.
            await checkpoint.AbortAsync("Compaction cancelled.").ConfigureAwait(false);
            throw;
        }
        catch (System.Exception ex)
        {
            await checkpoint.AbortAsync(ex.Message).ConfigureAwait(false);
            _logger.LogWarning(ex, "Force context compaction failed, returning false");
            return false;
        }
    }

    /// <summary>
    /// Force-compacts a live streaming-tool-loop message list in place and returns whether the
    /// current round may be retried. The session's history is only a mirror here: during a tool
    /// loop the in-flight assistant and tool messages live in <paramref name="messages"/> and may
    /// not have been persisted yet, so compacting the session alone would silently drop them.
    /// The active user turn is restored after the generated summary.
    /// </summary>
    internal Task<bool> ForceCompactLiveAsync(
        AgentSession? session,
        IList<ChatMessage> messages,
        AgentOptions options,
        UsageRecorder? recorder,
        ChatMessage? protectedMessage,
        CompactionCheckpointReason reason,
        CancellationToken ct)
        => ForceCompactLiveAsync(
            session, messages, options, recorder,
            protectedMessage is null ? null : new[] { protectedMessage },
            reason, ct);

    internal async Task<bool> ForceCompactLiveAsync(
        AgentSession? session,
        IList<ChatMessage> messages,
        AgentOptions options,
        UsageRecorder? recorder,
        IReadOnlyList<ChatMessage>? protectedMessages,
        CompactionCheckpointReason reason,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(options);

        var startIndex = FindStartIndex(messages);
        if (messages.Count - startIndex <= options.CompactionRetainRecent)
            return false;

        var tokensBefore = EstimateTokens(messages.Skip(startIndex).ToList());
        var messagesBefore = messages.Count - startIndex;
        var checkpoint = CreateCheckpointScope(session, options, reason);
        try
        {
            var (compacted, compactedMessages, oldCount, tokensElided) = await CompactMessageSliceAsync(
                messages, startIndex, null, options,
                substituteNullSummary: false, ResolveRecorder(recorder, session, options),
                protectedMessages, session?.SessionId, ct, checkpoint).ConfigureAwait(false);

            if (!compacted)
            {
                await checkpoint.AbortAsync("Compaction produced no summary.").ConfigureAwait(false);
                return false;
            }

            ct.ThrowIfCancellationRequested();

            var tokensAfter = EstimateTokens(compactedMessages);
            if (reason == CompactionCheckpointReason.Overflow && tokensAfter >= tokensBefore)
            {
                _logger.LogWarning(
                    "Overflow live compaction candidate did not reduce context size ({Before} -> {After} estimated tokens); leaving history unchanged.",
                    tokensBefore, tokensAfter);
                await checkpoint.AbortAsync("Overflow compaction did not reduce context size.").ConfigureAwait(false);
                return false;
            }

            while (messages.Count > startIndex)
                messages.RemoveAt(messages.Count - 1);
            foreach (var message in compactedMessages)
                messages.Add(message);

            if (session is not null)
            {
                session.MessageHistory = new List<ChatMessage>(messages.Skip(startIndex));
                session.LastKnownContextTokens = 0;
            }

            var result = new CompactionResult(
                tokensBefore, tokensAfter,
                messagesBefore, compactedMessages.Count)
                { TokensElided = tokensElided };

            await checkpoint.CompleteAsync(messages, result, ct).ConfigureAwait(false);
            options.OnCompacted?.Invoke(result);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await checkpoint.AbortAsync("Compaction cancelled.").ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await checkpoint.AbortAsync(ex.Message).ConfigureAwait(false);
            _logger.LogWarning(ex, "Live-list force compaction failed");
            return false;
        }
    }

    /// <summary>
    /// Compact-if-needed overload that operates on a live <see cref="IList{ChatMessage}"/>
    /// that may have diverged from <see cref="AgentSession.MessageHistory"/> during a streaming
    /// tool loop. When compaction occurs, both the <paramref name="messages"/> list and
    /// <see cref="AgentSession.MessageHistory"/> are updated to reflect the new (compacted) state.
    /// </summary>
    /// <param name="session">The session to update if compaction occurs; may be <c>null</c>.</param>
    /// <param name="messages">
    /// The live message list (with system prompt at index 0) to estimate tokens from and compact.
    /// </param>
    /// <param name="options">Agent options governing thresholds and callbacks.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// <c>true</c> if compaction was performed. For a single-call summarization failure, the
    /// failure is logged as a warning and the method returns <c>false</c>. For chunked
    /// summarization, behavior depends on <c>substituteNullSummary</c>: when <c>true</c>, a failed
    /// chunk is logged, its section is replaced with the fallback text
    /// "No summary available for this section.", and processing continues; the method may return
    /// <c>true</c> with that fallback in the compacted history. When <c>false</c>, a failed chunk
    /// returns <c>false</c> without substituting a fallback.
    /// </returns>
    /// <exception cref="OperationCanceledException">
    /// Rethrown when a summarization call throws while <paramref name="ct"/> is cancelled. In that
    /// case, the history, <paramref name="messages"/>, the session's
    /// <see cref="AgentSession.LastKnownContextTokens"/> and <see cref="AgentOptions.OnCompacted"/>
    /// are untouched; the attempted call is still recorded in usage. No-op paths may return
    /// <c>false</c> with an already-cancelled token. Exceptions from
    /// <see cref="AgentOptions.OnCompacting"/> or <see cref="AgentOptions.OnCompacted"/> are not
    /// covered by this guarantee. A client-originated <see cref="OperationCanceledException"/>
    /// while <paramref name="ct"/> is not cancelled retains the existing summarization-failure handling.
    /// </exception>
    public Task<bool> CompactIfNeededAsync(
        AgentSession? session,
        IList<ChatMessage> messages,
        AgentOptions options,
        CancellationToken ct = default)
        => CompactIfNeededAsync(session, messages, options, recorder: null, protectedMessage: null, ct);

    /// <summary>
    /// Overload of <see cref="CompactIfNeededAsync(AgentSession?, IList{ChatMessage}, AgentOptions, CancellationToken)"/>
    /// that reports this operation's compaction calls to the supplied execution-local
    /// <paramref name="recorder"/> (creating its own when <c>null</c>). When
    /// <paramref name="session"/> is <c>null</c> the calls are reported only to
    /// <see cref="AgentOptions.OnUsage"/> and the recorder's own summary — there is no session to
    /// update.
    /// </summary>
    internal Task<bool> CompactIfNeededAsync(
        AgentSession? session,
        IList<ChatMessage> messages,
        AgentOptions options,
        UsageRecorder? recorder,
        CancellationToken ct)
        => CompactIfNeededAsync(session, messages, options, recorder, protectedMessage: null,
            chatOptions: null, ct);

    /// <summary>
    /// Streaming-tool-loop overload that additionally preserves <paramref name="protectedMessage"/>
    /// (the active user turn) verbatim. The protected message is restored after the generated
    /// summary when summarization consumed it, so the provider's next request still has a valid
    /// user task. Direct callers of the public live-list overload pass <c>null</c> and retain the
    /// existing behavior.
    /// </summary>
    internal Task<bool> CompactIfNeededAsync(
        AgentSession? session,
        IList<ChatMessage> messages,
        AgentOptions options,
        UsageRecorder? recorder,
        ChatMessage? protectedMessage,
        CancellationToken ct)
        => CompactIfNeededAsync(session, messages, options, recorder, protectedMessage,
            chatOptions: null, ct);

    /// <summary>
    /// Streaming-tool-loop entry point used by <see cref="CodingAgent"/>; carries the execution's
    /// <see cref="ChatOptions"/> for the cache-friendly path.
    /// </summary>
    internal Task<bool> CompactIfNeededAsync(
        AgentSession? session,
        IList<ChatMessage> messages,
        AgentOptions options,
        UsageRecorder? recorder,
        ChatMessage? protectedMessage,
        ChatOptions? chatOptions,
        CancellationToken ct)
        => CompactIfNeededAsync(
            session, messages, options, recorder,
            protectedMessage is null ? null : new[] { protectedMessage },
            chatOptions, ct);

    /// <summary>
    /// Streaming-tool-loop entry point used by <see cref="CodingAgent"/>; carries the execution's
    /// <see cref="ChatOptions"/> for the cache-friendly path and preserves all
    /// <paramref name="protectedMessages"/> (active user prompt plus any unconsumed tool-loaded
    /// attachment messages) verbatim across mid-loop compaction.
    /// </summary>
    internal async Task<bool> CompactIfNeededAsync(
        AgentSession? session,
        IList<ChatMessage> messages,
        AgentOptions options,
        UsageRecorder? recorder,
        IReadOnlyList<ChatMessage>? protectedMessages,
        ChatOptions? chatOptions,
        CancellationToken ct)
    {
        if (!options.EnableAutoCompaction) return false;

        // Use a safe comparison for the threshold check:
        // - When LastKnownContextTokens is available (>0), use it as the base.
        // - In mid-loop scenarios, the live messages list may have grown since the
        //   last API response (assistant reply + tool results appended), so we take the
        //   maximum of the exact count and the current heuristic estimate.
        // - When no exact count is available, fall back to heuristic estimation.
        long estimated;
        int startIndex = messages.Count > 0 && messages[0].Role == ChatRole.System ? 1 : 0;

        // Compute heuristic estimate from current message content (skipping any system prefix)
        var heuristicEstimate = UsageEstimator.EstimateMessagesTokens(messages.Skip(startIndex));

        if (session != null && session.LastKnownContextTokens > 0)
        {
            // Prefer exact count, but cap upward with current heuristic in case the
            // live list has grown past what the previous response reflected.
            estimated = Math.Max(session.LastKnownContextTokens, heuristicEstimate);
        }
        else
        {
            estimated = heuristicEstimate;
        }

        var threshold = (long)(options.MaxContextTokens * options.CompactionThreshold);
        if (estimated < threshold) return false;

        if (UseProviderCache())
        {
            // The live list already starts with the system prompt; the cache-friendly call replays
            // it as-is. The active user turn and unconsumed attachments are restored by CompactWithProviderCacheAsync.
            return await CompactWithProviderCacheAsync(
                session, options, recorder, chatOptions, messages, systemPrompt: null,
                CompactionCheckpointReason.MidLoop, ct, protectedMessages);
        }

        // Count non-system messages
        int nonSystemCount = messages.Count - startIndex;
        if (nonSystemCount <= options.CompactionRetainRecent)
            return false;

        var tokensBefore = estimated;
        var messagesBefore = nonSystemCount;

        _logger.LogInformation(
            "Mid-loop context compaction triggered: ~{Tokens} tokens (threshold: {Threshold}), {Messages} non-system messages",
            estimated, threshold, messagesBefore);

        var checkpoint = CreateCheckpointScope(session, options, CompactionCheckpointReason.MidLoop);
        try
        {
            var (compacted, compactedMessages, oldCount, tokensElided) = await CompactMessageSliceAsync(
                messages, startIndex, null, options,
                substituteNullSummary: true, ResolveRecorder(recorder, session, options),
                protectedMessages, session?.SessionId, ct, checkpoint);

            if (!compacted)
            {
                await checkpoint.AbortAsync("Compaction produced no summary.").ConfigureAwait(false);
                return false;
            }

            ct.ThrowIfCancellationRequested();

            // Rebuild the live messages list in-place
            // Keep system prompt if present, then append compacted messages (summary + recent)
            while (messages.Count > startIndex)
                messages.RemoveAt(messages.Count - 1);

            foreach (var msg in compactedMessages)
                messages.Add(msg);

            // Sync session.MessageHistory to match
            if (session != null)
            {
                session.MessageHistory = new List<ChatMessage>(messages.Skip(startIndex));
            }

            var messagesAfter = compactedMessages.Count;

            _logger.LogInformation(
                "Mid-loop compacted {OldCount} messages into summary. {NewCount} messages remaining",
                oldCount, messagesAfter);

            var result = new CompactionResult(
                tokensBefore, session?.EstimatedContextTokens ?? 0,
                messagesBefore, messagesAfter)
                { TokensElided = tokensElided };

            if (session != null)
                session.LastKnownContextTokens = 0;
            // The live list (with its leading system prompt) is authoritative for the checkpoint.
            await checkpoint.CompleteAsync(messages, result, ct).ConfigureAwait(false);
            options.OnCompacted?.Invoke(result);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancellation during summarization is not a compaction failure: propagate it.
            // For summary-call cancellation, history and the live list have not been mutated;
            // callback exceptions are not covered by that guarantee.
            await checkpoint.AbortAsync("Compaction cancelled.").ConfigureAwait(false);
            throw;
        }
        catch (System.Exception ex)
        {
            await checkpoint.AbortAsync(ex.Message).ConfigureAwait(false);
            _logger.LogWarning(ex, "Mid-loop context compaction failed, continuing with full history");
            return false;
        }
    }

    /// <summary>
    /// Ensures that every protected active-turn message (active user prompt and any unconsumed
    /// tool-loaded attachment messages) remains in the compacted prompt. Any protected message that
    /// was in the summarized range is inserted after the generated summary, before the retained
    /// tail, preserving relative order. Protected messages are never elided or replaced with
    /// rewritten copies, so their original text and attachments are always available to the next
    /// provider round.
    /// </summary>
    private static IList<ChatMessage> RestoreProtectedMessages(
        IList<ChatMessage> compactedMessages,
        IReadOnlyList<ChatMessage>? protectedMessages)
    {
        if (protectedMessages is null || protectedMessages.Count == 0)
            return compactedMessages;

        List<ChatMessage>? missing = null;
        foreach (var candidate in protectedMessages)
        {
            if (candidate is null)
                continue;

            var alreadyPresent = false;
            foreach (var message in compactedMessages)
            {
                if (ReferenceEquals(message, candidate))
                {
                    alreadyPresent = true;
                    break;
                }
            }

            if (!alreadyPresent)
                (missing ??= new List<ChatMessage>()).Add(candidate);
        }

        if (missing is null)
            return compactedMessages;

        var insertAt = 0;
        while (insertAt < compactedMessages.Count && IsContextSummary(compactedMessages[insertAt]))
            insertAt++;

        var restored = new List<ChatMessage>(compactedMessages.Count + missing.Count);
        for (var i = 0; i < compactedMessages.Count; i++)
        {
            if (i == insertAt)
                restored.AddRange(missing);
            restored.Add(compactedMessages[i]);
        }
        if (insertAt == compactedMessages.Count)
            restored.AddRange(missing);

        return restored;
    }

    private static HashSet<ChatMessage>? BuildProtectedSet(IReadOnlyList<ChatMessage>? protectedMessages)
    {
        if (protectedMessages is null || protectedMessages.Count == 0)
            return null;

        var set = new HashSet<ChatMessage>(ReferenceEqualityComparer.Instance);
        foreach (var msg in protectedMessages)
        {
            if (msg is not null)
                set.Add(msg);
        }
        return set.Count == 0 ? null : set;
    }

    /// <summary>True when the message is a generated context-summary message.</summary>
    private static bool IsContextSummary(ChatMessage message) =>
        message.Role == ChatRole.Assistant &&
        message.Text?.StartsWith(SummaryHeaderPrefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// True when this compaction should reuse the provider's cached prompt prefix instead of
    /// building a separate (flattened) summarization prompt. This is the ONLY mode when the
    /// compactor shares the agent's own client (no dedicated compaction model was configured):
    /// that client has a cached prefix to reuse, whereas a dedicated compaction model does not.
    /// <para>
    /// <c>_sharesClientWithAgent</c> was captured at construction, when <see cref="CodingAgent"/>
    /// chose <c>options.CompactionClient ?? client</c>, so later mutations of the options object
    /// cannot switch the strategy. Directly constructed compactors (public API, host-initiated
    /// compaction) are not attached to an agent loop and keep the bounded path.
    /// </para>
    /// </summary>
    private bool UseProviderCache() => _sharesClientWithAgent;

    /// <summary>
    /// Cache-friendly compaction: replays the exact conversation to the main model, appends one
    /// instruction, and stores the model's reply as the whole history (plus an explicitly protected
    /// active in-flight user turn when compacting mid-loop). No message is truncated, reordered or
    /// flattened, so the provider can serve the prefix from its prompt cache.
    /// </summary>
    /// <param name="session">Session to rewrite; may be <c>null</c> on the mid-loop path.</param>
    /// <param name="options">Agent options.</param>
    /// <param name="recorder">Execution-local usage recorder.</param>
    /// <param name="chatOptions">
    /// The agent execution's chat options (system instructions and tool definitions). Reproduced
    /// on the summary call so the cached prefix is byte-identical; <c>null</c> for direct calls.
    /// </param>
    /// <param name="liveMessages">
    /// The live request list from a streaming tool loop, when one is available. It is rewritten
    /// in place on success. When <c>null</c>, the session's history is used to build the request.
    /// </param>
    /// <param name="systemPrompt">
    /// The system prompt the agent execution sent, used to rebuild the cached prefix for
    /// session-only compactions. Ignored when <paramref name="liveMessages"/> is supplied.
    /// </param>
    /// <param name="reason">Why this compaction was triggered, recorded in its checkpoints.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="protectedMessages">
    /// Already-materialized active-turn messages (active user prompt and any unconsumed
    /// tool-loaded attachments) whose exact instances must survive the rewrite during mid-loop
    /// compaction. When <c>null</c> (between-turns manual or pre-turn compaction), only the
    /// summary is stored so no completed historical user prompt is replayed ahead of the next turn.
    /// </param>
    private async Task<bool> CompactWithProviderCacheAsync(
        AgentSession? session,
        AgentOptions options,
        UsageRecorder? recorder,
        ChatOptions? chatOptions,
        IList<ChatMessage>? liveMessages,
        string? systemPrompt,
        CompactionCheckpointReason reason,
        CancellationToken ct,
        IReadOnlyList<ChatMessage>? protectedMessages = null)
    {
        // Build the request from the most authoritative list available. The live list already
        // includes the current in-flight turn; a session-only call does not, so the existing
        // history is replayed verbatim.
        IList<ChatMessage> replay = liveMessages is not null
            ? new List<ChatMessage>(liveMessages)
            : session is not null
                ? PrependSystemPrompt(session.MessageHistory,
                    systemPrompt ?? BuildSystemInstructions(chatOptions))
                : new List<ChatMessage>();

        var replayStartIndex = FindStartIndex(replay);
        var nonSystemCount = replay.Count - replayStartIndex;
        if (nonSystemCount == 0)
            return false;

        var hasProtected = protectedMessages is { Count: > 0 };
        var protectedSet = BuildProtectedSet(protectedMessages);

        // Already reduced to a lone context summary with no active turn to preserve (e.g. a
        // repeated /compact with no turns since): nothing new to summarize.
        if (!hasProtected && nonSystemCount == 1 && IsContextSummary(replay[replayStartIndex]))
            return false;

        // Exclude trailing unconsumed synthetic tool-attachment messages from the summarization
        // request so newly loaded images/PDFs aren't billed to the summary call or summarized
        // away before the agent gets a normal round to inspect them. The checkpoint still records
        // the full authoritative replay list.
        var summaryReplayEnd = replay.Count;
        if (protectedSet is not null)
        {
            while (summaryReplayEnd > replayStartIndex
                && protectedSet.Contains(replay[summaryReplayEnd - 1])
                && ToolAttachmentInjection.IsSyntheticAttachmentMessage(replay[summaryReplayEnd - 1]))
            {
                summaryReplayEnd--;
            }
        }

        if (summaryReplayEnd <= replayStartIndex)
            return false;

        var request = new List<ChatMessage>(summaryReplayEnd + 1);
        for (var idx = 0; idx < summaryReplayEnd; idx++)
            request.Add(replay[idx]);
        request.Add(new ChatMessage(ChatRole.User, CacheFriendlyInstruction));

        // Capture the pre-compaction size BEFORE any state is rewritten, so OnCompacted reports a
        // real reduction rather than the same value for "before" and "after".
        var tokensBefore = EstimateTokens(replay);
        var messagesBefore = replay.Count;

        _logger.LogInformation(
            "Cache-friendly context compaction: replaying {Messages} messages verbatim (~{Tokens} tokens)",
            request.Count, tokensBefore);

        var checkpoint = CreateCheckpointScope(session, options, reason);
        try
        {
            await checkpoint.BeginAsync(replay, reason, ct).ConfigureAwait(false);
            options.OnCompacting?.Invoke();

            // Use the exact same outbound projection -> usage recording -> tool-name sanitization
            // wrapper order as CodingAgent so provider cache prefixes match byte-for-byte.
            var sanitizedClient = new CodingAgent.ToolCallNameSanitizingChatClient(_client);
            var recordingClient = new UsageRecordingChatClient(
                sanitizedClient,
                ResolveRecorder(recorder, session, options),
                UsageSource.Compaction);
            var cacheClient = new RuntimeContextProjectingChatClient(recordingClient);
            var response = await cacheClient
                .GetResponseAsync(request, chatOptions, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var summary = response.Text;
            if (string.IsNullOrWhiteSpace(summary))
            {
                await checkpoint.AbortAsync("Cache-friendly compaction returned no summary.").ConfigureAwait(false);
                _logger.LogWarning("Cache-friendly compaction returned no summary; history left unchanged");
                return false;
            }

            // Offload any non-protected image/PDF attachments from the summarized range now that
            // summarization has succeeded and we are about to commit.
            var summarizedSlice = replay.Skip(replayStartIndex).Take(summaryReplayEnd - replayStartIndex).ToList();
            var offloadedNotes = await OffloadAttachmentsFromSliceAsync(
                summarizedSlice, options, protectedSet, session?.SessionId, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var summaryText = $"{SummaryHeaderPrefix} — conversation summarized]\n{summary}";
            summaryText = AppendOffloadedAttachmentNotes(summaryText, offloadedNotes);

            // The summary is an assistant message, so the next turn has clean Assistant -> User
            // alternation without replaying a completed historical user prompt. Explicitly
            // protected in-flight messages (active user turn + unconsumed tool attachments) are
            // preserved after the summary in order.
            var summaryMessage = new ChatMessage(ChatRole.Assistant, summaryText);
            var compacted = new List<ChatMessage>(1 + (protectedMessages?.Count ?? 0)) { summaryMessage };
            if (protectedMessages is not null)
            {
                foreach (var pm in protectedMessages)
                {
                    if (pm is not null)
                        compacted.Add(pm);
                }
            }

            ct.ThrowIfCancellationRequested();

            if (liveMessages is not null)
            {
                // Preserve any leading system messages of the live request; drop everything else.
                var startIndex = FindStartIndex(liveMessages);
                while (liveMessages.Count > startIndex)
                    liveMessages.RemoveAt(liveMessages.Count - 1);
                foreach (var msg in compacted)
                    liveMessages.Add(msg);
            }

            if (session is not null)
            {
                // A stored leading system message is part of the cached prefix and must survive.
                var prefix = session.MessageHistory.Take(FindStartIndex(session.MessageHistory)).ToList();
                var newHistory = liveMessages is not null
                    ? liveMessages.Skip(FindStartIndex(liveMessages))
                    : compacted;
                session.MessageHistory = new List<ChatMessage>(prefix.Concat(newHistory));
                session.LastKnownContextTokens = 0;
            }

            var tokensAfter = EstimateTokens(compacted);
            var result = new CompactionResult(
                tokensBefore, tokensAfter, messagesBefore, compacted.Count);

            var afterMessages = liveMessages is not null
                ? liveMessages
                : (session is not null ? session.MessageHistory : compacted);
            await checkpoint.CompleteAsync(afterMessages, result, ct).ConfigureAwait(false);
            options.OnCompacted?.Invoke(result);

            _logger.LogInformation(
                "Cache-friendly compaction complete: {OldCount} messages replaced by {NewCount} message(s)",
                messagesBefore, compacted.Count);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Caller cancellation: state has not been mutated.
            await checkpoint.AbortAsync("Compaction cancelled.").ConfigureAwait(false);
            throw;
        }
        catch (System.Exception ex)
        {
            await checkpoint.AbortAsync(ex.Message).ConfigureAwait(false);
            _logger.LogWarning(ex, "Cache-friendly context compaction failed, continuing with full history");
            return false;
        }
    }

    /// <summary>
    /// Returns the replay list with a leading system message built from the execution's
    /// <see cref="ChatOptions.Instructions"/>, when any. Session history does not store the system
    /// prompt, so this reconstructs the same prefix the agent would send.
    /// </summary>
    private static IList<ChatMessage> PrependSystemPrompt(
        IList<ChatMessage> history, string? instructions)
    {
        var result = new List<ChatMessage>(history.Count + 1);
        if (!string.IsNullOrEmpty(instructions))
            result.Add(new ChatMessage(ChatRole.System, instructions!));
        foreach (var msg in history)
            result.Add(msg);
        return result;
    }

    /// <summary>System instructions the agent execution sent, if available.</summary>
    private static string? BuildSystemInstructions(ChatOptions? chatOptions)
        => chatOptions?.Instructions;

    /// <summary>
    /// Core compaction logic: computes the split, invokes the LLM to summarize the old messages,
    /// and returns the assembled compacted list (summary followed by recent messages).
    /// </summary>
    /// <param name="messages">The full message list to compact.</param>
    /// <param name="startIndex">
    /// Number of leading messages to skip (0 for session-based methods,
    /// 1 when a system prompt is present at index 0 in the mid-loop overload).
    /// </param>
    /// <param name="retainCountOverride">
    /// Exact number of recent messages to keep verbatim (used by percentage-based compaction);
    /// when <c>null</c>, the tail is sized by the token budget (<see cref="AgentOptions.CompactionRetainTokens"/>),
    /// never smaller than <see cref="AgentOptions.CompactionRetainRecent"/> messages.
    /// </param>
    /// <param name="options">Agent options (used for <see cref="AgentOptions.OnCompacting"/>).</param>
    /// <param name="substituteNullSummary">
    /// When <c>true</c>, a null/whitespace LLM response is replaced with <c>"No summary available."</c>.
    /// When <c>false</c>, a null/whitespace LLM response causes this method to return
    /// <c>(false, empty)</c> so the caller can signal failure without mutating state.
    /// </param>
    /// <param name="recorder">
    /// The recorder for this compaction operation's summary calls; every call (each chunk
    /// included) is recorded exactly once with <see cref="UsageSource.Compaction"/>.
    /// </param>
    /// <param name="protectedMessages">
    /// Active-turn messages whose contents must never be elided or replaced with rewritten copies;
    /// when summarization consumes any of them, the original messages are restored after the summary.
    /// <c>null</c> for host-initiated compactions.
    /// </param>
    /// <param name="sessionId">Optional <see cref="AgentSession.SessionId"/> of the session being compacted, exposed via <see cref="CurrentCompactingSessionId"/> during attachment offloading.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="checkpoint">
    /// Scope that fires the additive <c>Before</c>/<c>After</c> checkpoint notifications; may be
    /// <c>null</c> when no host hook is attached to an internal caller.
    /// </param>
    /// <returns>
    /// A tuple of <c>(compacted, compactedMessages, oldCount, tokensElided)</c>. When <c>compacted</c> is
    /// <c>true</c>, <c>compactedMessages</c> contains the compacted history followed by the
    /// retained recent messages, <c>oldCount</c> is the number of messages compacted away, and
    /// <c>tokensElided</c> is how many tokens were reclaimed by tool-result elision (0 when elision
    /// is disabled, found nothing, or was not reached because summarization produced the history).
    /// When elision alone brings the context under the threshold, no summary message is produced.
    /// </returns>
    private async Task<(bool compacted, IList<ChatMessage> compactedMessages, int oldCount, long tokensElided)>
        CompactMessageSliceAsync(
            IList<ChatMessage> messages,
            int startIndex,
            int? retainCountOverride,
            AgentOptions options,
            bool substituteNullSummary,
            UsageRecorder recorder,
            IReadOnlyList<ChatMessage>? protectedMessages,
            string? sessionId,
            CancellationToken ct,
            CompactionCheckpointScope? checkpoint = null)
    {
        var slice = messages.Skip(startIndex).ToList();
        if (slice.Count <= options.CompactionRetainRecent)
            return (false, Array.Empty<ChatMessage>(), 0, 0);

        int splitPoint;
        if (retainCountOverride is int retainCount)
        {
            splitPoint = AdjustSplitPoint(slice, Math.Max(0, slice.Count - retainCount));
        }
        else
        {
            splitPoint = AdjustSplitPoint(slice, TokenBudgetSplitIndex(
                slice, RetainBudget(options), options.CompactionRetainRecent));
        }
        if (splitPoint <= 0)
            return (false, Array.Empty<ChatMessage>(), 0, 0);

        var oldMessages = slice.Take(splitPoint).ToList();
        var recentMessages = slice.Skip(splitPoint).ToList();
        var protectedSet = BuildProtectedSet(protectedMessages);

        // Stage 1 (optional): evaluate elision purely in memory with zero external side effects.
        // Only when elision alone meets the headroom target do we checkpoint, notify OnCompacting,
        // and invoke the external OnElideAttachmentAsync offload hook.
        var threshold = (long)(options.MaxContextTokens * options.CompactionThreshold);
        long tokensElided = 0;
        if (options.EnableToolResultElision)
        {
            var (elidedPreview, reclaimed, elidedItems) = PlanElision(oldMessages, protectedSet);
            // Elision must not be a shallow "just below threshold" trim: that throws away old tool
            // results, leaves the conversational history intact, and causes another compaction a
            // few turns later. Require a full context-half of headroom after elision, matching the
            // guarantee of a real summarization pass.
            if (reclaimed > 0
                && EstimateTokens(elidedPreview) + EstimateTokens(recentMessages) <= threshold / 2)
            {
                _logger.LogInformation(
                    "Elided {Items} bulky items from the compacted range (~{Tokens:n0} tokens reclaimed); no summary call needed",
                    elidedItems, reclaimed);
                if (checkpoint is not null)
                    await checkpoint.BeginAsync(slice, CompactionCheckpointReason.Elision, ct).ConfigureAwait(false);
                options.OnCompacting?.Invoke();
                ct.ThrowIfCancellationRequested();

                var elidedMessages = options.OnElideAttachmentAsync is null
                    ? elidedPreview
                    : await ApplyElisionWithOffloadAsync(oldMessages, options, protectedSet, sessionId, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                var elidedOnly = new List<ChatMessage>(elidedMessages.Count + recentMessages.Count);
                elidedOnly.AddRange(elidedMessages);
                elidedOnly.AddRange(recentMessages);
                return (true, RestoreProtectedMessages(elidedOnly, protectedMessages),
                    oldMessages.Count, reclaimed);
            }
        }

        if (checkpoint is not null)
            await checkpoint.BeginAsync(slice, checkpoint.Reason, ct).ConfigureAwait(false);
        options.OnCompacting?.Invoke();

        // Budget is 75% of the compaction model's context window. When no dedicated
        // compaction limit is configured, fall back to the main model's limit.
        // Size single-call vs chunked requests against the actual summary-prompt text sent to the
        // summarizer (BuildSummaryPrompt omits raw PDF/image bytes, so raw attachment byte weights
        // must not trigger spurious multi-chunk calls).
        var budget = (long)((options.CompactionMaxTokens ?? options.MaxContextTokens) * 0.75);
        var summaryPromptTokens = EstimateSummaryPromptTokens(oldMessages);

        int chunkCount;
        string summary;

        if (summaryPromptTokens > budget)
        {
            var (success, chunkedSummary, chunksUsed) = await SummarizeInChunksAsync(
                oldMessages, (int)budget, options, substituteNullSummary, recorder, ct);

            if (!success)
            {
                if (checkpoint is not null)
                    await checkpoint.AbortAsync("Chunked summarization did not produce a summary.").ConfigureAwait(false);
                return (false, Array.Empty<ChatMessage>(), 0, 0);
            }

            summary = chunkedSummary;
            chunkCount = chunksUsed;
        }
        else
        {
            // Single-call path: preserve exact existing behavior and output format.
            chunkCount = 1;
            var summaryPromptText = BuildSummaryPrompt(oldMessages);
            var summaryPromptMessages = new List<ChatMessage>
            {
                new ChatMessage(ChatRole.User, summaryPromptText)
            };

            // The summary call goes through the shared recording wrapper (Source = Compaction), so
            // it is recorded exactly once when it ends — completion or failure alike.
            var summaryResponse = await CreateRecordingClient(recorder)
                .GetResponseAsync(summaryPromptMessages, cancellationToken: ct);
            var rawSummary = summaryResponse.Text;

            if (string.IsNullOrWhiteSpace(rawSummary))
            {
                if (!substituteNullSummary)
                {
                    if (checkpoint is not null)
                        await checkpoint.AbortAsync("Summarization returned no content.").ConfigureAwait(false);
                    return (false, Array.Empty<ChatMessage>(), 0, 0);
                }
                summary = "No summary available.";
            }
            else
            {
                summary = rawSummary!;
            }
        }

        ct.ThrowIfCancellationRequested();

        // Offload non-protected image/PDF attachments from the summarized slice now that summary
        // generation succeeded and we are about to commit, appending deterministic path references
        // so recovery never depends on the model repeating them.
        var offloadedNotes = await OffloadAttachmentsFromSliceAsync(
            oldMessages, options, protectedSet, sessionId, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        string header = chunkCount > 1
            ? $"{SummaryHeaderPrefix} — {oldMessages.Count} messages compacted in {chunkCount} chunks]"
            : $"{SummaryHeaderPrefix} — {oldMessages.Count} messages compacted]";

        var summaryText = AppendOffloadedAttachmentNotes($"{header}\n{summary}", offloadedNotes);
        var compactedMessages = new List<ChatMessage>
        {
            new ChatMessage(ChatRole.Assistant, summaryText)
        };

        foreach (var msg in recentMessages)
            compactedMessages.Add(msg);

        return (true, RestoreProtectedMessages(compactedMessages, protectedMessages),
            oldMessages.Count, tokensElided);
    }

    /// <summary>
    /// Token budget for the verbatim tail retained by compaction: the smaller of
    /// <see cref="AgentOptions.CompactionRetainTokens"/> and half the compaction threshold
    /// (which guarantees a full half-threshold of headroom after compacting). At least 1.
    /// </summary>
    private static long RetainBudget(AgentOptions options)
    {
        long threshold = (long)(options.MaxContextTokens * options.CompactionThreshold);
        long cap = Math.Max(1, threshold / 2);
        return Math.Max(1, Math.Min(options.CompactionRetainTokens, cap));
    }

    /// <summary>
    /// Computes the split index for a token-budgeted retained tail: walks from the newest
    /// message backwards until adding one more would exceed <paramref name="budgetTokens"/>,
    /// but never keeps fewer than <paramref name="minKeep"/> messages. Returns 0 when the whole
    /// slice fits the budget (nothing worth compacting).
    /// </summary>
    private static int TokenBudgetSplitIndex(IList<ChatMessage> slice, long budgetTokens, int minKeep)
    {
        long tokens = 0;
        int kept = 0;
        for (int i = slice.Count - 1; i >= 0; i--)
        {
            long t = UsageEstimator.EstimateMessagesTokens(new[] { slice[i] });
            if (kept >= minKeep && tokens + t > budgetTokens) break;
            tokens += t;
            kept++;
        }
        return slice.Count - kept;
    }

    /// <summary>Smallest tool-result body (in characters) considered worthwhile to elide.</summary>
    private const int MinElideChars = 256;

    /// <summary>
    /// Side-effect-free elision planner: replaces bulky tool-result bodies and image/PDF
    /// attachments in <paramref name="slice"/> with default one-line stubs so headroom can be
    /// evaluated without invoking any external offload hook.
    /// </summary>
    private static (List<ChatMessage> Messages, long TokensReclaimed, int ItemsElided) PlanElision(
        IReadOnlyList<ChatMessage> slice,
        HashSet<ChatMessage>? protectedSet)
    {
        var callInfo = BuildToolCallInfoMap(slice);
        var result = new List<ChatMessage>(slice.Count);
        long reclaimed = 0;
        int elided = 0;
        foreach (var msg in slice)
        {
            var isProtected = protectedSet is not null && protectedSet.Contains(msg);

            List<AIContent>? rebuilt = null;
            for (int i = 0; i < msg.Contents.Count; i++)
            {
                var content = msg.Contents[i];
                switch (content)
                {
                    case FunctionResultContent fr when !isProtected && UsageEstimator.EstimateResultLength(fr) >= MinElideChars:
                        var (name, hint) = callInfo.TryGetValue(fr.CallId ?? string.Empty, out var info)
                            ? info
                            : ("tool", (string?)null);
                        long original = UsageEstimator.EstimateResultLength(fr);
                        string stub = $"[tool result elided: {name}{(hint is null ? string.Empty : "(" + hint + ")")} - {original} chars - re-run the tool to see the contents]";
                        reclaimed += Math.Max(0, original - stub.Length) / 4;
                        elided++;
                        (rebuilt ??= new List<AIContent>(msg.Contents))[i] = new FunctionResultContent(fr.CallId ?? string.Empty, stub)
                        {
                            AdditionalProperties = RuntimeContextMetadata.CopyUnreservedAdditionalProperties(fr.AdditionalProperties),
                        };
                        break;
                    case DataContent dc when !isProtected && UsageEstimator.IsImageOrPdf(dc):
                        reclaimed += UsageEstimator.EstimateAttachmentTokens(dc);
                        elided++;
                        (rebuilt ??= new List<AIContent>(msg.Contents))[i] =
                            new TextContent($"[{NormalizeMediaTypeForStub(dc.MediaType)} attachment elided - re-attach if needed]");
                        break;
                }
            }

            result.Add(isProtected || rebuilt is null ? msg : CloneRebuiltMessage(msg, rebuilt));
        }

        return (result, reclaimed, elided);
    }

    /// <summary>
    /// Commits elision after checkpointing, invoking <see cref="AgentOptions.OnElideAttachmentAsync"/>
    /// with detached <see cref="DataContent"/> copies and embedding validated offload paths into
    /// replacement stubs.
    /// </summary>
    private async Task<List<ChatMessage>> ApplyElisionWithOffloadAsync(
        IReadOnlyList<ChatMessage> slice,
        AgentOptions options,
        HashSet<ChatMessage>? protectedSet,
        string? sessionId,
        CancellationToken ct)
    {
        var callInfo = BuildToolCallInfoMap(slice);
        var result = new List<ChatMessage>(slice.Count);
        foreach (var msg in slice)
        {
            var isProtected = protectedSet is not null && protectedSet.Contains(msg);

            List<AIContent>? rebuilt = null;
            for (int i = 0; i < msg.Contents.Count; i++)
            {
                var content = msg.Contents[i];
                switch (content)
                {
                    case FunctionResultContent fr when !isProtected && UsageEstimator.EstimateResultLength(fr) >= MinElideChars:
                        var (name, hint) = callInfo.TryGetValue(fr.CallId ?? string.Empty, out var info)
                            ? info
                            : ("tool", (string?)null);
                        long original = UsageEstimator.EstimateResultLength(fr);
                        string stub = $"[tool result elided: {name}{(hint is null ? string.Empty : "(" + hint + ")")} - {original} chars - re-run the tool to see the contents]";
                        (rebuilt ??= new List<AIContent>(msg.Contents))[i] = new FunctionResultContent(fr.CallId ?? string.Empty, stub)
                        {
                            AdditionalProperties = RuntimeContextMetadata.CopyUnreservedAdditionalProperties(fr.AdditionalProperties),
                        };
                        break;
                    case DataContent dc when !isProtected && UsageEstimator.IsImageOrPdf(dc):
                        var savedPath = await InvokeOffloadHookAsync(dc, options, sessionId, ct).ConfigureAwait(false);
                        var stubText = savedPath is not null
                            ? FormatOffloadedAttachmentStub(dc, savedPath)
                            : $"[{NormalizeMediaTypeForStub(dc.MediaType)} attachment elided - re-attach if needed]";
                        (rebuilt ??= new List<AIContent>(msg.Contents))[i] = new TextContent(stubText);
                        break;
                }
            }

            result.Add(isProtected || rebuilt is null ? msg : CloneRebuiltMessage(msg, rebuilt));
        }

        return result;
    }

    private async Task<List<string>> OffloadAttachmentsFromSliceAsync(
        IReadOnlyList<ChatMessage> slice,
        AgentOptions options,
        HashSet<ChatMessage>? protectedSet,
        string? sessionId,
        CancellationToken ct)
    {
        var notes = new List<string>();
        if (options.OnElideAttachmentAsync is null)
            return notes;

        foreach (var msg in slice)
        {
            if (protectedSet is not null && protectedSet.Contains(msg))
                continue;

            foreach (var content in msg.Contents)
            {
                if (content is DataContent dc && UsageEstimator.IsImageOrPdf(dc))
                {
                    var savedPath = await InvokeOffloadHookAsync(dc, options, sessionId, ct).ConfigureAwait(false);
                    if (savedPath is not null)
                        notes.Add(FormatOffloadedAttachmentStub(dc, savedPath));
                }
            }
        }

        return notes;
    }

    private static readonly AsyncLocal<string?> CompactingSessionId = new();

    /// <summary>
    /// The <see cref="AgentSession.SessionId"/> of the session currently being compacted while
    /// <see cref="AgentOptions.OnElideAttachmentAsync"/> is executing, or <see langword="null"/>
    /// outside a compaction offload callback or when compacting a stateless live message list.
    /// Hosts can use this to verify session identity before writing offloaded attachments.
    /// </summary>
    public static string? CurrentCompactingSessionId => CompactingSessionId.Value;

    private async Task<string?> InvokeOffloadHookAsync(
        DataContent original,
        AgentOptions options,
        string? sessionId,
        CancellationToken ct)
    {
        if (options.OnElideAttachmentAsync is not { } offload)
            return null;

        ct.ThrowIfCancellationRequested();
        var detached = CloneDetachedDataContent(original);
        var previousSessionId = CompactingSessionId.Value;
        CompactingSessionId.Value = sessionId;
        string? candidate;
        try
        {
            candidate = await offload(detached, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Attachment offload hook failed during compaction for {MediaType}", original.MediaType);
            return null;
        }
        finally
        {
            CompactingSessionId.Value = previousSessionId;
        }

        ct.ThrowIfCancellationRequested();
        var sanitized = ImageAttachmentValidation.SanitizeOffloadPath(candidate);
        if (candidate is not null && !string.IsNullOrWhiteSpace(candidate) && sanitized is null)
        {
            _logger.LogWarning("Attachment offload hook returned an unsafe display path; ignoring.");
        }
        return sanitized;
    }

    private static DataContent CloneDetachedDataContent(DataContent original)
    {
        var bytes = original.Data.ToArray();
        var mediaType = (original.MediaType ?? string.Empty).Trim();
        return new DataContent(bytes, mediaType)
        {
            Name = ImageAttachmentValidation.SanitizeDisplayName(original.Name),
        };
    }

    private static Dictionary<string, (string Name, string? Hint)> BuildToolCallInfoMap(IReadOnlyList<ChatMessage> slice)
    {
        var callInfo = new Dictionary<string, (string Name, string? Hint)>(StringComparer.Ordinal);
        foreach (var msg in slice)
        foreach (var fc in msg.Contents.OfType<FunctionCallContent>())
            if (fc.CallId is { } id && !callInfo.ContainsKey(id))
                callInfo[id] = (fc.Name ?? "tool", FormatArgumentsHint(fc.Arguments));
        return callInfo;
    }

    private static ChatMessage CloneRebuiltMessage(ChatMessage msg, List<AIContent> rebuilt) =>
        new(msg.Role, rebuilt)
        {
            AuthorName = msg.AuthorName,
            MessageId = msg.MessageId,
            CreatedAt = msg.CreatedAt,
            AdditionalProperties = RuntimeContextMetadata.CopyAllAdditionalProperties(msg.AdditionalProperties),
        };

    private static string NormalizeMediaTypeForStub(string? mediaType)
    {
        var mt = (mediaType ?? "application/octet-stream").Trim().ToLowerInvariant();
        return ImageAttachmentValidation.SanitizeDisplayName(mt.Replace('/', '_')) is null
            ? "attachment"
            : mt;
    }

    private static string FormatOffloadedAttachmentStub(DataContent dc, string savedPath)
    {
        var displayName = ImageAttachmentValidation.SanitizeDisplayName(dc.Name);
        var namePart = displayName is null ? string.Empty : $"'{displayName}' ";
        return $"[{NormalizeMediaTypeForStub(dc.MediaType)} attachment {namePart}moved to '{savedPath}' - re-attach or delegate to a vision sub-agent if needed]";
    }

    private static string AppendOffloadedAttachmentNotes(string summaryText, List<string> offloadedNotes)
    {
        if (offloadedNotes.Count == 0)
            return summaryText;

        var sb = new StringBuilder(summaryText.Length + 64 * offloadedNotes.Count);
        sb.Append(summaryText);
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("[Offloaded attachments]");
        foreach (var note in offloadedNotes)
        {
            sb.Append("- ");
            sb.AppendLine(note);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Estimates tokens for the text-only prompt produced by <see cref="BuildSummaryPrompt"/>.</summary>
    private static long EstimateSummaryPromptTokens(IReadOnlyList<ChatMessage> messages)
    {
        long chars = 0;
        foreach (var msg in messages)
        {
            if (msg is null) continue;
            var text = msg.Text;
            if (!string.IsNullOrEmpty(text))
                chars += Math.Min(text.Length, 2000) + 16;
            else
                chars += 16;
        }
        return chars / 4;
    }

    /// <summary>Renders a short, single-line argument hint (truncated at 80 characters) for elision stubs.</summary>
    private static string? FormatArgumentsHint(IDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0) return null;
        var sb = new StringBuilder();
        foreach (var (key, value) in arguments)
        {
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(key).Append('=').Append(value);
            if (sb.Length >= 80) break;
        }
        var text = sb.ToString();
        return text.Length <= 80 ? text : text[..80] + "...";
    }

    private static long EstimateTokens(IList<ChatMessage> messages)
        => UsageEstimator.EstimateMessagesTokens(messages);

    private async Task<(bool success, string summary, int chunkCount)> SummarizeInChunksAsync(
        IList<ChatMessage> oldMessages,
        int budgetTokens,
        AgentOptions options,
        bool substituteNullSummary,
        UsageRecorder recorder,
        CancellationToken ct)
    {
        var chunks = new List<List<ChatMessage>>();
        var currentChunk = new List<ChatMessage>();

        foreach (var msg in oldMessages)
        {
            if (currentChunk.Count == 0)
            {
                // Always start a new chunk with this message. If the message itself
                // is over budget, it'll land in its own single-element chunk —
                // unavoidable since we have to send it to the compaction model.
                currentChunk.Add(msg);
            }
            else
            {
                // Greedy: would adding this message exceed the summary-prompt text budget?
                var candidateTokens = EstimateSummaryPromptTokens(currentChunk.Append(msg).ToList());
                if (candidateTokens <= budgetTokens)
                {
                    currentChunk.Add(msg);
                }
                else
                {
                    // Close current chunk (it's within budget) and start a new one
                    // with this message.
                    chunks.Add(currentChunk);
                    currentChunk = new List<ChatMessage> { msg };
                }
            }
        }

        if (currentChunk.Count > 0)
        {
            chunks.Add(currentChunk);
        }

        // One recording wrapper for the whole chunked operation: every chunk's call is recorded
        // exactly once (a throwing chunk call records a zero-token call) under
        // UsageSource.Compaction with the compaction client's model.
        var recordingClient = CreateRecordingClient(recorder);

        var summaries = new List<string>();
        foreach (var chunk in chunks)
        {
            string? raw;
            try
            {
                var promptText = BuildSummaryPrompt(chunk);
                var promptMessages = new List<ChatMessage>
                {
                    new ChatMessage(ChatRole.User, promptText)
                };

                var response = await recordingClient.GetResponseAsync(promptMessages, cancellationToken: ct);
                raw = response.Text;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Caller cancellation stops the chunk loop immediately: no fallback text and
                // no further chunk calls. A client-originated OperationCanceledException while
                // ct is NOT cancelled (e.g. an HTTP timeout) still falls through to the
                // failure handling below.
                throw;
            }
            catch (System.Exception ex)
            {
                if (!substituteNullSummary)
                    return (false, string.Empty, 0);

                _logger.LogWarning(ex, "Chunk summarization failed, using fallback");
                raw = "No summary available for this section.";
            }

            if (string.IsNullOrWhiteSpace(raw))
            {
                if (!substituteNullSummary)
                    return (false, string.Empty, 0);
                raw = "No summary available for this section.";
            }

            summaries.Add(raw!);
        }

        var combinedSummary = string.Join("\n\n", summaries);
        return (true, combinedSummary, chunks.Count);
    }

    private static string BuildSummaryPrompt(IList<ChatMessage> messages)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Summarize the following conversation history concisely. Preserve:");
        sb.AppendLine("- Key decisions made and their rationale");
        sb.AppendLine("- Important findings and discoveries");
        sb.AppendLine("- Current state and progress");
        sb.AppendLine("- Any unresolved issues or pending work");
        sb.AppendLine("- File paths and code changes mentioned");
        sb.AppendLine();
        sb.AppendLine("Omit tool call details (read_file, grep, etc.) — only keep their results if important.");
        sb.AppendLine();

        foreach (var msg in messages)
        {
            var text = msg.Text;
            if (string.IsNullOrWhiteSpace(text))
            {
                // Summarize tool calls briefly
                var toolCalls = msg.Contents.OfType<FunctionCallContent>().ToList();
                if (toolCalls.Count > 0)
                {
                    var names = string.Join(", ", toolCalls.Select(tc => tc.Name));
                    sb.AppendLine($"[{msg.Role}] Tool calls: {names}");
                    continue;
                }

                var toolResults = msg.Contents.OfType<FunctionResultContent>().ToList();
                if (toolResults.Count > 0)
                {
                    sb.AppendLine($"[{msg.Role}] Tool results returned");
                    continue;
                }
            }

            if (!string.IsNullOrWhiteSpace(text))
            {
                // Truncate very long messages
                var truncated = text.Length > 2000 ? text.Substring(0, 2000) + "..." : text;
                sb.AppendLine($"[{msg.Role}] {truncated}");
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Pairs the <c>Before</c>/<c>After</c> notifications of one compaction attempt. The scope is
    /// created without firing anything: <c>CompactMessageSliceAsync</c> and the cache-friendly path
    /// fire <see cref="BeginAsync"/> only once they know compaction will actually be committed
    /// (and whether elision alone is enough), so the reason is correct for both phases.
    /// </summary>
    private sealed class CompactionCheckpointScope(
        ContextCompactor owner,
        AgentSession? session,
        AgentOptions options,
        CompactionCheckpointReason reason)
    {
        private AgentSession? _beforeSnapshot;
        private bool _started;
        private bool _closed;

        // Without a host hook the scope is deliberately inert: serializing the full history twice
        // per compaction would be a large, silent cost for callers that never use checkpoints.
        private bool Enabled => options.OnCompactionCheckpointAsync is not null;

        public CompactionCheckpointReason Reason { get; private set; } = reason;

        public async Task BeginAsync(
            IList<ChatMessage> authoritative,
            CompactionCheckpointReason finalReason,
            CancellationToken ct)
        {
            if (!Enabled || _started)
                return;
            _started = true;
            Reason = finalReason;
            _beforeSnapshot = CompactionSnapshot.Create(session, authoritative);
            await owner.NotifyCheckpointAsync(new CompactionCheckpoint
            {
                Phase = CompactionCheckpointPhase.Before,
                Reason = Reason,
                SessionId = _beforeSnapshot.SessionId,
                Messages = _beforeSnapshot.MessageHistory.ToArray(),
                SessionSnapshot = _beforeSnapshot,
            }, options, ct).ConfigureAwait(false);
        }

        public async Task CompleteAsync(
            IList<ChatMessage> afterMessages,
            CompactionResult result,
            CancellationToken ct)
        {
            if (!Enabled || !_started || _closed)
                return;
            _closed = true;
            var snapshot = CompactionSnapshot.Create(session, afterMessages);
            await owner.NotifyCheckpointAsync(new CompactionCheckpoint
            {
                Phase = CompactionCheckpointPhase.After,
                Reason = Reason,
                SessionId = snapshot.SessionId,
                Messages = snapshot.MessageHistory.ToArray(),
                SessionSnapshot = snapshot,
                Result = result,
            }, options, ct).ConfigureAwait(false);
        }

        public async Task AbortAsync(string error)
        {
            if (!Enabled || !_started || _closed || _beforeSnapshot is null)
                return;
            _closed = true;
            await owner.NotifyCheckpointAsync(new CompactionCheckpoint
            {
                Phase = CompactionCheckpointPhase.After,
                Reason = Reason,
                SessionId = _beforeSnapshot.SessionId,
                Messages = _beforeSnapshot.MessageHistory.ToArray(),
                SessionSnapshot = _beforeSnapshot,
                Result = null,
                Error = BoundError(error),
            }, options, CancellationToken.None).ConfigureAwait(false);
        }

        private static string BoundError(string? text)
        {
            if (string.IsNullOrEmpty(text))
                return "Compaction did not produce a summary.";
            var clean = new string(text.Where(ch => !char.IsControl(ch)).ToArray());
            return clean.Length <= 200 ? clean : clean[..200] + "...";
        }
    }

    /// <summary>
    /// Adjusts the split point so that tool result messages at the start of the "recent"
    /// portion are moved into the "old" portion. This prevents orphaned tool results
    /// (role=tool without a preceding assistant tool_calls) which crash some LLM APIs.
    /// </summary>
    /// <param name="messages">Message sequence whose split boundary is to be adjusted.</param>
    /// <param name="splitPoint">Requested boundary index; negative values become zero.</param>
    /// <returns>The adjusted boundary, advanced past tool-result messages at its start and capped at the message count.</returns>
    public static int AdjustSplitPoint(IList<ChatMessage> messages, int splitPoint)
    {
        if (splitPoint < 0) splitPoint = 0;
        if (splitPoint >= messages.Count) return messages.Count;

        // Move the split forward past any tool result messages at the boundary
        while (splitPoint < messages.Count &&
               messages[splitPoint].Contents.OfType<FunctionResultContent>().Any())
        {
            splitPoint++;
        }

        return splitPoint;
    }
}
