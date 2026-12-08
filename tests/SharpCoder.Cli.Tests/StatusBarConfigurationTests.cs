using System.Reflection;
using Microsoft.Extensions.AI;
using SharpCoder.Providers;
using Spectre.Console;
using Spectre.Console.Testing;
using ReasoningEffortLevel = Microsoft.Extensions.AI.ReasoningEffort;

namespace SharpCoder.Cli.Tests;

/// <summary>Config, startup, snapshot and REPL-toggle regressions for the inline status bar.</summary>
public class StatusBarConfigurationTests
{
    [Fact]
    public void Parse_StatusBarFlagsAndConfig_ResolveWithCliPrecedence()
    {
        Assert.True(CliOptions.Parse(["chat"], ollamaApiKey: null)!.ShowStatusBar);
        Assert.False(CliOptions.Parse(
            ["--no-status-bar", "chat"], ollamaApiKey: null)!.ShowStatusBar);

        var file = ConfigFile.Deserialize("status-bar: false\n")!;
        Assert.Equal(["--no-status-bar"], file.ToCliArgs());
        Assert.Contains("status-bar", file.GetSpecifiedKeys());
        Assert.False(CliOptions.Parse(
            file.ToCliArgs().Concat(["chat"]).ToArray(), ollamaApiKey: null)!.ShowStatusBar);
        Assert.True(CliOptions.Parse(
            file.ToCliArgs().Concat(["--status-bar", "chat"]).ToArray(),
            ollamaApiKey: null)!.ShowStatusBar);
    }

    [Fact]
    public void HelpTextAndReplHelp_DocumentStatusBarToggle()
    {
        Assert.Contains("--no-status-bar", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("--status-bar", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("status-bar: false", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("/statusbar on|off", CliOptions.HelpText, StringComparison.Ordinal);

        var console = TestConsoleFactory.Create(width: 160);
        var ui = new ConsoleUi { RenderConsole = console };
        ui.ShowReplHelp();
        Assert.Contains("/statusbar", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Configuration_ReportsStatusBarPreference()
    {
        var console = TestConsoleFactory.Create(width: 140);
        var ui = new ConsoleUi { RenderConsole = console };

        ui.Configuration(
            model: "copilot/test",
            workDirectory: "/repo",
            maxSteps: 25,
            enableBash: false,
            readOnly: false,
            noEnvContext: false,
            confirmTools: ToolConfirmationMode.Auto,
            reasoning: null,
            contextTokens: 200_000,
            shell: SharpCoder.ShellPreference.Auto,
            statusBar: false);

        Assert.Contains("Status bar", console.Output, StringComparison.Ordinal);
        Assert.Contains("off", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfigManager_ShowAndSave_PersistLiveStatusBarSetting()
    {
        using var dir = new TempDir();
        var configPath = Path.Combine(dir.Path, "config.yaml");
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            StatusBarEnabled = true,
        };
        var manager = new ConfigManager(
            new CliOptions { ConfigPath = configPath, ShowStatusBar = true },
            ui,
            new ConfigLoadResult(configPath, dir.Path, null),
            []);

        ui.StatusBarEnabled = false;
        manager.MarkLive("status-bar");
        manager.Show();
        manager.Save(null);

        Assert.Contains("status-bar", console.Output, StringComparison.Ordinal);
        Assert.Contains("off", console.Output, StringComparison.Ordinal);
        var yaml = File.ReadAllText(configPath);
        Assert.Contains("status-bar: false", yaml, StringComparison.Ordinal);
        Assert.Equal(false, ConfigFile.Deserialize(yaml)!.StatusBar);
    }

    [Fact]
    public async Task SlashCommand_StatusBarOff_ChangesLiveSetting()
    {
        var console = TestConsoleFactory.Create(width: 160);
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            StatusBarEnabled = true,
        };
        var method = typeof(Program).GetMethod(
            "HandleSlashCommandAsync",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        var task = (Task<bool>)method.Invoke(null, [
            "/statusbar off",
            ui,
            null!,
            null!,
            null,
            null,
        ])!;

        Assert.False(await task);
        Assert.False(ui.StatusBarEnabled);
        Assert.Contains("status bar: off", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildStatusBarSnapshot_UsesLiveSessionNameAndMaximumContextEstimate()
    {
        var session = SharpCoder.AgentSession.Create("status-bar-test");
        session.LastKnownContextTokens = 9_000;
        session.MessageHistory.Add(new Microsoft.Extensions.AI.ChatMessage(
            Microsoft.Extensions.AI.ChatRole.User,
            new string('x', 80_000)));
        var info = new ManagedSessionInfo(
            "review-1",
            "/session",
            "/home",
            SharpCoderHomeSource.Default,
            HistoryEnabled: true,
            Restored: false,
            Warning: null);
        var options = new CliOptions
        {
            Model = "copilot/test",
            ReasoningEffort = ReasoningEffortLevel.High,
            ContextTokens = 200_000,
        };

        var snapshot = Program.BuildStatusBarSnapshot(options, session, info);

        Assert.Equal("copilot/test", snapshot.Model);
        Assert.Equal("high", snapshot.Reasoning);
        Assert.Equal("review-1", snapshot.SessionName);
        Assert.Equal(200_000, snapshot.MaxContextTokens);
        Assert.Equal(Math.Max(9_000, session.EstimatedContextTokens), snapshot.ContextTokens);
        Assert.Equal("idle", snapshot.Activity);
        Assert.Null(snapshot.ActivityElapsed);
    }

    [Fact]
    public void BuildStatusBarSnapshot_NoSessionHistory_ShowsEphemeral()
    {
        var snapshot = Program.BuildStatusBarSnapshot(
            new CliOptions(),
            SharpCoder.AgentSession.Create("ephemeral-test"),
            new ManagedSessionInfo(
                null,
                null,
                "/home",
                SharpCoderHomeSource.Default,
                HistoryEnabled: false,
                Restored: false,
                Warning: null));

        Assert.Equal("ephemeral", snapshot.SessionName);
    }

    [Theory]
    [InlineData(SandboxMode.Off)]
    [InlineData(SandboxMode.Container)]
    [InlineData(SandboxMode.Docker)]
    [InlineData(SandboxMode.Podman)]
    public void BuildStatusBarSnapshot_ReportsConfiguredSandboxMode(SandboxMode sandbox)
    {
        var snapshot = Program.BuildStatusBarSnapshot(
            new CliOptions { Sandbox = sandbox, EnableBash = true },
            null,
            null);

        Assert.Equal(sandbox, snapshot.Sandbox);
    }

    [Fact]
    public void BuildStatusBarSnapshot_SandboxWithoutBashTool_ReportsHostExecution()
    {
        var snapshot = Program.BuildStatusBarSnapshot(
            new CliOptions { Sandbox = SandboxMode.Docker, EnableBash = false },
            null,
            null);

        Assert.Equal(SandboxMode.Off, snapshot.Sandbox);
    }

    [Fact]
    public void StatusBarSnapshotCache_CurrentNeverEnumeratesMessageHistoryAndTracksLiveTokens()
    {
        var session = SharpCoder.AgentSession.Create("cache-test");
        var guardedHistory = new ThrowWhenLockedList<Microsoft.Extensions.AI.ChatMessage>
        {
            new(Microsoft.Extensions.AI.ChatRole.User, new string('x', 40_000)),
        };
        session.MessageHistory = guardedHistory;
        session.LastKnownContextTokens = 9_000;
        var info = new ManagedSessionInfo(
            "review-2",
            "/session",
            "/home",
            SharpCoderHomeSource.Default,
            HistoryEnabled: true,
            Restored: false,
            Warning: null);
        var options = new CliOptions
        {
            Model = "copilot/test",
            ReasoningEffort = ReasoningEffortLevel.High,
            ContextTokens = 200_000,
        };

        var cache = new StatusBarSnapshotCache();
        Assert.Null(cache.Current());

        var baseline = cache.Refresh(options, session, info);
        Assert.Equal(10_000, baseline.ContextTokens); // 40,000 / 4 > 9,000

        // Simulate a background heartbeat repaint while MessageHistory must not be enumerated.
        guardedHistory.ThrowOnEnumerate = true;

        var fromCache = cache.Current();
        Assert.NotNull(fromCache);
        Assert.Equal(10_000, fromCache!.ContextTokens);

        // Live round input tokens are reflected without enumerating MessageHistory.
        session.LastKnownContextTokens = 45_000;
        Assert.Equal(45_000, cache.Current()!.ContextTokens);

        // Compaction clears LastKnownContextTokens and lowers the cached baseline immediately.
        session.LastKnownContextTokens = 0;
        cache.UpdateAfterCompaction(1_400);
        Assert.Equal(1_400, cache.Current()!.ContextTokens);
    }

    [Fact]
    public void StatusBarSnapshotCache_RefreshIfEligible_SkipsHistoryScanWhenDisabledOrRawAndRefreshesOnReEnable()
    {
        var session = SharpCoder.AgentSession.Create("gated-cache-test");
        var guardedHistory = new ThrowWhenLockedList<ChatMessage>
        {
            new(ChatRole.User, new string('x', 40_000)),
        };
        session.MessageHistory = guardedHistory;
        var info = new ManagedSessionInfo(
            "review-3",
            "/session",
            "/home",
            SharpCoderHomeSource.Default,
            HistoryEnabled: true,
            Restored: false,
            Warning: null);
        var options = new CliOptions { Model = "copilot/test", ContextTokens = 200_000 };
        var cache = new StatusBarSnapshotCache();

        var console = TestConsoleFactory.Create(width: 100);
        console.EmitAnsiSequences = true;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.Ansi = true;
        console.Colors(ColorSystem.TrueColor);

        var ui = new ConsoleUi
        {
            RenderConsole = console,
            MarkdownMode = MarkdownMode.Live,
            StatusBarEnabled = false,
            StatusBarSnapshotProvider = cache.Current,
        };

        // 1. Disabled via --no-status-bar / /statusbar off -> must never enumerate MessageHistory.
        guardedHistory.ThrowOnEnumerate = true;
        Assert.False(ui.IsStatusBarActive);
        Assert.Null(cache.RefreshIfEligible(ui.IsStatusBarActive, options, session, info, "copilot/test"));

        // 2. Raw mode -> ineligible -> must never enumerate.
        ui.StatusBarEnabled = true;
        ui.MarkdownMode = MarkdownMode.Raw;
        Assert.False(ui.IsStatusBarActive);
        Assert.Null(cache.RefreshIfEligible(ui.IsStatusBarActive, options, session, info, "copilot/test"));

        // 3. Non-interactive / no-ANSI / no-color -> ineligible -> must never enumerate.
        ui.MarkdownMode = MarkdownMode.Live;
        console.Profile.Capabilities.Interactive = false;
        Assert.False(ui.IsStatusBarActive);
        Assert.Null(cache.RefreshIfEligible(ui.IsStatusBarActive, options, session, info, "copilot/test"));
        console.Profile.Capabilities.Interactive = true;

        console.Profile.Capabilities.Ansi = false;
        Assert.False(ui.IsStatusBarActive);
        Assert.Null(cache.RefreshIfEligible(ui.IsStatusBarActive, options, session, info, "copilot/test"));
        console.Profile.Capabilities.Ansi = true;

        console.Colors(ColorSystem.NoColors);
        Assert.False(ui.IsStatusBarActive);
        Assert.Null(cache.RefreshIfEligible(ui.IsStatusBarActive, options, session, info, "copilot/test"));
        console.Colors(ColorSystem.TrueColor);

        // 4. Eligible -> scans once on first refresh, then skips redundant clean refreshes (e.g. empty prompt).
        Assert.True(ui.IsStatusBarActive);
        guardedHistory.ThrowOnEnumerate = false;
        var first = cache.RefreshIfEligible(ui.IsStatusBarActive, options, session, info, "copilot/test");
        Assert.NotNull(first);
        Assert.Equal(10_000, first!.ContextTokens);

        guardedHistory.ThrowOnEnumerate = true;
        var redundant = cache.RefreshIfEligible(ui.IsStatusBarActive, options, session, info, "copilot/test");
        Assert.Same(first, redundant);

        // 5. Turn mutates session while bar is disabled -> MarkDirty() stays pending without scanning;
        //    re-enabling /statusbar on triggers an immediate refresh on the next eligible boundary.
        ui.StatusBarEnabled = false;
        guardedHistory.Add(new ChatMessage(ChatRole.Assistant, new string('y', 40_000)));
        cache.MarkDirty();
        Assert.Null(cache.RefreshIfEligible(ui.IsStatusBarActive, options, session, info, "copilot/test"));

        ui.StatusBarEnabled = true;
        guardedHistory.ThrowOnEnumerate = false;
        var refreshed = cache.RefreshIfEligible(ui.IsStatusBarActive, options, session, info, "copilot/test");
        Assert.NotNull(refreshed);
        Assert.Equal(20_000, refreshed!.ContextTokens);
    }

    private sealed class ThrowWhenLockedList<T> : List<T>, IList<T>
    {
        public bool ThrowOnEnumerate { get; set; }

        IEnumerator<T> IEnumerable<T>.GetEnumerator()
        {
            if (ThrowOnEnumerate)
                throw new InvalidOperationException("MessageHistory must not be enumerated during heartbeat repaint.");
            return base.GetEnumerator();
        }
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "sharpcoder-status-bar-config-" + Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}

[CollectionDefinition("StatusBarEnvMutation", DisableParallelization = true)]
public sealed class StatusBarEnvMutationCollection;

[Collection("StatusBarEnvMutation")]
public class StatusBarResolvedModelTests
{
    [Fact]
    public void ResolveClientModel_UsesEnvironmentSelectedAndBuiltInProviderModels()
    {
        var origProvider = Environment.GetEnvironmentVariable("LLM_PROVIDER");
        var origOllamaModel = Environment.GetEnvironmentVariable("OLLAMA_MODEL");
        try
        {
            // 1. Environment-selected model via LLM_PROVIDER + OLLAMA_MODEL (no --model).
            Environment.SetEnvironmentVariable("LLM_PROVIDER", "ollama-local");
            Environment.SetEnvironmentVariable("OLLAMA_MODEL", "review-selected-model");
            using (var envClient = ChatClientFactory.Create(null))
            {
                var resolved = AgentFactory.ResolveClientModel(envClient, configuredModel: null);
                Assert.Equal("ollama-local/review-selected-model", resolved);

                var snapshot = Program.BuildStatusBarSnapshot(
                    new CliOptions(), session: null, info: null, resolvedModel: resolved);
                Assert.Equal("ollama-local/review-selected-model", snapshot.Model);
            }

            // 2. Built-in provider fallback (no OLLAMA_MODEL, no --model) -> ollama-local/llama3.
            Environment.SetEnvironmentVariable("OLLAMA_MODEL", null);
            using (var defaultClient = ChatClientFactory.Create(null))
            {
                var resolved = AgentFactory.ResolveClientModel(defaultClient, configuredModel: null);
                Assert.Equal("ollama-local/llama3", resolved);

                var snapshot = Program.BuildStatusBarSnapshot(
                    new CliOptions(), session: null, info: null, resolvedModel: resolved);
                Assert.Equal("ollama-local/llama3", snapshot.Model);
            }

            // 3. Built-in Copilot default (LLM_PROVIDER unset, client exposes ChatClientMetadata).
            Environment.SetEnvironmentVariable("LLM_PROVIDER", null);
            using var metadataClient = new MetadataOnlyChatClient("claude-sonnet-4.6");
            var copilotResolved = AgentFactory.ResolveClientModel(metadataClient, configuredModel: null);
            Assert.Equal("copilot/claude-sonnet-4.6", copilotResolved);

            // 4. Explicit CLI --model overrides client metadata.
            Assert.Equal(
                "copilot/custom-model",
                AgentFactory.ResolveClientModel(metadataClient, configuredModel: "copilot/custom-model"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LLM_PROVIDER", origProvider);
            Environment.SetEnvironmentVariable("OLLAMA_MODEL", origOllamaModel);
        }
    }

    private sealed class MetadataOnlyChatClient(string modelId) : IChatClient
    {
        private readonly ChatClientMetadata _metadata = new("copilot", new Uri("https://example.invalid"), modelId);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? _metadata : null;

        public void Dispose()
        {
        }
    }
}
