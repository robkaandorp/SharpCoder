using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder;

namespace SharpCoder.Tests;

public class CodingAgentRuntimeContextTests
{
    private static AgentOptions CreateOptions(FakeTimeProvider clock, bool showToolCalls = false) => new()
    {
        WorkDirectory = Path.GetTempPath(),
        EnableBash = false,
        EnableFileOps = false,
        EnableSkills = false,
        AutoLoadWorkspaceInstructions = false,
        ShowToolCallsInStream = showToolCalls,
        TimeProvider = clock,
        MaxContextTokens = 100_000,
        MaxSteps = 10
    };

    [Fact]
    public async Task SystemPrompt_NeverContainsWallClock_AndCustomPromptOmitsStaticNote()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 14, 32, 10, TimeSpan.Zero));
        var defaultClient = new ScriptedClient([new ScriptedResponse("ok")]);
        var defaultAgent = new CodingAgent(defaultClient, CreateOptions(clock));
        await defaultAgent.ExecuteAsync("hi", TestContext.Current.CancellationToken);

        var defaultSystem = defaultClient.ReceivedMessages[0][0].Text!;
        Assert.DoesNotContain("2026-04-17", defaultSystem);
        Assert.DoesNotContain("14:32:10", defaultSystem);
        Assert.Contains("bracketed runtime status snapshot", defaultSystem);

        var customOpts = CreateOptions(clock);
        customOpts.SystemPrompt = "Custom host prompt.";
        var customClient = new ScriptedClient([new ScriptedResponse("ok")]);
        var customAgent = new CodingAgent(customClient, customOpts);
        await customAgent.ExecuteAsync("hi", TestContext.Current.CancellationToken);

        var customSystem = customClient.ReceivedMessages[0][0].Text!;
        Assert.Equal("Custom host prompt.", customSystem.Trim());
        Assert.DoesNotContain("bracketed runtime status snapshot", customSystem);
    }

    [Fact]
    public async Task StreamWithToolCalls_ParallelBatch_StampsShortOnNonFinal_FullOnFinal_AndMeasuresBeforeYield()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Plus2", TimeSpan.FromHours(2), "UTC+2", "UTC+2");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero), zone);

        var opts = CreateOptions(clock, showToolCalls: true);
        opts.EmitStructuredToolUpdates = true;
        opts.CustomTools =
        [
            AIFunctionFactory.Create((string id) =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(250));
                return $"res-{id}";
            }, "work")
        ];

        var client = new ScriptedClient(
        [
            new ScriptedResponse(
            [
                new FunctionCallContent("c1", "work", new Dictionary<string, object?> { ["id"] = "1" }),
                new FunctionCallContent("c2", "work", new Dictionary<string, object?> { ["id"] = "2" }),
                new FunctionCallContent("c3", "work", new Dictionary<string, object?> { ["id"] = "3" }),
            ], inputTokens: 20_000),
            new ScriptedResponse("done", inputTokens: 21_000)
        ]);

        var agent = new CodingAgent(client, opts);
        var session = AgentSession.Create("batch");
        var toolFinishedUpdates = new List<ToolCallUpdate>();

        await foreach (var update in agent.ExecuteStreamingAsync(session, "run 3", TestContext.Current.CancellationToken))
        {
            if (update.Kind == StreamingUpdateKind.TextDelta
                && update.Text is not null
                && update.Text.StartsWith("> res-", StringComparison.Ordinal))
            {
                // Advancing the clock at the text preview (BEFORE ToolCallCompleted is yielded)
                // proves Elapsed and the stamped footer timestamp were captured before yielding.
                clock.Advance(TimeSpan.FromSeconds(5));
            }

            if (update.Kind == StreamingUpdateKind.ToolCallCompleted && update.ToolCall is not null)
            {
                toolFinishedUpdates.Add(update.ToolCall);
            }
        }

        Assert.Equal(3, toolFinishedUpdates.Count);
        Assert.All(toolFinishedUpdates, u => Assert.Equal(TimeSpan.FromMilliseconds(250), u.Elapsed));
        // Canonical ToolCallUpdate.Result never contains the runtime footer
        Assert.Equal("res-1", toolFinishedUpdates[0].Result);
        Assert.Equal("res-3", toolFinishedUpdates[2].Result);

        // Wire messages on round 2: first 2 get [took 250ms], 3rd gets full footer
        var round2 = client.ReceivedMessages[1];
        var toolResults = round2.Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .ToList();
        Assert.Equal(3, toolResults.Count);
        Assert.Equal("res-1\n[took 250ms]", toolResults[0].Result);
        Assert.Equal("res-2\n[took 250ms]", toolResults[1].Result);

        var thirdWire = toolResults[2].Result?.ToString()!;
        Assert.StartsWith("res-3\n[took 250ms | turn ", thirdWire);
        Assert.Contains(" | 14:00:10 +02:00 | ", thirdWire);
        Assert.Contains("ctx ~", thirdWire);
        Assert.Contains("steps 3/10 (7 left)]", thirdWire);

        // Canonical session.MessageHistory remains clean
        var sessionToolResults = session.MessageHistory.Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .ToList();
        Assert.Equal("res-1", sessionToolResults[0].Result?.ToString());
        Assert.Equal("res-2", sessionToolResults[1].Result?.ToString());
        Assert.Equal("res-3", sessionToolResults[2].Result?.ToString());
        Assert.Equal("run 3", session.MessageHistory[0].Text);
    }

    [Theory]
    [InlineData("ExecuteAsync")]
    [InlineData("ExecuteStreaming_Sdk")]
    [InlineData("ExecuteStreaming_Manual")]
    [InlineData("ExecuteManualNonStreaming")]
    public async Task AllFourPaths_PersistStampedMetadata_AndReplayIdenticallyOnNextTurn(string mode)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 15, 0, 0, TimeSpan.Zero));
        var opts = CreateOptions(clock, showToolCalls: mode is "ExecuteStreaming_Manual" or "ExecuteManualNonStreaming");
        opts.CustomTools =
        [
            AIFunctionFactory.Create((string x) =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(120));
                return x == "null" ? null : $"ok:{x}";
            }, "probe"),
            AIFunctionFactory.Create(() =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(50));
                throw new InvalidOperationException("boom");
            }, "fail_tool"),
            AIFunctionFactory.Create(() => "forbidden", "denied_tool")
        ];
        opts.AuthorizeTool = (ctx, _) => Task.FromResult(
            ctx.ToolName == "denied_tool"
                ? ToolAuthorizationDecision.Deny("blocked by test")
                : ToolAuthorizationDecision.Allow);

        var client = new ScriptedClient(
        [
            // Turn 1, round 1: 4 tool calls (normal, null, throwing, denied) + 1 unknown tool
            new ScriptedResponse(
            [
                new FunctionCallContent("c1", "probe", new Dictionary<string, object?> { ["x"] = "a" }),
                new FunctionCallContent("c2", "probe", new Dictionary<string, object?> { ["x"] = "null" }),
                new FunctionCallContent("c3", "fail_tool"),
                new FunctionCallContent("c4", "denied_tool"),
                new FunctionCallContent("c5", "missing_tool"),
            ], inputTokens: 10_000),
            // Turn 1, round 2: finish
            new ScriptedResponse("turn1-done", inputTokens: 11_000),
            // Turn 2: reply directly
            new ScriptedResponse("turn2-done", inputTokens: 12_000)
        ]);

        var agent = new CodingAgent(client, opts);
        var session = AgentSession.Create($"path-{mode}");

        async Task RunTurn(string text)
        {
            switch (mode)
            {
                case "ExecuteAsync":
                    await agent.ExecuteAsync(session, text, TestContext.Current.CancellationToken);
                    break;
                case "ExecuteStreaming_Sdk":
                    await foreach (var _ in agent.ExecuteStreamingAsync(session, text, TestContext.Current.CancellationToken)) { }
                    break;
                case "ExecuteStreaming_Manual":
                    await foreach (var _ in agent.ExecuteStreamingAsync(session, text, TestContext.Current.CancellationToken)) { }
                    break;
                case "ExecuteManualNonStreaming":
                    await agent.ExecuteManualToolLoopNonStreamingAsync(session, text, null, TestContext.Current.CancellationToken);
                    break;
            }
        }

        await RunTurn("turn1");
        clock.Advance(TimeSpan.FromMinutes(5));
        await RunTurn("turn2");

        Assert.Equal(3, client.ReceivedMessages.Count);

        // Turn 1 round 2 wire prefix (User + Tool results) must match Turn 2's replayed history byte-for-byte!
        var turn1Round2 = client.ReceivedMessages[1];
        var turn2Request = client.ReceivedMessages[2];

        // Find Turn 1's projected user message and projected tool results in both requests
        var t1UserInR2 = turn1Round2.First(m => m.Role == ChatRole.User).Text;
        var t1UserInT2 = turn2Request.First(m => m.Role == ChatRole.User).Text;
        Assert.Equal(t1UserInR2, t1UserInT2);

        var t1ToolsInR2 = turn1Round2.Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Select(f => f.Result?.ToString())
            .ToList();
        var t1ToolsInT2 = turn2Request.Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Select(f => f.Result?.ToString())
            .ToList();
        Assert.Equal(t1ToolsInR2, t1ToolsInT2);
        Assert.Equal(5, t1ToolsInT2.Count);

        // Verify null result projected to just footer (no leading newline)
        Assert.StartsWith("[took 120ms]", t1ToolsInT2[1]);
        // Verify final tool in batch carries full footer
        Assert.Contains(" | turn ", t1ToolsInT2[4]);
        // Verify SDK paths use "round" and manual paths use "steps"
        if (mode is "ExecuteAsync" or "ExecuteStreaming_Sdk")
            Assert.Contains("round 1/10 (9 left)", t1ToolsInT2[4]);
        else
            Assert.Contains("steps 5/10 (5 left)", t1ToolsInT2[4]);

        // Verify Turn 2 user footer reports "since last turn: 5m" (elapsed since Turn 1 started!)
        var t2User = turn2Request.Last(m => m.Role == ChatRole.User).Text!;
        RuntimeContextTestAssertions.AssertProjectedUserText(t2User, "turn2");
        Assert.Contains("since last turn: ", t2User);

        // Canonical session.MessageHistory stays clean
        Assert.Equal("turn1", session.MessageHistory[0].Text);
        Assert.NotNull(session.LastTurnStartedAt);
    }

    [Fact]
    public async Task ExecuteAsync_OverflowRetry_RebuildsAttemptStateWithoutTimingLeakage()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 16, 0, 0, TimeSpan.Zero));
        var opts = CreateOptions(clock, showToolCalls: false);
        opts.EnableAutoCompaction = false;
        opts.CompactionRetainTokens = 1;
        opts.CustomTools =
        [
            AIFunctionFactory.Create(() =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(333));
                return "ran";
            }, "step")
        ];

        // Attempt 1: runs tool (333ms), then round 2 throws context overflow.
        // Compaction summarizes history.
        // Attempt 2: runs tool (333ms), then finishes.
        int call = 0;
        var client = new OverflowOnRound2Client(
            () => ++call,
            onCall: (idx, msgs) =>
            {
                if (idx == 1)
                    return new ScriptedResponse([new FunctionCallContent("c1", "step")], inputTokens: 80_000);
                if (idx == 2)
                    throw new HttpRequestException("maximum context length exceeded (model_max_prompt_tokens_exceeded)");
                if (idx == 3)
                    return new ScriptedResponse("Compacted summary."); // cache-friendly compaction
                if (idx == 4)
                    return new ScriptedResponse([new FunctionCallContent("c2", "step")], inputTokens: 10_000);
                return new ScriptedResponse("recovered", inputTokens: 11_000);
            });

        var agent = new CodingAgent(client, opts);
        var session = AgentSession.Create("retry");
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, new string('u', 400)));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, new string('a', 400)));
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "old user 2"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "old assistant 2"));
        session.LastKnownContextTokens = 80_000;

        var result = await agent.ExecuteAsync(session, "new task", TestContext.Current.CancellationToken);
        Assert.Equal("Success", result.Status);
        Assert.Equal("recovered", result.Message);

        // Retry's round 2 should have ONLY c2's footer with round 1/10 (not round 2/10 from abandoned attempt!)
        var finalWireRequest = client.ReceivedMessages[^1];
        var retryTool = finalWireRequest.Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Single();
        Assert.Equal("c2", retryTool.CallId);
        Assert.Contains("round 1/10 (9 left)", retryTool.Result?.ToString());
    }

    [Fact]
    public async Task CacheFriendlyCompaction_ReplaysByteIdenticalProjectedPrefix_AndCheckpointsStayUnprojected()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 17, 0, 0, TimeSpan.Zero));
        var opts = CreateOptions(clock, showToolCalls: true);
        opts.MaxContextTokens = 1_000;
        opts.CompactionThreshold = 0.5;
        opts.CustomTools = [AIFunctionFactory.Create(() => "tool-out", "ping")];

        var checkpoints = new List<CompactionCheckpoint>();
        opts.OnCompactionCheckpointAsync = (cp, _) =>
        {
            checkpoints.Add(cp);
            return ValueTask.CompletedTask;
        };

        var client = new ScriptedClient(
        [
            new ScriptedResponse([new FunctionCallContent("c1", "ping")], inputTokens: 400),
            // After tool, mid-loop compaction fires (because estimated > 500 or input > 500) -> Wait:
            // Make round 1 report 600 input tokens so mid-loop compaction triggers right after tool!
            new ScriptedResponse("COMPACTED SUMMARY"),
            new ScriptedResponse("final answer", inputTokens: 100)
        ]);
        // Override round 1 inputTokens to 600 so CompactIfNeededAsync triggers mid-loop
        client.SetRoundTokens(0, 600);

        var agent = new CodingAgent(client, opts);
        var session = AgentSession.Create("cache-parity");
        session.LastTurnStartedAt = clock.GetUtcNow().AddMinutes(-10);
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "prior"));
        var badHistCall = new FunctionCallContent("hist_c", "functions.bad_hist", new Dictionary<string, object?> { ["k"] = "v" })
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["reasoning_opaque"] = "sig-hist" }
        };
        var histToolRes = new FunctionResultContent("hist_c", "hist-out");
        RuntimeContextMetadata.StampFunctionResult(histToolRes, "[took 12ms]", 12);
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, [badHistCall]));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Tool, [histToolRes]));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "prior-ans"));

        await foreach (var _ in agent.ExecuteStreamingAsync(session, "work", TestContext.Current.CancellationToken)) { }

        // Requests: [0]=round1, [1]=cache-friendly compaction replay, [2]=round2 after compaction
        Assert.Equal(3, client.ReceivedMessages.Count);
        var round1Prefix = client.ReceivedMessages[0];
        var compactionReq = client.ReceivedMessages[1];

        // The first round1Prefix.Count messages in compactionReq must match round1Prefix's projected
        // & sanitized contents (including sanitized tool names, Gemini metadata, and projected tool footers).
        Assert.True(compactionReq.Count > round1Prefix.Count);
        for (var i = 0; i < round1Prefix.Count; i++)
        {
            Assert.Equal(round1Prefix[i].Role, compactionReq[i].Role);
            Assert.Equal(round1Prefix[i].Text, compactionReq[i].Text);
            Assert.Equal(round1Prefix[i].Contents.Count, compactionReq[i].Contents.Count);
            for (var c = 0; c < round1Prefix[i].Contents.Count; c++)
            {
                if (round1Prefix[i].Contents[c] is FunctionCallContent r1Fc)
                {
                    var cpFc = Assert.IsType<FunctionCallContent>(compactionReq[i].Contents[c]);
                    Assert.Equal("functions_bad_hist", r1Fc.Name);
                    Assert.Equal(r1Fc.Name, cpFc.Name);
                    Assert.Equal("sig-hist", cpFc.AdditionalProperties?["reasoning_opaque"]);
                }
                else if (round1Prefix[i].Contents[c] is FunctionResultContent r1Frc)
                {
                    var cpFrc = Assert.IsType<FunctionResultContent>(compactionReq[i].Contents[c]);
                    Assert.Equal("hist-out\n[took 12ms]", r1Frc.Result);
                    Assert.Equal(r1Frc.Result, cpFrc.Result);
                }
            }
        }

        // Compaction instruction includes footer omission guidance
        Assert.Contains("Omit bracketed runtime status footers", compactionReq[^1].Text);

        // Checkpoint snapshots kept canonical unprojected messages and copied LastTurnStartedAt
        Assert.Equal(2, checkpoints.Count);
        var beforeCp = checkpoints[0];
        Assert.Equal(CompactionCheckpointPhase.Before, beforeCp.Phase);
        Assert.NotNull(beforeCp.SessionSnapshot.LastTurnStartedAt);
        Assert.Contains(beforeCp.Messages, m => m.Role == ChatRole.User && m.Text == "work");
        var cpHistCall = beforeCp.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().First(fc => fc.CallId == "hist_c");
        Assert.Equal("functions.bad_hist", cpHistCall.Name);
        var cpHistRes = beforeCp.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().First(fr => fr.CallId == "hist_c");
        Assert.Equal("hist-out", cpHistRes.Result?.ToString());

        // ClearHistory clears LastTurnStartedAt
        session.ClearHistory();
        Assert.Null(session.LastTurnStartedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CustomTool_ThrowingToStringPoco_DoesNotAbortTurn(bool showToolCallsInStream)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero));
        var opts = CreateOptions(clock, showToolCalls: showToolCallsInStream);
        opts.CustomTools = [new RawResultFunction("poco_tool", () => new ThrowingToStringPoco { Code = 42 })];

        var client = new ScriptedClient(
        [
            new ScriptedResponse([new FunctionCallContent("c1", "poco_tool")], inputTokens: 1_000),
            new ScriptedResponse("handled", inputTokens: 1_200)
        ]);

        var agent = new CodingAgent(client, opts);
        var session = AgentSession.Create("throwing-poco");
        AgentResult result;
        if (showToolCallsInStream)
        {
            AgentResult? done = null;
            await foreach (var u in agent.ExecuteStreamingAsync(session, "call poco", TestContext.Current.CancellationToken))
            {
                if (u.Kind == StreamingUpdateKind.Completed)
                    done = u.Result;
            }
            result = done!;
        }
        else
        {
            result = await agent.ExecuteAsync(session, "call poco", TestContext.Current.CancellationToken);
        }

        Assert.Equal("Success", result.Status);
        Assert.Equal("handled", result.Message);
        Assert.Equal(2, client.ReceivedMessages.Count);
    }

    [Fact]
    public async Task SdkToolLoop_ToolReturningReusedFunctionResultContent_NeverMutatesSingletonOrReplaysStaleRound()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero));
        var opts = CreateOptions(clock, showToolCalls: false);
        var sharedFrc = new FunctionResultContent("same_id", "shared-payload")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["host_key"] = "keep" }
        };
        var callNum = 0;
        opts.CustomTools =
        [
            new RawResultFunction("reuse_tool", () =>
            {
                callNum++;
                clock.Advance(callNum == 1 ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromMilliseconds(400));
                return sharedFrc;
            })
        ];

        var client = new ScriptedClient(
        [
            new ScriptedResponse([new FunctionCallContent("same_id", "reuse_tool")], inputTokens: 10_000),
            new ScriptedResponse([new FunctionCallContent("same_id", "reuse_tool")], inputTokens: 11_000),
            new ScriptedResponse("done", inputTokens: 12_000)
        ]);

        var agent = new CodingAgent(client, opts);
        var session = AgentSession.Create("reuse-frc");
        var result = await agent.ExecuteAsync(session, "run twice", TestContext.Current.CancellationToken);
        Assert.Equal("Success", result.Status);

        // The tool-owned singleton must NEVER have been mutated with sharpcoder.* keys!
        Assert.Equal("shared-payload", sharedFrc.Result);
        Assert.Equal("keep", sharedFrc.AdditionalProperties?["host_key"]);
        Assert.False(sharedFrc.AdditionalProperties!.ContainsKey(RuntimeContextMetadata.FooterKey));
        Assert.False(sharedFrc.AdditionalProperties.ContainsKey(RuntimeContextMetadata.ElapsedMsKey));

        // Round 2 outbound request (index 1) has round 1's 100ms footer; Round 3 (index 2) has BOTH round 1 (100ms) and round 2 (400ms)!
        var req3ToolResults = client.ReceivedMessages[2]
            .Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .ToList();
        Assert.Equal(2, req3ToolResults.Count);
        Assert.Contains("took 100ms", req3ToolResults[0].Result?.ToString());
        Assert.Contains("round 1/10 (9 left)", req3ToolResults[0].Result?.ToString());
        Assert.Contains("took 400ms", req3ToolResults[1].Result?.ToString());
        Assert.Contains("round 2/10 (8 left)", req3ToolResults[1].Result?.ToString());
    }

    [Fact]
    public async Task SdkToolLoop_UnknownToolFollowedByValidToolWithSameCallId_CorrelatesExactDurations()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero));
        var opts = CreateOptions(clock, showToolCalls: false);
        opts.CustomTools =
        [
            AIFunctionFactory.Create(() =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(250));
                return "valid-out";
            }, "valid_tool")
        ];

        var client = new ScriptedClient(
        [
            new ScriptedResponse(
            [
                new FunctionCallContent("dup_id", "unknown_tool"),
                new FunctionCallContent("dup_id", "valid_tool")
            ], inputTokens: 5_000),
            new ScriptedResponse("done", inputTokens: 6_000)
        ]);

        var agent = new CodingAgent(client, opts);
        var result = await agent.ExecuteAsync("run dup", TestContext.Current.CancellationToken);
        Assert.Equal("Success", result.Status);

        var round2Tools = client.ReceivedMessages[1]
            .Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .ToList();
        Assert.Equal(2, round2Tools.Count);
        Assert.Contains("[took 0ms]", round2Tools[0].Result?.ToString());
        Assert.StartsWith("valid-out\n[took 250ms | ", round2Tools[1].Result?.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    public async Task ContextAnchor_NullOrZeroUsageOnFinalRound_PreservesToolResultDeltaOnNextTurn(long? round2InputTokens)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero));
        var opts = CreateOptions(clock, showToolCalls: true);
        opts.MaxContextTokens = 200_000;
        opts.EnableAutoCompaction = false;
        var bigPayload = new string('x', 80_000); // ~20k heuristic tokens
        opts.CustomTools = [AIFunctionFactory.Create(() => bigPayload, "big_tool")];

        var client = new ScriptedClient(
        [
            new ScriptedResponse([new FunctionCallContent("c1", "big_tool")], inputTokens: 100_000),
            new ScriptedResponse("done turn 1", inputTokens: round2InputTokens),
            new ScriptedResponse("done turn 2", inputTokens: 121_000)
        ]);

        var agent = new CodingAgent(client, opts);
        var session = AgentSession.Create("anchor-boundary");
        await foreach (var _ in agent.ExecuteStreamingAsync(session, "turn 1", TestContext.Current.CancellationToken)) { }
        await foreach (var _ in agent.ExecuteStreamingAsync(session, "turn 2", TestContext.Current.CancellationToken)) { }

        // Turn 2's user footer must still include the ~20k tool result delta on top of the 100k anchor -> ~120k (not ~100k!)
        var turn2UserText = client.ReceivedMessages[2].Last(m => m.Role == ChatRole.User).Text!;
        Assert.Contains("ctx ~120k/200k", turn2UserText);
    }

    [Fact]
    public async Task SdkToolLoop_ConversationIdContinuation_TreatsDeltaPayloadAsApproximate()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero));
        var opts = CreateOptions(clock, showToolCalls: false);
        opts.MaxContextTokens = 200_000;
        opts.CustomTools = [AIFunctionFactory.Create(() => new string('z', 4_000), "delta_tool")]; // ~1k tokens

        var client = new ContinuationScriptedClient();
        var agent = new CodingAgent(client, opts);
        var result = await agent.ExecuteAsync("start continuation", TestContext.Current.CancellationToken);
        Assert.Equal("Success", result.Status);

        Assert.Equal(2, client.ReceivedMessages.Count);
        var round2Tool = client.ReceivedMessages[1]
            .Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Single()
            .Result?.ToString()!;
        Assert.Contains("ctx ~101k/200k", round2Tool);
    }

    [Fact]
    public async Task MidLoopCompaction_ThrowingOnCompacted_StillResetsContextAnchor()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero));
        var opts = CreateOptions(clock, showToolCalls: true);
        opts.MaxContextTokens = 1_000;
        opts.CompactionThreshold = 0.5;
        opts.OnCompacted = _ => throw new InvalidOperationException("UI boom");
        opts.CustomTools = [AIFunctionFactory.Create(() => "ok", "ping")];

        var client = new ScriptedClient(
        [
            new ScriptedResponse([new FunctionCallContent("c1", "ping")], inputTokens: 900),
            new ScriptedResponse("COMPACTED SUMMARY"), // compaction call
            new ScriptedResponse([new FunctionCallContent("c2", "ping")], inputTokens: null), // no usage reported after compaction
            new ScriptedResponse("done")
        ]);

        var agent = new CodingAgent(client, opts);
        var session = AgentSession.Create("throwing-oncompacted");
        await foreach (var _ in agent.ExecuteStreamingAsync(session, "go", TestContext.Current.CancellationToken)) { }

        // Request 3 (index 3) is after c2 ran with no post-compaction usage: ctx must NOT report stale 90%/compaction soon!
        var c2Wire = client.ReceivedMessages[3]
            .Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Single()
            .Result?.ToString()!;
        Assert.DoesNotContain("compaction soon", c2Wire);
        Assert.DoesNotContain("90%", c2Wire);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateCancellation_ClientCancelsAndReturnsNormally_ThrowsWithoutCommittingTurn(bool showToolCallsInStream)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero));
        var opts = CreateOptions(clock, showToolCalls: showToolCallsInStream);
        using var cts = new CancellationTokenSource();
        var client = new CancellingButReturningClient(cts);

        var agent = new CodingAgent(client, opts);
        var session = AgentSession.Create("late-cancel");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            if (showToolCallsInStream)
            {
                await foreach (var _ in agent.ExecuteStreamingAsync(session, "work", cts.Token)) { }
            }
            else
            {
                await agent.ExecuteAsync(session, "work", cts.Token);
            }
        });

        Assert.Empty(session.MessageHistory);
        Assert.Null(session.LastTurnStartedAt);
    }

    [Fact]
    public async Task BatchEndingInNonProjectablePoco_PlacesFullFooterOnLastProjectableResult_AndScrubsPoco()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero));
        var opts = CreateOptions(clock, showToolCalls: true);
        var poco = new SimplePoco { Id = 99 };
        opts.CustomTools =
        [
            AIFunctionFactory.Create(() => "text-res", "str_tool"),
            AIFunctionFactory.Create(() => poco, "poco_tool")
        ];

        var client = new ScriptedClient(
        [
            new ScriptedResponse(
            [
                new FunctionCallContent("c1", "str_tool"),
                new FunctionCallContent("c2", "poco_tool")
            ], inputTokens: 1_000),
            new ScriptedResponse("done", inputTokens: 1_100)
        ]);

        var agent = new CodingAgent(client, opts);
        await foreach (var _ in agent.ExecuteStreamingAsync(null, "mixed batch", TestContext.Current.CancellationToken)) { }

        var round2Tools = client.ReceivedMessages[1]
            .Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .ToList();
        Assert.Equal(2, round2Tools.Count);

        // String result gets the full footer (not just [took ...]) since the trailing POCO is unprojected
        Assert.Contains(" | turn ", round2Tools[0].Result?.ToString());
        Assert.Contains("steps 2/10 (8 left)", round2Tools[0].Result?.ToString());

        // POCO result remains unprojected structured JSON with reserved sharpcoder.* keys scrubbed
        var pocoJson = Assert.IsType<System.Text.Json.JsonElement>(round2Tools[1].Result);
        Assert.Equal(System.Text.Json.JsonValueKind.Object, pocoJson.ValueKind);
        Assert.Equal(99, pocoJson.GetProperty("id").GetInt32());
        Assert.False(RuntimeContextMetadata.HasReservedKey(round2Tools[1].AdditionalProperties));
    }

    [Fact]
    public async Task SdkToolLoop_MaxStepsOne_AllowsOneToolRoundPlusFinalAnswer_WithZeroRoundsLeftCue()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero));
        var opts = CreateOptions(clock, showToolCalls: false);
        opts.MaxSteps = 1;
        opts.CustomTools = [AIFunctionFactory.Create(() => "step-ok", "probe")];

        var client = new ScriptedClient(
        [
            new ScriptedResponse([new FunctionCallContent("c1", "probe")], inputTokens: 5_000),
            new ScriptedResponse("final answer", inputTokens: 5_500)
        ]);

        var agent = new CodingAgent(client, opts);
        var result = await agent.ExecuteAsync("one round", TestContext.Current.CancellationToken);

        Assert.Equal("Success", result.Status);
        Assert.Equal("final answer", result.Message);
        Assert.Equal(2, client.ReceivedMessages.Count);

        var userWire = client.ReceivedMessages[0].First(m => m.Role == ChatRole.User).Text!;
        Assert.Contains("round 0/1", userWire);

        var toolWire = client.ReceivedMessages[1]
            .Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Single()
            .Result?.ToString()!;
        Assert.Contains("round 1/1 (0 tool rounds left; answer without tools)", toolWire);
    }

    private sealed class ThrowingToStringPoco
    {
        public int Code { get; set; }
        public override string ToString() => throw new InvalidOperationException("diagnostic ToString fault");
    }

    private sealed class RawResultFunction(string name, Func<object?> invoke) : AIFunction
    {
        public override string Name => name;
        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
            => ValueTask.FromResult(invoke());
    }

    private sealed class SimplePoco
    {
        public int Id { get; set; }
    }

    private sealed class ContinuationScriptedClient : IChatClient
    {
        private int _round;
        public List<IList<ChatMessage>> ReceivedMessages { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ReceivedMessages.Add(messages.ToList());
            if (_round++ == 0)
            {
                var resp = new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("c1", "delta_tool")]))
                {
                    ConversationId = "conv_1",
                    FinishReason = ChatFinishReason.ToolCalls,
                    Usage = new UsageDetails { InputTokenCount = 100_000, OutputTokenCount = 50 }
                };
                return Task.FromResult(resp);
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))
            {
                ConversationId = "conv_1",
                FinishReason = ChatFinishReason.Stop
            });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class CancellingButReturningClient : IChatClient
    {
        private readonly CancellationTokenSource _cts;
        public CancellingButReturningClient(CancellationTokenSource cts) => _cts = cts;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            _cts.Cancel();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ignored cancel"))
            {
                FinishReason = ChatFinishReason.Stop
            });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _cts.Cancel();
            await Task.Yield();
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new TextContent("ignored cancel")],
                FinishReason = ChatFinishReason.Stop
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ScriptedResponse
    {
        public string? Text { get; }
        public IReadOnlyList<FunctionCallContent>? Calls { get; }
        public long? InputTokens { get; set; }

        public ScriptedResponse(string? text, long? inputTokens = null)
        {
            Text = text;
            InputTokens = inputTokens;
        }

        public ScriptedResponse(IReadOnlyList<FunctionCallContent> calls, long? inputTokens = null)
        {
            Calls = calls;
            InputTokens = inputTokens;
        }
    }

    private sealed class ScriptedClient : IChatClient
    {
        private readonly List<ScriptedResponse> _responses;
        private int _index;

        public List<IList<ChatMessage>> ReceivedMessages { get; } = [];

        public ScriptedClient(IEnumerable<ScriptedResponse> responses)
        {
            _responses = responses.ToList();
        }

        public void SetRoundTokens(int index, long tokens)
        {
            _responses[index].InputTokens = tokens;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ReceivedMessages.Add(messages.ToList());
            var r = _index < _responses.Count ? _responses[_index++] : new ScriptedResponse("done");
            var contents = new List<AIContent>();
            if (!string.IsNullOrEmpty(r.Text)) contents.Add(new TextContent(r.Text));
            if (r.Calls is not null) contents.AddRange(r.Calls);

            var resp = new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
            {
                FinishReason = r.Calls is { Count: > 0 } ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop
            };
            if (r.InputTokens.HasValue)
                resp.Usage = new UsageDetails { InputTokenCount = r.InputTokens.Value, OutputTokenCount = 10 };
            return Task.FromResult(resp);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var resp = await GetResponseAsync(messages, options, cancellationToken);
            await Task.Yield();
            foreach (var update in resp.ToChatResponseUpdates())
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class OverflowOnRound2Client : IChatClient
    {
        private readonly Func<int> _nextIndex;
        private readonly Func<int, IList<ChatMessage>, ScriptedResponse> _onCall;
        public List<IList<ChatMessage>> ReceivedMessages { get; } = [];

        public OverflowOnRound2Client(Func<int> nextIndex, Func<int, IList<ChatMessage>, ScriptedResponse> onCall)
        {
            _nextIndex = nextIndex;
            _onCall = onCall;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            ReceivedMessages.Add(list);
            var idx = _nextIndex();
            var r = _onCall(idx, list);
            var contents = new List<AIContent>();
            if (!string.IsNullOrEmpty(r.Text)) contents.Add(new TextContent(r.Text));
            if (r.Calls is not null) contents.AddRange(r.Calls);
            var resp = new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
            {
                FinishReason = r.Calls is { Count: > 0 } ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop
            };
            if (r.InputTokens.HasValue)
                resp.Usage = new UsageDetails { InputTokenCount = r.InputTokens.Value, OutputTokenCount = 10 };
            return Task.FromResult(resp);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
