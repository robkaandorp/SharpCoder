using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder;

namespace SharpCoder.Tests;

public class CompactionCheckpointTests
{
    private sealed class FixedSummaryClient(string summary = "Summary of prior conversation.") : IChatClient
    {
        public int CallCount { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, summary)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ThrowingClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("API error");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class CancellingClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new OperationCanceledException(cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static AgentSession LargeSession(int count)
    {
        var session = AgentSession.Create();
        for (var i = 0; i < count; i++)
        {
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"message {i}: " + new string('x', 120)));
        }
        return session;
    }

    private static AgentOptions SmallContextOptions(
        Func<CompactionCheckpoint, CancellationToken, ValueTask>? hook = null) => new()
    {
        MaxContextTokens = 200,
        CompactionRetainTokens = 100,
        CompactionRetainRecent = 2,
        OnCompactionCheckpointAsync = hook,
    };

    private static List<CompactionCheckpoint> RecordHook()
    {
        var recorded = new List<CompactionCheckpoint>();
        return recorded;
    }

    private static Func<CompactionCheckpoint, CancellationToken, ValueTask> Hook(
        List<CompactionCheckpoint> recorded) =>
        (checkpoint, _) =>
        {
            recorded.Add(checkpoint);
            return ValueTask.CompletedTask;
        };

    [Fact]
    public async Task CompactIfNeeded_Threshold_FiresBeforeAndAfterWithDeepCopiedHistory()
    {
        var client = new FixedSummaryClient();
        var compactor = new ContextCompactor(client);
        var session = LargeSession(20);
        var originalCount = session.MessageHistory.Count;
        var originalFirstText = session.MessageHistory[0].Text;
        var recorded = RecordHook();

        var result = await compactor.CompactIfNeededAsync(
            session, SmallContextOptions(Hook(recorded)), TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Equal(2, recorded.Count);
        var before = recorded[0];
        var after = recorded[1];
        Assert.Equal(CompactionCheckpointPhase.Before, before.Phase);
        Assert.Equal(CompactionCheckpointPhase.After, after.Phase);
        Assert.Equal(CompactionCheckpointReason.Threshold, before.Reason);
        Assert.Equal(CompactionCheckpointReason.Threshold, after.Reason);
        Assert.Equal(session.SessionId, before.SessionId);
        Assert.Equal(originalCount, before.Messages.Count);
        Assert.All(before.Messages, m => Assert.NotEqual(ChatRole.System, m.Role));
        Assert.Equal(originalFirstText, before.Messages[0].Text);
        Assert.Null(before.Result);
        Assert.NotNull(after.Result);
        Assert.True(after.Succeeded);
        Assert.False(after.Aborted);
        Assert.True(after.Result!.MessagesBefore > after.Result.MessagesAfter);
        Assert.Equal(after.Messages.Count, after.SessionSnapshot.MessageHistory.Count);
        Assert.Equal(before.SessionSnapshot.SessionId, after.SessionSnapshot.SessionId);
        Assert.Equal(before.SessionSnapshot.InputTokensUsed, after.SessionSnapshot.InputTokensUsed);

        // The hook receives detached copies: later mutations cannot rewrite a checkpoint.
        session.MessageHistory[0] = new ChatMessage(ChatRole.User, "mutated after the checkpoint");
        Assert.Equal(originalFirstText, before.Messages[0].Text);
        Assert.Equal(originalFirstText, before.SessionSnapshot.MessageHistory[0].Text);
    }

    [Fact]
    public async Task CompactIfNeeded_LiveList_UsesAuthoritativeLiveMessagesAndMidLoopReason()
    {
        var compactor = new ContextCompactor(new FixedSummaryClient());
        var staleSession = AgentSession.Create();
        staleSession.MessageHistory.Add(new ChatMessage(ChatRole.User, "stale history"));
        var live = new List<ChatMessage> { new(ChatRole.System, "system prompt") };
        live.AddRange(LargeSession(20).MessageHistory);
        var liveNonSystemCount = live.Count - 1;
        var recorded = RecordHook();

        var result = await compactor.CompactIfNeededAsync(
            staleSession, live, SmallContextOptions(Hook(recorded)), TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Equal(2, recorded.Count);
        Assert.Equal(CompactionCheckpointReason.MidLoop, recorded[0].Reason);
        Assert.Equal(liveNonSystemCount, recorded[0].Messages.Count);
        Assert.All(recorded[0].Messages, m => Assert.NotEqual("stale history", m.Text));
        Assert.All(recorded[0].Messages, m => Assert.NotEqual(ChatRole.System, m.Role));
        Assert.True(recorded[1].Messages.Count < liveNonSystemCount);
        Assert.Equal(CompactionCheckpointReason.MidLoop, recorded[1].Reason);
    }

    [Fact]
    public async Task ForceCompact_PublicAndOverflowOverload_ReportManualAndOverflowReasons()
    {
        var recorded = RecordHook();
        var options = SmallContextOptions(Hook(recorded));
        var session = LargeSession(20);
        var compactor = new ContextCompactor(new FixedSummaryClient());

        Assert.True(await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken));
        Assert.Equal(CompactionCheckpointReason.Manual, recorded[0].Reason);

        recorded.Clear();
        var overflowSession = LargeSession(20);
        Assert.True(await compactor.ForceCompactAsync(
            overflowSession, options, recorder: null,
            CompactionCheckpointReason.Overflow, TestContext.Current.CancellationToken));
        Assert.Equal(CompactionCheckpointReason.Overflow, recorded[0].Reason);
        Assert.Equal(CompactionCheckpointReason.Overflow, recorded[1].Reason);
    }

    [Fact]
    public async Task CompactOldestPercent_ReportsManualCheckpoints()
    {
        var recorded = RecordHook();
        var compactor = new ContextCompactor(new FixedSummaryClient());

        var result = await compactor.CompactOldestPercentAsync(
            LargeSession(20), SmallContextOptions(Hook(recorded)), 50,
            TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Equal(2, recorded.Count);
        Assert.All(recorded, cp => Assert.Equal(CompactionCheckpointReason.Manual, cp.Reason));
        Assert.NotNull(recorded[1].Result);
    }

    [Fact]
    public async Task ElisionOnly_ReportsElisionReasonForBothPhases()
    {
        var recorded = RecordHook();
        var compactor = new ContextCompactor(new ThrowingClient());
        var session = AgentSession.Create();
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "Please read the specs"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, new List<AIContent>
        {
            new FunctionCallContent("call-1", "read_file", new Dictionary<string, object?> { ["path"] = "spec_01.txt" }),
        }));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Tool, new List<AIContent>
        {
            new FunctionResultContent("call-1", new string('a', 4000)),
        }));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "Reading the specs now."));
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "and the third one?"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "Working on it."));
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "thanks"));

        var options = new AgentOptions
        {
            MaxContextTokens = 1_000,
            CompactionRetainTokens = 40,
            CompactionRetainRecent = 2,
            EnableToolResultElision = true,
            OnCompactionCheckpointAsync = Hook(recorded),
        };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Equal(2, recorded.Count);
        Assert.All(recorded, cp => Assert.Equal(CompactionCheckpointReason.Elision, cp.Reason));
        Assert.True(recorded[1].Result!.TokensElided > 0);
    }

    [Fact]
    public async Task FailedCompaction_FiresAbortedAfterWithoutMutatingHistory()
    {
        var recorded = RecordHook();
        var compactor = new ContextCompactor(new ThrowingClient());
        var session = LargeSession(20);
        var original = session.MessageHistory.Select(m => m.Text).ToArray();

        var result = await compactor.ForceCompactAsync(
            session, SmallContextOptions(Hook(recorded)), TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal(2, recorded.Count);
        Assert.Equal(CompactionCheckpointPhase.Before, recorded[0].Phase);
        Assert.True(recorded[1].Aborted);
        Assert.False(recorded[1].Succeeded);
        Assert.Null(recorded[1].Result);
        Assert.False(string.IsNullOrWhiteSpace(recorded[1].Error));
        Assert.Equal(original, session.MessageHistory.Select(m => m.Text).ToArray());
    }

    [Fact]
    public async Task CancelledCompaction_FiresAbortedAfterAndRethrows()
    {
        var recorded = RecordHook();
        var compactor = new ContextCompactor(new CancellingClient());
        var session = LargeSession(20);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => compactor.ForceCompactAsync(
            session, SmallContextOptions(Hook(recorded)), cts.Token));

        Assert.Equal(2, recorded.Count);
        Assert.True(recorded[1].Aborted);
        Assert.Contains("cancel", recorded[1].Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HookException_DoesNotFailCompaction()
    {
        var compactor = new ContextCompactor(new FixedSummaryClient());
        var session = LargeSession(20);
        CompactionResult? fired = null;
        var options = SmallContextOptions((_, _) => throw new InvalidOperationException("hook failed"));
        options.OnCompacted = r => fired = r;

        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.NotNull(fired);
        Assert.True(session.MessageHistory.Count < 20);
    }

    [Fact]
    public async Task ProviderCacheCompaction_ThresholdAndMidLoop_UseReplayAndLiveSnapshots()
    {
        var client = new FixedSummaryClient();
        var compactor = new ContextCompactor(client, logger: null, sharesClientWithAgent: true);
        var recorded = RecordHook();
        var options = SmallContextOptions(Hook(recorded));

        var session = LargeSession(20);
        var threshold = await compactor.CompactIfNeededAsync(
            session,
            options,
            recorder: null,
            chatOptions: null,
            systemPrompt: "system prompt",
            ct: TestContext.Current.CancellationToken);

        Assert.True(threshold);
        Assert.Equal(2, recorded.Count);
        Assert.Equal(CompactionCheckpointReason.Threshold, recorded[0].Reason);
        Assert.Equal(20, recorded[0].Messages.Count);
        Assert.All(recorded[0].Messages, m => Assert.NotEqual(ChatRole.System, m.Role));
        Assert.Single(recorded[1].Messages);
        Assert.Equal(ChatRole.Assistant, recorded[1].Messages[0].Role);
        Assert.NotNull(recorded[1].Result);

        recorded.Clear();
        var liveSession = LargeSession(20);
        var activeUser = new ChatMessage(ChatRole.User, "active mid-loop task");
        var live = new List<ChatMessage> { new(ChatRole.System, "system prompt") };
        live.AddRange(liveSession.MessageHistory);
        live.Add(activeUser);
        var liveNonSystemCount = live.Count - 1;

        var midLoop = await compactor.CompactIfNeededAsync(
            liveSession,
            live,
            options,
            recorder: null,
            protectedMessage: activeUser,
            chatOptions: null,
            ct: TestContext.Current.CancellationToken);

        Assert.True(midLoop);
        Assert.Equal(2, recorded.Count);
        Assert.Equal(CompactionCheckpointReason.MidLoop, recorded[0].Reason);
        Assert.Equal(CompactionCheckpointReason.MidLoop, recorded[1].Reason);
        Assert.Equal(liveNonSystemCount, recorded[0].Messages.Count);
        Assert.Equal(2, recorded[1].Messages.Count);
        Assert.Equal("active mid-loop task", recorded[1].Messages[1].Text);
        Assert.All(recorded[0].Messages, m => Assert.NotEqual(ChatRole.System, m.Role));
        Assert.True(recorded[1].Messages.Count < liveNonSystemCount);
        Assert.Equal(2, client.CallCount);
    }

    [Fact]
    public async Task OnCompactedException_DoesNotTurnSuccessfulCheckpointIntoAbort()
    {
        var recorded = RecordHook();
        var options = SmallContextOptions(Hook(recorded));
        options.OnCompacted = _ => throw new InvalidOperationException("UI callback failed");
        var compactor = new ContextCompactor(new FixedSummaryClient());

        var result = await compactor.ForceCompactAsync(
            LargeSession(20), options, TestContext.Current.CancellationToken);

        // The synchronous UI callback keeps its historical failure behavior, but the checkpoint
        // was already closed successfully and must not be marked aborted after state mutation.
        Assert.False(result);
        Assert.Equal(2, recorded.Count);
        Assert.True(recorded[1].Succeeded);
        Assert.False(recorded[1].Aborted);
    }

    [Fact]
    public void CompactionSnapshot_DeepCopiesHistoryAndPreservesCounters()
    {
        var source = LargeSession(3);
        source.InputTokensUsed = 42;
        source.OutputTokensUsed = 7;
        source.TotalToolCalls = 3;
        source.LastKnownContextTokens = 1234;
        var authoritative = new List<ChatMessage>
        {
            new(ChatRole.System, "system prompt"),
            new(ChatRole.User, "first"),
            new(ChatRole.Assistant, "second"),
        };

        var snapshot = CompactionSnapshot.Create(source, authoritative);

        Assert.Equal(source.SessionId, snapshot.SessionId);
        Assert.Equal(42, snapshot.InputTokensUsed);
        Assert.Equal(7, snapshot.OutputTokensUsed);
        Assert.Equal(3, snapshot.TotalToolCalls);
        Assert.Equal(1234, snapshot.LastKnownContextTokens);
        Assert.Equal(2, snapshot.MessageHistory.Count);
        Assert.All(snapshot.MessageHistory, m => Assert.NotEqual(ChatRole.System, m.Role));

        authoritative[1] = new ChatMessage(ChatRole.User, "mutated");
        Assert.Equal("first", snapshot.MessageHistory[0].Text);
    }

    [Fact]
    public async Task CompactionCheckpoint_SessionSnapshot_RoundTripsThroughAgentSessionJson()
    {
        var recorded = RecordHook();
        var compactor = new ContextCompactor(new FixedSummaryClient());
        var session = LargeSession(20);
        session.InputTokensUsed = 99;
        await compactor.CompactIfNeededAsync(
            session, SmallContextOptions(Hook(recorded)), TestContext.Current.CancellationToken);

        var path = Path.Combine(Path.GetTempPath(), $"sharpcoder-checkpoint-{Guid.NewGuid():N}.json");
        try
        {
            await recorded[0].SessionSnapshot.SaveAsync(path, TestContext.Current.CancellationToken);
            var loaded = await AgentSession.LoadAsync(path, TestContext.Current.CancellationToken);
            Assert.Equal(session.SessionId, loaded.SessionId);
            Assert.Equal(99, loaded.InputTokensUsed);
            Assert.Equal(20, loaded.MessageHistory.Count);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
