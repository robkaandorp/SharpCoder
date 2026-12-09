using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder.SubAgents;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Verifies that CLI consumers (<see cref="ReplHistory.SeedFromSession"/>,
/// <see cref="SessionHistoryReplay.ExtractTurns"/>, and <see cref="SubAgentToolDisplay"/>) see
/// clean canonical history on real <see cref="CodingAgent"/>-produced sessions across save/reload,
/// fork, and clear, while sub-agent JSON tools remain display-compatible with the new
/// <c>elapsed</c> property.
/// </summary>
public class RuntimeContextCliIntegrationTests
{
    [Fact]
    public async Task RealAgentSession_SaveLoadForkClear_KeepsReplHistoryAndReplayClean()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"sc-cli-rc-{Guid.NewGuid():N}.json");
        try
        {
            var client = new TwoRoundToolClient();
            var options = new AgentOptions
            {
                WorkDirectory = Path.GetTempPath(),
                EnableBash = false,
                EnableFileOps = false,
                EnableSkills = false,
                AutoLoadWorkspaceInstructions = false,
                ShowToolCallsInStream = true,
                CustomTools = [AIFunctionFactory.Create((string q) => $"found:{q}", "lookup")]
            };

            await using var agent = new CodingAgent(client, options);
            var session = AgentSession.Create("cli-rc");

            await foreach (var _ in agent.ExecuteStreamingAsync(session, "Find the bug", TestContext.Current.CancellationToken))
            {
            }

            // Confirm wire messages actually received projected footers
            Assert.Equal(2, client.WireUserTexts.Count);
            Assert.Contains("\n\n[runtime: ", client.WireUserTexts[0]);
            Assert.Contains("\n[took ", client.WireToolResults.Single());

            // Save & reload
            await session.SaveAsync(tempFile, TestContext.Current.CancellationToken);
            var reloaded = await AgentSession.LoadAsync(tempFile, TestContext.Current.CancellationToken);
            Assert.NotNull(reloaded.LastTurnStartedAt);

            // Fork
            var forked = reloaded.Fork();
            Assert.Equal(reloaded.LastTurnStartedAt, forked.LastTurnStartedAt);

            foreach (var candidate in new[] { session, reloaded, forked })
            {
                var repl = new ReplHistory();
                repl.SeedFromSession(candidate);
                Assert.True(repl.TryMovePrevious(string.Empty, out var seededPrompt));
                Assert.Equal("Find the bug", seededPrompt);

                var turns = SessionHistoryReplay.ExtractTurns(candidate.MessageHistory);
                var turn = Assert.Single(turns);
                Assert.Equal("Find the bug", turn.UserText);
                var toolStep = Assert.IsType<SessionHistoryReplay.ReplayToolStep>(Assert.Single(turn.Steps, s => s is SessionHistoryReplay.ReplayToolStep));
                Assert.Equal("lookup", toolStep.Name);
                Assert.Equal("found:abc", toolStep.ResultText);
                Assert.DoesNotContain("[runtime:", turn.UserText);
                Assert.DoesNotContain("[took ", toolStep.ResultText);
            }

            // ClearHistory resets LastTurnStartedAt and empties replay/REPL history
            forked.ClearHistory();
            Assert.Null(forked.LastTurnStartedAt);
            Assert.Empty(SessionHistoryReplay.ExtractTurns(forked.MessageHistory));
            var clearedRepl = new ReplHistory();
            clearedRepl.SeedFromSession(forked);
            Assert.Equal(0, clearedRepl.Count);
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public void SubAgentToolDisplay_AcceptsAwaitAndStatusJsonWithElapsed()
    {
        var awaitJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                id = "sub-1",
                status = "Completed",
                summary = "done",
                error = (string?)null,
                input_tokens = 1200L,
                output_tokens = 300L,
                elapsed = "1.4s"
            }
        });
        var (awaitSubject, awaitMetrics, awaitFailed) = SubAgentToolDisplay.Result(
            "await_sub_agents", new Dictionary<string, object?>(), awaitJson);
        Assert.False(awaitFailed);
        Assert.Equal("1 sub-agent", awaitSubject.Clip(80).Plain);
        Assert.Contains("1 ok", awaitMetrics);

        var statusJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                id = "sub-1",
                status = "Running",
                started_at = "2026-04-17T12:00:00.0000000+00:00",
                completed_at = (string?)null,
                elapsed = "5.2s",
                model = "reviewer",
                summary = (string?)null
            }
        });
        var (_, statusMetrics, statusFailed) = SubAgentToolDisplay.Result(
            "get_sub_agent_status", new Dictionary<string, object?> { ["id"] = "sub-1" }, statusJson);
        Assert.False(statusFailed);
        Assert.Equal("1 running, 0 done", statusMetrics);
    }

    private sealed class TwoRoundToolClient : IChatClient
    {
        private int _round;
        public List<string> WireUserTexts { get; } = [];
        public List<string> WireToolResults { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            foreach (var u in list.Where(m => m.Role == ChatRole.User))
                WireUserTexts.Add(u.Text ?? string.Empty);
            foreach (var frc in list.Where(m => m.Role == ChatRole.Tool).SelectMany(m => m.Contents.OfType<FunctionResultContent>()))
                WireToolResults.Add(frc.Result?.ToString() ?? string.Empty);

            await Task.Yield();
            if (_round++ == 0)
            {
                yield return new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents = [new FunctionCallContent("c1", "lookup", new Dictionary<string, object?> { ["q"] = "abc" })]
                };
                yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.ToolCalls };
                yield break;
            }

            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new TextContent("Fixed.")],
                FinishReason = ChatFinishReason.Stop
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
