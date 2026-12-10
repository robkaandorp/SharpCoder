using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using SharpCoder.Cli.Tests.Component;

namespace SharpCoder.Cli.Tests;

public class SessionArtifactFactsStreamTests
{
    [Fact]
    public async Task Wrap_AttachesPublishedFactsToMatchingCallId_AndClearsContextAfterward()
    {
        var updates = await CollectAsync(StreamWithPublishedFacts(), TestContext.Current.CancellationToken);

        var completed = Assert.Single(updates, u => u.Kind == StreamingUpdateKind.ToolCallCompleted && u.ToolCall is not null);
        Assert.NotNull(completed.ToolCall!.Facts);
        Assert.Equal(3, completed.ToolCall.Facts!.StartLine);
        Assert.Equal(8, completed.ToolCall.Facts.EndLine);
        Assert.Equal(120, completed.ToolCall.Facts.CharactersRead);
        Assert.Null(SessionArtifactFactsContext.Active);

        static async IAsyncEnumerable<StreamingUpdate> StreamWithPublishedFacts()
        {
            var args = new Dictionary<string, object?> { ["path"] = "notes.md", ["offset"] = 3, ["limit"] = 6 };
            yield return StreamingUpdate.ToolStarted(new ToolCallUpdate
            {
                Name = SessionArtifactTools.ReadToolName,
                CallId = "call-1",
                Arguments = args,
            });
            SessionArtifactFactsContext.Publish(new SessionArtifactRenderFacts(StartLine: 3, EndLine: 8, CharactersRead: 120));
            yield return StreamingUpdate.ToolFinished(new ToolCallUpdate
            {
                Name = SessionArtifactTools.ReadToolName,
                CallId = "call-1",
                Arguments = args,
                Result = "UNTRUSTED DATA...",
            });
            yield return StreamingUpdate.Completed(new AgentResult { Status = "Success" });
            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Wrap_UsesSyntheticKeysWhenCallIdIsMissing()
    {
        var updates = await CollectAsync(StreamWithoutCallIds(), TestContext.Current.CancellationToken);

        var completions = updates
            .Where(u => u.Kind == StreamingUpdateKind.ToolCallCompleted && u.ToolCall is not null)
            .Select(u => u.ToolCall!)
            .ToArray();

        Assert.Equal(2, completions.Length);
        Assert.Equal(1, completions[0].Facts!.OccurrencesReplaced);
        Assert.Equal(4, completions[0].Facts!.CharactersRemoved);
        Assert.Equal(9, completions[0].Facts!.CharactersAdded);
        Assert.Equal(5, completions[1].Facts!.MatchCount);

        static async IAsyncEnumerable<StreamingUpdate> StreamWithoutCallIds()
        {
            yield return StreamingUpdate.ToolStarted(new ToolCallUpdate
            {
                Name = SessionArtifactTools.EditToolName,
                CallId = null,
            });
            SessionArtifactFactsContext.Publish(new SessionArtifactRenderFacts(
                OccurrencesReplaced: 1, CharactersRemoved: 4, CharactersAdded: 9));
            yield return StreamingUpdate.ToolFinished(new ToolCallUpdate
            {
                Name = SessionArtifactTools.EditToolName,
                CallId = null,
                Result = "edited",
            });

            yield return StreamingUpdate.ToolStarted(new ToolCallUpdate
            {
                Name = SessionArtifactTools.ListToolName,
                CallId = string.Empty,
            });
            SessionArtifactFactsContext.Publish(new SessionArtifactRenderFacts(ItemCount: 5));
            yield return StreamingUpdate.ToolFinished(new ToolCallUpdate
            {
                Name = SessionArtifactTools.ListToolName,
                CallId = string.Empty,
                Result = "listed",
            });
            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Wrap_DoesNotAttachFactsOnMissingOrFailedCall_AndDoesNotOverwriteExistingFacts()
    {
        var updates = await CollectAsync(MixedStream(), TestContext.Current.CancellationToken);
        var completions = updates
            .Where(u => u.Kind == StreamingUpdateKind.ToolCallCompleted)
            .Select(u => u.ToolCall!)
            .ToArray();

        Assert.Null(completions[0].Facts); // failed tool call published nothing
        Assert.Equal(99, completions[1].Facts!.CharactersWritten); // pre-existing library facts preserved
        Assert.Null(completions[2].Facts); // missing facts stay null, no leakage from earlier calls

        static async IAsyncEnumerable<StreamingUpdate> MixedStream()
        {
            yield return StreamingUpdate.ToolStarted(new ToolCallUpdate
            {
                Name = SessionArtifactTools.ReadToolName,
                CallId = "fail-1",
            });
            yield return StreamingUpdate.ToolFinished(new ToolCallUpdate
            {
                Name = SessionArtifactTools.ReadToolName,
                CallId = "fail-1",
                IsError = true,
                Result = "Error: missing",
            });

            yield return StreamingUpdate.ToolStarted(new ToolCallUpdate
            {
                Name = "write_file",
                CallId = "builtin-1",
            });
            SessionArtifactFactsContext.Publish(new SessionArtifactRenderFacts(CharactersWritten: 1));
            yield return StreamingUpdate.ToolFinished(new ToolCallUpdate
            {
                Name = "write_file",
                CallId = "builtin-1",
                Facts = new ToolCallFacts { CharactersWritten = 99 },
            });

            yield return StreamingUpdate.ToolStarted(new ToolCallUpdate
            {
                Name = SessionArtifactTools.DeleteToolName,
                CallId = "no-facts",
            });
            yield return StreamingUpdate.ToolFinished(new ToolCallUpdate
            {
                Name = SessionArtifactTools.DeleteToolName,
                CallId = "no-facts",
            });
            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Wrap_RestoresOuterContext_OnEarlyBreakOrException()
    {
        var outerPrevious = SessionArtifactFactsContext.BeginTurn(out var outerChannel);
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var _ in SessionArtifactFactsStream.Wrap(
                    ThrowingStream(), TestContext.Current.CancellationToken))
                {
                }
            });

            Assert.Same(outerChannel, SessionArtifactFactsContext.Active);
        }
        finally
        {
            SessionArtifactFactsContext.EndTurn(outerPrevious);
        }

        static async IAsyncEnumerable<StreamingUpdate> ThrowingStream()
        {
            yield return StreamingUpdate.TextDelta("hi");
            await Task.Yield();
            throw new InvalidOperationException("boom");
        }
    }

    [Fact]
    public async Task Wrap_WithRealCodingAgentAndSessionArtifactTools_RendersCompactFactsEndToEnd()
    {
        using var root = new SessionTestRoot();
        var options = root.Options(noEnvContext: true, noWebTools: true, confirmTools: ToolConfirmationMode.Never);
        using var manager = new SessionManager(root.Home(), options, "test-version");
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        var console = CompositionConsole.Interactive(width: 120);
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            MarkdownMode = MarkdownMode.Live,
            StatusInteractiveOverride = true,
            StatusErrorWriter = new StringWriter(),
        };

        var client = new TwoStepArtifactClient();
        await using var factory = new AgentFactory(
            options,
            ui,
            new EnvironmentDigest((_, _, _, _) => null),
            _ => client)
        {
            ArtifactTools = new SessionArtifactTools(manager, options),
        };
        var (agent, session) = await factory.CreateAsync(active.Session, TestContext.Current.CancellationToken);

        var stream = SessionArtifactFactsStream.Wrap(
            agent.ExecuteStreamingAsync(session, "write and read artifact", TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        var result = await ui.RenderStreamAsync(stream, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal("Success", result!.Status);
        var output = console.Output;
        Assert.Contains("Artifact Write", output, StringComparison.Ordinal);
        Assert.Contains("notes.md", output, StringComparison.Ordinal);
        Assert.Contains("11 chars", output, StringComparison.Ordinal);
        Assert.Contains("Artifact Read", output, StringComparison.Ordinal);
        Assert.Contains("1–2", output, StringComparison.Ordinal);
        Assert.Contains("10 chars", output, StringComparison.Ordinal);
        Assert.Null(SessionArtifactFactsContext.Active);
    }

    private static async Task<List<StreamingUpdate>> CollectAsync(
        IAsyncEnumerable<StreamingUpdate> source,
        CancellationToken ct)
    {
        var list = new List<StreamingUpdate>();
        await foreach (var item in SessionArtifactFactsStream.Wrap(source, ct))
            list.Add(item);
        return list;
    }

    private sealed class TwoStepArtifactClient : IChatClient
    {
        private int _step;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var step = Interlocked.Increment(ref _step);
            if (step == 1)
            {
                yield return new ChatResponseUpdate(
                    ChatRole.Assistant,
                    [new FunctionCallContent("call-w", SessionArtifactTools.WriteToolName,
                        new Dictionary<string, object?> { ["path"] = "notes.md", ["content"] = "alpha\nbeta!" })]);
                yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.ToolCalls };
            }
            else if (step == 2)
            {
                yield return new ChatResponseUpdate(
                    ChatRole.Assistant,
                    [new FunctionCallContent("call-r", SessionArtifactTools.ReadToolName,
                        new Dictionary<string, object?> { ["path"] = "notes.md", ["offset"] = 1, ["limit"] = 5 })]);
                yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.ToolCalls };
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
                yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop };
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
