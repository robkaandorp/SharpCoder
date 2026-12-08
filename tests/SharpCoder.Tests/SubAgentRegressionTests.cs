using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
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
}