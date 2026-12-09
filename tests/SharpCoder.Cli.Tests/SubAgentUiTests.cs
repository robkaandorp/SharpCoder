using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder;
using SharpCoder.Cli.Tests.Component;
using SharpCoder.SubAgents;
using Spectre.Console;
using Spectre.Console.Testing;
using ReasoningEffortLevel = Microsoft.Extensions.AI.ReasoningEffort;

namespace SharpCoder.Cli.Tests;

/// <summary>Phase 4: sub-agent rendering, status bar, notices, auth badge, events, and /subagents.</summary>
public class SubAgentUiTests
{
    private static ToolCallUpdate Detail(
        string name,
        IReadOnlyDictionary<string, object?>? arguments = null,
        string result = "{}") => new()
    {
        Name = name,
        CallId = "call_1",
        Arguments = arguments ?? new Dictionary<string, object?>(),
        Result = result,
        Elapsed = TimeSpan.FromMilliseconds(12),
    };

    private static string Render(string name, IReadOnlyDictionary<string, object?>? args, string result)
    {
        var console = TestConsoleFactory.Create(width: 120);
        var renderer = new StructuredToolCallRenderer(console, ToolDisplayMode.Compact, raw: false);
        renderer.Finished(Detail(name, args, result));
        return console.Output;
    }

    [Fact]
    public void ToolDisplayLabels_AllSubAgentTools_HaveFriendlyLabels()
    {
        Assert.Equal("Sub-Agent Start", ToolDisplayLabels.Plain("start_sub_agent"));
        Assert.Equal("Sub-Agents Await", ToolDisplayLabels.Plain("await_sub_agents"));
        Assert.Equal("Sub-Agent Status", ToolDisplayLabels.Plain("get_sub_agent_status"));
        Assert.Equal("Sub-Agent Models", ToolDisplayLabels.Plain("list_sub_agent_models"));
        Assert.Equal("Sub-Agent Cancel", ToolDisplayLabels.Plain("cancel_sub_agent"));
    }

    [Fact]
    public void Compact_StartSubAgent_ShowsIdModelTaskAndStarted()
    {
        var output = Render(
            "start_sub_agent",
            new Dictionary<string, object?> { ["task"] = "review the parser", ["model"] = "reviewer" },
            """{"id":"sub-1","status":"Running"}""");

        Assert.Contains("Sub-Agent Start", output, StringComparison.Ordinal);
        Assert.Contains("sub-1", output, StringComparison.Ordinal);
        Assert.Contains("review the parser", output, StringComparison.Ordinal);
        Assert.Contains("started", output, StringComparison.Ordinal);
        Assert.Contains("✓", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Compact_StartSubAgent_Error_IsFailure()
    {
        var output = Render(
            "start_sub_agent",
            new Dictionary<string, object?> { ["task"] = "x" },
            """{"error":"Unknown sub-agent model 'nope'."}""");

        Assert.Contains("✗", output, StringComparison.Ordinal);
        Assert.Contains("Unknown sub-agent model", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Compact_AwaitSubAgents_CountsOkFailedAndSumsTokens()
    {
        var output = Render(
            "await_sub_agents",
            new Dictionary<string, object?>(),
            "[" +
                "{\"id\":\"sub-1\",\"status\":\"Completed\",\"input_tokens\":12400,\"output_tokens\":1800}," +
                "{\"id\":\"sub-2\",\"status\":\"Failed\",\"input_tokens\":100,\"output_tokens\":20}," +
                "{\"id\":\"sub-3\",\"status\":\"Completed\",\"input_tokens\":50,\"output_tokens\":10}]" +
                "");

        Assert.Contains("2 ok", output, StringComparison.Ordinal);
        Assert.Contains("1 failed", output, StringComparison.Ordinal);
        Assert.Contains("12.6k in / 1.8k out", output, StringComparison.Ordinal);
        Assert.Contains("✓", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Compact_AwaitSubAgents_AllFailed_ShowsFailureGlyph()
    {
        var output = Render(
            "await_sub_agents",
            new Dictionary<string, object?>(),
            """[{"id":"sub-1","status":"TimedOut"}]""");

        Assert.Contains("✗", output, StringComparison.Ordinal);
        Assert.Contains("0 ok · 1 failed", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Compact_Status_ShowsRunningAndDone()
    {
        var output = Render(
            "get_sub_agent_status",
            new Dictionary<string, object?>(),
            "[" +
                "{\"id\":\"sub-1\",\"status\":\"Running\"}," +
                "{\"id\":\"sub-2\",\"status\":\"Completed\"}]" +
                "");

        Assert.Contains("1 running, 1 done", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Compact_ListModels_ShowsCount_And_DefaultOnly()
    {
        var listed = Render(
            "list_sub_agent_models",
            new Dictionary<string, object?>(),
            """[{"id":"reviewer","description":"review","supports_vision":true},{"id":"fast"}]""");
        Assert.Contains("2 models", listed, StringComparison.Ordinal);

        var empty = Render(
            "list_sub_agent_models",
            new Dictionary<string, object?>(),
            """{"models":[],"message":"No sub-agent models configured; the default model is used."}""");
        Assert.Contains("default only", empty, StringComparison.Ordinal);
    }

    [Fact]
    public void Compact_Cancel_ShowsIdAndStatus()
    {
        var output = Render(
            "cancel_sub_agent",
            new Dictionary<string, object?> { ["id"] = "sub-1" },
            """{"id":"sub-1","status":"Cancelled"}""");

        Assert.Contains("sub-1", output, StringComparison.Ordinal);
        Assert.Contains("cancelled", output, StringComparison.Ordinal);
        Assert.Contains("✓", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Compact_MalformedJson_NeverThrows_AndFallsBack()
    {
        var output = Render(
            "await_sub_agents",
            new Dictionary<string, object?>(),
            "{not json at all");

        Assert.Contains("Sub-Agents Await", output, StringComparison.Ordinal);
        Assert.Contains("✓", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Compact_StartSubject_ControlCharactersAndNewlines_AreFlattened()
    {
        var subject = SubAgentToolDisplay.StartSubject(
            "start_sub_agent",
            new Dictionary<string, object?>
            {
                ["task"] = "line1\nline2\u001b[31m\u0007",
                ["model"] = "fast\tmodel",
            });

        var (plain, _) = subject.Clip(200);
        Assert.DoesNotContain("\n", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("\u0007", plain, StringComparison.Ordinal);
        Assert.Contains("line1 line2", plain, StringComparison.Ordinal);
        Assert.Contains("[31m", plain, StringComparison.Ordinal); // literal text, not a control sequence
        // The ESC character is gone. The remaining printable '[31m' is harmless literal text:
        // PlainAnsi only converts known markup tags, and CompactSubject escaped the brackets.
    }

    [Fact]
    public void Compact_StartResult_MalformedPayload_FallsBackToTaskAndFailure()
    {
        var output = Render(
            "start_sub_agent",
            new Dictionary<string, object?> { ["task"] = "review [red]code[/]" },
            "{not json at all");

        Assert.Contains("unrecognized result", output, StringComparison.Ordinal);
        Assert.Contains("✗", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Compact_StartSubject_PreviewIncludesModelAndTask()
    {
        var console = TestConsoleFactory.Create(width: 120);
        var status = new TurnStatusIndicator(console, () => DateTimeOffset.UtcNow, null, new object());
        var renderer = new StructuredToolCallRenderer(console, ToolDisplayMode.Compact, raw: false, status);
        renderer.Started(Detail(
            "start_sub_agent",
            new Dictionary<string, object?> { ["task"] = "write tests", ["model"] = "fast" },
            "{}"));
        // Without a transient region the status indicator falls back to no output in tests;
        // verify the subject helper directly as well.
        var subject = SubAgentToolDisplay.StartSubject(
            "start_sub_agent",
            new Dictionary<string, object?> { ["task"] = "write tests", ["model"] = "fast" });
        var (plain, _) = subject.Clip(100);
        Assert.Equal("fast: write tests", plain);
    }

    [Fact]
    public void StatusBar_RunningSubAgents_ShownAtWideLevelsAndDroppedAtNarrowLevels()
    {
        var snapshot = new StatusBarSnapshot(
            "model", null, "session", 1_000, 200_000, 0.8,
            SandboxMode.Off, "thinking", TimeSpan.FromSeconds(3), RunningSubAgents: 2);

        var wide = InlineStatusBarFormatter.Format(snapshot, 160, ColorSystem.TrueColor)!;
        Assert.Contains("2 sub-agents", wide, StringComparison.Ordinal);

        var narrow = InlineStatusBarFormatter.Format(snapshot, 58, ColorSystem.TrueColor)!;
        Assert.DoesNotContain("sub-agent", narrow, StringComparison.Ordinal);
        Assert.Contains("thinking", narrow, StringComparison.Ordinal);
    }

    [Fact]
    public void StatusBarCache_CurrentFoldsRunningSubAgentCountWithoutDirtyingBaseline()
    {
        var options = new CliOptions { Model = "copilot/test", ContextTokens = 200_000 };
        var cache = new StatusBarSnapshotCache();
        var running = 1;
        cache.RunningSubAgentsProvider = () => running;

        Assert.Equal(0, cache.Refresh(options, null, null).RunningSubAgents);
        running = 3;
        var current = cache.Current();
        Assert.NotNull(current);
        Assert.Equal(3, current!.RunningSubAgents);
        Assert.False(cache.RefreshIfEligible(true, options, null, null)!.RunningSubAgents > 0);
    }

    [Fact]
    public void ShowResult_SubAgentUsage_PrintsBreakdownLine()
    {
        var console = TestConsoleFactory.Create(width: 100);
        var ui = new ConsoleUi { RenderConsole = console };
        var session = AgentSession.Create("sub-usage");
        var result = new AgentResult
        {
            Status = "Success",
            Message = "done",
            ToolCallCount = 2,
            TokenUsage = new UsageSummary(
            [
                new UsageEntry(UsageSource.Agent, "main", new TokenUsage { InputTokens = 10, OutputTokens = 5, Calls = 1 }),
                new UsageEntry(UsageSource.SubAgent, "child", new TokenUsage { InputTokens = 1_200, OutputTokens = 300, Calls = 2 }),
                new UsageEntry(UsageSource.SubAgentCompaction, "child", new TokenUsage { InputTokens = 50, OutputTokens = 10, Calls = 1 }),
            ]),
        };

        ui.ShowResult(result, session);

        Assert.Contains("sub-agents: in 1,250 / out 310 · 3 call(s) (included in turn total)",
            console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowSubAgentNotice_TerminalStatus_RendersCompactLine_RawSuppresses()
    {
        var console = TestConsoleFactory.Create(width: 100);
        console.Profile.Capabilities.Interactive = true;
        var ui = new ConsoleUi { RenderConsole = console, MarkdownMode = MarkdownMode.Live };
        var info = new SubAgentInfo
        {
            Id = "sub-1",
            Status = SubAgentStatus.Completed,
            Model = "copilot/child",
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-3),
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new TokenUsage { InputTokens = 1_000, OutputTokens = 200, Calls = 1 },
        };

        ui.ShowSubAgentNotice(info);
        Assert.Contains("↳", console.Output, StringComparison.Ordinal);
        Assert.Contains("sub-1 completed", console.Output, StringComparison.Ordinal);
        Assert.Contains("copilot/child", console.Output, StringComparison.Ordinal);

        var rawConsole = TestConsoleFactory.Create(width: 100);
        rawConsole.Profile.Capabilities.Interactive = true;
        var rawUi = new ConsoleUi { RenderConsole = rawConsole, MarkdownMode = MarkdownMode.Raw };
        rawUi.ShowSubAgentNotice(info);
        Assert.Equal(string.Empty, rawConsole.Output);
    }

    [Fact]
    public void ShowSubAgentNotice_RunningStatus_DoesNothing()
    {
        var console = TestConsoleFactory.Create(width: 100);
        var ui = new ConsoleUi { RenderConsole = console, MarkdownMode = MarkdownMode.Live };
        ui.ShowSubAgentNotice(new SubAgentInfo { Id = "sub-1", Status = SubAgentStatus.Running });
        Assert.Equal(string.Empty, console.Output);
    }

    [Fact]
    public void ShowSubAgentNotice_WhileForegroundOwnsInput_QueuesUntilSafeBoundary()
    {
        var console = TestConsoleFactory.Create(width: 100);
        console.Profile.Capabilities.Interactive = true;
        var gate = new InputOwnershipGate();
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            MarkdownMode = MarkdownMode.Live,
            InputOwnership = gate,
        };
        var info = new SubAgentInfo
        {
            Id = "sub-1",
            Status = SubAgentStatus.Completed,
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-1),
            CompletedAt = DateTimeOffset.UtcNow,
        };

        using (gate.EnterForeground(TestContext.Current.CancellationToken))
        {
            ui.ShowSubAgentNotice(info);
            Assert.Equal(string.Empty, console.Output);
        }

        ui.FlushPendingSubAgentNotices();

        Assert.Contains("sub-1 completed", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowSubAgentNotice_AfterReleaseWithoutFlush_DoesNotPaint()
    {
        var console = TestConsoleFactory.Create(width: 100);
        console.Profile.Capabilities.Interactive = true;
        var gate = new InputOwnershipGate();
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            MarkdownMode = MarkdownMode.Live,
            InputOwnership = gate,
        };
        var info = new SubAgentInfo
        {
            Id = "sub-1",
            Status = SubAgentStatus.Completed,
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-1),
            CompletedAt = DateTimeOffset.UtcNow,
        };

        using (gate.EnterForeground(TestContext.Current.CancellationToken))
            ui.ShowSubAgentNotice(info);
        Assert.Equal(string.Empty, console.Output);
    }

    [Fact]
    public async Task AuthBadge_PromptHeader_ContainsSubAgentId()
    {
        var console = TestConsoleFactory.Create(width: 120);
        var prompter = new SpectreToolConfirmationPrompter(console, _ => new ValueTask<char?>('y'));
        var ctx = SubAgentAuthorizationContextFactory.Create("write_file", "sub-7", ("filePath", "a.cs"));

        await prompter.AskAsync(ctx, CancellationToken.None);

        Assert.Contains("[sub-7]", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthBadge_NoSubAgent_OmitsBadge()
    {
        var console = TestConsoleFactory.Create(width: 120);
        var prompter = new SpectreToolConfirmationPrompter(console, _ => new ValueTask<char?>('y'));
        var ctx = AuthorizationContextFactory.Create("write_file", ("filePath", "a.cs"));

        await prompter.AskAsync(ctx, CancellationToken.None);

        Assert.DoesNotContain("[sub-", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecordSubAgentEventAsync_WritesStartAndCompletionRows()
    {
        using var root = new SessionTestRoot();
        var options = root.Options(noEnvContext: true, noWebTools: true);
        using var sessions = new SessionManager(root.Home(), options, "test-version");
        var active = await sessions.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        await sessions.RecordSubAgentEventAsync(new SubAgentInfo
        {
            Id = "sub-1",
            Task = "review the parser",
            Status = SubAgentStatus.Running,
            Model = "copilot/child",
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-1),
        }, TestContext.Current.CancellationToken);
        await sessions.RecordSubAgentEventAsync(new SubAgentInfo
        {
            Id = "sub-1",
            Task = "review the parser",
            Status = SubAgentStatus.Completed,
            Model = "copilot/child",
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-2),
            CompletedAt = DateTimeOffset.UtcNow,
            InputTokens = 1_000,
            OutputTokens = 200,
        }, TestContext.Current.CancellationToken);

        var events = File.ReadAllLines(Path.Combine(active.Info.Directory!, "events.jsonl"))
            .Select(line => JsonSerializer.Deserialize<SessionEventRecord>(line, SessionJson.Options)!)
            .Where(e => e.Kind.StartsWith("sub_agent_", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, events.Count);
        Assert.Equal("sub_agent_started", events[0].Kind);
        Assert.Equal("sub_agent_completed", events[1].Kind);
        Assert.Equal("sub-1", events[0].Name);
        Assert.Contains("review the parser", events[0].UserInput, StringComparison.Ordinal);
        Assert.Contains("completed", events[1].Detail, StringComparison.Ordinal);
        Assert.Contains("in=1000/out=200", events[1].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubAgentCommand_Status_ShowsConfiguredModelsAndRuns()
    {
        var console = TestConsoleFactory.Create(width: 160);
        var ui = new ConsoleUi { RenderConsole = console };
        var config = new ResolvedSubAgentsConfig(
            Enabled: true,
            MaxConcurrent: 2,
            DefaultTimeout: TimeSpan.FromSeconds(30),
            MaxTimeout: TimeSpan.FromSeconds(60),
            MaxSteps: 9,
            Models:
            [
                new ResolvedSubAgentModel("reviewer", "copilot/claude-sonnet-4.6", "Thorough review",
                    ReasoningEffortLevel.High, 30, 200_000, 16_000, true, true),
            ]);
        var tracker = new SubAgentTracker();
        tracker.SetModelHealth([new SubAgentModelHealthInfo("reviewer", SubAgentModelHealth.Ok, null)]);
        tracker.OnSubAgentChanged(new SubAgentInfo
        {
            Id = "sub-1",
            Task = "review the parser",
            Status = SubAgentStatus.Running,
            Model = "copilot/claude-sonnet-4.6",
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-2),
        });
        var handler = new SubAgentCommandHandler(ui, () => config, () => tracker, () => null);

        await handler.HandleAsync(null, TestContext.Current.CancellationToken);

        Assert.Contains("enabled", console.Output, StringComparison.Ordinal);
        Assert.Contains("reviewer", console.Output, StringComparison.Ordinal);
        Assert.Contains("claude-sonnet-4.6", console.Output, StringComparison.Ordinal);
        Assert.Contains("high", console.Output, StringComparison.Ordinal);
        Assert.Contains("ok", console.Output, StringComparison.Ordinal);
        Assert.Contains("sub-1", console.Output, StringComparison.Ordinal);
        Assert.Contains("review the parser", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubAgentCommand_InvalidArgs_ShowsUsage()
    {
        var console = TestConsoleFactory.Create(width: 120);
        var ui = new ConsoleUi { RenderConsole = console };
        var handler = new SubAgentCommandHandler(
            ui,
            () => new ResolvedSubAgentsConfig(false, 4, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30), 25, []),
            () => new SubAgentTracker(),
            () => null);

        await handler.HandleAsync("wat", TestContext.Current.CancellationToken);
        Assert.Contains("usage: /subagents", console.Output, StringComparison.Ordinal);

        await handler.HandleAsync("cancel", TestContext.Current.CancellationToken);
        Assert.Contains("usage: /subagents cancel", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubAgentCommand_Cancel_NoManager_ReportsUnavailable()
    {
        var console = TestConsoleFactory.Create(width: 120);
        var ui = new ConsoleUi { RenderConsole = console };
        var handler = new SubAgentCommandHandler(
            ui,
            () => new ResolvedSubAgentsConfig(true, 4, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30), 25, []),
            () => new SubAgentTracker(),
            () => null);

        await handler.HandleAsync("cancel sub-1", TestContext.Current.CancellationToken);
        Assert.Contains("not available", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Configuration_And_Help_IncludeSubAgents()
    {
        var console = TestConsoleFactory.Create(width: 120);
        var ui = new ConsoleUi { RenderConsole = console };
        ui.Configuration(
            model: "test",
            workDirectory: "/work",
            maxSteps: 10,
            enableBash: false,
            readOnly: false,
            noEnvContext: false,
            confirmTools: ToolConfirmationMode.Never,
            reasoning: null,
            contextTokens: 200_000,
            shell: SharpCoder.ShellPreference.Auto,
            subAgents: "[green]enabled[/] [dim](2 models, max 4 concurrent)[/]");
        Assert.Contains("Sub-agents", console.Output, StringComparison.Ordinal);
        Assert.Contains("2 models, max 4 concurrent", console.Output, StringComparison.Ordinal);

        var helpConsole = TestConsoleFactory.Create(width: 120);
        new ConsoleUi { RenderConsole = helpConsole }.ShowReplHelp();
        var helpOutput = helpConsole.Output;
        Assert.Contains("/subagents", helpOutput, StringComparison.Ordinal);
        Assert.Contains("/subagents cancel", helpOutput, StringComparison.Ordinal);
    }
}

internal static class SubAgentAuthorizationContextFactory
{
    public static ToolAuthorizationContext Create(
        string toolName,
        string subAgentId,
        params (string Name, object? Value)[] args)
    {
        var ctor = typeof(ToolAuthorizationContext).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            new[]
            {
                typeof(string), typeof(string), typeof(IReadOnlyDictionary<string, object?>), typeof(string),
            },
            modifiers: null)!;
        var dictionary = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in args)
            dictionary[name] = value;
        return (ToolAuthorizationContext)ctor.Invoke(new object?[]
        {
            toolName, "test-correlation", dictionary, subAgentId,
        });
    }
}
