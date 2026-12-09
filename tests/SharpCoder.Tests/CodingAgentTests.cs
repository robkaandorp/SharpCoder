using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using SharpCoder;
using SharpCoder.SubAgents;

namespace SharpCoder.Tests;

public class CodingAgentTests
{
    /// <summary>Chat client that returns a fixed text response (no tool calls).</summary>
    private sealed class FixedResponseClient : IChatClient
    {
        private readonly string _response;
        public List<IList<ChatMessage>> ReceivedMessages { get; } = [];

        public FixedResponseClient(string response = "Done.") => _response = response;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ReceivedMessages.Add(messages.ToList());
            var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, _response));
            return Task.FromResult(response);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Chat client that streams text in chunks for streaming tests.</summary>
    private sealed class StreamingResponseClient : IChatClient
    {
        private readonly string[] _chunks;
        public List<IList<ChatMessage>> ReceivedMessages { get; } = [];

        public StreamingResponseClient(params string[] chunks) => _chunks = chunks;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ReceivedMessages.Add(messages.ToList());
            var text = string.Join("", _chunks);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ReceivedMessages.Add(messages.ToList());
            bool first = true;
            foreach (var chunk in _chunks)
            {
                if (!string.IsNullOrEmpty(chunk))
                {
                    var update = new ChatResponseUpdate
                    {
                        Contents = [new TextContent(chunk)],
                    };
                    if (first) update.Role = ChatRole.Assistant;
                    first = false;
                    yield return update;
                }
                await Task.Yield();
            }
            yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static AgentOptions MinimalOptions() => new()
    {
        WorkDirectory = Path.GetTempPath(),
        EnableBash = false,
        EnableFileOps = false,
        EnableSkills = false,
        SystemPrompt = "You are a test agent.",
    };

    [Fact]
    public async Task ExecuteAsync_WithSession_AccumulatesHistory()
    {
        var client = new FixedResponseClient("Response 1");
        var agent = new CodingAgent(client, MinimalOptions());
        var session = AgentSession.Create("test");

        // First call
        await agent.ExecuteAsync(session, "Hello", TestContext.Current.CancellationToken);

        // Session should have: user("Hello") + assistant("Response 1")
        Assert.Equal(2, session.MessageHistory.Count);
        Assert.Equal(ChatRole.User, session.MessageHistory[0].Role);
        Assert.Equal("Hello", session.MessageHistory[0].Text);
        Assert.Equal(ChatRole.Assistant, session.MessageHistory[1].Role);
        Assert.Equal("Response 1", session.MessageHistory[1].Text);
    }

    [Fact]
    public async Task ExecuteAsync_MultipleCalls_PreservesFullHistory()
    {
        var client = new FixedResponseClient("Response");
        var agent = new CodingAgent(client, MinimalOptions());
        var session = AgentSession.Create("test");

        // Call 1
        await agent.ExecuteAsync(session, "First question", TestContext.Current.CancellationToken);
        Assert.Equal(2, session.MessageHistory.Count);

        // Call 2 — history from call 1 should be preserved
        await agent.ExecuteAsync(session, "Second question", TestContext.Current.CancellationToken);
        Assert.Equal(4, session.MessageHistory.Count);
        Assert.Equal("First question", session.MessageHistory[0].Text);
        Assert.Equal("Response", session.MessageHistory[1].Text);
        Assert.Equal("Second question", session.MessageHistory[2].Text);
        Assert.Equal("Response", session.MessageHistory[3].Text);

        // Call 3 — all history still there
        await agent.ExecuteAsync(session, "Third question", TestContext.Current.CancellationToken);
        Assert.Equal(6, session.MessageHistory.Count);
        Assert.Equal("Third question", session.MessageHistory[4].Text);
        Assert.Equal("Response", session.MessageHistory[5].Text);
    }

    [Fact]
    public async Task ExecuteAsync_MultipleCalls_LlmReceivesPriorHistory()
    {
        var client = new FixedResponseClient("OK");
        var agent = new CodingAgent(client, MinimalOptions());
        var session = AgentSession.Create("test");

        await agent.ExecuteAsync(session, "Turn 1", TestContext.Current.CancellationToken);
        await agent.ExecuteAsync(session, "Turn 2", TestContext.Current.CancellationToken);

        // The second call should have sent: system + user("Turn 1") + assistant("OK") + user("Turn 2")
        var secondCallMessages = client.ReceivedMessages[1];
        Assert.Equal(4, secondCallMessages.Count);
        Assert.Equal(ChatRole.System, secondCallMessages[0].Role);
        RuntimeContextTestAssertions.AssertProjectedUserText(secondCallMessages[1].Text, "Turn 1"); // history from call 1
        Assert.Equal("OK", secondCallMessages[2].Text);         // response from call 1
        RuntimeContextTestAssertions.AssertProjectedUserText(secondCallMessages[3].Text, "Turn 2"); // new user message
    }

    [Fact]
    public async Task ExecuteAsync_WithoutSession_DoesNotFail()
    {
        var client = new FixedResponseClient("Stateless response");
        var agent = new CodingAgent(client, MinimalOptions());

        // null session = stateless
        var result = await agent.ExecuteAsync("Do something", TestContext.Current.CancellationToken);

        Assert.Equal("Success", result.Status);
        Assert.Equal("Stateless response", result.Message);
    }

    [Fact]
    public async Task ExecuteAsync_CumulativeTokenTracking_AccumulatesAcrossCalls()
    {
        var client = new FixedResponseClient("OK");
        var agent = new CodingAgent(client, MinimalOptions());
        var session = AgentSession.Create("test");

        await agent.ExecuteAsync(session, "Call 1", TestContext.Current.CancellationToken);
        await agent.ExecuteAsync(session, "Call 2", TestContext.Current.CancellationToken);
        await agent.ExecuteAsync(session, "Call 3", TestContext.Current.CancellationToken);

        // 3 calls × (user + assistant) = 6 messages
        Assert.Equal(6, session.MessageHistory.Count);

        // Context estimate should reflect all messages
        Assert.True(session.EstimatedContextTokens > 0);
    }

    [Fact]
    public async Task ExecuteAsync_SessionHistoryExcludesSystemMessages()
    {
        var client = new FixedResponseClient("Hello!");
        var agent = new CodingAgent(client, MinimalOptions());
        var session = AgentSession.Create("test");

        await agent.ExecuteAsync(session, "Hi", TestContext.Current.CancellationToken);

        // Session should not contain system messages
        Assert.DoesNotContain(session.MessageHistory, m => m.Role == ChatRole.System);
    }

    // ── Streaming tests ──

    [Fact]
    public async Task ExecuteStreamingAsync_YieldsTextDeltasAndCompleted()
    {
        var client = new StreamingResponseClient("Hello, ", "world!");
        var agent = new CodingAgent(client, MinimalOptions());
        var ct = TestContext.Current.CancellationToken;

        var updates = new List<StreamingUpdate>();
        await foreach (var update in agent.ExecuteStreamingAsync(null, "Say hello", ct))
        {
            updates.Add(update);
        }

        // Should have 2 TextDelta updates + 1 Completed
        var textDeltas = updates.Where(u => u.Kind == StreamingUpdateKind.TextDelta).ToList();
        Assert.Equal(2, textDeltas.Count);
        Assert.Equal("Hello, ", textDeltas[0].Text);
        Assert.Equal("world!", textDeltas[1].Text);

        var completed = updates.Single(u => u.Kind == StreamingUpdateKind.Completed);
        Assert.NotNull(completed.Result);
        Assert.Equal("Success", completed.Result!.Status);
        Assert.Equal("Hello, world!", completed.Result.Message);
    }

    [Fact]
    public async Task ExecuteStreamingAsync_WithSession_UpdatesHistory()
    {
        var client = new StreamingResponseClient("Response 1");
        var agent = new CodingAgent(client, MinimalOptions());
        var session = AgentSession.Create("stream-test");
        var ct = TestContext.Current.CancellationToken;

        await foreach (var _ in agent.ExecuteStreamingAsync(session, "Hello", ct)) { }

        // Session should contain: user("Hello") + assistant("Response 1")
        Assert.Equal(2, session.MessageHistory.Count);
        Assert.Equal(ChatRole.User, session.MessageHistory[0].Role);
        Assert.Equal("Hello", session.MessageHistory[0].Text);
        Assert.Equal(ChatRole.Assistant, session.MessageHistory[1].Role);
        Assert.Equal("Response 1", session.MessageHistory[1].Text);
    }

    [Fact]
    public async Task ExecuteStreamingAsync_MultipleCallsWithSession_AccumulatesHistory()
    {
        var client = new StreamingResponseClient("OK");
        var agent = new CodingAgent(client, MinimalOptions());
        var session = AgentSession.Create("stream-multi");
        var ct = TestContext.Current.CancellationToken;

        await foreach (var _ in agent.ExecuteStreamingAsync(session, "Turn 1", ct)) { }
        await foreach (var _ in agent.ExecuteStreamingAsync(session, "Turn 2", ct)) { }

        Assert.Equal(4, session.MessageHistory.Count);
        Assert.Equal("Turn 1", session.MessageHistory[0].Text);
        Assert.Equal("OK", session.MessageHistory[1].Text);
        Assert.Equal("Turn 2", session.MessageHistory[2].Text);
        Assert.Equal("OK", session.MessageHistory[3].Text);
    }

    [Fact]
    public async Task ExecuteStreamingAsync_CompletedResultHasDiagnostics()
    {
        var client = new StreamingResponseClient("Done.");
        var agent = new CodingAgent(client, MinimalOptions());
        var ct = TestContext.Current.CancellationToken;

        StreamingUpdate? completed = null;
        await foreach (var update in agent.ExecuteStreamingAsync(null, "Do something", ct))
        {
            if (update.Kind == StreamingUpdateKind.Completed)
                completed = update;
        }

        Assert.NotNull(completed?.Result?.Diagnostics);
        Assert.Equal("Do something", completed!.Result!.Diagnostics!.UserMessage);
    }

    [Fact]
    public async Task ExecuteStreamingAsync_SingleChunk_YieldsOneDelta()
    {
        var client = new StreamingResponseClient("Hello World");
        var agent = new CodingAgent(client, MinimalOptions());
        var ct = TestContext.Current.CancellationToken;

        var textDeltas = new List<StreamingUpdate>();
        await foreach (var update in agent.ExecuteStreamingAsync(null, "Test", ct))
        {
            if (update.Kind == StreamingUpdateKind.TextDelta)
                textDeltas.Add(update);
        }

        Assert.Single(textDeltas);
        Assert.Equal("Hello World", textDeltas[0].Text);
    }

    [Fact]
    public async Task ExecuteStreamingAsync_LlmReceivesPriorSessionHistory()
    {
        var client = new StreamingResponseClient("OK");
        var agent = new CodingAgent(client, MinimalOptions());
        var session = AgentSession.Create("stream-history");
        var ct = TestContext.Current.CancellationToken;

        await foreach (var _ in agent.ExecuteStreamingAsync(session, "Turn 1", ct)) { }
        await foreach (var _ in agent.ExecuteStreamingAsync(session, "Turn 2", ct)) { }

        // Second call should have sent: system + user("Turn 1") + assistant("OK") + user("Turn 2")
        var secondCallMessages = client.ReceivedMessages[1];
        Assert.Equal(4, secondCallMessages.Count);
        Assert.Equal(ChatRole.System, secondCallMessages[0].Role);
        RuntimeContextTestAssertions.AssertProjectedUserText(secondCallMessages[1].Text, "Turn 1");
        Assert.Equal("OK", secondCallMessages[2].Text);
        RuntimeContextTestAssertions.AssertProjectedUserText(secondCallMessages[3].Text, "Turn 2");
    }

    // ── ShowToolCallsInStream tests ──

    /// <summary>
    /// Chat client that simulates tool calls: first response contains a FunctionCallContent,
    /// second response (after tool result) returns final text.
    /// </summary>
    private sealed class ToolCallingClient : IChatClient
    {
        private readonly string _toolName;
        private readonly Dictionary<string, object?> _toolArgs;
        private readonly string _finalText;
        private int _callCount;
        public List<IList<ChatMessage>> ReceivedMessages { get; } = [];

        public ToolCallingClient(string toolName, Dictionary<string, object?> toolArgs, string finalText)
        {
            _toolName = toolName;
            _toolArgs = toolArgs;
            _finalText = finalText;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ReceivedMessages.Add(messages.ToList());
            _callCount++;

            if (_callCount == 1)
            {
                // First round: text + tool call
                yield return new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents = [new TextContent("I'll create that for you.")]
                };
                await Task.Yield();
                yield return new ChatResponseUpdate
                {
                    Contents = [new FunctionCallContent("call_1", _toolName, _toolArgs)]
                };
                yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.ToolCalls };
            }
            else
            {
                // Second round: final text
                yield return new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents = [new TextContent(_finalText)]
                };
                await Task.Yield();
                yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop };
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static AgentOptions ToolCallOptions() => new()
    {
        WorkDirectory = Path.GetTempPath(),
        EnableBash = false,
        EnableFileOps = false,
        EnableSkills = false,
        SystemPrompt = "You are a test agent.",
        ShowToolCallsInStream = true,
    };

    [Fact]
    public async Task ShowToolCalls_YieldsToolCallAndResultAsTextDelta()
    {
        var client = new ToolCallingClient(
            "create_goal",
            new Dictionary<string, object?> { ["id"] = "add-auth" },
            "Done! Goal created.");

        var opts = ToolCallOptions();
        opts.CustomTools = [AIFunctionFactory.Create(
            (string id) => $"✅ Goal created: {id}", "create_goal")];

        var agent = new CodingAgent(client, opts);
        var ct = TestContext.Current.CancellationToken;

        var allText = new System.Text.StringBuilder();
        StreamingUpdate? completed = null;
        await foreach (var update in agent.ExecuteStreamingAsync(null, "Create a goal", ct))
        {
            if (update.Kind == StreamingUpdateKind.TextDelta)
                allText.Append(update.Text);
            if (update.Kind == StreamingUpdateKind.Completed)
                completed = update;
        }

        var text = allText.ToString();

        // Should contain the tool call markdown
        Assert.Contains("`🔧 create_goal(", text);
        Assert.Contains("id=\"add-auth\"", text);

        // Should contain the tool result as blockquote
        Assert.Contains("> ✅ Goal created: add-auth", text);

        // Should contain text from both LLM rounds
        Assert.Contains("I'll create that for you.", text);
        Assert.Contains("Done! Goal created.", text);

        // Completed result should report 1 tool call
        Assert.NotNull(completed?.Result);
        Assert.Equal(1, completed!.Result!.ToolCallCount);
        Assert.Equal("Success", completed.Result.Status);
    }

    [Fact]
    public async Task ShowToolCalls_SessionTrackingIncludesToolMessages()
    {
        var client = new ToolCallingClient(
            "get_goal",
            new Dictionary<string, object?> { ["id"] = "test" },
            "Here are the details.");

        var opts = ToolCallOptions();
        opts.CustomTools = [AIFunctionFactory.Create(
            (string id) => $"Goal {id}: Draft", "get_goal")];

        var agent = new CodingAgent(client, opts);
        var session = AgentSession.Create("tool-session");
        var ct = TestContext.Current.CancellationToken;

        await foreach (var _ in agent.ExecuteStreamingAsync(session, "Show goal", ct)) { }

        // Session should contain: user, assistant(with tool call), tool result, assistant(final)
        Assert.True(session.MessageHistory.Count >= 4);
        Assert.Equal(ChatRole.User, session.MessageHistory[0].Role);
        Assert.Equal("Show goal", session.MessageHistory[0].Text);
        Assert.Equal(1, session.TotalToolCalls);
    }

    [Fact]
    public async Task ShowToolCalls_TextOrderIsCorrect()
    {
        var client = new ToolCallingClient(
            "approve_goal",
            new Dictionary<string, object?> { ["id"] = "my-goal" },
            "All done.");

        var opts = ToolCallOptions();
        opts.CustomTools = [AIFunctionFactory.Create(
            (string id) => $"Approved: {id}", "approve_goal")];

        var agent = new CodingAgent(client, opts);
        var ct = TestContext.Current.CancellationToken;

        var textParts = new List<string>();
        await foreach (var update in agent.ExecuteStreamingAsync(null, "Approve it", ct))
        {
            if (update.Kind == StreamingUpdateKind.TextDelta)
                textParts.Add(update.Text!);
        }

        // Find indices to verify order: LLM text → tool call → result → LLM text
        var llmTextIdx = textParts.FindIndex(t => t.Contains("I'll create that"));
        var toolCallIdx = textParts.FindIndex(t => t.Contains("🔧 approve_goal"));
        var resultIdx = textParts.FindIndex(t => t.Contains("Approved:"));
        var finalIdx = textParts.FindIndex(t => t.Contains("All done."));

        Assert.True(llmTextIdx < toolCallIdx, "LLM text should come before tool call");
        Assert.True(toolCallIdx < resultIdx, "Tool call should come before result");
        Assert.True(resultIdx < finalIdx, "Result should come before final text");
    }

    [Fact]
    public async Task ShowToolCalls_DisabledByDefault_NoToolCallText()
    {
        // When ShowToolCallsInStream is false (default), tool calls
        // are handled by FunctionInvokingChatClient — no tool text injected.
        // This test ensures the default path still works with a simple response.
        var client = new StreamingResponseClient("Simple response");
        var agent = new CodingAgent(client, MinimalOptions());
        var ct = TestContext.Current.CancellationToken;

        var allText = new System.Text.StringBuilder();
        await foreach (var update in agent.ExecuteStreamingAsync(null, "Test", ct))
        {
            if (update.Kind == StreamingUpdateKind.TextDelta)
                allText.Append(update.Text);
        }

        Assert.Equal("Simple response", allText.ToString());
        Assert.DoesNotContain("🔧", allText.ToString());
    }

    [Fact]
    public async Task DefaultStreaming_WithToolCalls_PreservesToolCallsInSessionAndResult()
    {
        // Regression: the default streaming path rebuilt the response from text only,
        // discarding FunctionCallContent/FunctionResultContent. Tools still executed,
        // but ToolCallCount reported 0 and the session lost all tool call/result
        // messages — so the next turn had no memory of what the agent had done.
        var client = new ToolCallingClient(
            "get_goal",
            new Dictionary<string, object?> { ["id"] = "test" },
            "Here are the details.");

        var opts = ToolCallOptions();
        opts.ShowToolCallsInStream = false;
        opts.CustomTools = [AIFunctionFactory.Create(
            (string id) => $"Goal {id}: Draft", "get_goal")];

        var agent = new CodingAgent(client, opts);
        var session = AgentSession.Create("default-stream-session");
        var ct = TestContext.Current.CancellationToken;

        AgentResult? result = null;
        await foreach (var update in agent.ExecuteStreamingAsync(session, "Show goal", ct))
        {
            if (update.Kind == StreamingUpdateKind.Completed)
                result = update.Result;
        }

        Assert.NotNull(result);
        Assert.Equal(1, result!.ToolCallCount);
        Assert.Equal(1, session.TotalToolCalls);

        var toolCall = session.MessageHistory
            .SelectMany(m => m.Contents)
            .OfType<FunctionCallContent>()
            .Single();
        Assert.Equal("get_goal", toolCall.Name);

        Assert.Single(session.MessageHistory
            .SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>());

        // Text from both rounds is still surfaced in the final message.
        Assert.Contains("I'll create that for you.", result.Message);
        Assert.Contains("Here are the details.", result.Message);
    }

    // ── FormatToolCallArgs / TruncateFirstLine unit tests ──

    [Fact]
    public void FormatToolCallArgs_FormatsKeyValuePairs()
    {
        var args = new Dictionary<string, object?>
        {
            ["id"] = "add-auth",
            ["priority"] = "High"
        };
        var result = CodingAgent.FormatToolCallArgs(args);
        Assert.Contains("id=\"add-auth\"", result);
        Assert.Contains("priority=\"High\"", result);
    }

    [Fact]
    public void FormatToolCallArgs_TruncatesLongValues()
    {
        var args = new Dictionary<string, object?>
        {
            ["description"] = new string('x', 100)
        };
        var result = CodingAgent.FormatToolCallArgs(args);
        Assert.Contains("…", result);
        Assert.True(result.Length <= 102); // maxLength + quotes
    }

    [Fact]
    public void FormatToolCallArgs_NullOrEmpty_ReturnsEmpty()
    {
        Assert.Equal("", CodingAgent.FormatToolCallArgs(null));
        Assert.Equal("", CodingAgent.FormatToolCallArgs(new Dictionary<string, object?>()));
    }

    [Fact]
    public void TruncateFirstLine_ReturnsFirstLine()
    {
        Assert.Equal("first line", CodingAgent.TruncateFirstLine("first line\nsecond line", 120));
    }

    [Fact]
    public void TruncateFirstLine_TruncatesLongLine()
    {
        var result = CodingAgent.TruncateFirstLine(new string('a', 200), 50);
        Assert.Equal(50, result.Length);
        Assert.EndsWith("…", result);
    }

    [Fact]
    public void TruncateFirstLine_ShortLine_ReturnsAsIs()
    {
        Assert.Equal("short", CodingAgent.TruncateFirstLine("short", 120));
    }

    // ── LastKnownContextTokens tests ──

    /// <summary>
    /// Chat client that returns a fixed response with token usage information.
    /// </summary>
    private sealed class UsageTrackingClient : IChatClient
    {
        private readonly int? _inputTokenCount;
        private readonly int? _outputTokenCount;
        public List<IList<ChatMessage>> ReceivedMessages { get; } = [];

        public UsageTrackingClient(int? inputTokenCount = null, int? outputTokenCount = null)
        {
            _inputTokenCount = inputTokenCount;
            _outputTokenCount = outputTokenCount;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ReceivedMessages.Add(messages.ToList());
            var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done."));
            if (_inputTokenCount.HasValue)
            {
                response.Usage = new UsageDetails
                {
                    InputTokenCount = _inputTokenCount,
                    OutputTokenCount = _outputTokenCount ?? 0,
                    TotalTokenCount = (_inputTokenCount ?? 0) + (_outputTokenCount ?? 0)
                };
            }
            return Task.FromResult(response);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ReceivedMessages.Add(messages.ToList());
            
            // Yield text content
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new TextContent("Done.")]
            };
            await Task.Yield();
            
            // Yield usage content if specified
            if (_inputTokenCount.HasValue)
            {
                yield return new ChatResponseUpdate
                {
                    Contents = [new UsageContent(new UsageDetails
                    {
                        InputTokenCount = _inputTokenCount,
                        OutputTokenCount = _outputTokenCount ?? 0,
                        TotalTokenCount = (_inputTokenCount ?? 0) + (_outputTokenCount ?? 0)
                    })]
                };
            }
            
            yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task ExecuteAsync_UpdatesLastKnownContextTokens_FromInputTokenCount()
    {
        // Arrange: client returns exact InputTokenCount = 50000
        var client = new UsageTrackingClient(inputTokenCount: 50000, outputTokenCount: 1000);
        var agent = new CodingAgent(client, MinimalOptions());
        var session = AgentSession.Create("token-test");

        // Act
        await agent.ExecuteAsync(session, "Hello", TestContext.Current.CancellationToken);

        // Assert: session.LastKnownContextTokens should be set to exact value from API
        Assert.Equal(50000, session.LastKnownContextTokens);
    }

    [Fact]
    public async Task ExecuteAsync_NullInputTokenCount_DoesNotUpdateLastKnownContextTokens()
    {
        // Arrange: client returns response without usage (null InputTokenCount)
        var client = new UsageTrackingClient(inputTokenCount: null);
        var agent = new CodingAgent(client, MinimalOptions());
        var session = AgentSession.Create("null-usage-test");
        session.LastKnownContextTokens = 12345; // Pre-set a value

        // Act
        await agent.ExecuteAsync(session, "Hello", TestContext.Current.CancellationToken);

        // Assert: LastKnownContextTokens should remain unchanged (not set to 0)
        Assert.Equal(12345, session.LastKnownContextTokens);
    }

    [Fact]
    public async Task ExecuteStreamingAsync_UpdatesLastKnownContextTokens_FromInputTokenCount()
    {
        // Arrange: client returns InputTokenCount = 75000 in streaming response
        var client = new UsageTrackingClient(inputTokenCount: 75000, outputTokenCount: 500);
        var agent = new CodingAgent(client, MinimalOptions());
        var session = AgentSession.Create("stream-token-test");

        // Act
        await foreach (var _ in agent.ExecuteStreamingAsync(session, "Stream test", TestContext.Current.CancellationToken)) { }

        // Assert: LastKnownContextTokens should be updated from usage
        Assert.Equal(75000, session.LastKnownContextTokens);
    }

    // ── Session History Tests (Regression tests for session duplication fix) ──

    /// <summary>
    /// Verifies that the session history derived from messages contains no duplicates.
    /// This is a regression test for the session duplication bug where messages were
    /// re-appended after compaction, causing duplicate entries.
    /// </summary>
    [Fact]
    public void SessionHistory_NoDuplicates_AfterDerivingFromMessages()
    {
        // Arrange: Create a messages list that simulates what StreamWithToolCallsAsync builds
        // messages = [system, user, assistant(with tool call), tool result, assistant(final)]
        var messages = new List<ChatMessage>
        {
            new ChatMessage(ChatRole.System, "You are a helpful assistant."),
            new ChatMessage(ChatRole.User, "Hello"),
            new ChatMessage(ChatRole.Assistant, [
                new TextContent("I'll help you."),
                new FunctionCallContent("call_1", "test_tool", new Dictionary<string, object?> { ["arg"] = "value" })
            ]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_1", "tool result")]),
            new ChatMessage(ChatRole.Assistant, "Final response")
        };

        // Act: Derive session history from messages (simulating the fix logic)
        var startIdx = messages.Count > 0 && messages[0].Role == ChatRole.System ? 1 : 0;
        var sessionHistory = new List<ChatMessage>(messages.Skip(startIdx));

        // Assert: No duplicate message content
        var textContents = sessionHistory
            .Where(m => m.Text != null)
            .Select(m => m.Text)
            .ToList();
        
        Assert.Equal(textContents.Count, textContents.Distinct().Count());
        
        // Verify the correct messages are in history (system excluded)
        Assert.Equal(4, sessionHistory.Count);
        Assert.Equal(ChatRole.User, sessionHistory[0].Role);
        Assert.Equal("Hello", sessionHistory[0].Text);
    }

    /// <summary>
    /// Verifies backward compatibility: deriving history from messages produces
    /// the same result as the old re-appending logic for the simple case.
    /// </summary>
    [Fact]
    public async Task SessionHistory_BackwardCompatibility_DerivedFromMessages()
    {
        // Arrange: Use a simple conversation flow without compaction
        var client = new StreamingResponseClient("Response");
        var agent = new CodingAgent(client, MinimalOptions());
        var session = AgentSession.Create("compat-test");
        var ct = TestContext.Current.CancellationToken;

        // Act: Execute a streaming call (no tool calls, no compaction)
        await foreach (var _ in agent.ExecuteStreamingAsync(session, "Hello", ct)) { }

        // Assert: Session should contain user + assistant (no system)
        Assert.Equal(2, session.MessageHistory.Count);
        Assert.Equal(ChatRole.User, session.MessageHistory[0].Role);
        Assert.Equal("Hello", session.MessageHistory[0].Text);
        Assert.Equal(ChatRole.Assistant, session.MessageHistory[1].Role);
        Assert.Equal("Response", session.MessageHistory[1].Text);
        
        // No system message in history
        Assert.DoesNotContain(session.MessageHistory, m => m.Role == ChatRole.System);
    }

    /// <summary>
    /// Verifies that when the first message in messages is a system prompt,
    /// it is correctly stripped from session history.
    /// </summary>
    [Fact]
    public void SessionHistory_SystemPrompt_StrippedWhenFirst()
    {
        // Arrange: Create messages with system prompt first
        var messages = new List<ChatMessage>
        {
            new ChatMessage(ChatRole.System, "System instructions here."),
            new ChatMessage(ChatRole.User, "User message"),
            new ChatMessage(ChatRole.Assistant, "Assistant response")
        };

        // Act: Apply the logic from StreamWithToolCallsAsync
        var startIdx = messages.Count > 0 && messages[0].Role == ChatRole.System ? 1 : 0;
        var sessionHistory = new List<ChatMessage>(messages.Skip(startIdx));

        // Assert: System prompt is stripped
        Assert.Equal(2, sessionHistory.Count);
        Assert.Equal(ChatRole.User, sessionHistory[0].Role);
        Assert.Equal(ChatRole.Assistant, sessionHistory[1].Role);
        Assert.DoesNotContain(sessionHistory, m => m.Role == ChatRole.System);
    }

    /// <summary>
    /// Verifies that when there's no system prompt, startIdx is 0 and all messages are included.
    /// </summary>
    [Fact]
    public void SessionHistory_NoSystemPrompt_AllMessagesIncluded()
    {
        // Arrange: Create messages without system prompt (edge case)
        var messages = new List<ChatMessage>
        {
            new ChatMessage(ChatRole.User, "User message"),
            new ChatMessage(ChatRole.Assistant, "Assistant response")
        };

        // Act: Apply the logic from StreamWithToolCallsAsync
        var startIdx = messages.Count > 0 && messages[0].Role == ChatRole.System ? 1 : 0;
        var sessionHistory = new List<ChatMessage>(messages.Skip(startIdx));

        // Assert: All messages included
        Assert.Equal(2, sessionHistory.Count);
        Assert.Equal(ChatRole.User, sessionHistory[0].Role);
        Assert.Equal(ChatRole.Assistant, sessionHistory[1].Role);
    }

    /// <summary>
    /// Verifies that multiple tool calls and results don't cause duplicates in session history.
    /// </summary>
    [Fact]
    public async Task SessionHistory_MultipleToolCalls_NoDuplicates()
    {
        // This test uses ToolCallingClient which makes two calls (tool call + final response)
        var client = new ToolCallingClient(
            "test_tool",
            new Dictionary<string, object?> { ["arg"] = "value" },
            "Final response");

        var opts = ToolCallOptions();
        opts.CustomTools = [AIFunctionFactory.Create(
            (string arg) => $"Tool result for {arg}", "test_tool")];

        var agent = new CodingAgent(client, opts);
        var session = AgentSession.Create("multi-tool-test");
        var ct = TestContext.Current.CancellationToken;

        // Act
        await foreach (var _ in agent.ExecuteStreamingAsync(session, "Do something", ct)) { }

        // Assert: Session should have user, assistant(with tool call), tool result, assistant(final)
        // No duplicates
        Assert.True(session.MessageHistory.Count >= 3, $"Expected at least 3 messages, got {session.MessageHistory.Count}");
        
        // Check for no duplicate text content
        var textMessages = session.MessageHistory
            .Where(m => !string.IsNullOrEmpty(m.Text))
            .ToList();
        
        var textContents = textMessages.Select(m => m.Text).ToList();
        Assert.Equal(textContents.Count, textContents.Distinct().Count());
    }

    // ── CompactionClient tests ──

    [Fact]
    public void CompactionClient_WhenSet_IsPassedToCompactor()
    {
        // Verifies that when AgentOptions.CompactionClient is set, the CodingAgent
        // passes it to ContextCompactor instead of the main client.
        var compactionClient = new FixedResponseClient("compaction-response");
        var mainClient = new FixedResponseClient("main-response");
        var options = MinimalOptions();
        options.CompactionClient = compactionClient;

        var agent = new CodingAgent(mainClient, options);

        // Use reflection to inspect the private _compactor field
        var compactorField = typeof(CodingAgent).GetField("_compactor", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var compactor = compactorField.GetValue(agent);
        var compactorClientField = compactor!.GetType().GetField("_client", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var actualClient = compactorClientField.GetValue(compactor);

        Assert.Same(compactionClient, actualClient);
    }

    [Fact]
    public void CompactionClient_WhenNull_CompactorUsesMainClient()
    {
        // Verifies that when AgentOptions.CompactionClient is null (the default),
        // the CodingAgent passes the main client to ContextCompactor.
        var mainClient = new FixedResponseClient("main-response");
        var options = MinimalOptions();
        // CompactionClient is null by default — no need to set it

        var agent = new CodingAgent(mainClient, options);

        var compactorField = typeof(CodingAgent).GetField("_compactor", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var compactor = compactorField.GetValue(agent);
        var compactorClientField = compactor!.GetType().GetField("_client", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var actualClient = compactorClientField.GetValue(compactor);

        Assert.Same(mainClient, actualClient);
    }

    /// <summary>
    /// Fake client that simulates a two-round tool-call loop with different
    /// per-round input token counts. Supports both the non-streaming and the
    /// streaming code paths.
    /// </summary>
    private sealed class MultiRoundUsageClient : IChatClient
    {
        private readonly string _toolName;
        private readonly Dictionary<string, object?> _toolArgs;
        private readonly long _firstRoundInput;
        private readonly long _finalRoundInput;
        private int _callCount;

        public int CallCount => _callCount;

        public MultiRoundUsageClient(string toolName, Dictionary<string, object?> toolArgs,
            long firstRoundInput, long finalRoundInput)
        {
            _toolName = toolName;
            _toolArgs = toolArgs;
            _firstRoundInput = firstRoundInput;
            _finalRoundInput = finalRoundInput;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            _callCount++;
            if (_callCount == 1)
            {
                var msg = new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("call_1", _toolName, _toolArgs)]);
                return Task.FromResult(new ChatResponse(msg)
                {
                    FinishReason = ChatFinishReason.ToolCalls,
                    Usage = new UsageDetails
                    {
                        InputTokenCount = _firstRoundInput,
                        OutputTokenCount = 10,
                        TotalTokenCount = _firstRoundInput + 10,
                    },
                });
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "All done."))
            {
                FinishReason = ChatFinishReason.Stop,
                Usage = new UsageDetails
                {
                    InputTokenCount = _finalRoundInput,
                    OutputTokenCount = 20,
                    TotalTokenCount = _finalRoundInput + 20,
                },
            });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _callCount++;
            var round = _callCount;
            await Task.Yield();

            if (round == 1)
            {
                yield return new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents = [new FunctionCallContent("call_1", _toolName, _toolArgs)],
                };
                yield return new ChatResponseUpdate
                {
                    Contents = [new UsageContent(new UsageDetails
                    {
                        InputTokenCount = _firstRoundInput,
                        OutputTokenCount = 10,
                        TotalTokenCount = _firstRoundInput + 10,
                    })],
                };
                yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.ToolCalls };
            }
            else
            {
                yield return new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents = [new TextContent("All done.")],
                };
                yield return new ChatResponseUpdate
                {
                    Contents = [new UsageContent(new UsageDetails
                    {
                        InputTokenCount = _finalRoundInput,
                        OutputTokenCount = 20,
                        TotalTokenCount = _finalRoundInput + 20,
                    })],
                };
                yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop };
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static AgentOptions MultiRoundOptions()
    {
        var opts = MinimalOptions();
        opts.CustomTools = [AIFunctionFactory.Create((string id) => $"tool-result:{id}", "do_thing")];
        return opts;
    }

    [Fact]
    public async Task ExecuteAsync_MultiRoundToolLoop_LastKnownContextTokensIsFinalRoundNotSum()
    {
        var client = new MultiRoundUsageClient(
            "do_thing", new Dictionary<string, object?> { ["id"] = "x" },
            firstRoundInput: 10_000, finalRoundInput: 15_000);

        var agent = new CodingAgent(client, MultiRoundOptions());
        var session = AgentSession.Create("multi-round");

        await agent.ExecuteAsync(session, "Do the thing", TestContext.Current.CancellationToken);

        Assert.Equal(2, client.CallCount);
        Assert.Equal(15_000, session.LastKnownContextTokens);
        Assert.NotEqual(25_000, session.LastKnownContextTokens);
    }

    [Fact]
    public async Task ExecuteStreamingAsync_MultiRoundToolLoop_LastKnownContextTokensIsFinalRoundNotSum()
    {
        var client = new MultiRoundUsageClient(
            "do_thing", new Dictionary<string, object?> { ["id"] = "x" },
            firstRoundInput: 10_000, finalRoundInput: 15_000);

        var opts = MultiRoundOptions();
        opts.ShowToolCallsInStream = false;

        var agent = new CodingAgent(client, opts);
        var session = AgentSession.Create("multi-round-stream");

        await foreach (var _ in agent.ExecuteStreamingAsync(session, "Do the thing",
            TestContext.Current.CancellationToken)) { }

        Assert.Equal(2, client.CallCount);
        Assert.Equal(15_000, session.LastKnownContextTokens);
        Assert.NotEqual(25_000, session.LastKnownContextTokens);
    }

    [Fact]
    public async Task ExecuteAsync_MultiRoundToolLoop_DoesNotTriggerPrematureCompaction()
    {
        // Aggregate across rounds (90k) would exceed the 80k threshold, but the
        // real context after the final round is only 40k — no compaction expected.
        var client = new MultiRoundUsageClient(
            "do_thing", new Dictionary<string, object?> { ["id"] = "x" },
            firstRoundInput: 50_000, finalRoundInput: 40_000);

        var opts = MultiRoundOptions();
        opts.MaxContextTokens = 100_000;
        opts.CompactionThreshold = 0.8;

        var agent = new CodingAgent(client, opts);
        var session = AgentSession.Create("no-premature-compaction");

        await agent.ExecuteAsync(session, "Do the thing", TestContext.Current.CancellationToken);
        Assert.Equal(40_000, session.LastKnownContextTokens);

        var countAfterFirst = session.MessageHistory.Count;

        // A second turn would compact first if LastKnownContextTokens were inflated.
        await agent.ExecuteAsync(session, "Do it again", TestContext.Current.CancellationToken);

        Assert.Equal(40_000, session.LastKnownContextTokens);
        Assert.True(session.MessageHistory.Count > countAfterFirst);
        Assert.DoesNotContain(session.MessageHistory,
            m => m.Text?.Contains("CONTEXT SUMMARY", StringComparison.OrdinalIgnoreCase) == true);
    }

    [Fact]
    public async Task ShowToolCallsInStream_RecordsFinalRoundInputTokens()
    {
        var client = new MultiRoundUsageClient(
            "do_thing", new Dictionary<string, object?> { ["id"] = "x" },
            firstRoundInput: 10_000, finalRoundInput: 15_000);

        var opts = MultiRoundOptions();
        opts.ShowToolCallsInStream = true;

        var agent = new CodingAgent(client, opts);
        var session = AgentSession.Create("show-tool-calls-usage");

        await foreach (var _ in agent.ExecuteStreamingAsync(session, "Do the thing",
            TestContext.Current.CancellationToken)) { }

        Assert.Equal(2, client.CallCount);
        Assert.Equal(15_000, session.LastKnownContextTokens);
    }

    // ── SubAgentChanged agent-level forwarding tests ──

    /// <summary>
    /// Parent options with sub-agents enabled and a real model catalog, so the
    /// sub-agent runs on a dedicated factory client and the emitted Model is meaningful.
    /// </summary>
    private static AgentOptions SubAgentEnabledOptions(Func<string, IChatClient> clientFactory)
    {
        var subOptions = new SubAgentOptions();
        subOptions.AvailableModels.Add(new SubAgentModelInfo("sub-model"));
        subOptions.ClientFactory = clientFactory;
        return new AgentOptions
        {
            WorkDirectory = Path.GetTempPath(),
            EnableBash = false,
            EnableFileOps = false,
            EnableSkills = false,
            AutoLoadWorkspaceInstructions = false,
            SystemPrompt = "You are a test agent.",
            SubAgents = subOptions
        };
    }

    /// <summary>
    /// Thread-safe, deterministically awaitable collector for agent-level
    /// <c>SubAgentChanged</c> notifications. The forwarding handler runs on the sub-agent
    /// runner thread while the test thread asserts, and terminal events are raised AFTER
    /// awaiters are signalled — so tests must await delivery rather than assume it.
    /// </summary>
    private sealed class AgentEventCollector
    {
        private readonly ConcurrentQueue<SubAgentInfo> _events = new();
        private readonly object _sync = new();
        private readonly List<(int Count, TaskCompletionSource<bool> Signal)> _waiters = new();
        private int _count;

        public void Handle(SubAgentInfo info)
        {
            _events.Enqueue(info);
            var reached = Interlocked.Increment(ref _count);

            List<TaskCompletionSource<bool>>? toSignal = null;
            lock (_sync)
            {
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].Count <= reached)
                    {
                        (toSignal ??= new List<TaskCompletionSource<bool>>()).Add(_waiters[i].Signal);
                        _waiters.RemoveAt(i);
                    }
                }
            }

            if (toSignal is null) return;
            foreach (var signal in toSignal)
                signal.TrySetResult(true);
        }

        public int Count => Volatile.Read(ref _count);

        public IReadOnlyList<SubAgentInfo> Events => _events.ToArray();

        public async Task WaitForCountAsync(int count)
        {
            TaskCompletionSource<bool> signal;
            lock (_sync)
            {
                if (Volatile.Read(ref _count) >= count) return;
                signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((count, signal));
            }

            var finished = await Task.WhenAny(signal.Task, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.True(ReferenceEquals(finished, signal.Task),
                $"Timed out waiting for {count} agent-level SubAgentChanged event(s); only {Count} arrived.");
        }

        public async Task AssertNoMoreThanAsync(int expected)
        {
            await Task.Delay(250);
            Assert.Equal(expected, Count);
        }
    }

    /// <summary>
    /// Parent chat client that drives the agent through the REAL sub-agent tool path:
    /// round 1 issues a <c>start_sub_agent</c> call, round 2 issues <c>await_sub_agents</c>,
    /// round 3 returns final text. This exercises lazy manager creation plus tool
    /// construction/invocation instead of poking at internals via reflection.
    /// </summary>
    private sealed class SubAgentToolDrivingClient : IChatClient
    {
        private readonly string[] _toolSequence;
        private readonly string _finalText;
        private readonly Dictionary<string, object?> _startArgs;
        private int _round;

        /// <summary>Signalled once the parent has issued the start_sub_agent call.</summary>
        public TaskCompletionSource<bool> StartCallIssued { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SubAgentToolDrivingClient(
            Dictionary<string, object?> startArgs,
            string[]? toolSequence = null,
            string finalText = "parent done")
        {
            _startArgs = startArgs;
            _toolSequence = toolSequence ?? ["start_sub_agent", "await_sub_agents"];
            _finalText = finalText;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            _ = messages.ToList();
            var index = _round++;

            if (index < _toolSequence.Length)
            {
                var name = _toolSequence[index];
                var args = name == "start_sub_agent"
                    ? _startArgs
                    : new Dictionary<string, object?>();

                if (name == "start_sub_agent")
                    StartCallIssued.TrySetResult(true);

                var msg = new ChatMessage(ChatRole.Assistant,
                    new AIContent[] { new FunctionCallContent("call_" + index, name, args) });
                return Task.FromResult(new ChatResponse(msg) { FinishReason = ChatFinishReason.ToolCalls });
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _finalText))
            {
                FinishReason = ChatFinishReason.Stop
            });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>
    /// Sub-agent chat client that never completes until a gate is set, so a sub-agent
    /// stays Running while the parent agent is disposed.
    /// </summary>
    private sealed class GatedResponseClient : IChatClient
    {
        private readonly TaskCompletionSource<bool> _gate;

        /// <summary>Signalled once the sub-agent has actually entered the client call.</summary>
        public TaskCompletionSource<bool> Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GatedResponseClient(TaskCompletionSource<bool> gate) => _gate = gate;

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult(true);
            var cancelTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => cancelTcs.TrySetResult(true)))
            {
                var finished = await Task.WhenAny(_gate.Task, cancelTcs.Task).ConfigureAwait(false);
                if (ReferenceEquals(finished, cancelTcs.Task))
                    throw new OperationCanceledException(cancellationToken);
            }

            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done."));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task Agent_SubAgentChanged_Receives_First_Running_Event_Via_Tool_Path()
    {
        // Drives the sub-agent through the agent's registered start_sub_agent tool so the
        // real lazy-creation + tool-construction path must wire forwarding BEFORE the first
        // Running event. A regression there would leave the collector empty.
        var subClient = new FixedResponseClient("sub summary");
        var options = SubAgentEnabledOptions(_ => subClient);
        var parentClient = new SubAgentToolDrivingClient(
            new Dictionary<string, object?> { ["task"] = "analyze the repo", ["model"] = "sub-model" });

        await using var agent = new CodingAgent(parentClient, options);

        // Subscribed BEFORE any execution — the manager does not exist yet.
        var collector = new AgentEventCollector();
        agent.SubAgentChanged += collector.Handle;
        Assert.Null(agent.ActiveSubAgentManager);

        var result = await agent.ExecuteAsync("delegate the work", TestContext.Current.CancellationToken);

        Assert.Equal("Success", result.Status);
        Assert.True(parentClient.StartCallIssued.Task.IsCompleted,
            "The parent client must have issued the start_sub_agent tool call.");

        // Running + terminal, both forwarded through the agent-level event.
        await collector.WaitForCountAsync(2);

        var events = collector.Events;
        var running = events[0];
        Assert.Equal(SubAgentStatus.Running, running.Status);
        Assert.Equal("analyze the repo", running.Task);
        Assert.Equal("sub-model", running.Model);
        Assert.False(string.IsNullOrEmpty(running.Id));
        Assert.Null(running.CompletedAt);

        // The manager was created lazily by the tool path, not up front.
        Assert.NotNull(agent.ActiveSubAgentManager);

        await collector.AssertNoMoreThanAsync(2);
    }

    [Fact]
    public async Task Agent_SubAgentChanged_Forwards_Terminal_Event_Via_Tool_Path()
    {
        var subClient = new FixedResponseClient("all done");
        var options = SubAgentEnabledOptions(_ => subClient);
        var parentClient = new SubAgentToolDrivingClient(
            new Dictionary<string, object?> { ["task"] = "work", ["model"] = "sub-model" });

        await using var agent = new CodingAgent(parentClient, options);
        var collector = new AgentEventCollector();
        agent.SubAgentChanged += collector.Handle;

        await agent.ExecuteAsync("delegate", TestContext.Current.CancellationToken);
        await collector.WaitForCountAsync(2);

        var events = collector.Events;
        Assert.Equal(SubAgentStatus.Running, events[0].Status);

        var terminal = events[1];
        Assert.Equal(SubAgentStatus.Completed, terminal.Status);
        Assert.Equal("all done", terminal.Summary);
        Assert.Equal(events[0].Id, terminal.Id);
        Assert.Equal("sub-model", terminal.Model);
        Assert.NotNull(terminal.CompletedAt);
        Assert.Null(terminal.Error);

        await collector.AssertNoMoreThanAsync(2);
    }

    [Fact]
    public async Task Agent_SubAgentChanged_Per_Handler_Payload_Is_Isolated()
    {
        var subClient = new FixedResponseClient("sub summary");
        var options = SubAgentEnabledOptions(_ => subClient);
        var parentClient = new SubAgentToolDrivingClient(
            new Dictionary<string, object?> { ["task"] = "work", ["model"] = "sub-model" });

        await using var agent = new CodingAgent(parentClient, options);

        var collectorA = new AgentEventCollector();
        var collectorB = new AgentEventCollector();
        agent.SubAgentChanged += collectorA.Handle;
        agent.SubAgentChanged += collectorB.Handle;

        await agent.ExecuteAsync("delegate", TestContext.Current.CancellationToken);
        await collectorA.WaitForCountAsync(2);
        await collectorB.WaitForCountAsync(2);

        var a = collectorA.Events[0];
        var b = collectorB.Events[0];
        Assert.NotSame(a, b);
        Assert.Equal(a.Id, b.Id);
        Assert.Null(b.Summary);

        // Mutating one agent-level subscriber's copy must not affect the other's.
        a.Summary = "mutated";
        Assert.Null(b.Summary);
        Assert.NotEqual("mutated", b.Summary);

        // Terminal payloads are distinct instances as well.
        Assert.NotSame(collectorA.Events[1], collectorB.Events[1]);
        collectorA.Events[1].Error = "mutated-error";
        Assert.Null(collectorB.Events[1].Error);
    }

    [Fact]
    public async Task Agent_SubAgentChanged_Throwing_Handler_Does_Not_Break_Others()
    {
        var subClient = new FixedResponseClient("sub summary");
        var options = SubAgentEnabledOptions(_ => subClient);
        var parentClient = new SubAgentToolDrivingClient(
            new Dictionary<string, object?> { ["task"] = "work", ["model"] = "sub-model" });

        await using var agent = new CodingAgent(parentClient, options);

        var throwCount = 0;
        var collector = new AgentEventCollector();
        agent.SubAgentChanged += _ =>
        {
            Interlocked.Increment(ref throwCount);
            throw new InvalidOperationException("agent handler boom");
        };
        agent.SubAgentChanged += collector.Handle;

        await agent.ExecuteAsync("delegate", TestContext.Current.CancellationToken);
        await collector.WaitForCountAsync(2);

        // The throwing branch ran for both transitions...
        Assert.Equal(2, Volatile.Read(ref throwCount));
        // ...and the healthy subscriber still received both.
        var events = collector.Events;
        Assert.Equal(SubAgentStatus.Running, events[0].Status);
        Assert.Equal(SubAgentStatus.Completed, events[1].Status);

        await collector.AssertNoMoreThanAsync(2);
    }

    [Fact]
    public async Task Agent_SubAgentChanged_Disposal_Delivers_Cancelled()
    {
        // The sub-agent is gated so it is provably still Running when the agent is disposed.
        // CodingAgent.DisposeAsync unsubscribes only AFTER the manager's disposal completes,
        // so the disposal-triggered Cancelled event must still reach agent-level subscribers.
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subClient = new GatedResponseClient(gate);
        var options = SubAgentEnabledOptions(_ => subClient);
        // Only start the sub-agent — never await it, so it is still running at disposal.
        var parentClient = new SubAgentToolDrivingClient(
            new Dictionary<string, object?> { ["task"] = "long work", ["model"] = "sub-model" },
            toolSequence: ["start_sub_agent"]);

        var agent = new CodingAgent(parentClient, options);
        var collector = new AgentEventCollector();
        agent.SubAgentChanged += collector.Handle;

        try
        {
            await agent.ExecuteAsync("delegate", TestContext.Current.CancellationToken);

            // Running has been forwarded and the sub-agent is genuinely in flight.
            await collector.WaitForCountAsync(1);
            Assert.Equal(SubAgentStatus.Running, collector.Events[0].Status);
            await subClient.Entered.Task;
            Assert.Equal(1, collector.Count);
        }
        finally
        {
            // Disposing the agent disposes the manager it owns; never dispose the
            // manager directly (ActiveSubAgentManager is inspection-only).
            await agent.DisposeAsync();
            gate.TrySetResult(true);
        }

        await collector.WaitForCountAsync(2);
        var terminal = collector.Events[1];
        Assert.Equal(SubAgentStatus.Cancelled, terminal.Status);
        Assert.Equal(collector.Events[0].Id, terminal.Id);
        Assert.NotNull(terminal.CompletedAt);

        await collector.AssertNoMoreThanAsync(2);
    }
}
