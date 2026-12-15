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
using SharpCoder.Providers;
using static SharpCoder.Cli.Tests.FakeModelCatalog;
using ReasoningEffortLevel = Microsoft.Extensions.AI.ReasoningEffort;

namespace SharpCoder.Cli.Tests;

public class SessionModelSettingsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EnvironmentDigest EmptyDigest() => new((_, _, _, _) => null);

    private sealed class StubChatClient(string? defaultModelId = null) : IChatClient
    {
        private readonly ChatClientMetadata _metadata = new("stub", defaultModelId: defaultModelId);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata) ? _metadata : null;

        public void Dispose() { }
    }

    [Fact]
    public void ResolveForStartup_RestoredSession_OverridesConfigYamlDefaults()
    {
        var options = new CliOptions
        {
            Model = "copilot/config-default",
            ReasoningEffort = ReasoningEffortLevel.Medium,
            ContextTokens = 200_000,
            ModelFromExplicitCli = false,
            ReasoningFromExplicitCli = false,
            ContextTokensFromExplicitCli = false,
        };
        var manifest = new SessionManifest
        {
            Model = "ollama-cloud/gpt-5",
            Reasoning = "high",
            ContextTokens = 400_000,
        };

        var resolved = SessionModelSettings.ResolveForStartup(options, manifest, restoreFromSession: true);

        Assert.Equal("ollama-cloud/gpt-5", resolved.Model);
        Assert.True(resolved.ModelFromSession);
        Assert.Equal(ReasoningEffortLevel.High, resolved.Reasoning);
        Assert.True(resolved.ReasoningFromSession);
        Assert.Equal(400_000, resolved.MaxContextTokens);
        Assert.False(resolved.ContextTokensIsDefault);
        Assert.True(resolved.ContextTokensFromSession);
        Assert.Empty(resolved.Warnings);
    }

    [Fact]
    public void ResolveForStartup_ExplicitCliFlags_WinOverSavedSessionPerField()
    {
        var options = new CliOptions
        {
            Model = "copilot/cli-model",
            ReasoningEffort = ReasoningEffortLevel.Low,
            ContextTokens = 128_000,
            ModelFromExplicitCli = true,
            ReasoningFromExplicitCli = false,
            ContextTokensFromExplicitCli = true,
        };
        var manifest = new SessionManifest
        {
            Model = "copilot/session-model",
            Reasoning = "extra-high",
            ContextTokens = 500_000,
        };

        var resolved = SessionModelSettings.ResolveForStartup(options, manifest, restoreFromSession: true);

        Assert.Equal("copilot/cli-model", resolved.Model);
        Assert.False(resolved.ModelFromSession);
        Assert.Equal(ReasoningEffortLevel.ExtraHigh, resolved.Reasoning);
        Assert.True(resolved.ReasoningFromSession);
        Assert.Equal(128_000, resolved.MaxContextTokens);
        Assert.False(resolved.ContextTokensFromSession);
    }

    [Fact]
    public void ResolveForStartup_SavedDefaultReasoningAndBuiltInContext_OverrideConfigYaml()
    {
        var options = new CliOptions
        {
            Model = "copilot/config-default",
            ReasoningEffort = ReasoningEffortLevel.High,
            ContextTokens = 200_000,
        };
        var manifest = new SessionManifest
        {
            Model = "copilot/session-model",
            Reasoning = "default",
            ContextTokens = CliOptions.DefaultContextTokens,
        };

        var resolved = SessionModelSettings.ResolveForStartup(options, manifest, restoreFromSession: true);

        Assert.Null(resolved.Reasoning);
        Assert.True(resolved.ReasoningFromSession);
        Assert.Equal(CliOptions.DefaultContextTokens, resolved.MaxContextTokens);
        Assert.False(resolved.ContextTokensIsDefault);
        Assert.True(resolved.ContextTokensFromSession);
    }

    [Fact]
    public void ResolveForStartup_LegacyManifestMissingReasoningAndContext_FallsBackToConfig()
    {
        var options = new CliOptions
        {
            Model = "copilot/config-default",
            ReasoningEffort = ReasoningEffortLevel.Medium,
            ContextTokens = 256_000,
        };
        var manifest = new SessionManifest
        {
            Model = "copilot/legacy-model",
            Reasoning = null,
            ContextTokens = null,
        };

        var resolved = SessionModelSettings.ResolveForStartup(options, manifest, restoreFromSession: true);

        Assert.Equal("copilot/legacy-model", resolved.Model);
        Assert.True(resolved.ModelFromSession);
        Assert.Equal(ReasoningEffortLevel.Medium, resolved.Reasoning);
        Assert.False(resolved.ReasoningFromSession);
        Assert.Equal(256_000, resolved.MaxContextTokens);
        Assert.False(resolved.ContextTokensFromSession);
        Assert.Empty(resolved.Warnings);
    }

    [Fact]
    public void ResolveForStartup_MalformedManifestValues_WarnAndFallBack()
    {
        var options = new CliOptions
        {
            Model = "copilot/config-default",
            ReasoningEffort = ReasoningEffortLevel.Low,
            ContextTokens = null,
        };
        var manifest = new SessionManifest
        {
            Model = "copilot/session-model",
            Reasoning = "nonsense-level",
            ContextTokens = -50,
        };

        var resolved = SessionModelSettings.ResolveForStartup(options, manifest, restoreFromSession: true);

        Assert.Equal("copilot/session-model", resolved.Model);
        Assert.True(resolved.ModelFromSession);
        Assert.Equal(ReasoningEffortLevel.Low, resolved.Reasoning);
        Assert.False(resolved.ReasoningFromSession);
        Assert.Equal(CliOptions.DefaultContextTokens, resolved.MaxContextTokens);
        Assert.True(resolved.ContextTokensIsDefault);
        Assert.False(resolved.ContextTokensFromSession);
        Assert.Equal(2, resolved.Warnings.Count);
    }

    [Fact]
    public void CliOptionsParse_TracksExplicitCliModelFlagsSeparatelyFromConfigArgs()
    {
        var configArgs = new[] { "--model", "copilot/from-config", "--reasoning", "high", "--context-tokens", "200000" };
        var cliArgs = new[] { "--reasoning", "low" };
        var combined = configArgs.Concat(cliArgs).ToArray();

        var parsed = CliOptions.Parse(
            combined,
            ollamaApiKey: null,
            envFile: null,
            config: null,
            home: null,
            noSessionHistoryFromEnvironment: null,
            explicitCliArgStartIndex: configArgs.Length)!;

        Assert.Equal("copilot/from-config", parsed.Model);
        Assert.False(parsed.ModelFromExplicitCli);
        Assert.Equal(ReasoningEffortLevel.Low, parsed.ReasoningEffort);
        Assert.True(parsed.ReasoningFromExplicitCli);
        Assert.Equal(200_000, parsed.ContextTokens);
        Assert.False(parsed.ContextTokensFromExplicitCli);
    }

    [Fact]
    public async Task SessionManager_RecordSettingsChangeAndTurns_PersistAllThreeSettings()
    {
        using var root = new SessionTestRoot();
        var options = new CliOptions
        {
            WorkDirectory = root.WorkDirectory,
            HomePath = root.HomePath,
            Model = "copilot/default",
            ReasoningEffort = ReasoningEffortLevel.Medium,
            ContextTokens = 200_000,
        };
        var settings = new RuntimeModelSettings(options);
        using var manager = new SessionManager(root.Home(), options, "test-version")
        {
            LiveModelSettings = () => settings.Current,
        };

        var active = await manager.LoadOrCreateAsync(Ct);
        var initial = ReadManifest(active);
        Assert.Equal("copilot/default", initial.Model);
        Assert.Equal("medium", initial.Reasoning);
        Assert.Equal(200_000, initial.ContextTokens);

        await manager.RecordSettingsChangeAsync("model", "copilot/default", "ollama-local/qwen3", Ct);
        await manager.RecordSettingsChangeAsync("reasoning", "medium", "provider default", Ct);
        await manager.RecordSettingsChangeAsync("context-window", "200000", "512000", Ct);

        var updated = ReadManifest(active);
        Assert.Equal("ollama-local/qwen3", updated.Model);
        Assert.Equal("default", updated.Reasoning);
        Assert.Equal(512_000, updated.ContextTokens);

        // Plain finalize keeps manifest settings; turn save stamps LiveModelSettings.
        settings.SetModel("copilot/gpt-5", "copilot/gpt-5");
        settings.SetReasoning(ReasoningEffortLevel.ExtraHigh);
        settings.SetContextWindow(300_000);

        await manager.SaveLatestAsync(active.Session, Ct, recordLiveModel: false);
        var afterPlainSave = ReadManifest(active);
        Assert.Equal("ollama-local/qwen3", afterPlainSave.Model);
        Assert.Equal("default", afterPlainSave.Reasoning);
        Assert.Equal(512_000, afterPlainSave.ContextTokens);

        await manager.SaveLatestAsync(active.Session, Ct, recordLiveModel: true);
        var afterTurnSave = ReadManifest(active);
        Assert.Equal("copilot/gpt-5", afterTurnSave.Model);
        Assert.Equal("extra-high", afterTurnSave.Reasoning);
        Assert.Equal(300_000, afterTurnSave.ContextTokens);
    }

    [Fact]
    public async Task SessionManager_RecordInitialModelAsync_WritesOnlyWhenMissing()
    {
        using var root = new SessionTestRoot();
        var options = new CliOptions
        {
            WorkDirectory = root.WorkDirectory,
            HomePath = root.HomePath,
            Model = null,
        };
        using var manager = new SessionManager(root.Home(), options, "test-version");
        var active = await manager.LoadOrCreateAsync(Ct);
        Assert.Null(ReadManifest(active).Model);

        await manager.RecordInitialModelAsync(active, "copilot/claude-sonnet-4.5", Ct);
        Assert.Equal("copilot/claude-sonnet-4.5", ReadManifest(active).Model);

        // Subsequent calls do not overwrite an already-recorded model.
        await manager.RecordInitialModelAsync(active, "copilot/other", Ct);
        Assert.Equal("copilot/claude-sonnet-4.5", ReadManifest(active).Model);
    }

    [Fact]
    public async Task SessionManager_StartupFork_InheritsSourceModelSettingsOverConfigYaml()
    {
        using var root = new SessionTestRoot();

        // Create and save a session with custom model settings.
        var initialOptions = new CliOptions
        {
            WorkDirectory = root.WorkDirectory,
            HomePath = root.HomePath,
            Model = "copilot/initial",
            ReasoningEffort = ReasoningEffortLevel.High,
            ContextTokens = 320_000,
        };
        using (var first = new SessionManager(root.Home(), initialOptions, "test-version"))
        {
            await first.LoadOrCreateAsync(Ct);
            await first.RecordSettingsChangeAsync("model", "copilot/initial", "ollama-cloud/gpt-5", Ct);
            await first.RecordSettingsChangeAsync("reasoning", "high", "low", Ct);
            await first.RecordSettingsChangeAsync("context-window", "320000", "450000", Ct);
        }

        // Startup --fork with a different config.yaml default, plus an explicit CLI --reasoning override.
        var forkOptions = new CliOptions
        {
            WorkDirectory = root.WorkDirectory,
            HomePath = root.HomePath,
            Model = "copilot/config-default",
            ReasoningEffort = ReasoningEffortLevel.ExtraHigh,
            ContextTokens = 128_000,
            ModelFromExplicitCli = false,
            ReasoningFromExplicitCli = true,
            ContextTokensFromExplicitCli = false,
            ForkSessionRequested = true,
            ForkSessionName = "branched",
        };
        using var forker = new SessionManager(root.Home(), forkOptions, "test-version");
        var forked = await forker.LoadOrCreateAsync(Ct);

        var manifest = ReadManifest(forked);
        Assert.Equal("ollama-cloud/gpt-5", manifest.Model);
        Assert.Equal("extra-high", manifest.Reasoning);
        Assert.Equal(450_000, manifest.ContextTokens);
    }

    [Fact]
    public async Task AgentFactory_StartupRestore_UsesSessionSettingsAndShowsThemInConfiguration()
    {
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var options = new CliOptions
        {
            Model = "copilot/config-default",
            ReasoningEffort = ReasoningEffortLevel.Low,
            ContextTokens = 200_000,
        };
        var manifest = new SessionManifest
        {
            Model = "copilot/session-model",
            Reasoning = "high",
            ContextTokens = 600_000,
        };
        var startupResolved = SessionModelSettings.ResolveForStartup(options, manifest, restoreFromSession: true);
        var settings = new RuntimeModelSettings(options);
        var requestedModels = new List<string?>();
        var catalog = new FakeModelCatalog();
        catalog.Lists["copilot"] = [Chat("config-default"), Chat("session-model")];

        await using var factory = new AgentFactory(
            options,
            ui,
            EmptyDigest(),
            clientFactory: m =>
            {
                requestedModels.Add(m);
                return new StubChatClient(m);
            },
            modelCatalog: catalog)
        {
            ModelSettings = settings,
        };

        await factory.CreateAsync(AgentSession.Create(), startupResolved, Ct);

        Assert.Equal(["copilot/session-model"], requestedModels);
        Assert.True(factory.StartupModelFromSession);
        Assert.Equal("copilot/session-model", settings.Current.DisplayModel);
        Assert.Equal(ReasoningEffortLevel.High, settings.Current.Reasoning);
        Assert.Equal(600_000, settings.Current.MaxContextTokens);
        Assert.False(settings.Current.ContextTokensIsDefault);
        Assert.Equal(ReasoningEffortLevel.High, factory.CurrentAgentOptions!.ReasoningEffort);
        Assert.Equal(600_000, factory.CurrentAgentOptions!.MaxContextTokens);

        factory.ShowConfiguration();
        Assert.Contains("copilot/session-model", console.Output, StringComparison.Ordinal);
        Assert.Contains("600,000", console.Output, StringComparison.Ordinal);
        Assert.Contains("High", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentFactory_StartupRestore_UnavailableSessionModelInCatalog_WarnsAndFallsBackToDefault()
    {
        var console = TestConsoleFactory.Create(width: 200);
        var warnings = new StringWriter();
        var ui = new ConsoleUi { RenderConsole = console, StatusErrorWriter = warnings };
        var options = new CliOptions
        {
            Model = "copilot/config-default",
            ReasoningEffort = ReasoningEffortLevel.Low,
            ContextTokens = 200_000,
        };
        var manifest = new SessionManifest
        {
            Model = "copilot/retired-model",
            Reasoning = "high",
            ContextTokens = 500_000,
        };
        var startupResolved = SessionModelSettings.ResolveForStartup(options, manifest, restoreFromSession: true);
        var settings = new RuntimeModelSettings(options);
        var requestedModels = new List<string?>();
        var catalog = new FakeModelCatalog();
        catalog.Lists["copilot"] = [Chat("config-default")];

        await using var factory = new AgentFactory(
            options,
            ui,
            EmptyDigest(),
            clientFactory: m =>
            {
                requestedModels.Add(m);
                return new StubChatClient(m);
            },
            modelCatalog: catalog)
        {
            ModelSettings = settings,
        };

        await factory.CreateAsync(AgentSession.Create(), startupResolved, Ct);

        Assert.Equal(["copilot/config-default"], requestedModels);
        Assert.False(factory.StartupModelFromSession);
        Assert.Equal("copilot/config-default", settings.Current.DisplayModel);
        Assert.Equal(ReasoningEffortLevel.High, factory.CurrentAgentOptions!.ReasoningEffort);
        Assert.Equal(500_000, factory.CurrentAgentOptions!.MaxContextTokens);
        Assert.Contains("retired-model", warnings.ToString(), StringComparison.Ordinal);
        Assert.Contains("falling back", warnings.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentFactory_StartupRestore_ClientInitFailureOnSessionModel_WarnsAndFallsBackToDefault()
    {
        var console = TestConsoleFactory.Create(width: 200);
        var warnings = new StringWriter();
        var ui = new ConsoleUi { RenderConsole = console, StatusErrorWriter = warnings };
        var options = new CliOptions
        {
            Model = "copilot/config-default",
            ReasoningEffort = ReasoningEffortLevel.Medium,
            ContextTokens = 200_000,
        };
        var manifest = new SessionManifest
        {
            Model = "ollama-cloud/needs-key",
            Reasoning = "low",
            ContextTokens = 300_000,
        };
        var startupResolved = SessionModelSettings.ResolveForStartup(options, manifest, restoreFromSession: true);
        var settings = new RuntimeModelSettings(options);

        await using var factory = new AgentFactory(
            options,
            ui,
            EmptyDigest(),
            clientFactory: m =>
            {
                if (string.Equals(m, "ollama-cloud/needs-key", StringComparison.Ordinal))
                    throw new InvalidOperationException("OLLAMA_API_KEY is not set.");
                return new StubChatClient(m);
            })
        {
            ModelSettings = settings,
        };

        await factory.CreateAsync(AgentSession.Create(), startupResolved, Ct);

        Assert.False(factory.StartupModelFromSession);
        Assert.Equal("copilot/config-default", settings.Current.DisplayModel);
        Assert.Contains("could not be initialized", warnings.ToString(), StringComparison.Ordinal);
        Assert.Contains("OLLAMA_API_KEY", warnings.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReplSessionOpenAndNew_SwitchesModelSettingsPerSession_AndResetsOnNew()
    {
        using var root = new SessionTestRoot();
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var options = new CliOptions
        {
            WorkDirectory = root.WorkDirectory,
            HomePath = root.HomePath,
            Model = "copilot/config-default",
            ReasoningEffort = ReasoningEffortLevel.Medium,
            ContextTokens = 200_000,
        };
        var configPath = Path.Combine(root.HomePath, "config.yaml");
        var configFile = new ConfigFile
        {
            Model = new ModelConfig
            {
                Name = "copilot/config-default",
                Reasoning = "medium",
                ContextTokens = "200000",
            },
        };
        var settings = new RuntimeModelSettings(options);
        var configManager = new ConfigManager(
            options,
            ui,
            new ConfigLoadResult(configPath, root.HomePath, configFile),
            args: [],
            settings: settings);

        using var sessions = new SessionManager(root.Home(), options, "test-version")
        {
            LiveModelSettings = () => settings.Current,
        };
        var sessionA = await sessions.NewAsync("alpha", Ct);
        await sessions.RecordSettingsChangeAsync("model", "copilot/config-default", "copilot/model-a", Ct);
        await sessions.RecordSettingsChangeAsync("reasoning", "medium", "high", Ct);
        await sessions.RecordSettingsChangeAsync("context-window", "200000", "400000", Ct);

        var sessionB = await sessions.NewAsync("beta", Ct);
        await sessions.RecordSettingsChangeAsync("model", "copilot/config-default", "ollama-local/model-b", Ct);
        await sessions.RecordSettingsChangeAsync("reasoning", "medium", "provider default", Ct);
        await sessions.RecordSettingsChangeAsync("context-window", "200000", "128000", Ct);

        var catalog = new FakeModelCatalog();
        catalog.Lists["copilot"] = [Chat("config-default"), Chat("model-a")];
        catalog.Lists["ollama-local"] = [Chat("model-b")];
        await using var factory = new AgentFactory(
            options,
            ui,
            EmptyDigest(),
            clientFactory: m => new StubChatClient(m),
            modelCatalog: catalog)
        {
            ModelSettings = settings,
            SubAgentOriginSessionProvider = () => sessions.Active,
        };
        var startupBeta = SessionModelSettings.ResolveForStartup(options, sessionB.Manifest, restoreFromSession: true);
        await factory.CreateAsync(sessionB.Session, startupBeta, Ct);
        configManager.ApplySessionModelSources(
            factory.StartupModelFromSession,
            startupBeta.ReasoningFromSession,
            startupBeta.ContextTokensFromSession);

        var artifactTools = new SessionArtifactTools(sessions, options);
        var handler = new SessionCommandHandler(
            sessions,
            ui,
            options.ContextTokens,
            artifactTools,
            settings: settings,
            retireSubAgents: factory.QuiesceSubAgentsAsync,
            rebindAgent: factory.RebindAgentToActiveSessionAsync,
            prepareRebind: factory.PrepareRebindForSession,
            applySessionModelSettings: (target, isNew, ct) => factory.ApplySessionModelSettingsAsync(
                target,
                isNew,
                configManager.ApplySessionModelSources,
                sessions.RecordInitialModelAsync,
                ct));

        // 1. Open alpha -> switches to alpha's model, reasoning, context window.
        await handler.HandleSessionAsync("open alpha", Ct);
        Assert.Equal("copilot/model-a", settings.Current.DisplayModel);
        Assert.Equal(ReasoningEffortLevel.High, settings.Current.Reasoning);
        Assert.Equal(400_000, settings.Current.MaxContextTokens);
        Assert.Equal(ReasoningEffortLevel.High, factory.CurrentAgentOptions!.ReasoningEffort);
        Assert.Equal(400_000, factory.CurrentAgentOptions!.MaxContextTokens);

        configManager.Show();
        Assert.Contains("copilot/model-a", console.Output, StringComparison.Ordinal);
        Assert.Contains("session", console.Output, StringComparison.Ordinal);

        // 2. Open beta -> switches to beta's model, explicit "default" reasoning (null), and 128k context.
        await handler.HandleSessionAsync("open beta", Ct);
        Assert.Equal("ollama-local/model-b", settings.Current.DisplayModel);
        Assert.Null(settings.Current.Reasoning);
        Assert.Equal(128_000, settings.Current.MaxContextTokens);
        Assert.Null(factory.CurrentAgentOptions!.ReasoningEffort);
        Assert.Equal(128_000, factory.CurrentAgentOptions!.MaxContextTokens);

        // Ensure alpha's manifest was NOT overwritten when switching away.
        var alphaOnDisk = JsonSerializer.Deserialize<SessionManifest>(
            File.ReadAllText(Path.Combine(sessionA.Directory!, "session.json")), SessionJson.Options)!;
        Assert.Equal("copilot/model-a", alphaOnDisk.Model);
        Assert.Equal("high", alphaOnDisk.Reasoning);
        Assert.Equal(400_000, alphaOnDisk.ContextTokens);

        // 3. /new gamma -> resets to config.yaml defaults!
        await handler.HandleNewAsync("gamma", Ct);
        Assert.Equal("copilot/config-default", settings.Current.DisplayModel);
        Assert.Equal(ReasoningEffortLevel.Medium, settings.Current.Reasoning);
        Assert.Equal(200_000, settings.Current.MaxContextTokens);
        Assert.Equal(ReasoningEffortLevel.Medium, factory.CurrentAgentOptions!.ReasoningEffort);
        Assert.Equal(200_000, factory.CurrentAgentOptions!.MaxContextTokens);

        var gammaOnDisk = ReadManifest(sessions.Active!);
        Assert.Equal("copilot/config-default", gammaOnDisk.Model);
        Assert.Equal("medium", gammaOnDisk.Reasoning);
        Assert.Equal(200_000, gammaOnDisk.ContextTokens);

        // Status bar reflects the active session's settings.
        var bar = Program.BuildStatusBarSnapshot(options, sessions.Active!.Session, sessions.Active!.Info, factory.ResolvedModel, settings);
        Assert.Equal("copilot/config-default", bar.Model);
        Assert.Equal("medium", bar.Reasoning);
        Assert.Equal(200_000, bar.MaxContextTokens);
    }

    [Fact]
    public async Task ReplSessionOpen_UnavailableSavedModel_OpensSessionWithWarningAndKeepsWorkingModel()
    {
        using var root = new SessionTestRoot();
        var console = TestConsoleFactory.Create(width: 200);
        var warnings = new StringWriter();
        var ui = new ConsoleUi { RenderConsole = console, StatusErrorWriter = warnings };
        var options = new CliOptions
        {
            WorkDirectory = root.WorkDirectory,
            HomePath = root.HomePath,
            Model = "copilot/working",
            ReasoningEffort = ReasoningEffortLevel.Medium,
            ContextTokens = 200_000,
        };
        var settings = new RuntimeModelSettings(options);
        using var sessions = new SessionManager(root.Home(), options, "test-version")
        {
            LiveModelSettings = () => settings.Current,
        };

        await sessions.NewAsync("broken-model", Ct);
        await sessions.RecordSettingsChangeAsync("model", "copilot/working", "copilot/embed-only", Ct);
        await sessions.RecordSettingsChangeAsync("reasoning", "medium", "low", Ct);
        await sessions.RecordSettingsChangeAsync("context-window", "200000", "300000", Ct);

        var current = await sessions.NewAsync("current", Ct);

        var catalog = new FakeModelCatalog();
        catalog.Lists["copilot"] = [Chat("working"), OfType("embed-only", "embeddings")];
        await using var factory = new AgentFactory(
            options,
            ui,
            EmptyDigest(),
            clientFactory: m => new StubChatClient(m),
            modelCatalog: catalog)
        {
            ModelSettings = settings,
            SubAgentOriginSessionProvider = () => sessions.Active,
        };
        await factory.CreateAsync(current.Session, Ct);

        var artifactTools = new SessionArtifactTools(sessions, options);
        var handler = new SessionCommandHandler(
            sessions,
            ui,
            options.ContextTokens,
            artifactTools,
            settings: settings,
            retireSubAgents: factory.QuiesceSubAgentsAsync,
            rebindAgent: factory.RebindAgentToActiveSessionAsync,
            prepareRebind: factory.PrepareRebindForSession,
            applySessionModelSettings: (target, isNew, ct) => factory.ApplySessionModelSettingsAsync(
                target,
                isNew,
                ct: ct));

        await handler.HandleSessionAsync("open broken-model", Ct);

        // Session switched successfully, model stayed on working model with a warning, and reasoning/context applied.
        Assert.Equal("broken-model", sessions.Active!.Info.Name);
        Assert.Equal("copilot/working", settings.Current.DisplayModel);
        Assert.Equal(ReasoningEffortLevel.Low, settings.Current.Reasoning);
        Assert.Equal(300_000, settings.Current.MaxContextTokens);
        Assert.Contains("embed-only", warnings.ToString(), StringComparison.Ordinal);
        Assert.Contains("keeping current model", warnings.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReplSessionOpen_LegacySession_FallsBackToStartupDefaultsWithoutBleedOver()
    {
        using var root = new SessionTestRoot();
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var options = new CliOptions
        {
            WorkDirectory = root.WorkDirectory,
            HomePath = root.HomePath,
            Model = "copilot/config-default",
            ReasoningEffort = null,
            ContextTokens = null,
        };
        var settings = new RuntimeModelSettings(options);
        using var sessions = new SessionManager(root.Home(), options, "test-version")
        {
            LiveModelSettings = () => settings.Current,
        };

        var legacy = await sessions.NewAsync("legacy", Ct);
        // Simulate a pre-feature session.json that only recorded model (no reasoning/contextTokens).
        var legacyManifest = ReadManifest(legacy);
        legacyManifest.Model = "copilot/legacy-model";
        legacyManifest.Reasoning = null;
        legacyManifest.ContextTokens = null;
        File.WriteAllText(
            Path.Combine(legacy.Directory!, "session.json"),
            JsonSerializer.Serialize(legacyManifest, SessionJson.Options));

        var current = await sessions.NewAsync("current", Ct);
        await using var factory = new AgentFactory(
            options,
            ui,
            EmptyDigest(),
            clientFactory: m => new StubChatClient(m))
        {
            ModelSettings = settings,
            SubAgentOriginSessionProvider = () => sessions.Active,
        };
        await factory.CreateAsync(current.Session, Ct);

        // Mutate live settings in current session before opening legacy.
        factory.SetReasoning(ReasoningEffortLevel.ExtraHigh);
        factory.SetContextWindow(128_000);

        var artifactTools = new SessionArtifactTools(sessions, options);
        var handler = new SessionCommandHandler(
            sessions,
            ui,
            options.ContextTokens,
            artifactTools,
            settings: settings,
            retireSubAgents: factory.QuiesceSubAgentsAsync,
            rebindAgent: factory.RebindAgentToActiveSessionAsync,
            prepareRebind: factory.PrepareRebindForSession,
            applySessionModelSettings: (target, isNew, ct) => factory.ApplySessionModelSettingsAsync(
                target,
                isNew,
                ct: ct));

        await handler.HandleSessionAsync("open legacy", Ct);

        Assert.Equal("copilot/legacy-model", settings.Current.DisplayModel);
        Assert.Null(settings.Current.Reasoning);
        Assert.Equal(CliOptions.DefaultContextTokens, settings.Current.MaxContextTokens);
        Assert.True(settings.Current.ContextTokensIsDefault);
    }

    [Fact]
    public void ConfigManager_SourceLabels_FollowReplSessionCliConfigDefaultPrecedence()
    {
        using var root = new SessionTestRoot();
        var configPath = Path.Combine(root.HomePath, "config.yaml");
        var options = new CliOptions
        {
            ConfigPath = configPath,
            Model = "copilot/from-config",
            ReasoningEffort = ReasoningEffortLevel.Medium,
            ContextTokens = 200_000,
        };
        var configFile = new ConfigFile
        {
            Model = new ModelConfig
            {
                Name = "copilot/from-config",
                Reasoning = "medium",
                ContextTokens = "200000",
            },
        };
        var settings = new RuntimeModelSettings(options);

        string RenderShow(Action<ConfigManager> setup)
        {
            var console = TestConsoleFactory.Create(width: 200);
            var ui = new ConsoleUi { RenderConsole = console };
            var mgr = new ConfigManager(
                options,
                ui,
                new ConfigLoadResult(configPath, root.HomePath, configFile),
                args: ["--reasoning", "low"],
                settings: settings);
            setup(mgr);
            mgr.Show();
            return console.Output;
        }

        // Session overrides config for model and context-tokens, while explicit CLI holds reasoning.
        var sessionOutput = RenderShow(mgr => mgr.ApplySessionModelSources(
            modelFromSession: true,
            reasoningFromSession: false,
            contextTokensFromSession: true));
        Assert.Matches(@"model\.name\s+│\s+copilot/from-config\s+│\s+session", sessionOutput);
        Assert.Matches(@"model\.reasoning\s+│\s+medium\s+│\s+cli", sessionOutput);
        Assert.Matches(@"model\.context-tokens\s+│\s+200,000\s+│\s+session", sessionOutput);

        // Live REPL change wins over session.
        var replOutput = RenderShow(mgr =>
        {
            mgr.ApplySessionModelSources(true, true, true);
            mgr.MarkLive("model.name");
        });
        Assert.Matches(@"model\.name\s+│\s+copilot/from-config\s+│\s+repl", replOutput);
        Assert.Matches(@"model\.reasoning\s+│\s+medium\s+│\s+session", replOutput);

        // /new clears both repl and session markers back to config/cli.
        var resetOutput = RenderShow(mgr =>
        {
            mgr.ApplySessionModelSources(true, true, true);
            mgr.MarkLive("model.name");
            mgr.ApplySessionModelSources(false, false, false);
        });
        Assert.Matches(@"model\.name\s+│\s+copilot/from-config\s+│\s+config", resetOutput);
        Assert.Matches(@"model\.reasoning\s+│\s+medium\s+│\s+cli", resetOutput);
        Assert.Matches(@"model\.context-tokens\s+│\s+200,000\s+│\s+config", resetOutput);
    }

    private static SessionManifest ReadManifest(ManagedSession session) =>
        JsonSerializer.Deserialize<SessionManifest>(
            File.ReadAllText(Path.Combine(session.Directory!, "session.json")), SessionJson.Options)!;
}
