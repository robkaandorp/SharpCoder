using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.AI;
using SharpCoder.Cli.Tests.Component;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

public class ManualCompactionCommandTests
{
    [Fact]
    public async Task ProgramSlashDispatch_Compact_UsesSessionCommandHandler()
    {
        using var root = new SessionTestRoot();
        var console = TestConsoleFactory.Create(width: 160);
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            ForceCompactionNoticesToRenderConsole = true,
        };
        var options = root.Options(noEnvContext: true, noWebTools: true);
        using var manager = new SessionManager(root.Home(), options, "test-version");
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        SeedMessages(active.Session, 6);

        var client = new SummaryClient("Summary of earlier turns.");
        await using var factory = CreateFactory(options, ui, manager, client);
        await factory.CreateAsync(active.Session, TestContext.Current.CancellationToken);

        var handler = new SessionCommandHandler(
            manager,
            ui,
            contextTokens: null,
            new SessionArtifactTools(manager, options),
            compactSession: factory.CompactAsync);

        var method = typeof(Program).GetMethod(
            "HandleSlashCommandAsync",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        var task = (Task<bool>)method.Invoke(null, [
            "/compact",
            ui,
            null!,
            handler,
            null,
            null,
        ])!;

        Assert.False(await task);
        Assert.Contains("compacting context", console.Output, StringComparison.Ordinal);
        Assert.Contains("compacted 7 → 1 messages", console.Output, StringComparison.Ordinal);
        Assert.Single(active.Session.MessageHistory);
        Assert.Equal(ChatRole.Assistant, active.Session.MessageHistory[0].Role);
    }

    [Fact]
    public async Task HandleCompactAsync_WithArgument_ReportsErrorWithoutCallingCompaction()
    {
        using var root = new SessionTestRoot();
        var console = TestConsoleFactory.Create(width: 160);
        var ui = new ConsoleUi { RenderConsole = console };
        var options = root.Options(noEnvContext: true, noWebTools: true);
        using var manager = new SessionManager(root.Home(), options, "test-version");
        await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        var called = false;
        var handler = new SessionCommandHandler(
            manager,
            ui,
            contextTokens: null,
            new SessionArtifactTools(manager, options),
            compactSession: (_, _) =>
            {
                called = true;
                return Task.FromResult(true);
            });

        await handler.HandleCompactAsync("extra", TestContext.Current.CancellationToken);

        Assert.False(called);
        Assert.Contains("unknown /compact subcommand 'extra'", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleCompactAsync_NoSessionHistory_CompactsInMemorySession()
    {
        using var root = new SessionTestRoot();
        var console = TestConsoleFactory.Create(width: 160);
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            ForceCompactionNoticesToRenderConsole = true,
        };
        var options = root.Options(noSessionHistory: true, noEnvContext: true, noWebTools: true);
        using var manager = new SessionManager(root.Home(), options, "test-version");
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        SeedMessages(active.Session, 6);

        var client = new SummaryClient("In-memory summary.");
        await using var factory = CreateFactory(options, ui, manager, client);
        await factory.CreateAsync(active.Session, TestContext.Current.CancellationToken);

        var handler = new SessionCommandHandler(
            manager,
            ui,
            contextTokens: null,
            new SessionArtifactTools(manager, options),
            compactSession: factory.CompactAsync);

        await handler.HandleCompactAsync(null, TestContext.Current.CancellationToken);

        Assert.Contains("compacted 7 → 1 messages", console.Output, StringComparison.Ordinal);
        Assert.Single(active.Session.MessageHistory);
        Assert.Contains("[CONTEXT SUMMARY —", active.Session.MessageHistory[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("disabled", console.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HandleCompactAsync_ManagedSession_PersistsLatestJsonAndManualCheckpointWithoutTurnEvent()
    {
        using var root = new SessionTestRoot();
        var console = TestConsoleFactory.Create(width: 160);
        var ui = new ConsoleUi { RenderConsole = console };
        var options = root.Options(noEnvContext: true, noWebTools: true);
        using var manager = new SessionManager(root.Home(), options, "test-version");
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        SeedMessages(active.Session, 6);
        await manager.SaveLatestAsync(active.Session, TestContext.Current.CancellationToken);

        var client = new SummaryClient("Manual summary.");
        await using var factory = CreateFactory(options, ui, manager, client);
        await factory.CreateAsync(active.Session, TestContext.Current.CancellationToken);

        var handler = new SessionCommandHandler(
            manager,
            ui,
            contextTokens: null,
            new SessionArtifactTools(manager, options),
            compactSession: factory.CompactAsync);

        await handler.HandleCompactAsync(null, TestContext.Current.CancellationToken);

        var directory = active.Info.Directory!;
        var latest = await AgentSession.LoadAsync(
            Path.Combine(directory, "latest.json"),
            TestContext.Current.CancellationToken);
        Assert.Equal(active.Session.MessageHistory.Count, latest.MessageHistory.Count);
        Assert.Contains("[CONTEXT SUMMARY —", latest.MessageHistory[0].Text, StringComparison.Ordinal);

        Assert.True(File.Exists(Path.Combine(directory, "context", "000001-pre-compaction.json")));

        var checkpoints = ReadLines<CheckpointRecord>(Path.Combine(directory, "checkpoints.jsonl"))
            .Where(record => !string.Equals(record.Kind, "initial", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(["pending", "compacted"], checkpoints.Select(record => record.Kind).ToArray());
        Assert.All(checkpoints, record => Assert.Equal("Manual", record.Reason));

        var events = ReadLines<SessionEventRecord>(Path.Combine(directory, "events.jsonl"));
        Assert.DoesNotContain(events, e => string.Equals(e.Kind, "turn_recorded", StringComparison.Ordinal));
        Assert.Contains(events, e => string.Equals(e.Kind, "compaction_completed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HandleCompactAsync_AfterSessionSwitch_CompactsNewSessionAndRefreshesInstructions()
    {
        using var root = new SessionTestRoot();
        var console = TestConsoleFactory.Create(width: 160);
        var ui = new ConsoleUi { RenderConsole = console };
        var options = root.Options(noEnvContext: true, noWebTools: true);
        using var manager = new SessionManager(root.Home(), options, "test-version");
        var first = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        SeedMessages(first.Session, 6);
        var firstDirectory = first.Info.Directory!;

        var client = new SummaryClient("Switched session summary.");
        await using var factory = CreateFactory(options, ui, manager, client);
        await factory.CreateAsync(first.Session, TestContext.Current.CancellationToken);

        var handler = new SessionCommandHandler(
            manager,
            ui,
            contextTokens: null,
            new SessionArtifactTools(manager, options),
            compactSession: factory.CompactAsync);

        await handler.HandleNewAsync("branch-two", TestContext.Current.CancellationToken);
        var second = manager.Active!;
        SeedMessages(second.Session, 6);

        await handler.HandleCompactAsync(null, TestContext.Current.CancellationToken);

        Assert.Contains("branch-two", client.LastSystemPrompt, StringComparison.Ordinal);
        Assert.Contains("[CONTEXT SUMMARY —", second.Session.MessageHistory[0].Text, StringComparison.Ordinal);

        var persistedFirst = await AgentSession.LoadAsync(
            Path.Combine(firstDirectory, "latest.json"),
            TestContext.Current.CancellationToken);
        Assert.Equal(6, persistedFirst.MessageHistory.Count);

        var persistedSecond = await AgentSession.LoadAsync(
            Path.Combine(second.Info.Directory!, "latest.json"),
            TestContext.Current.CancellationToken);
        Assert.True(persistedSecond.MessageHistory.Count < 6);
    }

    [Fact]
    public async Task HandleCompactAsync_TooFewMessages_PrintsNothingToCompactAndSkipsCompactingCallback()
    {
        using var root = new SessionTestRoot();
        var console = TestConsoleFactory.Create(width: 160);
        var heartbeatFactory = new ManualStatusHeartbeatFactory();
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            HeartbeatFactory = heartbeatFactory,
            ForceCompactionNoticesToRenderConsole = true,
        };
        var options = root.Options(noEnvContext: true, noWebTools: true);
        using var manager = new SessionManager(root.Home(), options, "test-version");
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        // Empty history has nothing to compact even on the provider-cache path.

        var client = new SummaryClient("Should not be called.");
        await using var factory = CreateFactory(options, ui, manager, client);
        await factory.CreateAsync(active.Session, TestContext.Current.CancellationToken);

        var handler = new SessionCommandHandler(
            manager,
            ui,
            contextTokens: null,
            new SessionArtifactTools(manager, options),
            compactSession: factory.CompactAsync);

        await handler.HandleCompactAsync(null, TestContext.Current.CancellationToken);

        Assert.False(client.Called);
        Assert.False(ui.LastStandaloneCompactionAttempted);
        Assert.Contains("Nothing to compact", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("compacting context", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleCompactAsync_BlankSummary_ReportsFailureAndLeavesHistoryUnchanged()
    {
        using var root = new SessionTestRoot();
        var console = TestConsoleFactory.Create(width: 160);
        var ui = new ConsoleUi { RenderConsole = console };
        var options = root.Options(noEnvContext: true, noWebTools: true);
        using var manager = new SessionManager(root.Home(), options, "test-version");
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        SeedMessages(active.Session, 6);
        var originalTexts = active.Session.MessageHistory.Select(m => m.Text).ToArray();

        var client = new SummaryClient("   ");
        await using var factory = CreateFactory(options, ui, manager, client);
        await factory.CreateAsync(active.Session, TestContext.Current.CancellationToken);

        var handler = new SessionCommandHandler(
            manager,
            ui,
            contextTokens: null,
            new SessionArtifactTools(manager, options),
            compactSession: factory.CompactAsync);

        await handler.HandleCompactAsync(null, TestContext.Current.CancellationToken);

        Assert.True(ui.LastStandaloneCompactionAttempted);
        Assert.Contains("context compaction failed or produced no summary", console.Output, StringComparison.Ordinal);
        Assert.Equal(originalTexts, active.Session.MessageHistory.Select(m => m.Text).ToArray());
    }

    [Fact]
    public async Task HandleCompactAsync_RecoverableException_ReportsErrorWithoutCrashing()
    {
        using var root = new SessionTestRoot();
        var console = TestConsoleFactory.Create(width: 160);
        var ui = new ConsoleUi { RenderConsole = console };
        var options = root.Options(noEnvContext: true, noWebTools: true);
        using var manager = new SessionManager(root.Home(), options, "test-version");
        await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        var handler = new SessionCommandHandler(
            manager,
            ui,
            contextTokens: null,
            new SessionArtifactTools(manager, options),
            compactSession: (_, _) => throw new HttpRequestException("upstream gateway timeout"));

        await handler.HandleCompactAsync(null, TestContext.Current.CancellationToken);

        Assert.Contains("upstream gateway timeout", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleCompactAsync_Cancelled_ReportsCancelledAndRestoresCursor()
    {
        using var root = new SessionTestRoot();
        var console = CompositionConsole.Interactive(width: 120);
        var heartbeatFactory = new ManualStatusHeartbeatFactory();
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            HeartbeatFactory = heartbeatFactory,
            StatusInteractiveOverride = true,
            EnableCursorVisibility = true,
            CursorVisibilityOverride = true,
            ThinkingDelay = TimeSpan.Zero,
        };
        var options = root.Options(noEnvContext: true, noWebTools: true);
        using var manager = new SessionManager(root.Home(), options, "test-version");
        await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        using var cts = new CancellationTokenSource();
        var handler = new SessionCommandHandler(
            manager,
            ui,
            contextTokens: null,
            new SessionArtifactTools(manager, options),
            compactSession: async (_, token) =>
            {
                ui.Compacting();
                await heartbeatFactory.Heartbeat.TickAsync();
                cts.Cancel();
                token.ThrowIfCancellationRequested();
                return true;
            });

        await handler.HandleCompactAsync(null, cts.Token);

        var transcript = console.Output;
        Assert.Contains("cancelled.", transcript, StringComparison.Ordinal);
        Assert.Contains("\u001b[?25l", transcript, StringComparison.Ordinal);
        Assert.Contains("\u001b[?25h", transcript, StringComparison.Ordinal);
        Assert.Equal(1, heartbeatFactory.Heartbeat.TickCount);
        // Heartbeat disposed in finally -> further ticks are ignored.
        await heartbeatFactory.Heartbeat.TickAsync();
        Assert.Equal(1, heartbeatFactory.Heartbeat.TickCount);
    }

    private static AgentFactory CreateFactory(
        CliOptions options,
        ConsoleUi ui,
        SessionManager manager,
        IChatClient client) => new(
            options,
            ui,
            new EnvironmentDigest((_, _, _, _) => null),
            _ => client)
        {
            CompactionCheckpointHook = manager.WriteCompactionCheckpointAsync,
            ArtifactTools = new SessionArtifactTools(manager, options),
        };

    private static void SeedMessages(AgentSession session, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var role = i % 2 == 0 ? ChatRole.User : ChatRole.Assistant;
            session.MessageHistory.Add(new ChatMessage(role, $"Turn message {i + 1} with enough content to summarize."));
        }
    }

    private static List<T> ReadLines<T>(string path) =>
        File.ReadAllLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonSerializer.Deserialize<T>(line, SessionJson.Options)!)
            .ToList();

    private sealed class SummaryClient(string summaryText) : IChatClient
    {
        public bool Called { get; private set; }
        public string LastSystemPrompt { get; private set; } = string.Empty;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Called = true;
            var list = messages.ToList();
            LastSystemPrompt = list.FirstOrDefault(m => m.Role == ChatRole.System)?.Text ?? string.Empty;
            var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, summaryText))
            {
                Usage = new UsageDetails { InputTokenCount = 40, OutputTokenCount = 15, TotalTokenCount = 55 },
            };
            return Task.FromResult(response);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
