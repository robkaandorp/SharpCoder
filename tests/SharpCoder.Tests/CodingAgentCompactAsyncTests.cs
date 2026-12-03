using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace SharpCoder.Tests;

public class CodingAgentCompactAsyncTests
{
    private sealed class CapturingChatClient : IChatClient
    {
        private readonly string _summary;
        private readonly bool _throw;
        private readonly bool _throwOnCancel;

        public CapturingChatClient(
            string summary = "COMPACT SUMMARY",
            bool @throw = false,
            bool throwOnCancel = false)
        {
            _summary = summary;
            _throw = @throw;
            _throwOnCancel = throwOnCancel;
        }

        public List<(List<ChatMessage> Messages, ChatOptions? Options)> Requests { get; } = new();

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add((messages.ToList(), options));
            if (_throwOnCancel)
                cancellationToken.ThrowIfCancellationRequested();
            if (_throw)
                throw new InvalidOperationException("summary failure");
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _summary))
            {
                FinishReason = ChatFinishReason.Stop,
                Usage = new UsageDetails { InputTokenCount = 55, OutputTokenCount = 19 },
            });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static AgentSession SmallSession(out ChatMessage firstUser)
    {
        var session = AgentSession.Create();
        firstUser = new ChatMessage(ChatRole.User, "ORIGINAL USER REQUEST");
        session.MessageHistory.Add(firstUser);
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "initial reply"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "follow-up question"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "follow-up answer"));
        session.LastKnownContextTokens = 420;
        return session;
    }

    private static AgentSession LargeSession(int messages = 12)
    {
        var session = AgentSession.Create();
        for (int i = 0; i < messages; i++)
        {
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"msg-{i}: " + new string('x', 80)));
        }
        session.LastKnownContextTokens = 600;
        return session;
    }

    private static AgentOptions BaseOptions(
        IChatClient? compactionClient = null,
        Func<CompactionCheckpoint, CancellationToken, ValueTask>? checkpointHook = null) => new()
    {
        MaxContextTokens = 10_000_000, // threshold far above session size
        CompactionThreshold = 0.8,
        EnableAutoCompaction = false, // explicit manual compaction must still run
        EnableBash = false,
        EnableFileOps = false,
        EnableSkills = false,
        CustomInstructions = "ARTIFACT-CONTEXT: test-session",
        CompactionClient = compactionClient,
        OnCompactionCheckpointAsync = checkpointHook,
        WorkDirectory = Path.GetTempPath(),
    };

    [Fact]
    public async Task CompactAsync_ProviderCache_CompactsBelowThresholdAndBypassesDisableFlag()
    {
        var client = new CapturingChatClient("CACHED MANUAL SUMMARY");
        var checkpoints = new List<CompactionCheckpoint>();
        var compactingCount = 0;
        CompactionResult? compactedResult = null;

        var options = BaseOptions(checkpointHook: (cp, _) =>
        {
            checkpoints.Add(cp);
            return ValueTask.CompletedTask;
        });
        options.OnCompacting = () => compactingCount++;
        options.OnCompacted = r => compactedResult = r;

        await using var agent = new CodingAgent(client, options);
        var session = SmallSession(out var firstUser);

        var compacted = await agent.CompactAsync(session, TestContext.Current.CancellationToken);

        Assert.True(compacted);
        Assert.Single(client.Requests);
        var request = client.Requests[0];
        Assert.NotNull(request.Options);
        Assert.Equal(ChatRole.System, request.Messages[0].Role);
        Assert.Contains("ARTIFACT-CONTEXT: test-session", request.Messages[0].Text!, StringComparison.Ordinal);
        Assert.Same(firstUser, request.Messages[1]);
        Assert.Equal(ChatRole.User, request.Messages[^1].Role);
        Assert.Contains("summar", request.Messages[^1].Text!, StringComparison.OrdinalIgnoreCase);

        Assert.Single(session.MessageHistory);
        Assert.Equal(ChatRole.Assistant, session.MessageHistory[0].Role);
        Assert.Contains("CACHED MANUAL SUMMARY", session.MessageHistory[0].Text!, StringComparison.Ordinal);
        Assert.DoesNotContain(session.MessageHistory, m => ReferenceEquals(m, firstUser));
        Assert.Equal(0, session.LastKnownContextTokens);

        Assert.Equal(1, compactingCount);
        Assert.NotNull(compactedResult);
        Assert.Equal(1, session.Usage.Entries.Single(e => e.Source == UsageSource.Compaction).Usage!.Calls);

        Assert.Equal(2, checkpoints.Count);
        Assert.Equal(CompactionCheckpointPhase.Before, checkpoints[0].Phase);
        Assert.Equal(CompactionCheckpointPhase.After, checkpoints[1].Phase);
        Assert.Equal(CompactionCheckpointReason.Manual, checkpoints[0].Reason);
        Assert.Equal(CompactionCheckpointReason.Manual, checkpoints[1].Reason);
        Assert.True(checkpoints[1].Succeeded);
    }

    [Fact]
    public async Task CompactAsync_DedicatedCompactionClient_UsesBoundedPathWithManualReason()
    {
        var main = new CapturingChatClient("MAIN");
        var dedicated = new CapturingChatClient("BOUNDED MANUAL SUMMARY");
        var checkpoints = new List<CompactionCheckpoint>();

        var options = BaseOptions(
            compactionClient: dedicated,
            checkpointHook: (cp, _) =>
            {
                checkpoints.Add(cp);
                return ValueTask.CompletedTask;
            });
        options.CompactionRetainRecent = 2;
        options.CompactionRetainTokens = 20;

        await using var agent = new CodingAgent(main, options);
        var session = LargeSession(12);

        var compacted = await agent.CompactAsync(session, TestContext.Current.CancellationToken);

        Assert.True(compacted);
        Assert.Empty(main.Requests);
        Assert.Single(dedicated.Requests);
        Assert.Single(dedicated.Requests[0].Messages);
        Assert.Contains("Summarize the following conversation", dedicated.Requests[0].Messages[0].Text!, StringComparison.Ordinal);

        Assert.Equal(3, session.MessageHistory.Count); // summary + 2 retained
        Assert.Contains("BOUNDED MANUAL SUMMARY", session.MessageHistory[0].Text!, StringComparison.Ordinal);
        Assert.Equal(0, session.LastKnownContextTokens);
        Assert.Equal(1, session.Usage.Entries.Single(e => e.Source == UsageSource.Compaction).Usage!.Calls);

        Assert.Equal(2, checkpoints.Count);
        Assert.All(checkpoints, cp => Assert.Equal(CompactionCheckpointReason.Manual, cp.Reason));
    }

    [Fact]
    public async Task CompactAsync_TooFewMessages_ReturnsFalseWithoutModelCallOrCheckpoint()
    {
        var main = new CapturingChatClient();
        var checkpoints = new List<CompactionCheckpoint>();
        var compactingCount = 0;
        var opts = BaseOptions(checkpointHook: (cp, _) =>
        {
            checkpoints.Add(cp);
            return ValueTask.CompletedTask;
        });
        opts.OnCompacting = () => compactingCount++;

        await using var providerAgent = new CodingAgent(main, opts);
        var emptySession = AgentSession.Create();

        Assert.False(await providerAgent.CompactAsync(emptySession, TestContext.Current.CancellationToken));
        Assert.Empty(main.Requests);
        Assert.Empty(checkpoints);
        Assert.Equal(0, compactingCount);

        var dedicated = new CapturingChatClient();
        var boundedOpts = BaseOptions(
            compactionClient: dedicated,
            checkpointHook: (cp, _) =>
            {
                checkpoints.Add(cp);
                return ValueTask.CompletedTask;
            });
        boundedOpts.CompactionRetainRecent = 6;
        await using var boundedAgent = new CodingAgent(main, boundedOpts);
        var shortSession = SmallSession(out _);

        Assert.False(await boundedAgent.CompactAsync(shortSession, TestContext.Current.CancellationToken));
        Assert.Empty(dedicated.Requests);
        Assert.Empty(checkpoints);
        Assert.Equal(0, compactingCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompactAsync_BlankSummary_ReturnsFalseAndAbortsWithoutMutatingHistory(bool useDedicatedClient)
    {
        var main = new CapturingChatClient("   ");
        var dedicated = new CapturingChatClient("   ");
        var checkpoints = new List<CompactionCheckpoint>();

        var opts = BaseOptions(
            compactionClient: useDedicatedClient ? dedicated : null,
            checkpointHook: (cp, _) =>
            {
                checkpoints.Add(cp);
                return ValueTask.CompletedTask;
            });
        opts.CompactionRetainRecent = 2;
        opts.CompactionRetainTokens = 20;

        await using var agent = new CodingAgent(main, opts);
        var session = LargeSession(10);
        var original = session.MessageHistory.Select(m => m.Text).ToArray();

        var compacted = await agent.CompactAsync(session, TestContext.Current.CancellationToken);

        Assert.False(compacted);
        Assert.Equal(original, session.MessageHistory.Select(m => m.Text).ToArray());
        Assert.Equal(2, checkpoints.Count);
        Assert.Equal(CompactionCheckpointPhase.Before, checkpoints[0].Phase);
        Assert.True(checkpoints[1].Aborted);
        Assert.Equal(CompactionCheckpointReason.Manual, checkpoints[1].Reason);
    }

    [Fact]
    public async Task CompactAsync_Cancelled_AbortsCheckpointAndPropagates()
    {
        var client = new CapturingChatClient(throwOnCancel: true);
        var checkpoints = new List<CompactionCheckpoint>();
        var opts = BaseOptions(checkpointHook: (cp, _) =>
        {
            checkpoints.Add(cp);
            return ValueTask.CompletedTask;
        });
        await using var agent = new CodingAgent(client, opts);
        var session = SmallSession(out _);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            agent.CompactAsync(session, cts.Token));

        Assert.Equal(2, checkpoints.Count);
        Assert.True(checkpoints[1].Aborted);
        Assert.Equal(CompactionCheckpointReason.Manual, checkpoints[1].Reason);
        Assert.Equal(4, session.MessageHistory.Count);
    }

    [Fact]
    public async Task CompactAsync_DisposedOrNullSession_ThrowsExpectedExceptions()
    {
        var opts = BaseOptions();
        var agent = new CodingAgent(new CapturingChatClient(), opts);

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            agent.CompactAsync(null!, TestContext.Current.CancellationToken));

        await agent.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            agent.CompactAsync(AgentSession.Create(), TestContext.Current.CancellationToken));
    }
}
