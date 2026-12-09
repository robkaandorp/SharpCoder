using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SharpCoder;

namespace SharpCoder.Tests;

/// <summary>
/// Tests for the default provider-cache compaction path used when no dedicated compaction model
/// is configured. The whole conversation is replayed unchanged as the prefix of a single summary
/// request, and the model's reply becomes the new history (preserving an explicitly protected
/// active user turn only during mid-loop compaction). A dedicated compaction model keeps the
/// bounded summarization path instead.
/// </summary>
public class CacheFriendlyCompactionTests
{
    // ========================================================================
    // Fakes
    // ========================================================================

    /// <summary>Captures every request (messages + options) and returns a fixed response.</summary>
    private sealed class CapturingClient : IChatClient
    {
        private readonly string _response;
        private readonly bool _throw;
        internal readonly List<CapturedRequest> Requests = new();

        internal CapturingClient(string response = "SUMMARY OF EVERYTHING", bool @throw = false)
        {
            _response = response;
            _throw = @throw;
        }

        internal sealed class CapturedRequest
        {
            internal required List<ChatMessage> Messages { get; init; }
            internal ChatOptions? Options { get; init; }
        }

        internal int CallCount => Requests.Count;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(new CapturedRequest
            {
                Messages = messages.ToList(),
                Options = options
            });
            if (_throw) throw new InvalidOperationException("summary failed");
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _response))
            {
                FinishReason = ChatFinishReason.Stop,
                Usage = new UsageDetails { InputTokenCount = 123, OutputTokenCount = 45 }
            });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException("Compaction never streams.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Minimal streaming client so CodingAgent can complete one execution.</summary>
    private sealed class StreamingClient : IChatClient
    {
        private readonly CapturingClient _inner;
        internal StreamingClient(CapturingClient inner) => _inner = inner;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            // The compaction call goes straight through GetResponseAsync on this client (the agent
            // turn uses GetStreamingResponseAsync). Delegate so the response carries the summary.
            return _inner.GetResponseAsync(messages, options, cancellationToken);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _inner.Requests.Add(new CapturingClient.CapturedRequest
            {
                Messages = messages.ToList(), Options = options
            });
            yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    // ========================================================================
    // Helpers
    // ========================================================================

    /// <summary>Session big enough to cross the auto-compaction threshold.</summary>
    private static AgentSession MakeLargeSession(out ChatMessage firstUser)
    {
        var session = new AgentSession { LastKnownContextTokens = 90_000 };
        firstUser = new ChatMessage(ChatRole.User, "ORIGINAL TASK: build the thing");
        session.MessageHistory.Add(firstUser);
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "first answer"));
        for (int i = 0; i < 8; i++)
        {
            session.MessageHistory.Add(new ChatMessage(ChatRole.User,
                $"follow-up {i}: " + new string('x', 400)));
            session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant,
                $"answer {i}: " + new string('y', 400)));
        }
        return session;
    }

    private static AgentOptions Options() => new()
    {
        MaxContextTokens = 100_000,
        CompactionThreshold = 0.8,
        EnableAutoCompaction = true,
        EnableBash = false,
        EnableFileOps = false,
        EnableSkills = false,
        WorkDirectory = Path.GetTempPath(),
    };

    // ========================================================================
    // Tests
    // ========================================================================

    [Fact]
    public async Task SharedClient_AlwaysUsesCacheReplay_ThereIsNoOptionToTurnItOff()
    {
        // The mode is decided by whether the compactor shares the agent's client, not by any
        // AgentOptions flag. Even settings that only make sense for the bounded path
        // (CompactionRetainTokens / CompactionMaxTokens) must not change the strategy.
        var client = new CapturingClient();
        var compactor = new ContextCompactor(client, NullLogger.Instance, sharesClientWithAgent: true);
        var session = MakeLargeSession(out _);
        var opts = Options();
        opts.CompactionRetainTokens = 1;
        opts.CompactionMaxTokens = 10;

        var compacted = await compactor.CompactIfNeededAsync(
            session, opts, recorder: null, TestContext.Current.CancellationToken);

        Assert.True(compacted);
        Assert.Equal(1, client.CallCount);
        Assert.True(client.Requests[0].Messages.Count > 1,
            "expected a verbatim replay, not the single flattened summary prompt");
        Assert.Contains("summar", client.Requests[0].Messages[^1].Text,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DirectlyConstructedCompactor_UsesBoundedSummaryPath()
    {
        // A host that constructs ContextCompactor itself (public API) is not attached to an agent
        // loop and has no cached prefix, so it keeps the bounded summarization path.
        var client = new CapturingClient();
        var compactor = new ContextCompactor(client);
        var session = MakeLargeSession(out _);
        var opts = Options();
        opts.CompactionRetainTokens = 1;

        var compacted = await compactor.CompactIfNeededAsync(
            session, opts, recorder: null, TestContext.Current.CancellationToken);

        Assert.True(compacted);
        Assert.Equal(1, client.CallCount);
        Assert.Single(client.Requests[0].Messages);
        Assert.Contains("Summarize the following conversation", client.Requests[0].Messages[0].Text);
    }

    [Fact]
    public async Task SharedClient_ReplaysWholeHistory_Verbatim_AndAppendsOnlyOneInstruction()
    {
        var client = new CapturingClient();
        var compactor = new ContextCompactor(client, NullLogger.Instance, sharesClientWithAgent: true);
        var session = MakeLargeSession(out var firstUser);
        var history = session.MessageHistory.ToList();
        var opts = Options();

        var compacted = await compactor.CompactIfNeededAsync(
            session, opts, recorder: null, chatOptions: null, systemPrompt: "SYSTEM PROMPT",
            TestContext.Current.CancellationToken);

        Assert.True(compacted);
        Assert.Equal(1, client.CallCount);
        var request = client.Requests[0].Messages;

        // [system prompt] + unchanged history + one appended instruction, nothing else.
        Assert.Equal(history.Count + 2, request.Count);
        Assert.Equal(ChatRole.System, request[0].Role);
        Assert.Equal("SYSTEM PROMPT", request[0].Text);
        for (int i = 0; i < history.Count; i++)
            Assert.Same(history[i], request[i + 1]);
        Assert.Equal(ChatRole.User, request[^1].Role);
        Assert.Contains("summar", request[^1].Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SharedClient_BetweenTurns_ReplacesSessionWithSummaryOnly_DoesNotResurrectOldUserRequest()
    {
        var client = new CapturingClient("THE COMPACTED SUMMARY");
        var compactor = new ContextCompactor(client, NullLogger.Instance, sharesClientWithAgent: true);
        var session = MakeLargeSession(out var firstUser);

        await compactor.CompactIfNeededAsync(
            session, Options(), recorder: null, chatOptions: null, systemPrompt: null,
            TestContext.Current.CancellationToken);

        Assert.Single(session.MessageHistory);
        Assert.Equal(ChatRole.Assistant, session.MessageHistory[0].Role);
        Assert.Contains("THE COMPACTED SUMMARY", session.MessageHistory[0].Text);
        // Between turns there is no active in-flight user message; replaying an already-completed
        // historical user prompt would precede the next user turn with a stale user message.
        Assert.DoesNotContain(session.MessageHistory, m => ReferenceEquals(m, firstUser));
        Assert.Equal(0, session.LastKnownContextTokens);
    }

    [Fact]
    public async Task SharedClient_PassesAgentChatOptions_ToPreserveCachedPrefix()
    {
        var client = new CapturingClient();
        var compactor = new ContextCompactor(client, NullLogger.Instance, sharesClientWithAgent: true);
        var session = MakeLargeSession(out _);
        var chatOptions = new ChatOptions { ToolMode = ChatToolMode.Auto };

        await compactor.CompactIfNeededAsync(
            session, Options(), recorder: null, chatOptions, systemPrompt: null,
            TestContext.Current.CancellationToken);

        Assert.Same(chatOptions, client.Requests[0].Options);
    }

    [Fact]
    public async Task DedicatedCompactionClient_UsesBoundedSummaryPath()
    {
        var main = new CapturingClient();
        var dedicated = new CapturingClient();
        var options = Options();
        options.CompactionClient = dedicated;
        options.CompactionRetainTokens = 1; // force a non-trivial split for the legacy path
        var compactor = new ContextCompactor(dedicated, NullLogger.Instance, sharesClientWithAgent: false);
        var session = MakeLargeSession(out _);

        var compacted = await compactor.CompactIfNeededAsync(
            session, options, recorder: null, TestContext.Current.CancellationToken);

        Assert.True(compacted);
        Assert.Equal(1, dedicated.CallCount);
        Assert.Equal(0, main.CallCount);
        Assert.Single(dedicated.Requests[0].Messages);
        Assert.Contains("Summarize the following conversation", dedicated.Requests[0].Messages[0].Text);
    }

    [Fact]
    public async Task CodingAgent_WithDedicatedCompactionClient_UsesBoundedSummaryPath()
    {
        var main = new StreamingClient(new CapturingClient("MAIN"));
        var dedicated = new CapturingClient("DEDICATED SUMMARY");
        var opts = Options();
        opts.CompactionClient = dedicated;
        opts.CompactionRetainTokens = 1;
        var agent = new CodingAgent(main, opts);
        var session = MakeLargeSession(out _);

        await agent.ExecuteAsync(session, "new turn", TestContext.Current.CancellationToken);

        Assert.Equal(1, dedicated.CallCount);
        Assert.Single(dedicated.Requests[0].Messages);
        Assert.Contains("Summarize the following conversation", dedicated.Requests[0].Messages[0].Text);
    }

    [Fact]
    public async Task ForceCompactAsync_KeepsTruncatedSummaryPath_EvenWhenCacheModeIsEnabled()
    {
        // An overflow proves the full context does NOT fit, so replaying it verbatim would fail
        // again. Force compaction must therefore always use the bounded, flattened prompt.
        var client = new CapturingClient();
        var compactor = new ContextCompactor(client, NullLogger.Instance, sharesClientWithAgent: true);
        var session = MakeLargeSession(out _);
        var opts = Options();
        opts.CompactionRetainTokens = 1;

        var compacted = await compactor.ForceCompactAsync(
            session, opts, TestContext.Current.CancellationToken);

        Assert.True(compacted);
        Assert.Equal(1, client.CallCount);
        Assert.Single(client.Requests[0].Messages);
        Assert.Contains("Summarize the following conversation", client.Requests[0].Messages[0].Text);
    }

    [Fact]
    public async Task SummaryFailure_LeavesSessionUntouched()
    {
        var client = new CapturingClient(@throw: true);
        var compactor = new ContextCompactor(client, NullLogger.Instance, sharesClientWithAgent: true);
        var session = MakeLargeSession(out _);
        var before = session.MessageHistory.ToList();
        var tokensBefore = session.LastKnownContextTokens;

        var compacted = await compactor.CompactIfNeededAsync(
            session, Options(), recorder: null, chatOptions: null, systemPrompt: null,
            TestContext.Current.CancellationToken);

        Assert.False(compacted);
        Assert.Equal(before, session.MessageHistory);
        Assert.Equal(tokensBefore, session.LastKnownContextTokens);
    }

    [Fact]
    public async Task BlankSummary_LeavesSessionUntouched()
    {
        var client = new CapturingClient("   ");
        var compactor = new ContextCompactor(client, NullLogger.Instance, sharesClientWithAgent: true);
        var session = MakeLargeSession(out _);
        var before = session.MessageHistory.ToList();

        var compacted = await compactor.CompactIfNeededAsync(
            session, Options(), recorder: null, chatOptions: null, systemPrompt: null,
            TestContext.Current.CancellationToken);

        Assert.False(compacted);
        Assert.Equal(before, session.MessageHistory);
    }

    [Fact]
    public async Task SharedClient_PreservesLeadingSystemMessages_AndReportsRealTokenReduction()
    {
        var client = new CapturingClient("SUMMARY");
        var compactor = new ContextCompactor(client, NullLogger.Instance, sharesClientWithAgent: true);
        var session = MakeLargeSession(out var firstUser);
        var system = new ChatMessage(ChatRole.System, "STORED SYSTEM");
        session.MessageHistory.Insert(0, system);
        var opts = Options();
        CompactionResult? result = null;
        opts.OnCompacted = r => result = r;

        await compactor.CompactIfNeededAsync(
            session, opts, recorder: null, chatOptions: null, systemPrompt: "LIVE SYSTEM",
            TestContext.Current.CancellationToken);

        Assert.Same(system, session.MessageHistory[0]);
        Assert.Equal(2, session.MessageHistory.Count);
        Assert.Equal(ChatRole.Assistant, session.MessageHistory[1].Role);
        Assert.DoesNotContain(session.MessageHistory, m => ReferenceEquals(m, firstUser));
        Assert.NotNull(result);
        Assert.True(result!.TokensBefore > result.TokensAfter,
            $"expected a reduction, got {result.TokensBefore} -> {result.TokensAfter}");
    }

    [Fact]
    public async Task Callbacks_Fire_AndReportReducedMessageCount()
    {
        var client = new CapturingClient();
        var compactor = new ContextCompactor(client, NullLogger.Instance, sharesClientWithAgent: true);
        var session = MakeLargeSession(out _);
        var opts = Options();
        int compacting = 0;
        CompactionResult? result = null;
        opts.OnCompacting = () => compacting++;
        opts.OnCompacted = r => result = r;

        await compactor.CompactIfNeededAsync(
            session, opts, recorder: null, chatOptions: null, systemPrompt: null,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, compacting);
        Assert.NotNull(result);
        Assert.Equal(1, result!.MessagesAfter);
        Assert.True(result.MessagesBefore > result.MessagesAfter);
    }

    [Fact]
    public async Task LiveList_MidLoop_ReplaysSystemAndHistory_AndRestoresActiveUserMessage()
    {
        var client = new CapturingClient();
        var compactor = new ContextCompactor(client, NullLogger.Instance, sharesClientWithAgent: true);
        var session = MakeLargeSession(out _);
        var activeUser = new ChatMessage(ChatRole.User, "ACTIVE IN-FLIGHT TASK");
        var messages = new List<ChatMessage>
        {
            new ChatMessage(ChatRole.System, "SYSTEM"),
            session.MessageHistory[0],
            session.MessageHistory[1],
            activeUser,
            new ChatMessage(ChatRole.Assistant, "assistant with tool call"),
        };

        var compacted = await compactor.CompactIfNeededAsync(
            session, messages, Options(), recorder: null, protectedMessage: activeUser,
            chatOptions: null, TestContext.Current.CancellationToken);

        Assert.True(compacted);
        // system + summary + active user
        Assert.Equal(3, messages.Count);
        Assert.Equal(ChatRole.System, messages[0].Role);
        Assert.Same(activeUser, messages[2]);
        // session history mirrors the live list minus system
        Assert.Equal(2, session.MessageHistory.Count);
        Assert.Same(activeUser, session.MessageHistory[1]);
        // the request replayed the ORIGINAL 5-message live list, then appended one instruction
        Assert.Equal(6, client.Requests[0].Messages.Count);
        Assert.Same(activeUser, client.Requests[0].Messages[3]);
        Assert.Equal(ChatRole.User, client.Requests[0].Messages[5].Role);
    }

    [Fact]
    public async Task LiveList_MidLoop_WithNullSession_RewritesOnlyTheLiveList()
    {
        var client = new CapturingClient();
        var compactor = new ContextCompactor(client, NullLogger.Instance, sharesClientWithAgent: true);
        var activeUser = new ChatMessage(ChatRole.User, "ACTIVE TASK");
        var messages = new List<ChatMessage>
        {
            new ChatMessage(ChatRole.System, "SYSTEM"),
            new ChatMessage(ChatRole.User, "old task " + new string('x', 400)),
            new ChatMessage(ChatRole.Assistant, "old answer " + new string('y', 400)),
            activeUser,
        };
        var opts = Options();
        opts.MaxContextTokens = 100;
        opts.CompactionThreshold = 0.5;

        var compacted = await compactor.CompactIfNeededAsync(
            session: null, messages, opts, recorder: null, protectedMessage: activeUser,
            chatOptions: null, TestContext.Current.CancellationToken);

        Assert.True(compacted);
        Assert.Equal(3, messages.Count); // system + summary + active user
        Assert.Same(activeUser, messages[2]);
    }

    [Fact]
    public async Task CodingAgent_ExecuteAsync_UsesSameChatOptionsInstance_ForCompactionAndAgent()
    {
        var capture = new CapturingClient();
        var streaming = new StreamingClient(capture);
        var opts = Options();
        var agent = new CodingAgent(streaming, opts);
        var session = MakeLargeSession(out var firstUser);

        var result = await agent.ExecuteAsync(session, "new turn", TestContext.Current.CancellationToken);

        // No CompactionClient and no opt-in flag: cache replay is simply the default.
        Assert.Null(opts.CompactionClient);
        Assert.Equal("Success", result.Status);
        // The compaction call and the agent turn share the very same ChatOptions instance, which
        // is what makes their tool definitions/instructions a byte-identical cached prefix.
        Assert.True(capture.CallCount >= 2);
        var compactionOptions = capture.Requests[0].Options;
        Assert.NotNull(compactionOptions);
        Assert.All(capture.Requests.Skip(1), r => Assert.Same(compactionOptions, r.Options));
        // Compaction replays the original history verbatim, then the subsequent turn sends only
        // [System, Summary (Assistant), User ("new turn")] without resurrecting the old firstUser.
        Assert.Contains(capture.Requests[0].Messages, m => ReferenceEquals(m, firstUser));
        var agentMessages = capture.Requests[1].Messages;
        Assert.Equal(3, agentMessages.Count);
        Assert.Equal(ChatRole.System, agentMessages[0].Role);
        Assert.Equal(ChatRole.Assistant, agentMessages[1].Role);
        Assert.Contains("SUMMARY OF EVERYTHING", agentMessages[1].Text);
        Assert.Equal(ChatRole.User, agentMessages[2].Role);
        RuntimeContextTestAssertions.AssertProjectedUserText(agentMessages[2].Text, "new turn");
        Assert.DoesNotContain(agentMessages, m => ReferenceEquals(m, firstUser));
    }

    [Fact]
    public async Task ManualCompactFollowedByNextTurn_DoesNotPrependStaleHistoricalUserPrompt()
    {
        var capture = new CapturingClient("COMPACTED SUMMARY");
        var streaming = new StreamingClient(capture);
        var opts = Options();
        opts.EnableAutoCompaction = false;
        await using var agent = new CodingAgent(streaming, opts);

        var session = AgentSession.Create();
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "Start the implementation."));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "Implementation complete."));
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "Run the tests."));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "All tests pass."));

        Assert.True(await agent.CompactAsync(session, TestContext.Current.CancellationToken));
        Assert.Single(session.MessageHistory);
        Assert.Equal(ChatRole.Assistant, session.MessageHistory[0].Role);

        var result = await agent.ExecuteAsync(
            session, "Add these to future-ideas.md", TestContext.Current.CancellationToken);

        Assert.Equal("Success", result.Status);
        Assert.Equal(2, capture.CallCount);
        var turnMessages = capture.Requests[1].Messages;
        Assert.Equal(3, turnMessages.Count);
        Assert.Equal(ChatRole.System, turnMessages[0].Role);
        Assert.Equal(ChatRole.Assistant, turnMessages[1].Role);
        Assert.Contains("COMPACTED SUMMARY", turnMessages[1].Text);
        Assert.Equal(ChatRole.User, turnMessages[2].Role);
        RuntimeContextTestAssertions.AssertProjectedUserText(turnMessages[2].Text, "Add these to future-ideas.md");
        Assert.DoesNotContain(turnMessages, m => m.Text?.Contains("Start the implementation.") == true);
    }

    [Fact]
    public async Task RepeatedCompactWithOnlySummary_ReturnsFalseWithoutCallingModel()
    {
        var capture = new CapturingClient("COMPACTED SUMMARY");
        var opts = Options();
        await using var agent = new CodingAgent(capture, opts);

        var session = AgentSession.Create();
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "First task"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "First reply"));

        Assert.True(await agent.CompactAsync(session, TestContext.Current.CancellationToken));
        Assert.Equal(1, capture.CallCount);
        Assert.Single(session.MessageHistory);

        // Second compaction immediately after: only a lone context summary exists, so it is a no-op.
        Assert.False(await agent.CompactAsync(session, TestContext.Current.CancellationToken));
        Assert.Equal(1, capture.CallCount);
        Assert.Single(session.MessageHistory);

        // Once another turn happens after the summary, compacting again succeeds.
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "Second task"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "Second reply"));
        Assert.True(await agent.CompactAsync(session, TestContext.Current.CancellationToken));
        Assert.Equal(2, capture.CallCount);
        Assert.Single(session.MessageHistory);
        Assert.Equal(ChatRole.Assistant, session.MessageHistory[0].Role);
    }
}
