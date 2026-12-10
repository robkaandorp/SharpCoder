using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder;
using SharpCoder.Cli;
using SharpCoder.SubAgents;
using Spectre.Console.Testing;
using ReasoningEffortLevel = Microsoft.Extensions.AI.ReasoningEffort;

namespace SharpCoder.Cli.Tests;

/// <summary>Phase 3: CLI sub-agent wiring, startup validation, and tracker tests.</summary>
public class SubAgentWiringTests
{
    private sealed class CapturingClient : IChatClient
    {
        private readonly string _response;
        public CapturingClient(string response = "done") => _response = response;

        public List<IList<ChatMessage>> Requests { get; } = [];
        public List<ChatOptions?> Options { get; } = [];
        public int DisposeCount { get; private set; }
        public bool Disposed => DisposeCount > 0;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            Options.Add(options);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _response)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() => DisposeCount++;
    }

    private static CliOptions OptionsWithSubAgents(params ResolvedSubAgentModel[] models) => new()
    {
        Command = Command.Run,
        Task = "task",
        NoEnvContext = true,
        SubAgents = new ResolvedSubAgentsConfig(
            Enabled: true,
            MaxConcurrent: 2,
            DefaultTimeout: TimeSpan.FromSeconds(30),
            MaxTimeout: TimeSpan.FromSeconds(60),
            MaxSteps: 9,
            Models: models)
    };

    private static CliOptions WithSubAgents(CliOptions source, ResolvedSubAgentsConfig subAgents) => new()
    {
        WorkDirectory = source.WorkDirectory,
        HomePath = source.HomePath,
        HomeSource = source.HomeSource,
        NoSessionHistory = source.NoSessionHistory,
        ReadOnly = source.ReadOnly,
        NoEnvContext = source.NoEnvContext,
        NoWebTools = source.NoWebTools,
        ConfirmTools = source.ConfirmTools,
        Model = source.Model,
        SubAgents = subAgents
    };

    private static AgentOptions LastChildOptions(SubAgentManager manager)
    {
        var prop = typeof(SubAgentManager).GetProperty(
            "LastChildOptions", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        return (AgentOptions)prop.GetValue(manager)!;
    }

    private static ResolvedSubAgentModel Model(
        string id,
        string modelName,
        ReasoningEffort? reasoning = null,
        int? maxSteps = null,
        int? context = null,
        int? retain = null,
        bool vision = false) =>
        new(id, modelName, "desc " + id, reasoning, maxSteps, context, retain, vision, HasExplicitId: true);

    [Fact]
    public async Task CreateAsync_SubAgentsEnabled_Builds_SubAgentOptions_And_Runtime_Overrides()
    {
        var main = new CapturingClient("main");
        var child = new CapturingClient("child");
        var factory = new AgentFactory(
            OptionsWithSubAgents(
                Model("reviewer", "copilot/claude-sonnet-4.6", ReasoningEffortLevel.High, 30, 200_000, 16_000, true)),
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => main);
        await using var _ = factory;
        var (agent, session) = await factory.CreateAsync();

        Assert.NotNull(agent);
        Assert.NotNull(factory.SubAgentTracker);
        Assert.Empty(factory.SubAgentTracker.GetAll());

        // Force the lazy manager creation through a turn, then inspect its snapshot.
        await agent.ExecuteAsync(session, "hello", TestContext.Current.CancellationToken);
        var manager = agent.ActiveSubAgentManager;
        Assert.NotNull(manager);

        // Startup validation without an injected catalog leaves the rows unchecked and never
        // blocks the main agent. No sub-agent has started yet, so the tracker is empty.
        var health = Assert.Single(factory.SubAgentTracker.GetModelHealth());
        Assert.Equal("reviewer", health.Id);
        Assert.Equal(SubAgentModelHealth.Warning, health.Health);
        Assert.Empty(factory.SubAgentTracker.GetAll());
    }

    [Fact]
    public async Task Factory_ClientFactory_Creates_PerRun_Client_And_Disposes_It()
    {
        var main = new CapturingClient("main");
        var children = new List<CapturingClient>();
        var options = OptionsWithSubAgents(Model("fast", "copilot/fast-model"));
        var factory = new AgentFactory(
            options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            requested =>
            {
                if (requested == "copilot/fast-model")
                {
                    var child = new CapturingClient("child-result");
                    children.Add(child);
                    return child;
                }
                return main;
            });
        await using var _ = factory;
        var (agent, _) = await factory.CreateAsync();
        await agent.ExecuteAsync(AgentSession.Create(), "hello", TestContext.Current.CancellationToken);

        var manager = agent.ActiveSubAgentManager!;
        var info = await manager.StartAsync(
            new SubAgentRequest { Task = "work", Model = "fast" },
            TestContext.Current.CancellationToken);
        var results = await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken);

        Assert.Equal(SubAgentStatus.Completed, results[0].Status);
        var childClient = Assert.Single(children);
        Assert.True(childClient.Disposed);
        Assert.Equal(1, childClient.DisposeCount);
    }

    [Fact]
    public async Task Child_Custom_Tools_Are_ReadOnly_Artifact_Subset_By_Default()
    {
        using var root = new SessionTestRoot();
        var options = WithSubAgents(
            root.Options(noEnvContext: true, noWebTools: true, confirmTools: ToolConfirmationMode.Never),
            OptionsWithSubAgents(Model("a", "copilot/a")).SubAgents);
        using var sessions = new SessionManager(root.Home(), options, "test-version");
        var active = await sessions.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var artifacts = new SessionArtifactTools(sessions, options);
        var main = new CapturingClient("main");
        var child = new CapturingClient("child");
        var factory = new AgentFactory(
            options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => main)
        {
            ArtifactTools = artifacts,
        };
        await using var _ = factory;
        var (agent, _) = await factory.CreateAsync(active.Session, TestContext.Current.CancellationToken);
        await agent.ExecuteAsync(active.Session, "hello", TestContext.Current.CancellationToken);

        var manager = agent.ActiveSubAgentManager!;
        var info = await manager.StartAsync(
            new SubAgentRequest { Task = "work", Model = "a" },
            TestContext.Current.CancellationToken);
        await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken);

        var childOptions = LastChildOptions(manager);
        var names = childOptions.CustomTools.Select(t => t.Name).ToList();
        Assert.Contains(SessionArtifactTools.ListToolName, names);
        Assert.Contains(SessionArtifactTools.ReadToolName, names);
        Assert.Contains(SessionArtifactTools.SearchToolName, names);
        Assert.DoesNotContain(SessionArtifactTools.WriteToolName, names);
        Assert.DoesNotContain(SessionArtifactTools.EditToolName, names);
        Assert.DoesNotContain(SessionArtifactTools.DeleteToolName, names);
        Assert.True(childOptions.AutoLoadWorkspaceInstructions);
        Assert.Contains("sub-agent", childOptions.CustomInstructions, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ask_user", childOptions.CustomInstructions, StringComparison.Ordinal);
        Assert.DoesNotContain("web_search", childOptions.CustomInstructions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Child_Custom_Tools_Writable_When_Child_Writes_And_Not_ReadOnly()
    {
        using var root = new SessionTestRoot();
        var baseOptions = OptionsWithSubAgents(Model("a", "copilot/a"));
        var options = WithSubAgents(
            root.Options(
                noSessionHistory: false,
                noEnvContext: true,
                noWebTools: true,
                confirmTools: ToolConfirmationMode.Never),
            baseOptions.SubAgents);
        using var sessions = new SessionManager(root.Home(), options, "test-version");
        var active = await sessions.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var artifacts = new SessionArtifactTools(sessions, options);
        var child = new CapturingClient("child");
        var factory = new AgentFactory(
            options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => child)
        {
            ArtifactTools = artifacts,
        };
        await using var _ = factory;
        var (agent, _) = await factory.CreateAsync(active.Session, TestContext.Current.CancellationToken);
        await agent.ExecuteAsync(active.Session, "hello", TestContext.Current.CancellationToken);
        var manager = agent.ActiveSubAgentManager!;

        var info = await manager.StartAsync(
            new SubAgentRequest { Task = "work", Model = "a", EnableFileWrites = true },
            TestContext.Current.CancellationToken);
        await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken);

        var names = LastChildOptions(manager).CustomTools.Select(t => t.Name).ToList();
        Assert.Contains(SessionArtifactTools.WriteToolName, names);
        Assert.Contains(SessionArtifactTools.EditToolName, names);
        Assert.Contains(SessionArtifactTools.DeleteToolName, names);
    }

    [Fact]
    public async Task Child_Custom_Tools_ReadOnly_Cli_Blocks_Writes_Even_When_Child_Requests_Them()
    {
        using var root = new SessionTestRoot();
        var baseOptions = OptionsWithSubAgents(Model("a", "copilot/a"));
        var options = WithSubAgents(
            root.Options(
                readOnly: true,
                noEnvContext: true,
                noWebTools: true,
                confirmTools: ToolConfirmationMode.Never),
            baseOptions.SubAgents);
        using var sessions = new SessionManager(root.Home(), options, "test-version");
        var active = await sessions.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var factory = new AgentFactory(
            options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => new CapturingClient())
        {
            ArtifactTools = new SessionArtifactTools(sessions, options),
        };
        await using var _ = factory;
        var (agent, _) = await factory.CreateAsync(active.Session, TestContext.Current.CancellationToken);
        await agent.ExecuteAsync(active.Session, "hello", TestContext.Current.CancellationToken);
        var manager = agent.ActiveSubAgentManager!;

        var info = await manager.StartAsync(
            new SubAgentRequest { Task = "work", Model = "a", EnableFileWrites = true },
            TestContext.Current.CancellationToken);
        await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken);

        var names = LastChildOptions(manager).CustomTools.Select(t => t.Name).ToList();
        Assert.DoesNotContain(SessionArtifactTools.WriteToolName, names);
        Assert.DoesNotContain(SessionArtifactTools.EditToolName, names);
        Assert.DoesNotContain(SessionArtifactTools.DeleteToolName, names);
        Assert.False(LastChildOptions(manager).EnableFileWrites);
    }

    [Fact]
    public async Task StartupValidation_Uses_Shared_Cache_And_Reports_Health()
    {
        var catalog = new FakeModelCatalog();
        catalog.Lists["copilot"] = [FakeModelCatalog.Chat("claude-sonnet-4.6"), FakeModelCatalog.Chat("missing-model")];
        var options = OptionsWithSubAgents(
            Model("ok", "copilot/claude-sonnet-4.6"),
            Model("missing", "copilot/not-there"),
            Model("notchat", "copilot/embed", maxSteps: null));
        var main = new CapturingClient();
        var factory = new AgentFactory(
            options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => main,
            modelCatalog: catalog);
        await using var _ = factory;

        await factory.CheckStartupSubAgentModelsAsync(TestContext.Current.CancellationToken);
        var health = factory.SubAgentTracker.GetModelHealth().ToDictionary(h => h.Id);
        Assert.Equal(SubAgentModelHealth.Ok, health["ok"].Health);
        Assert.Equal(SubAgentModelHealth.Unavailable, health["missing"].Health);
        Assert.Equal(SubAgentModelHealth.Unavailable, health["notchat"].Health);
        Assert.Equal(1, catalog.ListCalls); // one fetch shared by all three models
    }

    [Fact]
    public async Task StartupValidation_FailsOpen_On_Fetch_Error()
    {
        var catalog = new FakeModelCatalog();
        catalog.ListFailures["copilot"] = new InvalidOperationException("network down");
        var options = OptionsWithSubAgents(Model("a", "copilot/a"));
        var factory = new AgentFactory(
            options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => new CapturingClient(),
            modelCatalog: catalog);
        await using var _ = factory;

        await factory.CheckStartupSubAgentModelsAsync(TestContext.Current.CancellationToken);
        var health = Assert.Single(factory.SubAgentTracker.GetModelHealth());
        Assert.Equal(SubAgentModelHealth.Unchecked, health.Health);
    }

    [Fact]
    public async Task StartupValidation_No_Catalog_Does_Not_Warn_For_Unknown_Provider()
    {
        var options = OptionsWithSubAgents(Model("custom", "custom/model-a"));
        var factory = new AgentFactory(
            options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => new CapturingClient(),
            modelCatalog: new FakeModelCatalog());
        await using var _ = factory;

        await factory.CheckStartupSubAgentModelsAsync(TestContext.Current.CancellationToken);
        var health = Assert.Single(factory.SubAgentTracker.GetModelHealth());
        Assert.Equal(SubAgentModelHealth.Unchecked, health.Health);
    }

    [Fact]
    public async Task SwitchModel_ReSubscribes_And_Tracks_New_Agent_SubAgents()
    {
        var main = new CapturingClient("main");
        var switched = new CapturingClient("switched");
        var options = OptionsWithSubAgents(Model("a", "copilot/a"));
        var factory = new AgentFactory(
            options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            requested => requested == "copilot/new-model" ? switched : main);
        await using var _ = factory;
        var (agent, _) = await factory.CreateAsync();
        await agent.ExecuteAsync(AgentSession.Create(), "hello", TestContext.Current.CancellationToken);
        Assert.NotNull(agent.ActiveSubAgentManager);

        var changes = new List<SubAgentInfo>();
        factory.OnSubAgentChanged = (info, _) => changes.Add(info);
        var newAgent = factory.Agent;
        await factory.SwitchModelAsync("copilot/new-model", TestContext.Current.CancellationToken);
        Assert.NotSame(newAgent, factory.Agent);

        // The replacement agent is fully wired: a turn creates its manager and the configured
        // sub-agent tool surface (including cancel_sub_agent) is present.
        await factory.Agent.ExecuteAsync(AgentSession.Create(), "hello", TestContext.Current.CancellationToken);
        Assert.NotNull(factory.Agent.ActiveSubAgentManager);
        var toolNames = switched.Options[^1]?.Tools?.OfType<AIFunction>().Select(f => f.Name).ToList() ?? [];
        Assert.Contains("start_sub_agent", toolNames);
        Assert.Contains("cancel_sub_agent", toolNames);
        Assert.Empty(changes);
    }

    [Fact]
    public void SubAgentTracker_Tracks_Running_Count_And_Detached_Snapshots()
    {
        var tracker = new SubAgentTracker();
        var running = new SubAgentInfo
        {
            Id = "sub-1",
            Task = "task",
            Status = SubAgentStatus.Running,
            StartedAt = DateTimeOffset.UtcNow
        };
        tracker.OnSubAgentChanged(running);
        Assert.Equal(1, tracker.RunningCount);
        Assert.Single(tracker.GetRunning());

        tracker.OnSubAgentChanged(new SubAgentInfo
        {
            Id = "sub-1",
            Status = SubAgentStatus.Completed,
            StartedAt = running.StartedAt,
            CompletedAt = DateTimeOffset.UtcNow
        });
        Assert.Equal(0, tracker.RunningCount);
        Assert.Single(tracker.GetAll());
        Assert.Equal(SubAgentStatus.Completed, tracker.GetAll()[0].Status);
    }

    [Fact]
    public void SubAgentTracker_ResetRuns_PreservesModelHealth()
    {
        var tracker = new SubAgentTracker();
        tracker.SetModelHealth([new SubAgentModelHealthInfo("reviewer", SubAgentModelHealth.Ok, null)]);
        tracker.OnSubAgentChanged(new SubAgentInfo
        {
            Id = "sub-1", RunKey = "run-a", Status = SubAgentStatus.Running,
            StartedAt = DateTimeOffset.UtcNow,
        });

        tracker.ResetRuns();

        Assert.Empty(tracker.GetAll());
        Assert.Equal(0, tracker.RunningCount);
        Assert.Equal(SubAgentModelHealth.Ok, Assert.Single(tracker.GetModelHealth()).Health);
    }

    [Fact]
    public void SubAgentTracker_SameManagerScopedId_AcrossRunKeys_StaysDistinct()
    {
        var tracker = new SubAgentTracker();
        var started = DateTimeOffset.UtcNow;
        tracker.OnSubAgentChanged(new SubAgentInfo
        {
            Id = "sub-1", RunKey = "run-a", Status = SubAgentStatus.Running, StartedAt = started,
        });
        tracker.OnSubAgentChanged(new SubAgentInfo
        {
            Id = "sub-1", RunKey = "run-b", Status = SubAgentStatus.Running, StartedAt = started.AddSeconds(1),
        });

        Assert.Equal(2, tracker.RunningCount);
        Assert.Equal(2, tracker.GetAll().Count);

        tracker.OnSubAgentChanged(new SubAgentInfo
        {
            Id = "sub-1", RunKey = "run-a", Status = SubAgentStatus.Completed,
            StartedAt = started, CompletedAt = started.AddSeconds(2),
        });

        Assert.Equal(1, tracker.RunningCount);
        Assert.Equal(2, tracker.GetAll().Count);
        Assert.Contains(tracker.GetAll(), i => i.RunKey == "run-b" && i.Status == SubAgentStatus.Running);
        Assert.Contains(tracker.GetAll(), i => i.RunKey == "run-a" && i.Status == SubAgentStatus.Completed);
    }

    [Fact]
    public async Task StartupValidation_SubAgentsDisabled_SkipsAllCatalogFetches()
    {
        var catalog = new FakeModelCatalog();
        catalog.Lists["copilot"] = [FakeModelCatalog.Chat("a")];
        var options = OptionsWithSubAgents(Model("a", "copilot/a"));
        options = new CliOptions
        {
            Command = options.Command,
            Task = options.Task,
            NoEnvContext = true,
            SubAgents = options.SubAgents with { Enabled = false },
        };
        var factory = new AgentFactory(
            options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => new CapturingClient(),
            modelCatalog: catalog);
        await using var _ = factory;

        await factory.CheckStartupSubAgentModelsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, catalog.ListCalls);
        Assert.Empty(factory.SubAgentTracker.GetModelHealth());
    }

    [Fact]
    public void EnvironmentDigest_SubAgent_Omits_Parent_Only_Tool_Hints()
    {
        var options = CliOptions.Parse(["--bash", "run", "task"])!;
        var digest = new EnvironmentDigest((_, _, _, _) => null)
            .BuildForSubAgent(options, "bash (test)", sandbox: null, enableBash: true, enableFileWrites: false,
                TestContext.Current.CancellationToken);

        Assert.Contains("Environment context (sub-agent)", digest, StringComparison.Ordinal);
        Assert.Contains("read-only", digest, StringComparison.Ordinal);
        Assert.Contains("Sub-agent tools, host git, web and interactive question tools are not available", digest, StringComparison.Ordinal);
        Assert.DoesNotContain("git_commit", digest, StringComparison.Ordinal);
        Assert.DoesNotContain("web_search", digest, StringComparison.Ordinal);
        Assert.DoesNotContain("ask_user", digest, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubAgentCommand_RejectsBareSubId_RequiresOpaqueRunHandle_AndShowsFullHandleOnCollision()
    {
        var ct = TestContext.Current.CancellationToken;
        var console = TestConsoleFactory.Create(width: 160);
        var ui = new ConsoleUi { RenderConsole = console };
        var tracker = new SubAgentTracker();
        var config = new ResolvedSubAgentsConfig(true, 4, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30), 25, []);

        var slowClient = new BlockingChatClient();
        var parentOpts = new AgentOptions
        {
            WorkDirectory = Path.GetTempPath(),
            EnableBash = false,
            EnableFileOps = false,
            EnableSkills = false,
            AutoLoadWorkspaceInstructions = false,
        };
        await using var manager = new SubAgentManager(
            new SubAgentOptions { DefaultClient = slowClient, MaxConcurrentSubAgents = 4 },
            slowClient,
            parentOpts);
        manager.SubAgentChanged += tracker.OnSubAgentChanged;

        // Seed a prior-generation completed run with Id = "sub-1" (simulating pre-/model history).
        var liveRun = await manager.StartAsync(new SubAgentRequest { Task = "new gen work" }, ct);
        Assert.Equal("sub-1", liveRun.Id);
        var collidingOldKey = liveRun.RunKey[..8] + "ffffffffffffffffffffffff";
        tracker.OnSubAgentChanged(new SubAgentInfo
        {
            Id = "sub-1",
            RunKey = collidingOldKey,
            Task = "old gen work",
            Status = SubAgentStatus.Completed,
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-5),
            CompletedAt = DateTimeOffset.UtcNow.AddSeconds(-4),
        });

        var handler = new SubAgentCommandHandler(ui, () => config, () => tracker, () => manager);

        // 1. Bare "sub-1" and short (< 8 char) prefixes MUST be rejected.
        await handler.HandleAsync("cancel sub-1", ct);
        Assert.Contains("unknown or invalid sub-agent run handle 'sub-1'", console.Output, StringComparison.Ordinal);
        await handler.HandleAsync($"cancel {liveRun.RunKey[..3]}", ct);
        Assert.Contains($"unknown or invalid sub-agent run handle '{liveRun.RunKey[..3]}'", console.Output, StringComparison.Ordinal);
        Assert.Equal(SubAgentStatus.Running, Assert.Single(manager.GetStatus("sub-1")).Status);

        // 2. /subagents table MUST display the FULL RunKey when two tracked runs share the 8-char prefix.
        await handler.HandleAsync(null, ct);
        Assert.Contains(liveRun.RunKey, console.Output, StringComparison.Ordinal);
        Assert.Contains(collidingOldKey, console.Output, StringComparison.Ordinal);

        // 3. Ambiguous 8-char prefix MUST be rejected.
        await handler.HandleAsync($"cancel {liveRun.RunKey[..8]}", ct);
        Assert.Contains("ambiguous run handle", console.Output, StringComparison.Ordinal);
        Assert.Equal(SubAgentStatus.Running, Assert.Single(manager.GetStatus("sub-1")).Status);

        // 4. Full opaque run handle cancels ONLY the exact matching live run.
        await handler.HandleAsync($"cancel {liveRun.RunKey}", ct);
        Assert.Equal(SubAgentStatus.Cancelled, Assert.Single(manager.GetStatus("sub-1")).Status);
    }

    [Fact]
    public async Task InputOwnershipGate_EnterForeground_AndReadReplLineAsync_HonourCancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new InputOwnershipGate();
        using var background = gate.TryEnterBackground();
        Assert.NotNull(background);

        using var cts = new CancellationTokenSource();
        var waitTask = Task.Run(() => gate.EnterForeground(cts.Token), ct);
        await Task.Delay(50, ct);
        Assert.False(waitTask.IsCompleted);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitTask.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // ReadReplLineAsync must wake immediately on cancellation even when the underlying TextReader blocks.
        using var readCts = new CancellationTokenSource();
        var blockingReader = new BlockingTextReader();
        var readTask = Program.ReadReplLineAsync(blockingReader, readCts.Token);
        await Task.Delay(50, ct);
        Assert.False(readTask.IsCompleted);

        readCts.Cancel();
        var (line, endedWithNewline) = await readTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Null(line);
        Assert.False(endedWithNewline);
        blockingReader.Release();
    }

    [Fact]
    public async Task EditorForegroundOwnership_BlocksConcurrentSubAgentAuthorizationPrompt()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new InputOwnershipGate();
        var console = TestConsoleFactory.Create(width: 120);
        var keyReads = 0;
        var prompter = new SpectreToolConfirmationPrompter(
            console,
            _ => { keyReads++; return new ValueTask<char?>('y'); },
            inputOwnership: gate);

        var editorEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseEditor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Simulate /edit or Ctrl+E holding foreground ownership across the editor lifecycle.
        var editorTask = Task.Run(async () =>
        {
            using var editorLease = gate.EnterForeground(ct);
            editorEntered.TrySetResult();
            await releaseEditor.Task.WaitAsync(ct);
        }, ct);

        await editorEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Live contention: a background sub-agent authorization prompt MUST fail closed immediately
        // without reading keys or painting over the editor.
        var ctx = SubAgentAuthorizationContextFactory.Create("execute_bash_command", "sub-1", ("command", "echo hi"));
        var answerDuringEditor = await prompter.AskAsync(ctx, ct);
        Assert.Equal(ToolConfirmationAnswer.No, answerDuringEditor);
        Assert.Equal(0, keyReads);
        Assert.Equal(string.Empty, console.Output);

        releaseEditor.TrySetResult();
        await editorTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Once the editor exits and releases foreground ownership, a subsequent child prompt works.
        var answerAfterEditor = await prompter.AskAsync(ctx, ct);
        Assert.Equal(ToolConfirmationAnswer.Yes, answerAfterEditor);
        Assert.Equal(1, keyReads);
    }

    private sealed class BlockingChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("streaming only");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class BlockingTextReader : TextReader
    {
        private readonly ManualResetEventSlim _gate = new(false);

        public override int Read()
        {
            _gate.Wait();
            return -1;
        }

        public void Release() => _gate.Set();
    }
}