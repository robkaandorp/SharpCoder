using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using SharpCoder;

namespace SharpCoder.Tests;

/// <summary>
/// Regressions for the manual streaming tool loop: compaction between provider rounds must
/// leave a provider-compatible prompt that still contains the active user's task.
/// </summary>
public class StreamingMidLoopCompactionTests
{
    [Fact]
    public async Task ExecuteStreamingAsync_MidLoopCompaction_KeepsCurrentUserMessageAndToolPairs()
    {
        CompactionResult? compacted = null;
        var (agent, compaction, main, session, prompt) = CreateAgent(
            retainTokens: 10_000,
            withSession: true,
            configure: options => options.OnCompacted = result => compacted = result);
        await using (agent)
        {
            AgentResult? result = null;
            await foreach (var update in agent.ExecuteStreamingAsync(
                session, prompt, TestContext.Current.CancellationToken))
            {
                if (update.Kind == StreamingUpdateKind.Completed)
                    result = update.Result;
            }

            Assert.NotNull(result);
            Assert.Equal("Success", result!.Status);
            Assert.True(compaction.CallCount >= 1);
            Assert.Equal(2, main.Requests.Count);

            var afterCompaction = main.Requests[1];
            Assert.Equal(ChatRole.System, afterCompaction[0].Role);
            Assert.Contains(afterCompaction,
                m => m.Text?.Contains("[CONTEXT SUMMARY", StringComparison.Ordinal) == true);
            Assert.Single(afterCompaction, m => m.Role == ChatRole.User && RuntimeContextTestAssertions.HasProjectedUserPrompt(m.Text, prompt));
            Assert.Contains(afterCompaction, m => m.Contents.OfType<FunctionCallContent>().Any());
            Assert.Contains(afterCompaction, m => m.Role == ChatRole.Tool);

            // The summary is prior context, while the active task and its tool tail follow it.
            var userIndex = afterCompaction.FindIndex(m => m.Role == ChatRole.User && RuntimeContextTestAssertions.HasProjectedUserPrompt(m.Text, prompt));
            var summaryIndex = afterCompaction.FindIndex(
                m => m.Text?.Contains("[CONTEXT SUMMARY", StringComparison.Ordinal) == true);
            Assert.True(summaryIndex < userIndex);

            for (var i = 0; i < afterCompaction.Count; i++)
            {
                if (afterCompaction[i].Role != ChatRole.Tool)
                    continue;

                Assert.True(i > 0);
                Assert.Contains(afterCompaction[i - 1].Contents, c => c is FunctionCallContent);
            }

            Assert.NotNull(session);
            Assert.Contains(session!.MessageHistory, m => m.Role == ChatRole.User && m.Text == prompt);

            Assert.NotNull(compacted);
            Assert.Equal(afterCompaction.Count - 1, compacted!.MessagesAfter);
        }
    }

    [Fact]
    public async Task ExecuteStreamingAsync_MidLoopCompactionCompactsEntireTail_ReinsertsCurrentUserMessage()
    {
        var (agent, compaction, main, _, prompt) = CreateAgent(
            retainTokens: 1,
            withSession: false);
        await using (agent)
        {
            AgentResult? result = null;
            await foreach (var update in agent.ExecuteStreamingAsync(
                null, prompt, TestContext.Current.CancellationToken))
            {
                if (update.Kind == StreamingUpdateKind.Completed)
                    result = update.Result;
            }

            Assert.NotNull(result);
            Assert.Equal("Success", result!.Status);
            Assert.True(compaction.CallCount >= 1);
            Assert.Equal(2, main.Requests.Count);

            var afterCompaction = main.Requests[1];
            Assert.Equal(ChatRole.System, afterCompaction[0].Role);
            Assert.Contains(afterCompaction,
                m => m.Text?.Contains("[CONTEXT SUMMARY", StringComparison.Ordinal) == true);
            Assert.Single(afterCompaction, m => m.Role == ChatRole.User && RuntimeContextTestAssertions.HasProjectedUserPrompt(m.Text, prompt));
            Assert.DoesNotContain(afterCompaction, m => m.Role == ChatRole.Tool);

            var userIndex = afterCompaction.FindIndex(m => m.Role == ChatRole.User && RuntimeContextTestAssertions.HasProjectedUserPrompt(m.Text, prompt));
            var summaryIndex = afterCompaction.FindIndex(
                m => m.Text?.Contains("[CONTEXT SUMMARY", StringComparison.Ordinal) == true);
            Assert.True(summaryIndex < userIndex);
        }
    }

    [Fact]
    public async Task ExecuteStreamingAsync_MidLoopCompactionWithImages_KeepsAttachmentsInCurrentUserMessage()
    {
        var image = new ImageAttachment
        {
            Data = [1, 2, 3, 4],
            MediaType = "image/png"
        };
        var (agent, compaction, main, _, prompt) = CreateAgent(
            retainTokens: 1,
            withSession: false,
            configure: options => options.EnableToolResultElision = true);
        await using (agent)
        {
            AgentResult? result = null;
            await foreach (var update in agent.ExecuteStreamingAsync(
                null, prompt, [image], TestContext.Current.CancellationToken))
            {
                if (update.Kind == StreamingUpdateKind.Completed)
                    result = update.Result;
            }

            Assert.NotNull(result);
            Assert.Equal("Success", result!.Status);
            Assert.True(compaction.CallCount >= 1);
            Assert.Equal(2, main.Requests.Count);

            var afterCompaction = main.Requests[1];
            var restoredUser = Assert.Single(afterCompaction,
                m => m.Role == ChatRole.User && RuntimeContextTestAssertions.HasProjectedUserPrompt(m.Text, prompt));
            Assert.Contains(restoredUser.Contents, c => c is DataContent);
            Assert.Contains(restoredUser.Contents,
                c => c is DataContent dc && dc.Data.Span.SequenceEqual(image.Data));
        }
    }

    private static (CodingAgent Agent, FixedResponseClient Compaction, RecordingStreamingClient Main,
        AgentSession? Session, string Prompt) CreateAgent(
            int retainTokens,
            bool withSession,
            Action<AgentOptions>? configure = null)
    {
        var compaction = new FixedResponseClient("Compacted summary text.");
        var main = new RecordingStreamingClient();
        var options = new AgentOptions
        {
            WorkDirectory = Path.GetTempPath(),
            EnableBash = false,
            EnableFileOps = false,
            EnableSkills = false,
            AutoLoadWorkspaceInstructions = false,
            ShowToolCallsInStream = true,
            EmitStructuredToolUpdates = true,
            MaxContextTokens = 1_000,
            CompactionThreshold = 0.5,
            CompactionRetainRecent = 1,
            CompactionRetainTokens = retainTokens,
            CompactionClient = compaction,
        };
        options.CustomTools.Add(AIFunctionFactory.Create((string id) => id, "do_thing"));
        configure?.Invoke(options);

        var prompt = new string('x', 4_000);
        return (new CodingAgent(main, options), compaction, main,
            withSession ? AgentSession.Create("mid-loop-compaction") : null, prompt);
    }

    private sealed class FixedResponseClient(string text) : IChatClient
    {
        public int CallCount { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text))
            {
                FinishReason = ChatFinishReason.Stop
            });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class RecordingStreamingClient : IChatClient
    {
        public List<List<ChatMessage>> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            await Task.Yield();
            if (Requests.Count == 1)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [
                    new FunctionCallContent("call_0", "do_thing", new Dictionary<string, object?> { ["id"] = "x" })
                ]);
                yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.ToolCalls };
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("All done.")]);
                yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop };
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
