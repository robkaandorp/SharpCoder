using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SharpCoder;
using SharpCoder.SubAgents;

namespace SharpCoder.Tests;

/// <summary>
/// Regression coverage for sub-agent review findings around streaming fallback, per-model
/// compaction, cancellation-ignoring clients, and step accounting.
/// </summary>
public class SubAgentRegressionTests
{
    private sealed class Round
    {
        public string? ToolName;
        public Dictionary<string, object?>? Args;
        public string? Text;
        public static Round Call(string name, Dictionary<string, object?> args) => new() { ToolName = name, Args = args };
        public static Round Say(string text) => new() { Text = text };
    }

    private sealed class ScriptedClient : IChatClient
    {
        private readonly IReadOnlyList<Round> _rounds;
        private readonly int _failAtRound;
        private readonly Exception? _failure;
        private int _index;

        public ScriptedClient(IReadOnlyList<Round> rounds, int failAtRound = -1, Exception? failure = null)
        {
            _rounds = rounds;
            _failAtRound = failAtRound;
            _failure = failure;
        }

        public List<IList<ChatMessage>> Requests { get; } = [];
        public int CallCount => _index;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var index = _index++;
            Requests.Add(messages.ToList());
            if (index == _failAtRound)
                throw _failure ?? new InvalidOperationException("scripted failure");
            var round = index < _rounds.Count ? _rounds[index] : Round.Say("done");
            if (round.ToolName is not null)
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent($"call_{index}", round.ToolName, round.Args)]))
                {
                    FinishReason = ChatFinishReason.ToolCalls
                });
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, round.Text ?? "done"))
            {
                FinishReason = ChatFinishReason.Stop
            });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            foreach (var update in response.ToChatResponseUpdates())
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static SubAgentOptions ChildOptions(IChatClient client) => new()
    {
        DefaultClient = client,
        DefaultEnableFileOps = true,
        DefaultEnableFileWrites = true,
    };

    private static AgentOptions ParentOptions(string workDir) => new()
    {
        WorkDirectory = workDir,
        EnableBash = false,
        EnableFileOps = true,
        EnableFileWrites = true,
        EnableSkills = false,
        AutoLoadWorkspaceInstructions = false,
    };

    [Fact]
    public async Task StreamingFailure_AfterToolSideEffect_DoesNotReplayTheTask()
    {
        var dir = Path.Combine(Path.GetTempPath(), "subagent-replay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var marker = Path.Combine(dir, "marker.txt");
            var childClient = new ScriptedClient(
            [
                Round.Call("write_file", new Dictionary<string, object?>
                {
                    ["filePath"] = marker,
                    ["content"] = "first",
                }),
                Round.Say("unreachable"),
            ], failAtRound: 1, failure: new NotSupportedException("streaming vanished mid-run"));
            var parent = ParentOptions(dir);
            await using var manager = new SubAgentManager(ChildOptions(childClient), childClient, parent);

            var info = await manager.StartAsync(
                new SubAgentRequest { Task = "write once", EnableFileWrites = true },
                TestContext.Current.CancellationToken);
            var done = Assert.Single(await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken));

            Assert.Equal(SubAgentStatus.Failed, done.Status);
            Assert.True(File.Exists(marker));
            Assert.Equal("first", await File.ReadAllTextAsync(marker, TestContext.Current.CancellationToken));
            // Two rounds: the write round and the failing round. A fallback replay would have
            // started a new execution (a third call) and overwritten/completed the task.
            Assert.Equal(2, childClient.CallCount);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task CancellationIgnoringClient_AfterTokenCancelled_IsNotCompleted()
    {
        var child = new CancellationIgnoringClient();
        var parent = ParentOptions(Path.GetTempPath());
        await using var manager = new SubAgentManager(ChildOptions(child), child, parent);
        var info = await manager.StartAsync(
            new SubAgentRequest { Task = "slow", Timeout = TimeSpan.FromMilliseconds(50) },
            TestContext.Current.CancellationToken);
        var done = Assert.Single(await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken));

        Assert.Equal(SubAgentStatus.TimedOut, done.Status);
        Assert.Null(done.Summary);
    }

    private sealed class CancellationIgnoringClient : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(500, CancellationToken.None).ConfigureAwait(false);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "late answer"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(500, CancellationToken.None).ConfigureAwait(false);
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("late answer")]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task PerModelRetainTokens_UsesBoundedCompaction_AndKeepsRetainedTail()
    {
        var dir = Path.Combine(Path.GetTempPath(), "subagent-retain-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "note.txt"), "hello", TestContext.Current.CancellationToken);
        try
        {
            var summaryClient = new ScriptedClient([Round.Say("summary of earlier work")]);
            var childClient = new ToolHeavyClient();
            var parent = ParentOptions(dir);
            parent.CompactionClient = summaryClient;
            parent.MaxContextTokens = 10_000;
            parent.CompactionThreshold = 0.01;
            parent.CompactionRetainRecent = 1;
            parent.CompactionRetainTokens = 9_000;

            var options = new SubAgentOptions
            {
                DefaultClient = childClient,
                DefaultEnableFileOps = true,
            };
            options.AvailableModels.Add(new SubAgentModelInfo("tight", contextWindow: 1_000)
            {
                CompactionRetainTokens = 1,
            });
            // The child must force bounded compaction because the model profile explicitly
            // supplies a retain-token budget.
            options.ClientFactory = _ => childClient;

            await using var manager = new SubAgentManager(options, childClient, parent);
            var info = await manager.StartAsync(
                new SubAgentRequest { Task = new string('x', 2_000), Model = "tight" },
                TestContext.Current.CancellationToken);
            var done = Assert.Single(await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken));

            Assert.Equal(SubAgentStatus.Completed, done.Status);
            Assert.Equal(1, manager.LastChildOptions!.CompactionRetainTokens);
            Assert.Same(summaryClient, manager.LastChildOptions.CompactionClient);
            Assert.True(manager.LastChildOptions.ForceBoundedCompaction);
            Assert.True(summaryClient.CallCount >= 1,
                $"retain={manager.LastChildOptions!.CompactionRetainTokens} " +
                $"recent={manager.LastChildOptions.CompactionRetainRecent} " +
                $"bounded={manager.LastChildOptions.ForceBoundedCompaction} " +
                $"threshold={manager.LastChildOptions.CompactionThreshold} " +
                $"context={manager.LastChildOptions.MaxContextTokens} " +
                $"childCalls={manager.LastChildSession?.MessageHistory.Count}");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task CancelByRunKey_ShortUniquePrefix_CancelsDisplayedRun()
    {
        var child = new SlowChildClient();
        var parent = ParentOptions(Path.GetTempPath());
        await using var manager = new SubAgentManager(ChildOptions(child), child, parent);
        var first = await manager.StartAsync(new SubAgentRequest { Task = "one" }, TestContext.Current.CancellationToken);
        var second = await manager.StartAsync(new SubAgentRequest { Task = "two" }, TestContext.Current.CancellationToken);
        var secondKey = manager.GetStatus().Single(s => s.Id == second.Id).RunKey;
        Assert.False(string.IsNullOrEmpty(secondKey));

        var cancelled = await manager.CancelByRunKeyAsync(secondKey[..8], TestContext.Current.CancellationToken);

        Assert.NotNull(cancelled);
        Assert.Equal(second.Id, cancelled!.Id);
        Assert.Equal(SubAgentStatus.Cancelled, cancelled.Status);
        await manager.CancelAllAsync();
    }

    private sealed class SlowChildClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("streaming only");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task MaxSteps_PartialToolBatch_PersistsResultForEveryCall()
    {
        var dir = Path.Combine(Path.GetTempPath(), "subagent-budget-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var child = new TwoCallClient();
            var options = new SubAgentOptions
            {
                DefaultClient = child,
                MaxSteps = 1,
                DefaultEnableFileOps = true,
            };
            var parent = ParentOptions(dir);
            await using var manager = new SubAgentManager(options, child, parent);

            var info = await manager.StartAsync(
                new SubAgentRequest { Task = "do two calls" },
                TestContext.Current.CancellationToken);
            var done = Assert.Single(await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken));

            Assert.Equal(SubAgentStatus.Failed, done.Status);
            var history = manager.LastChildSession!.MessageHistory;
            var calls = history.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            var results = history.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToList();
            Assert.Equal(2, calls.Count);
            Assert.Equal(2, results.Count);
            Assert.Contains(results, r => r.Result?.ToString()?.Contains("MaxSteps", StringComparison.Ordinal) == true);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class TwoCallClient : IChatClient
    {
        private int _calls;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("streaming only");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (_calls++ == 0)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                [
                    new FunctionCallContent("call_a", "read_file",
                        new Dictionary<string, object?> { ["filePath"] = "a.txt" }),
                    new FunctionCallContent("call_b", "read_file",
                        new Dictionary<string, object?> { ["filePath"] = "b.txt" }),
                ]);
                yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.ToolCalls };
                yield break;
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("unexpected")]);
            yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task SuccessfulChild_UsesTerminalToolFreeAnswer_NotIntermediateNarration()
    {
        var child = new NarratingThenFinalClient();
        var parent = ParentOptions(Path.GetTempPath());
        await using var manager = new SubAgentManager(ChildOptions(child), child, parent);

        var info = await manager.StartAsync(
            new SubAgentRequest { Task = "do the thing" },
            TestContext.Current.CancellationToken);
        var done = Assert.Single(await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken));

        Assert.Equal(SubAgentStatus.Completed, done.Status);
        Assert.Equal("final answer", done.Summary);
        Assert.DoesNotContain("working on it", done.Summary, StringComparison.Ordinal);
    }

    private sealed class NarratingThenFinalClient : IChatClient
    {
        private int _calls;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("streaming only");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (_calls++ == 0)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("working on it")]);
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                    [new FunctionCallContent("call_1", "read_file",
                        new Dictionary<string, object?> { ["filePath"] = "a.txt" })]);
                yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.ToolCalls };
                yield break;
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("final answer")]);
            yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Two tool-heavy rounds so mid-loop compaction has real material to summarize.</summary>
    private sealed class ToolHeavyClient : IChatClient
    {
        private int _round;

        public int ToolCalls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            _round++;
            if (_round <= 2)
            {
                ToolCalls++;
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent($"call_{_round}", "read_file",
                        new Dictionary<string, object?> { ["filePath"] = "note.txt" })]))
                {
                    FinishReason = ChatFinishReason.ToolCalls
                });
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "child done"))
            {
                FinishReason = ChatFinishReason.Stop
            });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            foreach (var update in response.ToChatResponseUpdates())
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    // ── Review #3 regressions ────────────────────────────────────────────────

    [Fact]
    public async Task UsageOnlyUpdate_BeforeNotSupported_DoesNotFallBackToNonStreaming()
    {
        var client = new UsageThenUnsupportedStreamClient();
        var parent = ParentOptions(Path.GetTempPath());
        await using var manager = new SubAgentManager(ChildOptions(client), client, parent);

        var info = await manager.StartAsync(
            new SubAgentRequest { Task = "no replay after usage" },
            TestContext.Current.CancellationToken);
        var done = Assert.Single(await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken));

        Assert.Equal(SubAgentStatus.Failed, done.Status);
        Assert.Equal(1, client.StreamingCalls);
        Assert.Equal(0, client.NonStreamingCalls);
    }

    private sealed class UsageThenUnsupportedStreamClient : IChatClient
    {
        public int StreamingCalls { get; private set; }
        public int NonStreamingCalls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            NonStreamingCalls++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "unexpected replay")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            StreamingCalls++;
            await Task.Yield();
            // A usage-only update is invisible to public text deltas, yet proves the provider
            // accepted the request; replaying via GetResponseAsync would duplicate work/billing.
            yield return new ChatResponseUpdate(ChatRole.Assistant,
                [new UsageContent(new UsageDetails { InputTokenCount = 42, OutputTokenCount = 0 })]);
            throw new NotSupportedException("stream terminated after usage");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task RepeatedOverflow_CompactsOncePerRound_AndStopsWithoutLooping()
    {
        var dir = Path.Combine(Path.GetTempPath(), "overflow-repeat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var client = new AlwaysOverflowClient(summaryText: "tiny");
            var options = ParentOptions(dir);
            options.ShowToolCallsInStream = true;
            options.EnableAutoCompaction = false;
            options.CompactionRetainRecent = 1;
            options.CompactionRetainTokens = 1;
            await using var agent = new CodingAgent(client, options);
            var session = AgentSession.Create("repeat-overflow");
            for (var i = 0; i < 6; i++)
                session.MessageHistory.Add(new ChatMessage(ChatRole.User, $"turn {i}: {new string('m', 300)}"));

            AgentResult? result = null;
            await foreach (var update in agent.ExecuteStreamingAsync(session, "go", TestContext.Current.CancellationToken))
            {
                if (update.Kind == StreamingUpdateKind.Completed)
                    result = update.Result;
            }

            Assert.NotNull(result);
            Assert.Equal("Error", result!.Status);
            // Exactly 2 streaming calls (initial overflow + 1 retry) and 1 compaction call.
            Assert.Equal(2, client.StreamingCalls);
            Assert.Equal(1, client.CompactionCalls);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task OverflowCompaction_NonReducingSummary_DoesNotCommitOrRetryLargerPrompt()
    {
        var dir = Path.Combine(Path.GetTempPath(), "overflow-nonreducing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // Summary is vastly larger than the original history: fewer messages, MORE tokens!
            var hugeSummary = new string('S', 4_000);
            var client = new AlwaysOverflowClient(summaryText: hugeSummary);
            var compactedEvents = 0;
            var abortedCheckpoints = 0;
            var options = ParentOptions(dir);
            options.ShowToolCallsInStream = true;
            options.EnableAutoCompaction = false;
            options.CompactionRetainRecent = 1;
            options.CompactionRetainTokens = 1;
            options.OnCompacted = _ => compactedEvents++;
            options.OnCompactionCheckpointAsync = (cp, _) =>
            {
                if (cp.Phase == CompactionCheckpointPhase.After && cp.Error is not null)
                    abortedCheckpoints++;
                return ValueTask.CompletedTask;
            };

            await using var agent = new CodingAgent(client, options);
            var session = AgentSession.Create("non-reducing");
            for (var i = 0; i < 4; i++)
                session.MessageHistory.Add(new ChatMessage(ChatRole.User, $"short {i}"));
            var originalCount = session.MessageHistory.Count;

            AgentResult? result = null;
            await foreach (var update in agent.ExecuteStreamingAsync(session, "go", TestContext.Current.CancellationToken))
            {
                if (update.Kind == StreamingUpdateKind.Completed)
                    result = update.Result;
            }

            Assert.NotNull(result);
            Assert.Equal("Error", result!.Status);
            // Must NOT retry the larger prompt and must NOT publish the non-reducing summary.
            Assert.Equal(1, client.StreamingCalls);
            Assert.Equal(1, client.CompactionCalls);
            Assert.Equal(0, compactedEvents);
            Assert.Equal(1, abortedCheckpoints);
            Assert.Equal(originalCount, session.MessageHistory.Count);
            Assert.DoesNotContain(session.MessageHistory, m => m.Text?.Contains("CONTEXT SUMMARY", StringComparison.Ordinal) == true);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class AlwaysOverflowClient(string summaryText) : IChatClient
    {
        public int StreamingCalls { get; private set; }
        public int CompactionCalls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            CompactionCalls++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, summaryText)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            StreamingCalls++;
            await Task.Yield();
            throw new InvalidOperationException("model_max_prompt_tokens_exceeded");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task UsageLessPostCompactionRound_DoesNotRestoreStalePreCompactionTokens()
    {
        var dir = Path.Combine(Path.GetTempPath(), "usageless-round-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "a.txt"), "hello", TestContext.Current.CancellationToken);
        try
        {
            var summaryClient = new ScriptedClient([Round.Say("short summary")]);
            var mainClient = new UsageThenUsageLessClient();
            var options = ParentOptions(dir);
            options.ShowToolCallsInStream = true;
            options.CompactionClient = summaryClient;
            options.MaxContextTokens = 1_000;
            options.CompactionThreshold = 0.5;
            options.CompactionRetainRecent = 1;
            options.CompactionRetainTokens = 1;

            await using var agent = new CodingAgent(mainClient, options);
            var session = AgentSession.Create("usageless-post-compaction");
            for (var i = 0; i < 4; i++)
                session.MessageHistory.Add(new ChatMessage(ChatRole.User, $"seed {i}: {new string('z', 200)}"));

            AgentResult? result = null;
            await foreach (var update in agent.ExecuteStreamingAsync(session, "inspect", TestContext.Current.CancellationToken))
            {
                if (update.Kind == StreamingUpdateKind.Completed)
                    result = update.Result;
            }

            Assert.NotNull(result);
            Assert.Equal("Success", result!.Status);
            Assert.True(summaryClient.CallCount >= 1);
            // Round 0 reported 900 input tokens -> triggered mid-loop compaction (resetting
            // LastKnownContextTokens to 0). Round 1 reported NO usage, so the stale 900 must
            // NOT be restored.
            Assert.Equal(0, session.LastKnownContextTokens);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class UsageThenUsageLessClient : IChatClient
    {
        private int _round;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("streaming only");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (_round++ == 0)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                [
                    new FunctionCallContent("c1", "read_file", new Dictionary<string, object?> { ["filePath"] = "a.txt" }),
                    new UsageContent(new UsageDetails { InputTokenCount = 900, OutputTokenCount = 10 }),
                ]);
                yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.ToolCalls };
                yield break;
            }

            // Round 1 intentionally emits NO UsageContent.
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("all done")]);
            yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task LegacyNonStreamingChild_EnforcesMaxStepsAuthorizationAndTerminalAnswerParity()
    {
        var dir = Path.Combine(Path.GetTempPath(), "legacy-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "a.txt"), "alpha", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(dir, "b.txt"), "beta", TestContext.Current.CancellationToken);
        try
        {
            // Part 1: Two-call batch with MaxSteps = 1 executes ONLY 1 call (authorized) and pairs
            // the skipped call with a synthetic MaxSteps result.
            var authorizedCalls = new List<string>();
            var twoCallLegacy = new LegacyNonStreamingClient(
            [
                new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new TextContent("narration before two calls"),
                    new FunctionCallContent("legacy_1", "read_file", new Dictionary<string, object?> { ["filePath"] = "a.txt" }),
                    new FunctionCallContent("legacy_2", "read_file", new Dictionary<string, object?> { ["filePath"] = "b.txt" }),
                ])) { FinishReason = ChatFinishReason.ToolCalls },
                new ChatResponse(new ChatMessage(ChatRole.Assistant, "unreachable")) { FinishReason = ChatFinishReason.Stop },
            ]);
            var parent1 = ParentOptions(dir);
            parent1.AuthorizeTool = (ctx, _) =>
            {
                authorizedCalls.Add(ctx.ToolName);
                return Task.FromResult(ToolAuthorizationDecision.Allow);
            };
            var subOpts1 = new SubAgentOptions { DefaultClient = twoCallLegacy, MaxSteps = 1, DefaultEnableFileOps = true };
            await using (var manager = new SubAgentManager(subOpts1, twoCallLegacy, parent1))
            {
                var info = await manager.StartAsync(new SubAgentRequest { Task = "two calls" }, TestContext.Current.CancellationToken);
                var done = Assert.Single(await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken));

                Assert.False(manager.LastChildUsedStreaming);
                Assert.Equal(SubAgentStatus.Failed, done.Status);
                Assert.Single(authorizedCalls);
                var results = manager.LastChildSession!.MessageHistory
                    .SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToList();
                Assert.Equal(2, results.Count);
                Assert.Contains(results, r => r.CallId == "legacy_1" && r.Result?.ToString()?.Contains("alpha") == true);
                Assert.Contains(results, r => r.CallId == "legacy_2" && r.Result?.ToString()?.Contains("MaxSteps") == true);
            }

            // Part 2: Successful multi-round legacy child returns ONLY terminal tool-free answer,
            // not earlier round narration, and enforces denial on authorization.
            var narratingLegacy = new LegacyNonStreamingClient(
            [
                new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new TextContent("intermediate narration"),
                    new FunctionCallContent("legacy_deny", "read_file", new Dictionary<string, object?> { ["filePath"] = "a.txt" }),
                ])) { FinishReason = ChatFinishReason.ToolCalls },
                new ChatResponse(new ChatMessage(ChatRole.Assistant, "final legacy answer")) { FinishReason = ChatFinishReason.Stop },
            ]);
            var parent2 = ParentOptions(dir);
            parent2.AuthorizeTool = (_, _) => Task.FromResult(ToolAuthorizationDecision.Deny("blocked"));
            var subOpts2 = new SubAgentOptions { DefaultClient = narratingLegacy, MaxSteps = 5, DefaultEnableFileOps = true };
            await using (var manager = new SubAgentManager(subOpts2, narratingLegacy, parent2))
            {
                var info = await manager.StartAsync(new SubAgentRequest { Task = "narrate then finish" }, TestContext.Current.CancellationToken);
                var done = Assert.Single(await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken));

                Assert.False(manager.LastChildUsedStreaming);
                Assert.Equal(SubAgentStatus.Completed, done.Status);
                Assert.Equal("final legacy answer", done.Summary);
                Assert.DoesNotContain("intermediate narration", done.Summary, StringComparison.Ordinal);
                var toolRes = manager.LastChildSession!.MessageHistory
                    .SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
                Assert.Contains("blocked", toolRes.Result?.ToString() ?? string.Empty, StringComparison.Ordinal);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class LegacyNonStreamingClient(IReadOnlyList<ChatResponse> responses) : IChatClient
    {
        private int _index;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var i = _index++;
            return Task.FromResult(i < responses.Count
                ? responses[i]
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")) { FinishReason = ChatFinishReason.Stop });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException("legacy non-streaming client");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task PartialToolBatch_SaveReloadSecondTurn_PairsExactCallIdsAndBothFinishReasons()
    {
        var dir = Path.Combine(Path.GetTempPath(), "partial-batch-reload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "a.txt"), "file-a", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(dir, "b.txt"), "file-b", TestContext.Current.CancellationToken);
        var sessionPath = Path.Combine(dir, "session.json");
        try
        {
            var options = ParentOptions(dir);
            options.ShowToolCallsInStream = true;
            options.MaxSteps = 1;

            // Turn 1: two calls in one batch with MaxSteps = 1 -> partial execution + skipped result.
            var turn1Client = new TwoCallClient();
            await using var agent1 = new CodingAgent(turn1Client, options);
            var session1 = AgentSession.Create("partial-batch");
            AgentResult? res1 = null;
            await foreach (var u in agent1.ExecuteStreamingAsync(session1, "turn one", TestContext.Current.CancellationToken))
            {
                if (u.Kind == StreamingUpdateKind.Completed)
                    res1 = u.Result;
            }

            Assert.NotNull(res1);
            Assert.Equal("MaxStepsReached", res1!.Status);
            Assert.Equal(ChatFinishReason.ToolCalls, res1.FinishReason);

            await session1.SaveAsync(sessionPath, TestContext.Current.CancellationToken);
            var reloaded = await AgentSession.LoadAsync(sessionPath, TestContext.Current.CancellationToken);

            var persistedCalls = reloaded.MessageHistory.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            var persistedResults = reloaded.MessageHistory.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToList();
            Assert.Equal(["call_a", "call_b"], persistedCalls.Select(c => c.CallId).ToArray());
            Assert.Equal(["call_a", "call_b"], persistedResults.Select(r => r.CallId).ToArray());
            Assert.Contains("file-a", persistedResults[0].Result?.ToString() ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("MaxSteps", persistedResults[1].Result?.ToString() ?? string.Empty, StringComparison.Ordinal);

            // Turn 2 on reloaded session: executes 1 allowed call then produces tool-free final answer -> Stop.
            var turn2Client = new ScriptedClient(
            [
                Round.Call("read_file", new Dictionary<string, object?> { ["filePath"] = "b.txt" }),
                Round.Say("turn two complete"),
            ]);
            await using var agent2 = new CodingAgent(turn2Client, options);
            AgentResult? res2 = null;
            await foreach (var u in agent2.ExecuteStreamingAsync(reloaded, "turn two", TestContext.Current.CancellationToken))
            {
                if (u.Kind == StreamingUpdateKind.Completed)
                    res2 = u.Result;
            }

            Assert.NotNull(res2);
            Assert.Equal("Success", res2!.Status);
            Assert.Equal(ChatFinishReason.Stop, res2.FinishReason);
            // Provider on Turn 2 received the exact paired call/result history from Turn 1.
            var firstReqResults = turn2Client.Requests[0]
                .SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.CallId).ToArray();
            Assert.Equal(["call_a", "call_b"], firstReqResults);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task TerminalNotificationAndLoggerFault_StillCompletesWaitersAndReleasesSlot()
    {
        var child = new ScriptedClient([Round.Say("ok"), Round.Say("ok2")]);
        var parent = ParentOptions(Path.GetTempPath());
        var subOpts = new SubAgentOptions
        {
            DefaultClient = child,
            MaxConcurrentSubAgents = 1,
        };
        // Case 1: Observer throws on terminal transition AND logger throws on LogWarning.
        await using (var manager = new SubAgentManager(subOpts, child, parent, new ThrowingLogger(LogLevel.Warning)))
        {
            manager.SubAgentChanged += _ => throw new InvalidOperationException("observer exploded");

            var first = await manager.StartAsync(
                new SubAgentRequest { Task = "first" },
                TestContext.Current.CancellationToken);
            var done1 = Assert.Single(await manager.AwaitAsync([first.Id], TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(SubAgentStatus.Completed, done1.Status);

            // Slot MUST have been released even though both observer and warning logger threw.
            var second = await manager.StartAsync(
                new SubAgentRequest { Task = "second" },
                TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var done2 = Assert.Single(await manager.AwaitAsync([second.Id], TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(SubAgentStatus.Completed, done2.Status);

            await manager.CancelAllAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        // Case 2: Logger throws on EVERY log level (including runner failure logging).
        await using (var manager = new SubAgentManager(subOpts, child, parent, new ThrowingLogger(LogLevel.Trace)))
        {
            manager.SubAgentChanged += _ => throw new InvalidOperationException("observer exploded");

            var first = await manager.StartAsync(
                new SubAgentRequest { Task = "fail-with-throwing-logger" },
                TestContext.Current.CancellationToken);
            var done1 = Assert.Single(await manager.AwaitAsync([first.Id], TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(SubAgentStatus.Failed, done1.Status);

            // Slot MUST still be released and CancelAllAsync must never hang.
            var second = await manager.StartAsync(
                new SubAgentRequest { Task = "second-after-fault" },
                TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var done2 = Assert.Single(await manager.AwaitAsync([second.Id], TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(SubAgentStatus.Failed, done2.Status);

            await manager.CancelAllAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    private sealed class ThrowingLogger(LogLevel minThrowLevel) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= minThrowLevel)
                throw new InvalidOperationException("logger exploded");
        }
    }

    [Fact]
    public async Task ManualStreamingLoop_DistinguishesToolBodyCancellationFromAuthorizationCancellation()
    {
        var toolBodyTool = AIFunctionFactory.Create(
            string (CancellationToken _) => throw new OperationCanceledException("internal-tool-timeout"),
            "flaky_tool");
        var client = new ScriptedClient(
        [
            Round.Call("flaky_tool", new Dictionary<string, object?>()),
            Round.Say("recovered"),
        ]);
        var options = ParentOptions(Path.GetTempPath());
        options.ShowToolCallsInStream = true;
        options.EnableFileOps = false;
        options.CustomTools = [toolBodyTool];
        options.AuthorizeTool = (_, _) => Task.FromResult(ToolAuthorizationDecision.Allow);

        await using var agent = new CodingAgent(client, options);
        AgentResult? result = null;
        await foreach (var u in agent.ExecuteStreamingAsync(null, "run tool", TestContext.Current.CancellationToken))
        {
            if (u.Kind == StreamingUpdateKind.Completed)
                result = u.Result;
        }

        Assert.NotNull(result);
        Assert.Equal("Success", result!.Status);
        var toolResult = result.Messages
            .SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result?.ToString() ?? string.Empty;
        Assert.Contains("was cancelled", toolResult, StringComparison.Ordinal);
        Assert.DoesNotContain("authorization", toolResult, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("internal-tool-timeout", toolResult, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonStreamingOverflowCompaction_WithLeadingSystemMessage_RejectsNonReducingSummary()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nonstream-overflow-sys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var hugeSummary = new string('S', 3_000);
            var client = new NonStreamingOverflowClient(hugeSummary);
            var options = ParentOptions(dir);
            options.EnableAutoCompaction = false;
            options.CompactionRetainRecent = 1;
            options.CompactionRetainTokens = 1;
            await using var agent = new CodingAgent(client, options);

            var session = AgentSession.Create("nonstream-overflow-sys");
            // Leading system message larger than the summary: previously ForceCompactAsync included
            // this in tokensBefore while excluding it from tokensAfter, letting a growing summary pass!
            session.MessageHistory.Add(new ChatMessage(ChatRole.System, new string('P', 8_000)));
            for (var i = 0; i < 4; i++)
                session.MessageHistory.Add(new ChatMessage(ChatRole.User, $"short {i}"));
            var originalCount = session.MessageHistory.Count;

            var result = await agent.ExecuteAsync(session, "go", TestContext.Current.CancellationToken);

            Assert.Equal("Error", result.Status);
            // Exactly 2 calls: 1 failing agent call + 1 compaction summary call (NO larger retry!).
            Assert.Equal(2, client.Calls);
            Assert.Equal(originalCount, session.MessageHistory.Count);
            Assert.DoesNotContain(session.MessageHistory, m => m.Text?.Contains("CONTEXT SUMMARY", StringComparison.Ordinal) == true);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class NonStreamingOverflowClient(string summaryText) : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var call = Calls++;
            if (call == 0)
                throw new InvalidOperationException("model_max_prompt_tokens_exceeded");
            if (call == 1)
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, summaryText)));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "unexpected retry")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task CodingAgent_SubAgentChangedRelay_IsolatesThrowingLoggerSoSubsequentObserversFire()
    {
        var child = new ScriptedClient([Round.Say("done")]);
        var parent = ParentOptions(Path.GetTempPath());
        parent.Logger = new ThrowingLogger(LogLevel.Warning);
        parent.SubAgents = new SubAgentOptions { DefaultClient = child };

        var parentClient = new ScriptedClient(
        [
            Round.Call("start_sub_agent", new Dictionary<string, object?> { ["task"] = "relay check" }),
            Round.Call("await_sub_agents", new Dictionary<string, object?>()),
            Round.Say("done"),
        ]);
        await using var agent = new CodingAgent(parentClient, parent);
        var secondObserverCalls = 0;
        agent.SubAgentChanged += _ => throw new InvalidOperationException("first observer boom");
        agent.SubAgentChanged += _ => Interlocked.Increment(ref secondObserverCalls);

        await agent.ExecuteAsync("run child", TestContext.Current.CancellationToken);

        Assert.True(Volatile.Read(ref secondObserverCalls) >= 2,
            $"Expected both start and terminal events on second observer despite throwing logger; got {secondObserverCalls}.");
    }
}