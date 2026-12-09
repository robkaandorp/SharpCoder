using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace SharpCoder;

/// <summary>
/// Execution-attempt-scoped timing and runtime-context state for the SDK-owned
/// <see cref="FunctionInvokingChatClient"/> loop. Records per-invocation tool durations correlated
/// by <c>(Iteration, FunctionCallIndex)</c>, produces shallow stamped outbound copies for every
/// loop-generated tool batch without ever mutating tool-owned or caller-owned messages, and builds
/// clean stamped copies for committing into <see cref="AgentSession.MessageHistory"/>.
/// </summary>
internal sealed class SdkToolLoopRuntimeAttemptState
{
    private readonly record struct StampedSlot(string CallId, string Footer, long ElapsedMs);

    private readonly AgentOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly long _turnStartTimestamp;
    private readonly DateTime _turnStartLocalDate;
    private readonly object _sync = new();
    private readonly Dictionary<int, TimeSpan> _currentBatchTimings = new();
    private readonly List<List<StampedSlot>> _stampedBatches = new();

    private long _anchorTokens;
    private int _accountedMessageCount;
    private int _initialMessageCount;
    private int _lastSentMessageCount;
    private int _lastSentNonSystemCount;
    private int _requestCount;

    public SdkToolLoopRuntimeAttemptState(
        AgentOptions options,
        TimeProvider timeProvider,
        long initialAnchorTokens,
        int initialAccountedCount,
        long turnStartTimestamp,
        DateTime turnStartLocalDate)
    {
        _options = options;
        _timeProvider = timeProvider;
        _anchorTokens = initialAnchorTokens;
        _accountedMessageCount = initialAccountedCount;
        _turnStartTimestamp = turnStartTimestamp;
        _turnStartLocalDate = turnStartLocalDate;
    }

    public long LastReportedInputTokens { get; private set; }
    public int LastReportedNonSystemCount { get; private set; }

    public void Reset(long initialAnchorTokens, int initialAccountedCount)
    {
        lock (_sync)
        {
            _currentBatchTimings.Clear();
            _stampedBatches.Clear();
            _anchorTokens = initialAnchorTokens;
            _accountedMessageCount = initialAccountedCount;
            _initialMessageCount = 0;
            _lastSentMessageCount = 0;
            _lastSentNonSystemCount = 0;
            _requestCount = 0;
            LastReportedInputTokens = 0;
            LastReportedNonSystemCount = 0;
        }
    }

    /// <summary>
    /// Clones a <see cref="FunctionResultContent"/> returned directly by a custom tool so neither
    /// M.E.AI nor SharpCoder can mutate or reuse a tool-owned singleton instance across invocations.
    /// </summary>
    public static FunctionResultContent CloneToolReturnedResult(FunctionResultContent original)
    {
        return new FunctionResultContent(original.CallId, original.Result)
        {
            Exception = original.Exception,
            Annotations = original.Annotations,
            AdditionalProperties = RuntimeContextMetadata.CopyUnreservedAdditionalProperties(
                original.AdditionalProperties)
        };
    }

    public void RecordToolTiming(int functionCallIndex, TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
            elapsed = TimeSpan.Zero;

        lock (_sync)
        {
            _currentBatchTimings[functionCallIndex] = elapsed;
        }
    }

    public IReadOnlyList<ChatMessage> OnOutboundRequest(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options,
        UsageRecordingChatClient recordingClient)
    {
        lock (_sync)
        {
            if (_requestCount > 0 && recordingClient.LastRoundInputTokens is > 0)
            {
                _anchorTokens = recordingClient.LastRoundInputTokens.Value;
                _accountedMessageCount = _lastSentMessageCount;
                LastReportedInputTokens = _anchorTokens;
                LastReportedNonSystemCount = _lastSentNonSystemCount;
            }

            recordingClient.ResetRoundInputTokens();

            if (_requestCount == 0)
            {
                _initialMessageCount = messages.Count;
                _lastSentMessageCount = messages.Count;
                _lastSentNonSystemCount = CountNonSystem(messages);
                _requestCount = 1;
                return messages;
            }

            var isContinuation = messages.Count < _initialMessageCount
                || (!string.IsNullOrEmpty(options?.ConversationId) && messages.Count <= _lastSentMessageCount);

            IReadOnlyList<ChatMessage> outbound;
            if (isContinuation)
            {
                outbound = StampContinuationRequestLocked(messages);
                _lastSentMessageCount = messages.Count;
                // Continuation payloads only contain the delta, not the full history prefix.
                _lastSentNonSystemCount = 0;
            }
            else
            {
                outbound = StampFullHistoryRequestLocked(messages);
                _lastSentMessageCount = messages.Count;
                _lastSentNonSystemCount = CountNonSystem(messages);
            }

            _requestCount++;
            return outbound;
        }
    }

    public void CaptureFinalRoundTokens(UsageRecordingChatClient recordingClient)
    {
        lock (_sync)
        {
            if (recordingClient.LastRoundInputTokens is > 0)
            {
                LastReportedInputTokens = recordingClient.LastRoundInputTokens.Value;
                LastReportedNonSystemCount = _lastSentNonSystemCount;
            }
        }
    }

    /// <summary>
    /// Builds the response message list to commit into <see cref="AgentSession.MessageHistory"/>,
    /// replacing loop-produced <see cref="ChatRole.Tool"/> messages with fresh shallow copies that
    /// carry their frozen runtime footers without mutating tool-owned or M.E.AI-owned objects.
    /// Tool calls whose loop ended via <see cref="FunctionInvocationContext.Terminate"/> (no
    /// follow-up outbound request) still receive a short <c>[took ...]</c> footer.
    /// </summary>
    public List<ChatMessage> BuildCommittedResponseMessages(IList<ChatMessage> responseMessages)
    {
        lock (_sync)
        {
            var committed = new List<ChatMessage>(responseMessages.Count);
            var batchIndex = 0;
            var i = 0;
            while (i < responseMessages.Count)
            {
                var msg = responseMessages[i];
                if (msg is null || msg.Role == ChatRole.System)
                {
                    i++;
                    continue;
                }

                if (msg.Role != ChatRole.Tool)
                {
                    committed.Add(msg);
                    i++;
                    continue;
                }

                // Group one contiguous run of ChatRole.Tool messages into a single batch.
                var runEnd = i;
                while (runEnd < responseMessages.Count
                    && responseMessages[runEnd] is not null
                    && responseMessages[runEnd].Role == ChatRole.Tool)
                {
                    runEnd++;
                }

                var hasStampedBatch = batchIndex < _stampedBatches.Count;
                var stampedBatch = hasStampedBatch ? _stampedBatches[batchIndex] : null;
                var slot = 0;

                for (var m = i; m < runEnd; m++)
                {
                    var toolMsg = responseMessages[m];
                    var clonedContents = new List<AIContent>(toolMsg.Contents.Count);
                    foreach (var content in toolMsg.Contents)
                    {
                        if (content is FunctionResultContent frc)
                        {
                            string footer;
                            long elapsedMs;
                            if (stampedBatch is not null && slot < stampedBatch.Count)
                            {
                                footer = stampedBatch[slot].Footer;
                                elapsedMs = stampedBatch[slot].ElapsedMs;
                            }
                            else
                            {
                                var elapsed = TakeCurrentBatchTimingOrZeroLocked(slot);
                                footer = RuntimeContextFormatter.FormatToolShortFooter(elapsed);
                                elapsedMs = (long)elapsed.TotalMilliseconds;
                            }

                            var clonedFrc = CloneAndStampFunctionResult(frc, footer, elapsedMs);
                            clonedContents.Add(clonedFrc);
                            slot++;
                        }
                        else
                        {
                            clonedContents.Add(content);
                        }
                    }

                    committed.Add(CloneMessageShell(toolMsg, clonedContents));
                }

                batchIndex++;
                i = runEnd;
            }

            return committed;
        }
    }

    private IReadOnlyList<ChatMessage> StampContinuationRequestLocked(IReadOnlyList<ChatMessage> messages)
    {
        var tailStart = messages.Count;
        while (tailStart > 0 && messages[tailStart - 1].Role == ChatRole.Tool)
            tailStart--;

        if (tailStart >= messages.Count)
            return messages;

        var slots = CollectToolSlots(messages, tailStart, messages.Count);
        if (slots.Count == 0)
            return messages;

        var batchIndex = _stampedBatches.Count;
        var batch = CreateBatchFootersLocked(
            messages,
            slots,
            iteration: batchIndex + 1,
            accountedMessageCount: 0,
            forceApproximate: true);
        _stampedBatches.Add(batch);

        var rewritten = new List<ChatMessage>(messages);
        ApplyBatchToMessageRange(rewritten, tailStart, messages.Count, batch);
        return rewritten;
    }

    private IReadOnlyList<ChatMessage> StampFullHistoryRequestLocked(IReadOnlyList<ChatMessage> messages)
    {
        List<ChatMessage>? rewritten = null;
        var batchIndex = 0;
        var i = Math.Min(_initialMessageCount, messages.Count);

        while (i < messages.Count)
        {
            if (messages[i].Role != ChatRole.Tool)
            {
                i++;
                continue;
            }

            var runEnd = i;
            while (runEnd < messages.Count && messages[runEnd].Role == ChatRole.Tool)
                runEnd++;

            var slots = CollectToolSlots(messages, i, runEnd);
            if (slots.Count > 0)
            {
                List<StampedSlot> batch;
                if (batchIndex < _stampedBatches.Count)
                {
                    batch = _stampedBatches[batchIndex];
                }
                else
                {
                    batch = CreateBatchFootersLocked(
                        messages,
                        slots,
                        iteration: batchIndex + 1,
                        accountedMessageCount: _accountedMessageCount,
                        forceApproximate: false);
                    _stampedBatches.Add(batch);
                }

                rewritten ??= new List<ChatMessage>(messages);
                ApplyBatchToMessageRange(rewritten, i, runEnd, batch);
                batchIndex++;
            }

            i = runEnd;
        }

        return rewritten ?? messages;
    }

    private List<StampedSlot> CreateBatchFootersLocked(
        IReadOnlyList<ChatMessage> messages,
        List<FunctionResultContent> slots,
        int iteration,
        int accountedMessageCount,
        bool forceApproximate)
    {
        // Place the full runtime footer on the final projectable tool result in the batch
        // (falling back to the last item if none is projectable) so a trailing POCO does not hide
        // turn, wall-clock, context pressure, and budget cues from the model.
        var fullFooterIndex = slots.Count - 1;
        for (var idx = slots.Count - 1; idx >= 0; idx--)
        {
            if (RuntimeContextProjection.TryExtractProjectableString(slots[idx].Result, out _))
            {
                fullFooterIndex = idx;
                break;
            }
        }

        var batch = new List<StampedSlot>(slots.Count);
        for (var idx = 0; idx < slots.Count; idx++)
        {
            var frc = slots[idx];
            var elapsed = TakeCurrentBatchTimingOrZeroLocked(idx);
            var elapsedMs = (long)elapsed.TotalMilliseconds;
            var footer = idx == fullFooterIndex
                ? RuntimeContextFormatter.FormatToolFullFooter(
                    _options,
                    messages,
                    _anchorTokens,
                    accountedMessageCount,
                    elapsed,
                    _turnStartTimestamp,
                    _turnStartLocalDate,
                    iteration,
                    RuntimeBudgetMode.SdkRounds,
                    _timeProvider,
                    forceApproximate: forceApproximate)
                : RuntimeContextFormatter.FormatToolShortFooter(elapsed);

            batch.Add(new StampedSlot(frc.CallId ?? string.Empty, footer, elapsedMs));
        }

        _currentBatchTimings.Clear();
        return batch;
    }

    private TimeSpan TakeCurrentBatchTimingOrZeroLocked(int callIndex)
    {
        return _currentBatchTimings.TryGetValue(callIndex, out var elapsed)
            ? elapsed
            : TimeSpan.Zero;
    }

    private static List<FunctionResultContent> CollectToolSlots(
        IReadOnlyList<ChatMessage> messages,
        int start,
        int end)
    {
        var slots = new List<FunctionResultContent>();
        for (var m = start; m < end; m++)
        {
            foreach (var content in messages[m].Contents)
            {
                if (content is FunctionResultContent frc)
                    slots.Add(frc);
            }
        }
        return slots;
    }

    private static void ApplyBatchToMessageRange(
        List<ChatMessage> target,
        int start,
        int end,
        List<StampedSlot> batch)
    {
        var slot = 0;
        for (var m = start; m < end; m++)
        {
            var original = target[m];
            var clonedContents = new List<AIContent>(original.Contents.Count);
            foreach (var content in original.Contents)
            {
                if (content is FunctionResultContent frc && slot < batch.Count)
                {
                    var stamped = batch[slot++];
                    clonedContents.Add(CloneAndStampFunctionResult(frc, stamped.Footer, stamped.ElapsedMs));
                }
                else
                {
                    clonedContents.Add(content);
                }
            }
            target[m] = CloneMessageShell(original, clonedContents);
        }
    }

    private static FunctionResultContent CloneAndStampFunctionResult(
        FunctionResultContent original,
        string footer,
        long elapsedMs)
    {
        var copy = new FunctionResultContent(original.CallId, original.Result)
        {
            Exception = original.Exception,
            Annotations = original.Annotations,
            AdditionalProperties = RuntimeContextMetadata.CopyUnreservedAdditionalProperties(
                original.AdditionalProperties)
        };
        RuntimeContextMetadata.StampFunctionResult(copy, footer, elapsedMs);
        return copy;
    }

    private static ChatMessage CloneMessageShell(ChatMessage original, IList<AIContent> contents)
    {
        return new ChatMessage(original.Role, contents)
        {
            AuthorName = original.AuthorName,
            MessageId = original.MessageId,
            CreatedAt = original.CreatedAt,
            AdditionalProperties = RuntimeContextMetadata.CopyAllAdditionalProperties(original.AdditionalProperties)
        };
    }

    private static int CountNonSystem(IReadOnlyList<ChatMessage> messages)
    {
        var start = messages.Count > 0 && messages[0].Role == ChatRole.System ? 1 : 0;
        return Math.Max(0, messages.Count - start);
    }
}

/// <summary>
/// Sits immediately below <see cref="FunctionInvokingChatClient"/> and above
/// <see cref="RuntimeContextProjectingChatClient"/> to stamp SDK-loop tool results with
/// runtime-context footers before outbound wire projection, without mutating input messages.
/// </summary>
internal sealed class SdkToolLoopRuntimeStampingClient : DelegatingChatClient
{
    private readonly SdkToolLoopRuntimeAttemptState _state;
    private readonly UsageRecordingChatClient _recordingClient;

    public SdkToolLoopRuntimeStampingClient(
        IChatClient innerClient,
        SdkToolLoopRuntimeAttemptState state,
        UsageRecordingChatClient recordingClient)
        : base(innerClient)
    {
        _state = state;
        _recordingClient = recordingClient;
    }

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var materialized = Materialize(messages);
        var outbound = _state.OnOutboundRequest(materialized, options, _recordingClient);
        return InnerClient.GetResponseAsync(outbound, options, cancellationToken);
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var materialized = Materialize(messages);
        var outbound = _state.OnOutboundRequest(materialized, options, _recordingClient);
        return InnerClient.GetStreamingResponseAsync(outbound, options, cancellationToken);
    }

    private static IReadOnlyList<ChatMessage> Materialize(IEnumerable<ChatMessage> messages)
    {
        if (messages is IReadOnlyList<ChatMessage> list)
            return list;

        var copy = new List<ChatMessage>();
        foreach (var msg in messages)
            copy.Add(msg);
        return copy;
    }
}
