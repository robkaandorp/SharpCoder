using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.AI;
using SharpCoder;

namespace SharpCoder.Tests;

public class ContextCompactorTests
{
    /// <summary>Minimal chat client mock that returns a fixed summary.</summary>
    private sealed class MockSummarizingClient : IChatClient
    {
        private readonly string _summary;
        public int CallCount { get; private set; }

        public MockSummarizingClient(string summary = "Summary of prior conversation.")
        {
            _summary = summary;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, _summary));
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

    /// <summary>Client that throws when called (to verify compaction is NOT triggered).</summary>
    private sealed class ThrowingClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Should not be called");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Client that fails on summarization to test error resilience.</summary>
    private sealed class FailingClient : IChatClient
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

    [Fact]
    public async Task CompactIfNeeded_BelowThreshold_DoesNotCompact()
    {
        var client = new ThrowingClient();
        var compactor = new ContextCompactor(client);
        var session = AgentSession.Create();
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "Hello"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "Hi"));

        var options = new AgentOptions { MaxContextTokens = 100_000 };
        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal(2, session.MessageHistory.Count);
    }

    [Fact]
    public async Task CompactIfNeeded_DisabledAutoCompaction_DoesNotCompact()
    {
        var client = new ThrowingClient();
        var compactor = new ContextCompactor(client);
        var session = CreateLargeSession(100);

        var options = new AgentOptions
        {
            MaxContextTokens = 100,
            EnableAutoCompaction = false
        };

        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);
        Assert.False(result);
    }

    [Fact]
    public async Task CompactIfNeeded_AboveThreshold_CompactsOldMessages()
    {
        var mockClient = new MockSummarizingClient("Compressed conversation summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = CreateLargeSession(20);

        var options = new AgentOptions
        {
            MaxContextTokens = 100, // Very low threshold to trigger compaction
            CompactionMaxTokens = 2000, // Keep old messages within the chunk budget so the single-call path is used
            CompactionThreshold = 0.5,
            CompactionRetainRecent = 5
        };

        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Equal(1, mockClient.CallCount);
        // Should have: 1 summary message + 5 recent = 6 total
        Assert.Equal(6, session.MessageHistory.Count);
        Assert.Contains("[CONTEXT SUMMARY", session.MessageHistory[0].Text!);
        Assert.Contains("Compressed conversation summary", session.MessageHistory[0].Text!);
    }

    [Fact]
    public async Task CompactIfNeeded_PreservesRecentMessages()
    {
        var mockClient = new MockSummarizingClient();
        var compactor = new ContextCompactor(mockClient);

        var session = AgentSession.Create();
        for (int i = 0; i < 20; i++)
        {
            // Use large enough messages to trigger compaction at low thresholds
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 200)));
        }

        var options = new AgentOptions
        {
            MaxContextTokens = 100,
            CompactionThreshold = 0.1,
            CompactionRetainRecent = 3
        };

        await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        // Last 3 messages should be preserved verbatim
        Assert.Contains("Message-17", session.MessageHistory[^3].Text!);
        Assert.Contains("Message-18", session.MessageHistory[^2].Text!);
        Assert.Contains("Message-19", session.MessageHistory[^1].Text!);
    }

    [Fact]
    public async Task CompactIfNeeded_TooFewMessages_DoesNotCompact()
    {
        var client = new ThrowingClient();
        var compactor = new ContextCompactor(client);

        var session = AgentSession.Create();
        // Add few but large messages
        for (int i = 0; i < 3; i++)
            session.MessageHistory.Add(new ChatMessage(ChatRole.User, new string('x', 10000)));

        var options = new AgentOptions
        {
            MaxContextTokens = 100,
            CompactionThreshold = 0.01,
            CompactionRetainRecent = 5 // Retain more than we have
        };

        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);
        Assert.False(result); // Not enough messages to compact
    }

    [Fact]
    public async Task CompactIfNeeded_SummarizationFails_ReturnsFalseAndPreservesHistory()
    {
        // Use ForceCompactAsync to exercise the substituteNullSummary=false path,
        // where per-chunk failures must cause the whole compaction to return false.
        var client = new FailingClient();
        var compactor = new ContextCompactor(client);
        var session = CreateLargeSession(20);
        var originalCount = session.MessageHistory.Count;

        var options = new AgentOptions
        {
            MaxContextTokens = 100,
            CompactionThreshold = 0.1,
            CompactionRetainRecent = 5
        };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal(originalCount, session.MessageHistory.Count); // History unchanged
    }

    [Fact]
    public void IsContextOverflowError_MatchingMessage_ReturnsTrue()
    {
        var ex = new InvalidOperationException("Request failed: model_max_prompt_tokens_exceeded");
        Assert.True(ContextCompactor.IsContextOverflowError(ex));
    }

    [Fact]
    public void IsContextOverflowError_InnerExceptionMatches_ReturnsTrue()
    {
        var inner = new InvalidOperationException("model_max_prompt_tokens_exceeded");
        var outer = new Exception("Outer error", inner);
        Assert.True(ContextCompactor.IsContextOverflowError(outer));
    }

    [Fact]
    public void IsContextOverflowError_NoMatch_ReturnsFalse()
    {
        var ex = new InvalidOperationException("Some other error");
        Assert.False(ContextCompactor.IsContextOverflowError(ex));
    }

    [Fact]
    public void IsContextOverflowError_NullException_ReturnsFalse()
    {
        Assert.False(ContextCompactor.IsContextOverflowError(null));
    }

    [Fact]
    public void IsContextOverflowError_NestedInnerException_ThreeLevelsDeep_ReturnsTrue()
    {
        // 3 levels deep: outer -> middle -> inner (where inner has the error)
        var inner = new InvalidOperationException("model_max_prompt_tokens_exceeded");
        var middle = new Exception("Middle exception", inner);
        var outer = new Exception("Outer exception", middle);
        Assert.True(ContextCompactor.IsContextOverflowError(outer));
    }

    [Fact]
    public void IsContextOverflowError_ErrorInData_DoesNotMatch()
    {
        // Error string in ex.Data should NOT match - only message and InnerException chain
        var ex = new InvalidOperationException("Some other error");
        ex.Data["error"] = "model_max_prompt_tokens_exceeded";
        Assert.False(ContextCompactor.IsContextOverflowError(ex));
    }

    [Theory]
    [InlineData("context window exceeds limit")]
    [InlineData("context window exceeds the limit")]
    [InlineData("CONTEXT WINDOW EXCEEDS LIMIT")]
    [InlineData("Maximum context length")]
    [InlineData("maximum context length exceeded")]
    [InlineData("Max prompt tokens exceeded")]
    [InlineData("max prompt tokens")]
    [InlineData("Prompt too long")]
    [InlineData("prompt too long for model")]
    [InlineData("invalid_request_prompt_too_long")]
    [InlineData("INVALID_REQUEST_PROMPT_TOO_LONG")]
    public void IsContextOverflowError_ProviderVariants_ReturnsTrue(string errorPhrase)
    {
        var ex = new InvalidOperationException($"API error: {errorPhrase}");
        Assert.True(ContextCompactor.IsContextOverflowError(ex), $"Expected true for: {errorPhrase}");
    }

    [Theory]
    [InlineData("context window")]
    [InlineData("context limit")]
    [InlineData("max tokens")]
    [InlineData("prompt is long")]
    [InlineData("maximum length exceeded")]  // missing "context"
    [InlineData("The prompt is too long for the model")] // different phrase
    [InlineData("error code 3059 in unrelated payload")]
    public void IsContextOverflowError_UnrelatedErrors_ReturnsFalse(string errorPhrase)
    {
        var ex = new InvalidOperationException(errorPhrase);
        Assert.False(ContextCompactor.IsContextOverflowError(ex), $"Expected false for: {errorPhrase}");
    }

    [Fact]
    public void IsContextOverflowError_NestedInnerException_VariantInMiddle_ReturnsTrue()
    {
        var inner = new InvalidOperationException("context window exceeds limit");
        var outer = new Exception("Outer error", inner);
        Assert.True(ContextCompactor.IsContextOverflowError(outer));
    }

    [Fact]
    public void IsContextOverflowError_OriginalPhraseStillWorks_ReturnsTrue()
    {
        var ex = new InvalidOperationException("model_max_prompt_tokens_exceeded");
        Assert.True(ContextCompactor.IsContextOverflowError(ex));
    }

    [Fact]
    public void IsContextOverflowError_InnerExceptionWithVariant_ReturnsTrue()
    {
        var inner = new Exception("maximum context length");
        var outer = new Exception("Some other outer error", inner);
        Assert.True(ContextCompactor.IsContextOverflowError(outer));
    }

    [Fact]
    public async Task ForceCompactAsync_BelowThreshold_StillCompacts()
    {
        // ForceCompactAsync should compact even if token count is below threshold
        var mockClient = new MockSummarizingClient("Forced summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // Add enough messages to compact (more than CompactionRetainRecent + 1)
        for (int i = 0; i < 15; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message {i}"));

        // Options with a very high threshold — normal compaction would NOT trigger
        var options = new AgentOptions
        {
            MaxContextTokens = 10_000_000,
            CompactionThreshold = 0.99,
            CompactionRetainRecent = 5,
            CompactionRetainTokens = 10,
        };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Equal(1, mockClient.CallCount);
        // 1 summary + 5 recent = 6
        Assert.Equal(6, session.MessageHistory.Count);
        Assert.Contains("[CONTEXT SUMMARY", session.MessageHistory[0].Text!);
        Assert.Contains("Forced summary.", session.MessageHistory[0].Text!);
    }

    [Fact]
    public async Task ForceCompactAsync_InvokesOnCompactedCallback()
    {
        var mockClient = new MockSummarizingClient("Summary text.");
        var compactor = new ContextCompactor(mockClient);
        var session = CreateLargeSession(20);

        CompactionResult? callbackResult = null;
        var options = new AgentOptions
        {
            CompactionRetainRecent = 5,
            CompactionRetainTokens = 10,
            OnCompacted = r => callbackResult = r,
        };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.NotNull(callbackResult);
        Assert.True(callbackResult!.TokensBefore > 0);
    }

    [Fact]
    public async Task ForceCompactAsync_RespectsCompactionRetainRecent()
    {
        // Verify that the last N messages remain verbatim after ForceCompactAsync
        var mockClient = new MockSummarizingClient("Summary of old messages.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // Add exactly 15 messages with distinct content
        for (int i = 0; i < 15; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"UniqueMessage-{i}"));

        var options = new AgentOptions
        {
            CompactionRetainRecent = 4,  // Keep last 4 messages verbatim
            CompactionRetainTokens = 10, // tiny tail budget so retention follows the floor
        };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        // 1 summary + 4 recent = 5 total
        Assert.Equal(5, session.MessageHistory.Count);

        // First message is the summary
        Assert.Contains("[CONTEXT SUMMARY", session.MessageHistory[0].Text!);

        // Last 4 messages should be verbatim (indices 11, 12, 13, 14 from original)
        // After compaction they are at indices 1, 2, 3, 4
        Assert.Equal("UniqueMessage-11", session.MessageHistory[1].Text);
        Assert.Equal("UniqueMessage-12", session.MessageHistory[2].Text);
        Assert.Equal("UniqueMessage-13", session.MessageHistory[3].Text);
        Assert.Equal("UniqueMessage-14", session.MessageHistory[4].Text);
    }

    [Fact]
    public async Task CompactIfNeededAsync_LiveMessages_OverThreshold_CompactsAndUpdatesSession()
    {
        var mockClient = new MockSummarizingClient("Live compaction summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // Build a live messages list with a system prompt + many large messages
        var messages = new List<Microsoft.Extensions.AI.ChatMessage>
        {
            new(Microsoft.Extensions.AI.ChatRole.System, "You are a helpful assistant.")
        };
        for (int i = 0; i < 20; i++)
            messages.Add(new Microsoft.Extensions.AI.ChatMessage(
                i % 2 == 0 ? Microsoft.Extensions.AI.ChatRole.User : Microsoft.Extensions.AI.ChatRole.Assistant,
                $"Message {i}: " + new string('x', 200)));

        // Sync session history to non-system messages (mimicking in-loop state)
        session.MessageHistory = new List<Microsoft.Extensions.AI.ChatMessage>(messages.Skip(1));

        var options = new AgentOptions
        {
            MaxContextTokens = 100,       // Very low to trigger compaction
            CompactionThreshold = 0.1,
            CompactionRetainRecent = 5,
        };

        var result = await compactor.CompactIfNeededAsync(session, messages, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        // Live messages list: system prompt + summary + 5 recent = 7
        Assert.Equal(7, messages.Count);
        Assert.Equal(Microsoft.Extensions.AI.ChatRole.System, messages[0].Role);
        Assert.Contains("[CONTEXT SUMMARY", messages[1].Text!);
        Assert.Contains("Live compaction summary.", messages[1].Text!);

        // session.MessageHistory should also be updated (without system prompt)
        Assert.Equal(6, session.MessageHistory.Count);
        Assert.Contains("[CONTEXT SUMMARY", session.MessageHistory[0].Text!);
    }

    [Fact]
    public async Task CompactIfNeededAsync_LiveMessages_BelowThreshold_DoesNotCompact()
    {
        var client = new ThrowingClient();
        var compactor = new ContextCompactor(client);

        var messages = new List<Microsoft.Extensions.AI.ChatMessage>
        {
            new(Microsoft.Extensions.AI.ChatRole.User, "Hello"),
            new(Microsoft.Extensions.AI.ChatRole.Assistant, "Hi"),
        };

        var options = new AgentOptions { MaxContextTokens = 100_000 };

        var result = await compactor.CompactIfNeededAsync(null, messages, options, TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal(2, messages.Count);
    }

    [Fact]
    public async Task CompactIfNeededAsync_LiveMessages_OverThreshold_InvokesOnCompactedCallback()
    {
        // Verify that mid-loop compaction invokes the OnCompacted callback
        var mockClient = new MockSummarizingClient("Mid-loop summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // Build a live messages list with a system prompt + many large messages
        var messages = new List<Microsoft.Extensions.AI.ChatMessage>
        {
            new(Microsoft.Extensions.AI.ChatRole.System, "You are a helpful assistant.")
        };
        for (int i = 0; i < 20; i++)
            messages.Add(new Microsoft.Extensions.AI.ChatMessage(
                i % 2 == 0 ? Microsoft.Extensions.AI.ChatRole.User : Microsoft.Extensions.AI.ChatRole.Assistant,
                $"Message {i}: " + new string('x', 200)));

        // Sync session history to non-system messages (mimicking in-loop state)
        session.MessageHistory = new List<Microsoft.Extensions.AI.ChatMessage>(messages.Skip(1));

        CompactionResult? callbackResult = null;
        var options = new AgentOptions
        {
            MaxContextTokens = 100,       // Very low to trigger compaction
            CompactionThreshold = 0.1,
            CompactionRetainRecent = 5,
            OnCompacted = r => callbackResult = r,
        };

        var result = await compactor.CompactIfNeededAsync(session, messages, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.NotNull(callbackResult);
        Assert.True(callbackResult!.TokensBefore > 0);
        Assert.True(callbackResult.MessagesBefore > callbackResult.MessagesAfter);
        // Verify compaction occurred: before count should be greater than after count
        Assert.Equal(20, callbackResult.MessagesBefore); // 20 non-system messages before
        Assert.Equal(6, callbackResult.MessagesAfter);   // 1 summary + 5 recent after
    }

    private static AgentSession CreateLargeSession(int messageCount)
    {
        var session = AgentSession.Create();
        for (int i = 0; i < messageCount; i++)
        {
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message {i}: " + new string('a', 200)));
        }
        return session;
    }

    [Fact]
    public async Task CompactIfNeeded_PreservesOneLeadingSystemMessage()
    {
        var mockClient = new MockSummarizingClient("Summary of prior conversation.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // Add 1 system message at index 0
        const string systemPrompt = "You are a helpful coding assistant.";
        session.MessageHistory.Add(new ChatMessage(ChatRole.System, systemPrompt));

        // Add 20 non-system messages large enough to trigger compaction
        for (int i = 0; i < 20; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 200)));

        var options = new AgentOptions
        {
            MaxContextTokens = 100,
            CompactionThreshold = 0.1,
            CompactionRetainRecent = 3
        };

        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        // System message preserved at index 0
        Assert.Equal(ChatRole.System, session.MessageHistory[0].Role);
        Assert.Equal(systemPrompt, session.MessageHistory[0].Text);
        // Summary at index 1
        Assert.Contains("[CONTEXT SUMMARY", session.MessageHistory[1].Text!);
        // Total: 1 (system) + 1 (summary) + 3 (recent) = 5
        Assert.Equal(5, session.MessageHistory.Count);
    }

    [Fact]
    public async Task CompactIfNeeded_PreservesTwoLeadingSystemMessages()
    {
        var mockClient = new MockSummarizingClient("Summary of prior conversation.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // Add 2 consecutive system messages at indices 0 and 1
        const string systemPrompt1 = "You are a helpful coding assistant.";
        const string systemPrompt2 = "Always respond in markdown.";
        session.MessageHistory.Add(new ChatMessage(ChatRole.System, systemPrompt1));
        session.MessageHistory.Add(new ChatMessage(ChatRole.System, systemPrompt2));

        // Add 20 non-system messages large enough to trigger compaction
        for (int i = 0; i < 20; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 200)));

        var options = new AgentOptions
        {
            MaxContextTokens = 100,
            CompactionThreshold = 0.1,
            CompactionRetainRecent = 3
        };

        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        // Two system messages preserved at indices 0 and 1
        Assert.Equal(ChatRole.System, session.MessageHistory[0].Role);
        Assert.Equal(systemPrompt1, session.MessageHistory[0].Text);
        Assert.Equal(ChatRole.System, session.MessageHistory[1].Role);
        Assert.Equal(systemPrompt2, session.MessageHistory[1].Text);
        // Summary at index 2
        Assert.Contains("[CONTEXT SUMMARY", session.MessageHistory[2].Text!);
        // Total: 2 (system) + 1 (summary) + 3 (recent) = 6
        Assert.Equal(6, session.MessageHistory.Count);
    }

    [Fact]
    public async Task ForceCompact_PreservesOneLeadingSystemMessage()
    {
        var mockClient = new MockSummarizingClient("Summary of prior conversation.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // Add 1 system message at index 0
        const string systemPrompt = "You are a helpful coding assistant.";
        session.MessageHistory.Add(new ChatMessage(ChatRole.System, systemPrompt));

        // Add 15 non-system messages
        for (int i = 0; i < 15; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 200)));

        var options = new AgentOptions
        {
            CompactionRetainRecent = 3,
            CompactionRetainTokens = 10
        };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        // System message preserved at index 0
        Assert.Equal(ChatRole.System, session.MessageHistory[0].Role);
        Assert.Equal(systemPrompt, session.MessageHistory[0].Text);
        // Summary at index 1
        Assert.Contains("[CONTEXT SUMMARY", session.MessageHistory[1].Text!);
        // Total: 1 (system) + 1 (summary) + 3 (recent) = 5
        Assert.Equal(5, session.MessageHistory.Count);
    }

    [Fact]
    public async Task ForceCompact_PreservesTwoLeadingSystemMessages()
    {
        var mockClient = new MockSummarizingClient("Summary of prior conversation.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // Add 2 consecutive system messages at indices 0 and 1
        const string systemPrompt1 = "You are a helpful coding assistant.";
        const string systemPrompt2 = "Always respond in markdown.";
        session.MessageHistory.Add(new ChatMessage(ChatRole.System, systemPrompt1));
        session.MessageHistory.Add(new ChatMessage(ChatRole.System, systemPrompt2));

        // Add 15 non-system messages
        for (int i = 0; i < 15; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 200)));

        var options = new AgentOptions
        {
            CompactionRetainRecent = 3,
            CompactionRetainTokens = 10
        };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        // Two system messages preserved at indices 0 and 1
        Assert.Equal(ChatRole.System, session.MessageHistory[0].Role);
        Assert.Equal(systemPrompt1, session.MessageHistory[0].Text);
        Assert.Equal(ChatRole.System, session.MessageHistory[1].Role);
        Assert.Equal(systemPrompt2, session.MessageHistory[1].Text);
        // Summary at index 2
        Assert.Contains("[CONTEXT SUMMARY", session.MessageHistory[2].Text!);
        // Total: 2 (system) + 1 (summary) + 3 (recent) = 6
        Assert.Equal(6, session.MessageHistory.Count);
    }

    [Fact]
    public async Task CompactionResult_CountsExcludeSystemMessages()
    {
        var mockClient = new MockSummarizingClient("Summary of prior conversation.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // Add 1 system message
        session.MessageHistory.Add(new ChatMessage(ChatRole.System, "You are a helpful assistant."));

        // Add 20 non-system messages large enough to trigger compaction
        for (int i = 0; i < 20; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 200)));

        CompactionResult? callbackResult = null;
        var options = new AgentOptions
        {
            MaxContextTokens = 100,
            CompactionThreshold = 0.1,
            CompactionRetainRecent = 3,
            OnCompacted = r => callbackResult = r
        };

        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.NotNull(callbackResult);
        // MessagesBefore excludes the system message: 20 non-system messages
        Assert.Equal(20, callbackResult!.MessagesBefore);
        // MessagesAfter excludes the system message: 1 summary + 3 recent = 4
        Assert.Equal(4, callbackResult.MessagesAfter);
    }

    [Fact]
    public async Task SystemMessageAfterNonSystem_IsCompacted()
    {
        var mockClient = new MockSummarizingClient("Summary of prior conversation.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // NO leading system messages. Start with a User message, then a System message at index 1
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "First user message " + new string('x', 200)));
        session.MessageHistory.Add(new ChatMessage(ChatRole.System, "Mid-list system message " + new string('x', 200)));

        // Add 18 more alternating User/Assistant messages large enough to trigger compaction
        for (int i = 0; i < 18; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 200)));

        // Total: 20 messages, none leading system
        var options = new AgentOptions
        {
            MaxContextTokens = 100,
            CompactionThreshold = 0.1,
            CompactionRetainRecent = 3
        };

        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        // The first message after compaction should NOT be a system message
        Assert.NotEqual(ChatRole.System, session.MessageHistory[0].Role);
        // The mid-list system message was compacted; the first message is the summary
        Assert.Contains("[CONTEXT SUMMARY", session.MessageHistory[0].Text!);
    }

    [Fact]
    public void AdjustSplitPoint_NoToolResults_ReturnsOriginalSplitPoint()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Hello"),
            new(ChatRole.Assistant, "Hi"),
            new(ChatRole.User, "How?"),
            new(ChatRole.Assistant, "Like this"),
        };

        Assert.Equal(2, ContextCompactor.AdjustSplitPoint(messages, 2));
    }

    [Fact]
    public void AdjustSplitPoint_ToolResultAtBoundary_MovesForward()
    {
        // Simulate: assistant made tool call (old), tool result at split point (orphaned)
        var assistantWithCall = new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent("call1", "grep", new Dictionary<string, object?> { ["pattern"] = "test" })]);
        var toolResult = new ChatMessage(ChatRole.Tool,
            [new FunctionResultContent("call1", "result data")]);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Find test"),
            assistantWithCall,               // index 1 (old)
            toolResult,                       // index 2 (would be start of recent — orphaned!)
            new(ChatRole.Assistant, "Found"), // index 3
            new(ChatRole.User, "Great"),      // index 4
        };

        // Original split at 2 would orphan the tool result
        var adjusted = ContextCompactor.AdjustSplitPoint(messages, 2);

        // Should move to 3, past the tool result
        Assert.Equal(3, adjusted);
    }

    [Fact]
    public void AdjustSplitPoint_MultipleToolResultsAtBoundary_MovesForwardPastAll()
    {
        var assistantWithCalls = new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("c1", "grep", new Dictionary<string, object?> { ["p"] = "a" }),
                new FunctionCallContent("c2", "read_file", new Dictionary<string, object?> { ["path"] = "f.cs" }),
            ]);
        var toolResult1 = new ChatMessage(ChatRole.Tool,
            [new FunctionResultContent("c1", "r1")]);
        var toolResult2 = new ChatMessage(ChatRole.Tool,
            [new FunctionResultContent("c2", "r2")]);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Search"),
            assistantWithCalls,
            toolResult1,                       // index 2 — orphaned
            toolResult2,                       // index 3 — orphaned
            new(ChatRole.Assistant, "Done"),    // index 4
            new(ChatRole.User, "Next"),
        };

        var adjusted = ContextCompactor.AdjustSplitPoint(messages, 2);
        Assert.Equal(4, adjusted);
    }

    [Fact]
    public void AdjustSplitPoint_ToolCallAndResultInRecent_NoAdjustment()
    {
        var assistantWithCall = new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent("c1", "grep", new Dictionary<string, object?> { ["p"] = "x" })]);
        var toolResult = new ChatMessage(ChatRole.Tool,
            [new FunctionResultContent("c1", "found")]);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Old msg 1"),
            new(ChatRole.Assistant, "Old msg 2"),
            assistantWithCall,                 // index 2 (start of recent — has tool call)
            toolResult,                        // index 3 (tool result paired with index 2)
            new(ChatRole.User, "Continue"),
        };

        // Split at 2 — tool call and result are both in recent, no orphan
        var adjusted = ContextCompactor.AdjustSplitPoint(messages, 2);
        Assert.Equal(2, adjusted);
    }

    [Fact]
    public void AdjustSplitPoint_AtZero_ReturnsZero()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Hello"),
        };

        Assert.Equal(0, ContextCompactor.AdjustSplitPoint(messages, 0));
    }

    [Fact]
    public void AdjustSplitPoint_AtEnd_ReturnsEnd()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Hello"),
            new(ChatRole.Assistant, "Hi"),
        };

        Assert.Equal(2, ContextCompactor.AdjustSplitPoint(messages, 2));
    }

    [Fact]
    public async Task CompactIfNeeded_OrphanedToolResults_IncludedInOldMessages()
    {
        var mockClient = new MockSummarizingClient("Summary with tools handled.");
        var compactor = new ContextCompactor(mockClient);

        var session = AgentSession.Create();

        // Build a session with tool calls at the compaction boundary
        for (int i = 0; i < 10; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Msg {i}: " + new string('x', 200)));

        // Add assistant with tool call + tool results right before the last 5 messages
        var assistantWithCall = new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent("tc1", "read_file", new Dictionary<string, object?> { ["path"] = "test.cs" })]);
        var toolResult = new ChatMessage(ChatRole.Tool,
            [new FunctionResultContent("tc1", "file contents here")]);

        session.MessageHistory.Add(assistantWithCall);  // index 10
        session.MessageHistory.Add(toolResult);         // index 11

        // 5 more recent messages
        for (int i = 12; i < 17; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Recent {i}: " + new string('y', 200)));

        // 17 messages total. retainRecent=5, so original split at 12.
        // msg[11] is a tool result → split should adjust to 12, which is not a tool result. Good.
        // But if retainRecent=6, original split at 11 — msg[11] is tool result → adjust to 12.
        var options = new AgentOptions
        {
            MaxContextTokens = 100,
            CompactionThreshold = 0.01,
            CompactionRetainRecent = 6
        };

        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        // No message in the remaining history should be a lone tool result
        // without a preceding assistant tool call
        for (int i = 1; i < session.MessageHistory.Count; i++)
        {
            var msg = session.MessageHistory[i];
            if (msg.Contents.OfType<FunctionResultContent>().Any())
            {
                // The preceding message must have tool calls
                var prev = session.MessageHistory[i - 1];
                Assert.True(prev.Contents.OfType<FunctionCallContent>().Any(),
                    $"Tool result at index {i} has no preceding tool call");
            }
        }
    }

    [Fact]
    public async Task CompactIfNeeded_PrefersExactLastKnownContextTokens_OverEstimate()
    {
        // Arrange: session has exact token count (50000) and heuristic is higher (70000)
        var mockClient = new MockSummarizingClient("Summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();
        
        // Add messages that would give a higher heuristic estimate
        // ~800 chars per message → ~200 tokens per message, 30 messages → ~6000 tokens estimated
        for (int i = 0; i < 30; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message {i}: " + new string('x', 800)));
        
        // Set exact count to 50000 (lower than heuristic ~6000)
        session.LastKnownContextTokens = 50000;
        
        // Options: threshold = 50000 * 0.5 = 25000 tokens
        // With exact count (50000 >= 25000) → compaction triggered
        // With heuristic (~6000 < 25000) → NO compaction
        // This test verifies the exact count is used
        var options = new AgentOptions
        {
            MaxContextTokens = 50000,
            CompactionThreshold = 0.5, // threshold = 25000
            CompactionRetainRecent = 5,
            CompactionRetainTokens = 1,
            EnableAutoCompaction = true
        };

        // Act
        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        // Assert: compaction should be triggered because 50000 >= 25000 (exact count used)
        Assert.True(result, "Compaction should be triggered when exact count exceeds threshold");
        Assert.Equal(1, mockClient.CallCount);
    }

    [Fact]
    public async Task CompactIfNeeded_FallsBackToEstimate_WhenExactCountIsZero()
    {
        // Arrange: session has LastKnownContextTokens = 0 (no API response yet), use estimate
        var client = new ThrowingClient(); // Should not be called if below threshold
        var compactor = new ContextCompactor(client);
        var session = AgentSession.Create();
        
        // Add small messages → low estimate
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "Hello"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "Hi"));
        
        // LastKnownContextTokens = 0 by default
        Assert.Equal(0, session.LastKnownContextTokens);
        
        // High threshold - compaction should NOT trigger
        var options = new AgentOptions
        {
            MaxContextTokens = 100_000,
            CompactionThreshold = 0.5,
            EnableAutoCompaction = true
        };

        // Act
        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        // Assert: compaction should NOT trigger because estimate is below threshold
        Assert.False(result);
    }

    [Fact]
    public async Task CompactIfNeeded_ResetsLastKnownContextTokens_AfterCompaction()
    {
        // Arrange
        var mockClient = new MockSummarizingClient("Summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        for (int i = 0; i < 20; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                new string('x', 400)));

        // Set a non-zero value to simulate stale token count
        session.LastKnownContextTokens = 99_000;

        var options = new AgentOptions
        {
            MaxContextTokens = 100_000,
            CompactionThreshold = 0.9, // threshold = 90000 — below LastKnownContextTokens
            CompactionRetainRecent = 5,
            CompactionRetainTokens = 1,
            EnableAutoCompaction = true
        };

        // Act
        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        // Assert: compaction succeeded and LastKnownContextTokens is reset to 0
        Assert.True(result);
        Assert.Equal(0, session.LastKnownContextTokens);
    }

    [Fact]
    public async Task ForceCompactAsync_ResetsLastKnownContextTokens_AfterCompaction()
    {
        // Arrange
        var mockClient = new MockSummarizingClient("Summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        for (int i = 0; i < 15; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message {i}"));

        session.LastKnownContextTokens = 55_000;

        var options = new AgentOptions { CompactionRetainRecent = 5, CompactionRetainTokens = 10 };

        // Act
        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result);
        Assert.Equal(0, session.LastKnownContextTokens);
    }

    [Fact]
    public async Task CompactIfNeededAsync_LiveMessages_ResetsLastKnownContextTokens_AfterCompaction()
    {
        // Arrange
        var mockClient = new MockSummarizingClient("Summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        var messages = new List<ChatMessage>
        {
            new ChatMessage(ChatRole.System, "You are an agent.")
        };

        for (int i = 0; i < 20; i++)
            messages.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                new string('x', 400)));

        // Sync session history (no system prompt)
        foreach (var m in messages.Skip(1))
            session.MessageHistory.Add(m);

        session.LastKnownContextTokens = 77_000;

        var options = new AgentOptions
        {
            MaxContextTokens = 10_000,
            CompactionThreshold = 0.1, // very low so compaction triggers on estimated chars
            CompactionRetainRecent = 5,
            EnableAutoCompaction = true
        };

        // Act
        var result = await compactor.CompactIfNeededAsync(session, messages, options, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result);
        Assert.Equal(0, session.LastKnownContextTokens);
    }

    [Fact]
    public async Task CompactIfNeededAsync_LiveMessages_UsesExactTokenCountWhenAvailable()
    {
        // Arrange: session has exact token count (50000) and heuristic estimate is lower (~6000)
        var mockClient = new MockSummarizingClient("Summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // Build messages with system prompt + many large messages (high heuristic estimate)
        var messages = new List<ChatMessage>
        {
            new ChatMessage(ChatRole.System, "System prompt")
        };
        for (int i = 0; i < 20; i++)
            messages.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                "Message " + i + ": " + new string('x', 400)));

        // Sync session history (no system prompt)
        session.MessageHistory = new List<ChatMessage>(messages.Skip(1));

        // Set exact count to 50000 (triggers compaction)
        session.LastKnownContextTokens = 50_000;

        // Options: threshold = 10000 * 0.5 = 5000 tokens
        // With exact count (50000 >= 5000) → compaction triggered
        // With heuristic estimate (~6000 >= 5000) → also triggered, but we verify exact count wins
        var options = new AgentOptions
        {
            MaxContextTokens = 10_000,
            CompactionThreshold = 0.5, // threshold = 5000
            CompactionRetainRecent = 5,
            CompactionRetainTokens = 1,
            EnableAutoCompaction = true
        };

        // Act
        var result = await compactor.CompactIfNeededAsync(session, messages, options, TestContext.Current.CancellationToken);

        // Assert: compaction triggered because exact count is used
        Assert.True(result);
        Assert.Equal(1, mockClient.CallCount);
        // Messages should be: system + summary + 5 recent = 7
        Assert.Equal(7, messages.Count);
        Assert.Contains("[CONTEXT SUMMARY", messages[1].Text!);
    }

    [Fact]
    public async Task CompactIfNeededAsync_LiveMessages_FallsBackToEstimate_WhenLastKnownIsZero()
    {
        // Arrange: session has LastKnownContextTokens = 0 (no exact data), uses heuristic
        var mockClient = new MockSummarizingClient("Summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // Build small messages with system prompt
        var messages = new List<ChatMessage>
        {
            new ChatMessage(ChatRole.System, "System prompt")
        };
        for (int i = 0; i < 10; i++)
            messages.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                "Small message " + i));

        session.MessageHistory = new List<ChatMessage>(messages.Skip(1));

        // LastKnownContextTokens = 0 (default)
        Assert.Equal(0, session.LastKnownContextTokens);

        // Options: threshold = 100000 * 0.1 = 10000 tokens
        // Heuristic estimate is small → NO compaction unless exact count triggers it
        var options = new AgentOptions
        {
            MaxContextTokens = 100_000,
            CompactionThreshold = 0.1, // threshold = 10000
            CompactionRetainRecent = 5,
            EnableAutoCompaction = true
        };

        // Act
        var result = await compactor.CompactIfNeededAsync(session, messages, options, TestContext.Current.CancellationToken);

        // Assert: should NOT compact because both exact (0) and estimate (small) are below threshold
        Assert.False(result);
        Assert.Equal(0, mockClient.CallCount);
        // Messages unchanged
        Assert.Equal(11, messages.Count); // system + 10 messages
    }

    [Fact]
    public async Task CompactIfNeededAsync_LiveMessages_WithExactTokens_CompactsWhenEstimateWouldNot()
    {
        // Key test: verify exact token count is used over heuristic
        // Session has exact count that triggers compaction, but heuristic is below threshold
        var mockClient = new MockSummarizingClient("Summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // Build small messages (low heuristic)
        var messages = new List<ChatMessage>
        {
            new ChatMessage(ChatRole.System, "System prompt")
        };
        // 10 small messages (~200 chars each → ~500 tokens estimated)
        for (int i = 0; i < 10; i++)
            messages.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                "Msg " + i));

        session.MessageHistory = new List<ChatMessage>(messages.Skip(1));

        // Exact count is high enough to trigger compaction (but heuristic is not)
        session.LastKnownContextTokens = 80_000;

        // threshold = 100000 * 0.5 = 50000
        // With exact count: 80000 >= 50000 → compaction
        // With heuristic: ~500 < 50000 → no compaction
        var options = new AgentOptions
        {
            MaxContextTokens = 100_000,
            CompactionThreshold = 0.5, // threshold = 50000
            CompactionRetainRecent = 3,
            CompactionRetainTokens = 1,
            EnableAutoCompaction = true
        };

        // Act
        var result = await compactor.CompactIfNeededAsync(session, messages, options, TestContext.Current.CancellationToken);

        // Assert: compaction SHOULD be triggered (exact count wins)
        Assert.True(result);
        Assert.Equal(1, mockClient.CallCount);
    }

    [Fact]
    public async Task CompactIfNeededAsync_LiveMessages_NullSession_UsesEstimate()
    {
        // Arrange: null session, only heuristic estimate is available
        var client = new ThrowingClient(); // Should not be called if below threshold
        var compactor = new ContextCompactor(client);
        var session = AgentSession.Create();

        // Small messages with system prompt
        var messages = new List<ChatMessage>
        {
            new ChatMessage(ChatRole.System, "System")
        };
        messages.Add(new ChatMessage(ChatRole.User, "Hello"));
        messages.Add(new ChatMessage(ChatRole.Assistant, "Hi"));

        var options = new AgentOptions
        {
            MaxContextTokens = 100_000,
            CompactionThreshold = 0.5,
            EnableAutoCompaction = true
        };

        // Act: pass null session
        var result = await compactor.CompactIfNeededAsync(null, messages, options, TestContext.Current.CancellationToken);

        // Assert: should use estimate and not compact (small messages below threshold)
        Assert.False(result);
    }

    [Fact]
    public async Task CompactIfNeededAsync_LiveMessages_TriggersOnCurrentEstimate_WhenLastKnownIsStale()
    {
        // Arrange: LastKnownContextTokens (40,000) is lower than current heuristic estimate (~60,000).
        // After tool execution, the live messages list has grown past what the previous
        // API response reflected. Compaction MUST be triggered because the estimate
        // exceeds the threshold, even though the exact count does not.
        var mockClient = new MockSummarizingClient("Summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // Build messages with system prompt + many large messages
        // ~80 chars per message → ~20 tokens each, 300 messages → ~6000 tokens estimated
        // We need to exceed threshold = 50000, so we need ~200,000+ tokens (chars/4)
        // Using ~680 chars per message to get ~51,000 tokens estimated
        var messages = new List<ChatMessage>
        {
            new ChatMessage(ChatRole.System, "System prompt")
        };
        for (int i = 0; i < 300; i++)
            messages.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                "Message " + i + ": " + new string('x', 680)));

        session.MessageHistory = new List<ChatMessage>(messages.Skip(1));

        // Exact count is 40,000 (stale — does not reflect the 300 new messages)
        session.LastKnownContextTokens = 40_000;

        // Options: threshold = 100000 * 0.5 = 50000 tokens
        // With LastKnownContextTokens alone (40000 >= 50000): NO compaction
        // With heuristic estimate (~60000 >= 50000): compaction triggered
        // This test verifies the max() logic catches the stale case
        var options = new AgentOptions
        {
            MaxContextTokens = 100_000,
            CompactionThreshold = 0.5, // threshold = 50000
            CompactionRetainRecent = 5,
            EnableAutoCompaction = true
        };

        // Act
        var result = await compactor.CompactIfNeededAsync(session, messages, options, TestContext.Current.CancellationToken);

        // Assert: compaction SHOULD be triggered because current heuristic estimate exceeds threshold
        Assert.True(result, "Compaction should be triggered when heuristic estimate exceeds threshold even if LastKnownContextTokens is lower");
        Assert.Equal(1, mockClient.CallCount);
    }

    [Fact]
    public async Task CompactIfNeeded_LargeHistory_ChunksSummarization()
    {
        var mockClient = new MockSummarizingClient("Chunked summary text.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        for (int i = 0; i < 20; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 500)));

        var options = new AgentOptions
        {
            MaxContextTokens = 1000,
            CompactionMaxTokens = 200,
            CompactionThreshold = 0.5,
            CompactionRetainRecent = 2,
        };

        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.True(mockClient.CallCount > 1, $"Expected multiple calls, got {mockClient.CallCount}");
        var summary = session.MessageHistory[0].Text!;
        Assert.Contains("messages compacted in", summary);
        Assert.Matches(@"\d+ chunks", summary);
    }

    [Fact]
    public async Task CompactIfNeeded_SingleChunkWhenWithinBudget()
    {
        var mockClient = new MockSummarizingClient("Single summary text.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // Messages large enough to trigger compaction at a low threshold, but small enough
        // to fit within the explicit compaction chunk budget as a single chunk.
        for (int i = 0; i < 10; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 25)));

        var options = new AgentOptions
        {
            MaxContextTokens = 100,
            CompactionMaxTokens = 200,
            CompactionThreshold = 0.5,
            CompactionRetainRecent = 2,
        };

        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Equal(1, mockClient.CallCount);
        var summary = session.MessageHistory[0].Text!;
        Assert.Contains("[CONTEXT SUMMARY — 8 messages compacted]", summary);
        Assert.DoesNotContain("in 1 chunks", summary);
    }

    [Fact]
    public async Task ForceCompactAsync_CompactionModelOverflow_ReturnsFalseNotException()
    {
        var client = new FailingClient();
        var compactor = new ContextCompactor(client);
        var session = AgentSession.Create();

        for (int i = 0; i < 15; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message {i}: " + new string('x', 500)));

        var options = new AgentOptions
        {
            CompactionRetainRecent = 5,
        };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal(15, session.MessageHistory.Count);
    }

    [Fact]
    public async Task CompactOldestPercent_50Percent_CompactsOldestHalf()
    {
        var mockClient = new MockSummarizingClient("Summary of oldest half.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // 20 messages of varying sizes (some larger than others) to create a token-weighted split
        for (int i = 0; i < 20; i++)
        {
            var size = i % 2 == 0 ? 200 : 100;
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', size)));
        }

        var options = new AgentOptions
        {
            CompactionRetainRecent = 3,
            CompactionMaxTokens = 10_000, // Large budget so single-call path is used
        };

        var result = await compactor.CompactOldestPercentAsync(session, options, 50, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Equal(1, mockClient.CallCount);
        Assert.True(session.MessageHistory.Count < 20, "Session should have fewer messages after compaction");
        Assert.Contains("[CONTEXT SUMMARY", session.MessageHistory[0].Text!);
    }

    [Fact]
    public async Task CompactOldestPercent_TooFewMessages_ReturnsFalse()
    {
        var client = new ThrowingClient();
        var compactor = new ContextCompactor(client);
        var session = AgentSession.Create();

        // Only 3 non-system messages
        for (int i = 0; i < 3; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 200)));

        var options = new AgentOptions
        {
            CompactionRetainRecent = 3,
        };

        var result = await compactor.CompactOldestPercentAsync(session, options, 50, TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal(3, session.MessageHistory.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(96)]
    [InlineData(100)]
    public async Task CompactOldestPercent_InvalidPercent_Throws(int percent)
    {
        var client = new ThrowingClient();
        var compactor = new ContextCompactor(client);
        var session = CreateLargeSession(20);

        var options = new AgentOptions { CompactionRetainRecent = 3 };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => compactor.CompactOldestPercentAsync(session, options, percent, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CompactOldestPercent_PreservesRecentMessages()
    {
        var mockClient = new MockSummarizingClient("Summary of oldest messages.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // 20 messages with unique identifiable content
        for (int i = 0; i < 20; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"UniqueMsg-{i}"));

        var options = new AgentOptions { CompactionRetainRecent = 3 };

        var result = await compactor.CompactOldestPercentAsync(session, options, 50, TestContext.Current.CancellationToken);

        Assert.True(result);
        // The most recent messages should appear unchanged in the compacted session
        Assert.Contains("UniqueMsg-17", session.MessageHistory[^3].Text!);
        Assert.Contains("UniqueMsg-18", session.MessageHistory[^2].Text!);
        Assert.Contains("UniqueMsg-19", session.MessageHistory[^1].Text!);
    }

    [Fact]
    public async Task CompactOldestPercent_InvokesOnCompactedCallback()
    {
        var mockClient = new MockSummarizingClient("Summary text.");
        var compactor = new ContextCompactor(mockClient);
        var session = CreateLargeSession(20);

        CompactionResult? callbackResult = null;
        var options = new AgentOptions
        {
            CompactionRetainRecent = 3,
            OnCompacted = r => callbackResult = r,
        };

        var result = await compactor.CompactOldestPercentAsync(session, options, 50, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.NotNull(callbackResult);
        Assert.True(callbackResult!.MessagesBefore > callbackResult.MessagesAfter);
        Assert.True(callbackResult.TokensBefore > 0);
    }

    [Fact]
    public async Task CompactOldestPercent_ResultingSessionIsSmaller()
    {
        var mockClient = new MockSummarizingClient("Compacted summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // 20 large messages of equal size
        for (int i = 0; i < 20; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 200)));

        var messagesBefore = session.MessageHistory.Count;
        var tokensBefore = session.EstimatedContextTokens;

        var options = new AgentOptions
        {
            CompactionRetainRecent = 3,
            CompactionMaxTokens = 10_000,
        };

        var result = await compactor.CompactOldestPercentAsync(session, options, 50, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.True(session.MessageHistory.Count < messagesBefore, "Message count should decrease");
        Assert.True(session.EstimatedContextTokens < tokensBefore, "Estimated tokens should decrease");
    }

    [Fact]
    public async Task CompactOldestPercent_PreservesLeadingSystemMessages()
    {
        var mockClient = new MockSummarizingClient("Summary of oldest messages with system prefix.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // Add 2 leading system messages
        const string systemPrompt1 = "You are a helpful coding assistant.";
        const string systemPrompt2 = "Always respond in markdown.";
        session.MessageHistory.Add(new ChatMessage(ChatRole.System, systemPrompt1));
        session.MessageHistory.Add(new ChatMessage(ChatRole.System, systemPrompt2));

        // Add 20 non-system messages large enough to compact
        for (int i = 0; i < 20; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 200)));

        var options = new AgentOptions
        {
            CompactionRetainRecent = 3,
            CompactionMaxTokens = 10_000, // Large budget so single-call path is used
        };

        var result = await compactor.CompactOldestPercentAsync(session, options, 50, TestContext.Current.CancellationToken);

        Assert.True(result);
        // System messages preserved at indices 0 and 1
        Assert.Equal(ChatRole.System, session.MessageHistory[0].Role);
        Assert.Equal(systemPrompt1, session.MessageHistory[0].Text);
        Assert.Equal(ChatRole.System, session.MessageHistory[1].Role);
        Assert.Equal(systemPrompt2, session.MessageHistory[1].Text);
        // Summary at index 2 (right after the system prefix)
        Assert.Contains("[CONTEXT SUMMARY", session.MessageHistory[2].Text!);
        // The compacted session should have fewer total messages than the original 22
        Assert.True(session.MessageHistory.Count < 22, "Session should have fewer messages after compaction");
        // The last message should be preserved verbatim (not summarized)
        Assert.Contains("Message-19", session.MessageHistory[^1].Text!);
    }

    [Fact]
    public async Task CompactOldestPercent_Percent1_TinySliver_ReturnsFalseWhenTooFewOldMessages()
    {
        var mockClient = new MockSummarizingClient("Tiny summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // 20 messages of equal size — 1% means ~0.2 of one message worth of tokens, so the
        // percent-derived split lands after the first message (oldCount = 1). With
        // CompactionRetainRecent = 10, the guard requires oldCount >= 11, so 1 < 11 → returns false.
        // No clamp is applied; the method simply declines to compact such a tiny sliver.
        for (int i = 0; i < 20; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 200)));

        var options = new AgentOptions
        {
            CompactionRetainRecent = 10, // Set high so oldCount is too small
        };

        var result = await compactor.CompactOldestPercentAsync(session, options, 1, TestContext.Current.CancellationToken);

        Assert.False(result);
        // Session unchanged
        Assert.Equal(20, session.MessageHistory.Count);
        Assert.Equal(0, mockClient.CallCount);
    }

    [Fact]
    public async Task CompactOldestPercent_Percent95_CompactsAlmostEverything()
    {
        var mockClient = new MockSummarizingClient("Summary of nearly all messages.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // 20 messages of equal size
        for (int i = 0; i < 20; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 200)));

        var options = new AgentOptions
        {
            CompactionRetainRecent = 3,
            CompactionMaxTokens = 10_000, // Large budget so single-call path is used
        };

        var result = await compactor.CompactOldestPercentAsync(session, options, 95, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Equal(1, mockClient.CallCount);
        // At 95%, the split point is purely percent-derived (no recent-message clamp).
        // Accumulating per-message tokens until reaching 95% of the total lands the split
        // at a message boundary near the end, compacting almost everything and retaining
        // only the final message(s) verbatim.
        Assert.Contains("[CONTEXT SUMMARY", session.MessageHistory[0].Text!);
        // Most messages are summarized: the header reports ~18-19 messages compacted
        Assert.Matches(@"\[CONTEXT SUMMARY — (18|19) messages compacted\]", session.MessageHistory[0].Text!);
        // The most recent message must be preserved verbatim
        Assert.Contains("Message-19", session.MessageHistory[^1].Text!);
        // Session should be much smaller than the original 20 messages
        Assert.True(session.MessageHistory.Count <= 3,
            $"Expected almost everything compacted, but session has {session.MessageHistory.Count} messages");
    }

    private sealed class RecordingMockClient : IChatClient
    {
        private readonly string _summary;
        public int CallCount { get; private set; }
        public List<IList<ChatMessage>> Calls { get; } = new();

        public RecordingMockClient(string summary = "Recorded summary.")
        {
            _summary = summary;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            CallCount++;
            Calls.Add(list);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _summary)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static long EstimateTokensForTest(IList<ChatMessage> messages)
    {
        long chars = 0;
        foreach (var msg in messages)
        {
            foreach (var content in msg.Contents)
            {
                if (content is TextContent tc)
                    chars += tc.Text?.Length ?? 0;
                else if (content is FunctionCallContent fc)
                    chars += (fc.Name?.Length ?? 0) + EstimateArgumentsLengthForTest(fc);
                else if (content is FunctionResultContent fr)
                    chars += fr.Result?.ToString()?.Length ?? 0;
            }
        }
        return chars / 4;
    }

    private static long EstimateArgumentsLengthForTest(FunctionCallContent fc)
    {
        if (fc.Arguments == null) return 0;
        long len = 0;
        foreach (var kvp in fc.Arguments)
        {
            len += kvp.Key?.Length ?? 0;
            len += kvp.Value?.ToString()?.Length ?? 0;
        }
        return len;
    }

    [Fact]
    public async Task SummarizeInChunks_RespectsTokenBudget()
    {
        var mockClient = new RecordingMockClient("Chunk summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        for (int i = 0; i < 12; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 500)));

        var options = new AgentOptions
        {
            MaxContextTokens = 1000,
            CompactionMaxTokens = 300,
            CompactionThreshold = 0.5,
            CompactionRetainRecent = 2,
        };

        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.True(mockClient.CallCount > 1, $"Expected multiple calls, got {mockClient.CallCount}");

        int budget = (int)(options.CompactionMaxTokens!.Value * 0.75);
        foreach (var call in mockClient.Calls)
        {
            var userMessage = call[0];
            var estimated = EstimateTokensForTest(new[] { userMessage });
            Assert.True(estimated <= budget,
                $"Chunk prompt estimated {estimated} tokens, exceeds budget {budget}. Text length {userMessage.Text?.Length}");
            Assert.True((userMessage.Text?.Length ?? 0) / 4 <= budget,
                $"Chunk prompt text length / 4 = {(userMessage.Text?.Length ?? 0) / 4} exceeds budget {budget}");
        }
    }

    /// <summary>
    /// Verifies that when chunked compaction is enabled and a chunk returns a
    /// null/empty summary while substituteNullSummary is false (the ForceCompactAsync
    /// path), the compaction returns false and preserves the session history verbatim.
    /// This exercises the substituteNullSummary=false branch inside SummarizeInChunksAsync.
    /// </summary>
    [Fact]
    public async Task ForceCompactAsync_ChunkedNullSummary_ReturnsFalseAndPreservesHistory()
    {
        var client = new NullReturningClient();
        var compactor = new ContextCompactor(client);
        var session = AgentSession.Create();

        // Large messages so old slice exceeds the chunk budget -> triggers chunked path.
        for (int i = 0; i < 15; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 500)));

        var originalCount = session.MessageHistory.Count;

        var options = new AgentOptions
        {
            CompactionMaxTokens = 200, // small budget forces chunking
            CompactionRetainRecent = 5,
        };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.False(result, "ForceCompactAsync should return false when a chunk yields no summary content");
        Assert.Equal(originalCount, session.MessageHistory.Count);
    }

    /// <summary>
    /// Verifies chunked compaction handles messages containing function-call and
    /// function-result content (not just plain text) — the EstimateTokens helper must
    /// account for these content types so chunk boundaries are computed correctly and
    /// multiple LLM calls are made.
    /// </summary>
    [Fact]
    public async Task CompactIfNeeded_ChunkedMixedContent_MakesMultipleCalls()
    {
        var mockClient = new RecordingMockClient("Mixed chunk summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        for (int i = 0; i < 16; i++)
        {
            if (i % 4 == 1)
            {
                // assistant message with a function call
                var fc = new FunctionCallContent($"call-{i}", "read_file", new Dictionary<string, object?>
                {
                    ["path"] = $"file-{i}.txt"
                });
                session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, [fc]));
            }
            else if (i % 4 == 2)
            {
                // tool result message
                var fr = new FunctionResultContent($"call-{i}", "result content " + new string('y', 400));
                session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, [fr]));
            }
            else
            {
                session.MessageHistory.Add(new ChatMessage(
                    i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                    $"Message-{i}: " + new string('x', 400)));
            }
        }

        var options = new AgentOptions
        {
            MaxContextTokens = 1000,
            CompactionMaxTokens = 200,
            CompactionThreshold = 0.5,
            CompactionRetainRecent = 2,
        };

        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.True(mockClient.CallCount > 1,
            $"Expected multiple chunk calls for mixed content, got {mockClient.CallCount}");
        var summary = session.MessageHistory[0].Text!;
        Assert.Contains("messages compacted in", summary);
        Assert.Matches(@"\d+ chunks", summary);
    }

    /// <summary>Client that returns a null/whitespace summary, simulating a model
    /// that produces no usable output (exercises the substituteNullSummary=false
    /// branch in the chunked path).</summary>
    private sealed class NullReturningClient : IChatClient
    {
        public int CallCount { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            // Return an assistant message with whitespace-only text so summaryResponse.Text
            // is null/whitespace, triggering the null-summary branch.
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "   ")));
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
    /// Verifies the exception-fallback path in SummarizeInChunksAsync (Bug #3 fix).
    /// When the compaction client throws on every chunk call but
    /// substituteNullSummary is true (the public CompactIfNeededAsync path),
    /// the compactor must NOT propagate the exception. Instead it substitutes
    /// "No summary available for this section." for each failed chunk and returns
    /// true, producing a valid summary message containing the fallback text.
    /// </summary>
    [Fact]
    public async Task CompactIfNeeded_ChunkedException_SubstitutesFallback()
    {
        // FailingClient throws on every GetResponseAsync call. When wired as the
        // compactor's client, every chunk summarization call throws.
        var failingClient = new FailingClient();
        var compactor = new ContextCompactor(failingClient);
        var session = AgentSession.Create();

        // 12 large messages (~500 chars each) so the old slice far exceeds the
        // chunk budget and the chunked path is triggered.
        for (int i = 0; i < 12; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 500)));

        var options = new AgentOptions
        {
            MaxContextTokens = 1000,
            CompactionMaxTokens = 200,
            CompactionThreshold = 0.5,
            CompactionRetainRecent = 2,
        };

        // The public CompactIfNeededAsync path uses substituteNullSummary: true,
        // so exceptions are caught and substituted rather than propagated.
        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result, "CompactIfNeededAsync should succeed with fallback sections, not throw");

        var summary = session.MessageHistory[0].Text!;
        Assert.Contains("No summary available for this section.", summary);
    }

    /// <summary>
    /// Verifies Bug #1 fix: when CompactionMaxTokens is null, the chunk budget
    /// falls back to MaxContextTokens. With a small MaxContextTokens and large
    /// messages, the chunked path must still be triggered and produce multiple
    /// LLM calls.
    /// </summary>
    [Fact]
    public async Task CompactIfNeeded_NullCompactionMaxTokens_FallsBackToMaxContextTokens()
    {
        var mockClient = new RecordingMockClient("Fallback-budget chunk summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // 8 large messages (~500 chars each) so old slice exceeds the budget
        // derived from MaxContextTokens (200 * 0.75 = 150 tokens).
        for (int i = 0; i < 8; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 500)));

        var options = new AgentOptions
        {
            MaxContextTokens = 200,
            CompactionMaxTokens = null, // fall back to MaxContextTokens
            CompactionThreshold = 0.5,
            CompactionRetainRecent = 1,
        };

        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result, "Compaction should trigger with null CompactionMaxTokens falling back to MaxContextTokens");
        Assert.True(mockClient.CallCount > 1,
            $"Expected multiple chunk calls when CompactionMaxTokens is null, got {mockClient.CallCount}");
    }

    /// <summary>
    /// Locks in greedy chunk packing (iteration 3 fix): when each message is small
    /// enough that multiple fit within the chunk budget, the greedy packer must
    /// combine them into multi-message chunks rather than emitting one chunk per
    /// message. This guards against a regression to the non-greedy "every message
    /// its own chunk" behaviour.
    /// </summary>
    [Fact]
    public async Task CompactIfNeeded_ModerateMessages_GreedyChunksPackMultipleMessages()
    {
        var mockClient = new RecordingMockClient("Greedy chunk summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        // 16 messages of ~250 chars each => ~62 tokens per message. The chunk
        // budget is 200 * 0.75 = 150 tokens, so two messages (124 tokens) fit but
        // three (186 tokens) do not. Greedy packing should yield ~2 messages per
        // chunk, producing far fewer chunks than the 14 old messages.
        for (int i = 0; i < 16; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message-{i}: " + new string('x', 250)));

        var options = new AgentOptions
        {
            MaxContextTokens = 1000,
            CompactionMaxTokens = 200,
            CompactionThreshold = 0.5,
            CompactionRetainRecent = 2,
        };

        var result = await compactor.CompactIfNeededAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);

        // 14 old messages with ~2 per chunk => ~7 chunks. A non-greedy regression
        // would produce 14 chunks (one per message), so the upper bound of 8
        // catches that while allowing a little slack for boundary effects.
        Assert.True(mockClient.CallCount >= 2 && mockClient.CallCount <= 8,
            $"Expected 2-8 greedy chunks for 14 old messages, got {mockClient.CallCount}");

        // At least one chunk must contain multiple packed messages. The prompt
        // text from BuildSummaryPrompt emits one "[Role] Message-N ..." line per
        // message, so we count "Message-" occurrences in the prompt text to
        // determine how many messages each chunk holds.
        var perChunkMessageCounts = new List<int>();
        foreach (var call in mockClient.Calls)
        {
            var promptText = call[0].Text ?? string.Empty;
            var count = System.Text.RegularExpressions.Regex.Matches(promptText, "Message-").Count;
            perChunkMessageCounts.Add(count);
        }

        Assert.True(perChunkMessageCounts.Any(c => c >= 2),
            $"Expected at least one chunk with multiple messages, but per-chunk counts were: [{string.Join(", ", perChunkMessageCounts)}]");
    }

    // ======================================================================
    // Token-budgeted tail retention and tool-result elision
    // ======================================================================

    private sealed class CapturingSummaryClient : IChatClient
    {
        public List<IList<ChatMessage>> Calls { get; } = new();

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(messages.ToList());
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Summary of prior conversation.")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static ChatMessage AssistantWithCall(string callId, string tool, string argValue)
        => new(ChatRole.Assistant,
            [new FunctionCallContent(callId, tool, new Dictionary<string, object?> { ["path"] = argValue })]);

    private static ChatMessage ToolResult(string callId, string content)
        => new(ChatRole.Tool, [new FunctionResultContent(callId, content)]);

    [Fact]
    public async Task RetainTokens_SmallBudget_KeepsOnlyFloorMessages()
    {
        var mockClient = new MockSummarizingClient("Summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        for (int i = 0; i < 15; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                "Message-" + i + ": " + new string('x', 200))); // ~52 tokens each

        var options = new AgentOptions
        {
            CompactionRetainRecent = 3,
            CompactionRetainTokens = 1, // token budget cannot fit even one message -> floor (3) wins
        };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Equal(4, session.MessageHistory.Count); // 1 summary + 3 retained
        Assert.Equal("Message-12", session.MessageHistory[1].Text![..10]);
        Assert.Equal("Message-14", session.MessageHistory[3].Text![..10]);
    }

    [Fact]
    public async Task RetainTokens_BudgetLimitsTail_WhenLargerThanFloor()
    {
        var mockClient = new MockSummarizingClient("Summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        for (int i = 0; i < 12; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                "Message-" + i + ": " + new string('x', 200))); // ~52 tokens each

        var options = new AgentOptions
        {
            CompactionRetainRecent = 2,
            CompactionRetainTokens = 150, // ~2 messages fit
        };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Equal(3, session.MessageHistory.Count); // 1 summary + 2 retained
        Assert.Equal("Message-10", session.MessageHistory[1].Text![..10]);
        Assert.Equal("Message-11", session.MessageHistory[2].Text![..10]);
    }

    [Fact]
    public async Task RetainTokens_EverythingFits_CompactionIsANoOp()
    {
        var mockClient = new MockSummarizingClient("Summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        for (int i = 0; i < 6; i++)
            session.MessageHistory.Add(new ChatMessage(ChatRole.User, $"tiny {i}"));

        var options = new AgentOptions { CompactionRetainTokens = 100_000 };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal(0, mockClient.CallCount);
        Assert.Equal(6, session.MessageHistory.Count);
    }

    [Fact]
    public async Task RetainSplit_NeverBeginsTailWithOrphanedToolResult()
    {
        var mockClient = new MockSummarizingClient("Summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        for (int i = 0; i < 8; i++)
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                "Filler " + i + ": " + new string('x', 200)));
        session.MessageHistory.Add(AssistantWithCall("call-1", "read_file", "f1.txt"));
        session.MessageHistory.Add(ToolResult("call-1", new string('a', 200)));
        session.MessageHistory.Add(ToolResult("call-1", new string('b', 200)));
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "final question"));

        var options = new AgentOptions
        {
            CompactionRetainRecent = 2,
            CompactionRetainTokens = 110, // fits the two tool results but not the call message
        };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        for (int i = 1; i < session.MessageHistory.Count; i++)
        {
            var results = session.MessageHistory[i].Contents.OfType<FunctionResultContent>().ToList();
            foreach (var fr in results)
            {
                Assert.Contains(session.MessageHistory.Take(i).SelectMany(m => m.Contents).OfType<FunctionCallContent>(),
                    fc => fc.CallId == fr.CallId);
            }
        }
    }

    [Fact]
    public async Task Elision_BigToolResults_SkipsSummaryCallAndStubsResults()
    {
        var client = new ThrowingClient(); // fails the test if the LLM is called
        var compactor = new ContextCompactor(client);
        var session = AgentSession.Create();

        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "Please read the specs"));
        session.MessageHistory.Add(AssistantWithCall("call-1", "read_file", "spec_01.txt"));
        session.MessageHistory.Add(ToolResult("call-1", new string('a', 4000)));
        session.MessageHistory.Add(AssistantWithCall("call-2", "read_file", "spec_02.txt"));
        session.MessageHistory.Add(ToolResult("call-2", new string('b', 4000)));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "Reading the two specs now."));
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "and the third one?"));

        CompactionResult? fired = null;
        var options = new AgentOptions
        {
            MaxContextTokens = 1_000, // threshold = 800; elision alone must get below half (400)
            CompactionRetainTokens = 40,
            CompactionRetainRecent = 2,
            EnableToolResultElision = true,
            OnCompacted = r => fired = r,
        };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.NotNull(fired);
        Assert.True(fired!.TokensElided > 0);
        Assert.DoesNotContain(session.MessageHistory, m => m.Text?.Contains("CONTEXT SUMMARY", StringComparison.Ordinal) == true);
        var results = session.MessageHistory.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToList();
        Assert.Equal(2, results.Count);
        Assert.All(results, fr =>
        {
            var text = Assert.IsType<string>(fr.Result);
            Assert.Contains("tool result elided", text, StringComparison.Ordinal);
            Assert.Contains("read_file", text, StringComparison.Ordinal);
        });
        Assert.Contains(session.MessageHistory, m => m.Text == "Reading the two specs now.");
        var callIds = session.MessageHistory.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.CallId).ToList();
        foreach (var fr in results)
            Assert.Contains(fr.CallId, callIds);
    }

    [Fact]
    public async Task Elision_NotEnoughAfterElision_FallsBackToSummaryOnElidedInput()
    {
        var capturing = new CapturingSummaryClient();
        var compactor = new ContextCompactor(capturing);
        var session = AgentSession.Create();

        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "Please read the specs"));
        session.MessageHistory.Add(AssistantWithCall("call-1", "read_file", "spec_01.txt"));
        session.MessageHistory.Add(ToolResult("call-1", new string('a', 4000)));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "Reading it now."));
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "and then?"));

        var options = new AgentOptions
        {
            MaxContextTokens = 40, // threshold = 32 tokens — elision cannot reach half (16)
            CompactionMaxTokens = 100_000, // keep the summarizer on the single-call path
            CompactionRetainTokens = 10,
            CompactionRetainRecent = 1,
            EnableToolResultElision = true,
        };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Single(capturing.Calls); // exactly one summary call
        var prompt = string.Concat(capturing.Calls[0].SelectMany(m => m.Contents).OfType<TextContent>().Select(t => t.Text));
        Assert.DoesNotContain(new string('a', 4000), prompt); // bulk never reaches the LLM
        Assert.Contains(session.MessageHistory, m => m.Text?.Contains("CONTEXT SUMMARY", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(session.MessageHistory.SelectMany(m => m.Contents).OfType<FunctionResultContent>(),
            fr => fr.Result as string == new string('a', 4000));
    }

    [Fact]
    public async Task Elision_NothingBulky_FallsBackToSummaryWithZeroElided()
    {
        var capturing = new CapturingSummaryClient();
        var compactor = new ContextCompactor(capturing);
        var session = AgentSession.Create();

        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "read it"));
        session.MessageHistory.Add(AssistantWithCall("call-1", "read_file", "tiny.txt"));
        session.MessageHistory.Add(ToolResult("call-1", "small result")); // < 256 chars -> not elided
        for (int i = 0; i < 10; i++)
            session.MessageHistory.Add(new ChatMessage(ChatRole.User, "padding " + new string('x', 200)));

        var options = new AgentOptions
        {
            MaxContextTokens = 1_000,
            CompactionRetainTokens = 20,
            CompactionRetainRecent = 2,
            EnableToolResultElision = true,
        };

        CompactionResult? fired = null;
        options.OnCompacted = r => fired = r;

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Single(capturing.Calls); // nothing worth eliding -> the history is summarized
        Assert.NotNull(fired);
        Assert.Equal(0, fired!.TokensElided);
        var prompt = string.Concat(capturing.Calls[0].SelectMany(m => m.Contents).OfType<TextContent>().Select(t => t.Text));
        Assert.DoesNotContain("tool result elided", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Elision_ShallowHeadroom_DoesNotSkipSummary()
    {
        var capturing = new CapturingSummaryClient();
        var compactor = new ContextCompactor(capturing);
        var session = AgentSession.Create();

        session.MessageHistory.Add(AssistantWithCall("call-1", "read_file", "spec.txt"));
        session.MessageHistory.Add(ToolResult("call-1", new string('a', 180)));
        for (int i = 0; i < 8; i++)
            session.MessageHistory.Add(new ChatMessage(ChatRole.User, "step " + i + new string('x', 40)));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "latest"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "continue"));

        var options = new AgentOptions
        {
            MaxContextTokens = 200, // threshold 160; elision gets below it but not below 80
            CompactionRetainTokens = 20,
            CompactionRetainRecent = 2,
            EnableToolResultElision = true,
        };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.NotEmpty(capturing.Calls);
        Assert.Contains(session.MessageHistory, m => m.Text?.Contains("CONTEXT SUMMARY", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Elision_Disabled_SummarizesWithoutElision()
    {
        var mockClient = new MockSummarizingClient("Summary.");
        var compactor = new ContextCompactor(mockClient);
        var session = AgentSession.Create();

        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "read it"));
        session.MessageHistory.Add(AssistantWithCall("call-1", "read_file", "big.txt"));
        session.MessageHistory.Add(ToolResult("call-1", new string('a', 4000)));
        for (int i = 0; i < 4; i++)
            session.MessageHistory.Add(new ChatMessage(ChatRole.User, "padding " + new string('x', 200)));

        CompactionResult? fired = null;
        var options = new AgentOptions
        {
            MaxContextTokens = 1_000,
            CompactionMaxTokens = 100_000, // keep the summarizer on the single-call path
            CompactionRetainTokens = 20,
            CompactionRetainRecent = 2,
            EnableToolResultElision = false,
            OnCompacted = r => fired = r,
        };

        var result = await compactor.ForceCompactAsync(session, options, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Equal(1, mockClient.CallCount);
        Assert.NotNull(fired);
        Assert.Equal(0, fired!.TokensElided);
    }

    [Fact]
    public void CompactionDefaults_AreSensible()
    {
        var options = new AgentOptions();
        Assert.Equal(2, options.CompactionRetainRecent);
        Assert.Equal(16_000, options.CompactionRetainTokens);
        Assert.False(options.EnableToolResultElision);
    }
}
