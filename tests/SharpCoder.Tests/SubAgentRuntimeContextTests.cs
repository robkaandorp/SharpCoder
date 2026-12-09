using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder;
using SharpCoder.SubAgents;

namespace SharpCoder.Tests;

public class SubAgentRuntimeContextTests
{
    [Fact]
    public async Task ChildReceivesWallClockStepsContextAndTimeoutCountdown_AndToolsIncludeElapsed()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Plus1", TimeSpan.FromHours(1), "UTC+1", "UTC+1");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 9, 0, 0, TimeSpan.Zero), zone);

        var childClient = new ChildToolClient(clock);
        var parentClient = new ParentScriptClient();

        var parentOptions = new AgentOptions
        {
            WorkDirectory = Path.GetTempPath(),
            EnableBash = false,
            EnableFileOps = false,
            EnableSkills = false,
            AutoLoadWorkspaceInstructions = false,
            TimeProvider = clock,
            MaxContextTokens = 200_000,
            SubAgents = new SubAgentOptions
            {
                DefaultClient = childClient,
                DefaultTimeout = TimeSpan.FromSeconds(100),
                MaxSteps = 8,
                AutoLoadWorkspaceInstructions = false
            }
        };

        await using var agent = new CodingAgent(parentClient, parentOptions);
        var result = await agent.ExecuteAsync("delegate task", TestContext.Current.CancellationToken);
        Assert.Equal("Success", result.Status);

        // Child turn-start user message saw wall clock, ctx, steps 0/8, and timeout 1m40s
        var childUserText = childClient.ReceivedMessages[0].First(m => m.Role == ChatRole.User).Text!;
        RuntimeContextTestAssertions.AssertProjectedUserText(childUserText, "analyze");
        Assert.Contains("2026-04-17 10:00:00 +01:00 (Fri)", childUserText);
        Assert.Contains("steps 0/8", childUserText);
        Assert.Contains("timeout 1m40s", childUserText);

        // Child tool result saw timeout countdown (turn 15s/1m40s (1m25s left))
        var childToolResult = childClient.ReceivedMessages[1]
            .Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Single()
            .Result?.ToString()!;
        Assert.Contains("turn 15s/1m40s (1m25s left)", childToolResult);
        Assert.Contains("steps 1/8 (7 left)", childToolResult);

        // Parent's await_sub_agents and get_sub_agent_status both contain monotonic "elapsed" in JSON
        var awaitWire = parentClient.AwaitResults.Single();
        var awaitJson = RuntimeContextTestAssertions.ExtractToolPayloadAndAssertFooter(awaitWire);
        using (var doc = JsonDocument.Parse(awaitJson))
        {
            var item = Assert.Single(doc.RootElement.EnumerateArray());
            Assert.Equal("sub-1", item.GetProperty("id").GetString());
            Assert.Equal("Completed", item.GetProperty("status").GetString());
            Assert.Equal("15s", item.GetProperty("elapsed").GetString());
        }

        var statusWire = parentClient.StatusResults.Single();
        var statusJson = RuntimeContextTestAssertions.ExtractToolPayloadAndAssertFooter(statusWire);
        using (var doc = JsonDocument.Parse(statusJson))
        {
            var item = Assert.Single(doc.RootElement.EnumerateArray());
            Assert.Equal("15s", item.GetProperty("elapsed").GetString());
        }
    }

    [Fact]
    public async Task SubAgentTimeout_EnforcedByInjectedFakeTimeProvider()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 9, 0, 0, TimeSpan.Zero));
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childClient = new HangingUntilCancelledClient(childStarted);

        var parentOptions = new AgentOptions
        {
            WorkDirectory = Path.GetTempPath(),
            EnableBash = false,
            EnableFileOps = false,
            EnableSkills = false,
            AutoLoadWorkspaceInstructions = false,
            TimeProvider = clock
        };
        var subOptions = new SubAgentOptions
        {
            DefaultClient = childClient,
            DefaultTimeout = TimeSpan.FromSeconds(30),
            MaxTimeout = TimeSpan.FromMinutes(5)
        };

        await using var manager = new SubAgentManager(subOptions, childClient, parentOptions);
        var started = await manager.StartAsync(
            new SubAgentRequest { Task = "wait forever" },
            TestContext.Current.CancellationToken);

        await childStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Advancing less than timeout keeps it Running
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(SubAgentStatus.Running, manager.GetStatus(started.Id).Single().Status);
        Assert.Equal(TimeSpan.FromSeconds(29), manager.GetStatus(started.Id).Single().Elapsed);

        // Advancing past 30s triggers the TimeProvider-backed CancellationTokenSource deterministically!
        clock.Advance(TimeSpan.FromSeconds(2));
        var results = await manager.AwaitAsync([started.Id], TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var terminal = Assert.Single(results);
        Assert.Equal(SubAgentStatus.TimedOut, terminal.Status);
        Assert.Equal("Sub-agent timed out.", terminal.Error);
        Assert.Equal(TimeSpan.FromSeconds(31), terminal.Elapsed);
    }

    [Fact]
    public async Task SubAgentManager_ThrowingTimerDispose_DoesNotLeakConcurrencySlot()
    {
        var clock = new ThrowingTimerDisposeTimeProvider();
        var childClient = new InstantChildClient("done");

        var parentOptions = new AgentOptions
        {
            WorkDirectory = Path.GetTempPath(),
            EnableBash = false,
            EnableFileOps = false,
            EnableSkills = false,
            AutoLoadWorkspaceInstructions = false,
            TimeProvider = clock
        };
        var subOptions = new SubAgentOptions
        {
            MaxConcurrentSubAgents = 1,
            DefaultClient = childClient,
            DefaultTimeout = TimeSpan.FromSeconds(30),
            MaxTimeout = TimeSpan.FromMinutes(5)
        };

        await using var manager = new SubAgentManager(subOptions, childClient, parentOptions);
        var first = await manager.StartAsync(
            new SubAgentRequest { Task = "first" },
            TestContext.Current.CancellationToken);
        var firstDone = await manager.AwaitAsync([first.Id], TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(SubAgentStatus.Completed, Assert.Single(firstDone).Status);

        // If timeoutCts.Dispose() leaked the concurrency slot, this second StartAsync would block forever!
        var second = await manager.StartAsync(
            new SubAgentRequest { Task = "second" },
            TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var secondDone = await manager.AwaitAsync([second.Id], TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(SubAgentStatus.Completed, Assert.Single(secondDone).Status);
    }

    [Fact]
    public async Task SubAgentManager_ZeroBasedTimestampClock_PopulatesMonotonicElapsedEvenWithWallClockJump()
    {
        var clock = new ZeroStartTimeProvider(new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero));
        var startedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childClient = new GatedChildClient(startedGate, releaseGate);

        var parentOptions = new AgentOptions
        {
            WorkDirectory = Path.GetTempPath(),
            EnableBash = false,
            EnableFileOps = false,
            EnableSkills = false,
            AutoLoadWorkspaceInstructions = false,
            TimeProvider = clock
        };
        var subOptions = new SubAgentOptions
        {
            DefaultClient = childClient,
            DefaultTimeout = TimeSpan.FromSeconds(60),
            MaxTimeout = TimeSpan.FromMinutes(5)
        };

        await using var manager = new SubAgentManager(subOptions, childClient, parentOptions);
        // Timestamp is literally 0 at start!
        Assert.Equal(0L, clock.GetTimestamp());
        var started = await manager.StartAsync(
            new SubAgentRequest { Task = "zero-ts" },
            TestContext.Current.CancellationToken);

        await startedGate.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Advance monotonic clock by 7s while jumping wall clock backward by 1 hour.
        clock.AdvanceMonotonicOnly(TimeSpan.FromSeconds(7));
        clock.SetUtcNow(new DateTimeOffset(2026, 4, 17, 11, 0, 0, TimeSpan.Zero));

        var live = Assert.Single(manager.GetStatus(started.Id));
        Assert.Equal(SubAgentStatus.Running, live.Status);
        Assert.Equal(TimeSpan.FromSeconds(7), live.Elapsed);

        clock.AdvanceMonotonicOnly(TimeSpan.FromSeconds(3));
        releaseGate.SetResult();

        var terminal = Assert.Single(await manager.AwaitAsync([started.Id], TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(SubAgentStatus.Completed, terminal.Status);
        Assert.Equal(TimeSpan.FromSeconds(10), terminal.Elapsed);

        // Also verify SubAgentTools JSON reports monotonic "10s" (not "0ms" from backward wall clock!)
        var tools = SubAgentTools.BuildTools(manager, subOptions, TestContext.Current.CancellationToken);
        var statusTool = tools.OfType<AIFunction>().Single(f => f.Name == "get_sub_agent_status");
        var statusJson = (await statusTool.InvokeAsync(
            new AIFunctionArguments(new Dictionary<string, object?> { ["id"] = started.Id }),
            TestContext.Current.CancellationToken))?.ToString()!;
        using var doc = JsonDocument.Parse(statusJson);
        Assert.Equal("10s", doc.RootElement[0].GetProperty("elapsed").GetString());
    }

    private sealed class ThrowingTimerDisposeTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => new ThrowingDisposeTimer();

        private sealed class ThrowingDisposeTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() => throw new InvalidOperationException("timer dispose fault");
            public ValueTask DisposeAsync() => throw new InvalidOperationException("timer dispose fault");
        }
    }

    private sealed class ZeroStartTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;
        private long _timestamp;

        public ZeroStartTimeProvider(DateTimeOffset startUtc) => _utcNow = startUtc;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public override long GetTimestamp() => _timestamp;
        public void SetUtcNow(DateTimeOffset utcNow) => _utcNow = utcNow;
        public void AdvanceMonotonicOnly(TimeSpan delta) => _timestamp += delta.Ticks;
    }

    private sealed class InstantChildClient(string text) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)) { FinishReason = ChatFinishReason.Stop });

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent(text)], FinishReason = ChatFinishReason.Stop };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class GatedChildClient(TaskCompletionSource started, TaskCompletionSource release) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("done")], FinishReason = ChatFinishReason.Stop };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ChildToolClient : IChatClient
    {
        private readonly FakeTimeProvider _clock;
        private int _round;
        public List<IList<ChatMessage>> ReceivedMessages { get; } = [];

        public ChildToolClient(FakeTimeProvider clock) => _clock = clock;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ReceivedMessages.Add(messages.ToList());
            await Task.Yield();
            if (_round++ == 0)
            {
                // Advance simulated time during child execution (unknown tool or real work)
                _clock.Advance(TimeSpan.FromSeconds(15));
                yield return new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents = [new FunctionCallContent("sc1", "nonexistent_probe")]
                };
                yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.ToolCalls };
                yield break;
            }

            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new TextContent("child-summary")],
                FinishReason = ChatFinishReason.Stop
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ParentScriptClient : IChatClient
    {
        private int _step;
        private readonly Dictionary<string, string> _callToTool = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _resultsByCallId = new(StringComparer.Ordinal);
        public IEnumerable<string> AwaitResults => _resultsByCallId
            .Where(kv => _callToTool.GetValueOrDefault(kv.Key) == "await_sub_agents")
            .Select(kv => kv.Value);
        public IEnumerable<string> StatusResults => _resultsByCallId
            .Where(kv => _callToTool.GetValueOrDefault(kv.Key) == "get_sub_agent_status")
            .Select(kv => kv.Value);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            foreach (var frc in messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>())
            {
                if (_callToTool.ContainsKey(frc.CallId))
                    _resultsByCallId[frc.CallId] = frc.Result?.ToString() ?? string.Empty;
            }

            _step++;
            if (_step == 1)
            {
                _callToTool["p1"] = "start_sub_agent";
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("p1", "start_sub_agent", new Dictionary<string, object?> { ["task"] = "analyze" })]))
                { FinishReason = ChatFinishReason.ToolCalls });
            }
            if (_step == 2)
            {
                _callToTool["p2"] = "await_sub_agents";
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("p2", "await_sub_agents", new Dictionary<string, object?>())]))
                { FinishReason = ChatFinishReason.ToolCalls });
            }
            if (_step == 3)
            {
                _callToTool["p3"] = "get_sub_agent_status";
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("p3", "get_sub_agent_status", new Dictionary<string, object?> { ["id"] = "sub-1" })]))
                { FinishReason = ChatFinishReason.ToolCalls });
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "all done"))
            { FinishReason = ChatFinishReason.Stop });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class HangingUntilCancelledClient : IChatClient
    {
        private readonly TaskCompletionSource _started;

        public HangingUntilCancelledClient(TaskCompletionSource started) => _started = started;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
