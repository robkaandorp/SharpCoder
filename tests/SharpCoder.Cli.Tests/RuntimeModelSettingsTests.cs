using System.Text.Json;
using Microsoft.Extensions.AI;
using Spectre.Console.Testing;
using ReasoningEffortLevel = Microsoft.Extensions.AI.ReasoningEffort;

namespace SharpCoder.Cli.Tests;

/// <summary>Live model settings: snapshot publishing, agent switching, display surfaces and session metadata.</summary>
public class RuntimeModelSettingsTests
{
    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "sharpcoder-settings-" + Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Chat client that records disposal and the options of its last request.</summary>
    private sealed class TrackingClient(string model) : IChatClient, IDisposable
    {
        public string Model { get; } = model;
        public bool Disposed { get; private set; }
        public ChatOptions? LastOptions { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastOptions = options;
            yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() => Disposed = true;
    }

    private static AgentFactory CreateFactory(
        CliOptions options,
        List<TrackingClient> clients,
        Func<string?, bool>? failFor = null) => new(
            options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            model =>
            {
                if (failFor?.Invoke(model!) == true)
                    throw new InvalidOperationException("Unknown LLM provider: 'nope'");
                var client = new TrackingClient(model ?? "default");
                clients.Add(client);
                return client;
            });

    [Fact]
    public void Constructor_PublishesStartupValues()
    {
        var settings = new RuntimeModelSettings(new CliOptions
        {
            Model = "copilot/test",
            ReasoningEffort = ReasoningEffortLevel.Low,
            ContextTokens = null,
        });

        Assert.Equal("copilot/test", settings.Current.ConfiguredModel);
        Assert.Equal(ReasoningEffortLevel.Low, settings.Current.Reasoning);
        Assert.Equal(CliOptions.DefaultContextTokens, settings.Current.MaxContextTokens);
        Assert.True(settings.Current.ContextTokensIsDefault);
        Assert.Null(settings.Current.ResolvedModel);
        Assert.Equal("copilot/test", settings.Current.DisplayModel);
    }

    [Fact]
    public void Publish_RaisesChangedAfterTheNewSnapshotIsVisible()
    {
        var settings = new RuntimeModelSettings(new CliOptions());
        var observed = new List<string?>();
        settings.Changed += () => observed.Add(settings.Current.ResolvedModel);

        settings.SetModel("a", "provider/a");
        settings.SetReasoning(ReasoningEffortLevel.ExtraHigh);
        settings.SetContextWindow(200_000);

        Assert.Equal(["provider/a", "provider/a", "provider/a"], observed);
        Assert.Equal("provider/a", settings.Current.ResolvedModel);
        Assert.Equal(ReasoningEffortLevel.ExtraHigh, settings.Current.Reasoning);
        Assert.Equal(200_000, settings.Current.MaxContextTokens);
        Assert.False(settings.Current.ContextTokensIsDefault);
        Assert.Equal("extra-high", RuntimeModelSettings.FormatReasoning(ReasoningEffortLevel.ExtraHigh));
        Assert.Equal("provider default", RuntimeModelSettings.FormatReasoning(null));
    }

    [Fact]
    public async Task SwitchModelAsync_RebuildsAgentOverSameOptions_AndDisposesPreviousClient()
    {
        var options = CliOptions.Parse(["run", "--no-env-context", "--no-web-tools", "--model", "copilot/a", "task"])!;
        var clients = new List<TrackingClient>();
        await using var factory = CreateFactory(options, clients);
        var settings = new RuntimeModelSettings(options);
        factory.ModelSettings = settings;
        var (first, _) = await factory.CreateAsync();
        var firstClient = clients[0];

        var switched = await factory.SwitchModelAsync("ollama-local/llama3", TestContext.Current.CancellationToken);

        Assert.True(switched);
        Assert.NotSame(first, factory.Agent);
        Assert.Equal(2, clients.Count);
        Assert.True(firstClient.Disposed);
        Assert.False(clients[1].Disposed);
        Assert.Equal("ollama-local/llama3", factory.ResolvedModel);
        Assert.Equal("ollama-local/llama3", settings.Current.ConfiguredModel);
        Assert.Equal("ollama-local/llama3", settings.Current.DisplayModel);
    }

    [Fact]
    public async Task SwitchModelAsync_SameModel_KeepsAgentAndDisposesTheSpareClient()
    {
        var options = CliOptions.Parse(["run", "--no-env-context", "--no-web-tools", "--model", "copilot/a", "task"])!;
        var clients = new List<TrackingClient>();
        await using var factory = CreateFactory(options, clients);
        var (first, _) = await factory.CreateAsync();

        var switched = await factory.SwitchModelAsync("copilot/a", TestContext.Current.CancellationToken);

        Assert.False(switched);
        Assert.Same(first, factory.Agent);
        Assert.False(clients[0].Disposed);
        Assert.True(clients[1].Disposed);
    }

    [Fact]
    public async Task SwitchModelAsync_EquivalentSpelling_IsANoOp()
    {
        // The same provider and model id under a different spelling must not rebuild the agent,
        // which would discard the client's state for no reason.
        var options = CliOptions.Parse(["run", "--no-env-context", "--no-web-tools", "--model", "ollama-local/a", "task"])!;
        var clients = new List<TrackingClient>();
        await using var factory = CreateFactory(options, clients);
        var settings = new RuntimeModelSettings(options);
        factory.ModelSettings = settings;
        var (first, _) = await factory.CreateAsync();

        foreach (var equivalent in new[] { "OLLAMA-LOCAL/a", "ollama-local/a" })
        {
            Assert.False(await factory.SwitchModelAsync(equivalent, TestContext.Current.CancellationToken));
        }

        Assert.Same(first, factory.Agent);
        Assert.False(clients[0].Disposed);
        Assert.Equal(3, clients.Count);
        Assert.All(clients.Skip(1), client => Assert.True(client.Disposed));
        Assert.Equal("ollama-local/a", settings.Current.ConfiguredModel);

        // A different model id, or the same id on another provider, is a real switch.
        Assert.True(await factory.SwitchModelAsync("ollama-local/b", TestContext.Current.CancellationToken));
        Assert.True(await factory.SwitchModelAsync("copilot/a", TestContext.Current.CancellationToken));
        Assert.NotSame(first, factory.Agent);
    }

    [Fact]
    public async Task SwitchModelAsync_BareNameUnderCurrentProvider_IsANoOp()
    {
        var originalProvider = Environment.GetEnvironmentVariable("LLM_PROVIDER");
        try
        {
            Environment.SetEnvironmentVariable("LLM_PROVIDER", "ollama-local");
            var options = CliOptions.Parse(["run", "--no-env-context", "--no-web-tools", "--model", "ollama-local/a", "task"])!;
            var clients = new List<TrackingClient>();
            await using var factory = CreateFactory(options, clients);
            var (first, _) = await factory.CreateAsync();

            Assert.False(await factory.SwitchModelAsync("a", TestContext.Current.CancellationToken));
            Assert.Same(first, factory.Agent);
            Assert.False(clients[0].Disposed);
            Assert.True(clients[1].Disposed);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LLM_PROVIDER", originalProvider);
        }
    }

    [Theory]
    [InlineData("ollama-local/org/model", "org/model", true)]
    [InlineData("ollama-local/org/model", "copilot/org/model", false)]
    [InlineData("ollama-local/a", "A", false)]
    [InlineData(null, null, true)]
    public void IsSameModel_ComparesProviderAndModelId(string? active, string? requested, bool expected)
    {
        var originalProvider = Environment.GetEnvironmentVariable("LLM_PROVIDER");
        try
        {
            Environment.SetEnvironmentVariable("LLM_PROVIDER", "ollama-local");
            Assert.Equal(expected, AgentFactory.IsSameModel(active, requested));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LLM_PROVIDER", originalProvider);
        }
    }

    [Fact]
    public async Task SwitchModelAsync_CancelledBeforeCommit_LeavesCurrentAgentAndClientUsable()
    {
        var options = CliOptions.Parse(["run", "--no-env-context", "--no-web-tools", "--model", "copilot/a", "task"])!;
        var clients = new List<TrackingClient>();
        await using var factory = CreateFactory(options, clients);
        var settings = new RuntimeModelSettings(options);
        factory.ModelSettings = settings;
        var (first, _) = await factory.CreateAsync();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => factory.SwitchModelAsync("copilot/b", cts.Token));

        Assert.Same(first, factory.Agent);
        Assert.False(clients[0].Disposed);
        Assert.True(clients[1].Disposed);
        Assert.Equal("copilot/a", settings.Current.ConfiguredModel);
    }

    [Fact]
    public async Task SwitchModelAsync_FactoryThrows_LeavesCurrentAgentAndClientUsable()
    {
        var options = CliOptions.Parse(["run", "--no-env-context", "--no-web-tools", "--model", "copilot/a", "task"])!;
        var clients = new List<TrackingClient>();
        await using var factory = CreateFactory(options, clients, failFor: model => model!.StartsWith("nope/"));
        var settings = new RuntimeModelSettings(options);
        factory.ModelSettings = settings;
        var (first, _) = await factory.CreateAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => factory.SwitchModelAsync("nope/x", TestContext.Current.CancellationToken));

        Assert.Same(first, factory.Agent);
        Assert.False(clients[0].Disposed);
        Assert.Equal("copilot/a", settings.Current.ConfiguredModel);
    }

    [Fact]
    public async Task SwitchModelAsync_BeforeCreation_Throws()
    {
        var options = CliOptions.Parse(["run", "task"])!;
        await using var factory = new AgentFactory(options, new ConsoleUi(), new EnvironmentDigest((_, _, _, _) => null), _ => new TrackingClient("x"));

        Assert.Throws<InvalidOperationException>(() => factory.Agent);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => factory.SwitchModelAsync("x", TestContext.Current.CancellationToken));
        Assert.Throws<InvalidOperationException>(() => factory.SetReasoning(ReasoningEffortLevel.Low));
        Assert.Throws<InvalidOperationException>(() => factory.SetContextWindow(1000));
    }

    [Fact]
    public async Task SetReasoningAndContextWindow_MutateTheLiveAgentOptions()
    {
        var options = CliOptions.Parse(["run", "--no-env-context", "--no-web-tools", "task"])!;
        var clients = new List<TrackingClient>();
        await using var factory = CreateFactory(options, clients);
        var settings = new RuntimeModelSettings(options);
        factory.ModelSettings = settings;
        var (agent, _) = await factory.CreateAsync();
        var session = SharpCoder.AgentSession.Create();

        factory.SetReasoning(ReasoningEffortLevel.Medium);
        await foreach (var _ in agent.ExecuteStreamingAsync(session, "first", TestContext.Current.CancellationToken))
        {
        }
        var firstOptions = clients[0].LastOptions;

        factory.SetContextWindow(123_456);
        await foreach (var _ in agent.ExecuteStreamingAsync(session, "second", TestContext.Current.CancellationToken))
        {
        }

        Assert.Equal(ReasoningEffortLevel.Medium, firstOptions?.Reasoning?.Effort);
        Assert.Equal(123_456, settings.Current.MaxContextTokens);
        Assert.Equal(ReasoningEffortLevel.Medium, settings.Current.Reasoning);
        Assert.True(factory.CompactionRetainTokens > 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => factory.SetContextWindow(0));
    }

    [Fact]
    public void BuildStatusBarSnapshot_PrefersLiveSettings()
    {
        var options = new CliOptions { Model = "copilot/test", ReasoningEffort = ReasoningEffortLevel.High, ContextTokens = 1_000_000 };
        var settings = new RuntimeModelSettings(options, resolvedModel: "copilot/test");
        settings.SetModel("ollama-local/llama3", "ollama-local/llama3");
        settings.SetReasoning(null);
        settings.SetContextWindow(200_000);

        var snapshot = Program.BuildStatusBarSnapshot(options, null, null, resolvedModel: "copilot/test", settings: settings);

        Assert.Equal("ollama-local/llama3", snapshot.Model);
        Assert.Null(snapshot.Reasoning);
        Assert.Equal(200_000, snapshot.MaxContextTokens);

        var startup = Program.BuildStatusBarSnapshot(options, null, null, resolvedModel: "copilot/test");
        Assert.Equal("copilot/test", startup.Model);
        Assert.Equal("high", startup.Reasoning);
        Assert.Equal(1_000_000, startup.MaxContextTokens);
    }

    [Fact]
    public void ConfigManager_ShowAndSave_UseLiveSettingsWithReplSource()
    {
        using var dir = new TempDir();
        var configPath = System.IO.Path.Combine(dir.Path, "config.yaml");
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var options = new CliOptions { ConfigPath = configPath };
        var settings = new RuntimeModelSettings(options);
        var manager = new ConfigManager(options, ui, new ConfigLoadResult(configPath, dir.Path, null), [], settings: settings);

        manager.Show();
        Assert.Contains("1,000,000 (default)", console.Output, StringComparison.Ordinal);

        settings.SetModel("ollama-cloud/gpt-4.1", "ollama-cloud/gpt-4.1");
        settings.SetReasoning(ReasoningEffortLevel.ExtraHigh);
        settings.SetContextWindow(200_000);
        manager.MarkLive("model.name");
        manager.MarkLive("model.reasoning");
        manager.MarkLive("model.context-tokens");
        manager.Show();
        manager.Save(null);

        Assert.Contains("ollama-cloud/gpt-4.1", console.Output, StringComparison.Ordinal);
        Assert.Contains("extra-high", console.Output, StringComparison.Ordinal);
        Assert.Contains("200,000", console.Output, StringComparison.Ordinal);
        Assert.Equal(3, CountOccurrences(console.Output, "repl"));
        var yaml = File.ReadAllText(configPath);
        Assert.Contains("name: ollama-cloud/gpt-4.1", yaml, StringComparison.Ordinal);
        Assert.Contains("reasoning: extra-high", yaml, StringComparison.Ordinal);
        var roundTripped = ConfigFile.Deserialize(yaml)!;
        Assert.Equal("ollama-cloud/gpt-4.1", roundTripped.Model!.Name);
        Assert.Equal("extra-high", roundTripped.Model.Reasoning);
        Assert.Equal(ReasoningEffortLevel.ExtraHigh, CliOptions.Parse(["--reasoning", roundTripped.Model.Reasoning!, "chat"], null)!.ReasoningEffort);
    }

    [Fact]
    public void ConfigManager_Save_OmitsAWindowEqualToTheDefault()
    {
        using var dir = new TempDir();
        var configPath = System.IO.Path.Combine(dir.Path, "config.yaml");
        var ui = new ConsoleUi { RenderConsole = TestConsoleFactory.Create(width: 200) };
        var options = new CliOptions { ConfigPath = configPath };
        var settings = new RuntimeModelSettings(options);
        settings.SetContextWindow(CliOptions.DefaultContextTokens);
        var manager = new ConfigManager(options, ui, new ConfigLoadResult(configPath, dir.Path, null), [], settings: settings);

        manager.Save(null);

        // Every value is a default, so the document is empty: no context window is written.
        Assert.Equal(string.Empty, File.ReadAllText(configPath));
    }

    [Fact]
    public void ConfigManager_AfterReasoningDefault_ShowsAndSavesTheReset()
    {
        // `/reasoning default` is an explicit reset; it must not fall back to the startup level
        // from --reasoning / config.yaml when displayed or saved.
        using var dir = new TempDir();
        var configPath = System.IO.Path.Combine(dir.Path, "config.yaml");
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var options = new CliOptions { ConfigPath = configPath, ReasoningEffort = ReasoningEffortLevel.High };
        var settings = new RuntimeModelSettings(options);
        var manager = new ConfigManager(options, ui, new ConfigLoadResult(configPath, dir.Path, null), [], settings: settings);

        settings.SetReasoning(null);
        manager.MarkLive("model.reasoning");
        manager.Show();
        manager.Save(null);

        Assert.Contains("provider default", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("high", console.Output, StringComparison.Ordinal);
        // The reset leaves no reasoning level to persist: every remaining value is a default.
        Assert.Equal(string.Empty, File.ReadAllText(configPath));
    }

    [Fact]
    public void ConfigManager_WithoutLiveSettings_StillShowsTheStartupReasoning()
    {
        using var dir = new TempDir();
        var configPath = System.IO.Path.Combine(dir.Path, "config.yaml");
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var options = new CliOptions { ConfigPath = configPath, ReasoningEffort = ReasoningEffortLevel.High };
        var manager = new ConfigManager(options, ui, new ConfigLoadResult(configPath, dir.Path, null), []);

        manager.Show();
        manager.Save(null);

        Assert.Contains("high", console.Output, StringComparison.Ordinal);
        Assert.Equal("high", ConfigFile.Deserialize(File.ReadAllText(configPath))!.Model!.Reasoning);
    }

    [Fact]
    public async Task RecordSettingsChangeAsync_WritesEventRow_AndUpdatesManifestForModelReasoningAndContext()
    {
        using var root = new SessionTestRoot();
        var options = root.Options();
        using var manager = new SessionManager(root.Home(), options, "test-version");
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var eventsPath = Path.Combine(active.Directory!, "events.jsonl");

        await manager.RecordSettingsChangeAsync("reasoning", "high", "low", TestContext.Current.CancellationToken);
        await manager.RecordSettingsChangeAsync("model", "copilot/test", "ollama-cloud/gpt-4.1", TestContext.Current.CancellationToken);
        await manager.RecordSettingsChangeAsync("context-window", "1000000", "256000", TestContext.Current.CancellationToken);

        // Session creation writes its own lifecycle rows; only the settings rows matter here.
        var records = File.ReadAllLines(eventsPath)
            .Where(line => line.Length > 0)
            .Select(line => JsonSerializer.Deserialize<SessionEventRecord>(line, SessionJson.Options)!)
            .Where(record => record.Kind == "settings_changed")
            .ToList();
        Assert.Equal(3, records.Count);
        Assert.Equal("reasoning: high → low", records[0].Detail);
        Assert.Equal("model: copilot/test → ollama-cloud/gpt-4.1", records[1].Detail);
        Assert.Equal("context-window: 1000000 → 256000", records[2].Detail);
        Assert.Equal(active.Session.SessionId, records[0].SessionId);
        var manifest = JsonSerializer.Deserialize<SessionManifest>(
            File.ReadAllText(Path.Combine(active.Directory!, "session.json")), SessionJson.Options)!;
        Assert.Equal("ollama-cloud/gpt-4.1", manifest.Model);
        Assert.Equal("low", manifest.Reasoning);
        Assert.Equal(256_000, manifest.ContextTokens);
    }

    [Fact]
    public async Task RecordSettingsChangeAsync_WithoutHistory_WritesNothing()
    {
        using var root = new SessionTestRoot();
        var options = root.Options(noSessionHistory: true);
        using var manager = new SessionManager(root.Home(), options, "test-version");
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        await manager.RecordSettingsChangeAsync("model", "a", "b", TestContext.Current.CancellationToken);

        Assert.Null(active.Directory);
        Assert.False(Directory.Exists(root.HomePath));
    }

    [Fact]
    public async Task NewSession_RecordsStartupDefaultModelSettings()
    {
        using var root = new SessionTestRoot();
        var options = root.Options();
        using var manager = new SessionManager(root.Home(), options, "test-version")
        {
            LiveModel = () => "ollama-local/llama3",
        };

        var created = await manager.NewAsync("default-model", TestContext.Current.CancellationToken);

        var manifest = JsonSerializer.Deserialize<SessionManifest>(
            File.ReadAllText(Path.Combine(created.Directory!, "session.json")), SessionJson.Options)!;
        Assert.Equal(options.Model, manifest.Model);
        Assert.Equal(SessionModelSettings.DefaultReasoningToken, manifest.Reasoning);
        Assert.Equal(CliOptions.DefaultContextTokens, manifest.ContextTokens);
    }

    [Fact]
    public async Task SaveLatestAsync_AfterATurn_RecordsTheLiveModel_PlainFinalizeKeepsIt()
    {
        using var root = new SessionTestRoot();
        var options = root.Options();
        using var manager = new SessionManager(root.Home(), options, "test-version")
        {
            LiveModel = () => "ollama-local/a",
        };
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        // Plain finalize (recordLiveModel: false) preserves the session's recorded model without
        // stamping live changes until a turn actually runs (recordLiveModel: true).
        manager.LiveModel = () => "ollama-local/b";
        await manager.SaveLatestAsync(active.Session, TestContext.Current.CancellationToken);
        Assert.Equal(options.Model, ReadManifestModel(active));

        await manager.SaveLatestAsync(active.Session, TestContext.Current.CancellationToken, recordLiveModel: true);
        Assert.Equal("ollama-local/b", ReadManifestModel(active));

        static string? ReadManifestModel(ManagedSession session) =>
            JsonSerializer.Deserialize<SessionManifest>(
                File.ReadAllText(Path.Combine(session.Directory!, "session.json")), SessionJson.Options)!.Model;
    }

    [Fact]
    public void ShowSessionStats_ShowsLiveModelAndReasoningRows()
    {
        var console = TestConsoleFactory.Create(width: 120);
        var ui = new ConsoleUi { RenderConsole = console };
        ui.ShowSessionStats(
            SharpCoder.AgentSession.Create("stats"),
            model: "ollama-cloud/gpt-4.1",
            reasoning: "provider default");

        Assert.Contains("Model", console.Output, StringComparison.Ordinal);
        Assert.Contains("ollama-cloud/gpt-4.1", console.Output, StringComparison.Ordinal);
        Assert.Contains("provider default", console.Output, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string text, string word)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(word, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += word.Length;
        }
        return count;
    }
}
