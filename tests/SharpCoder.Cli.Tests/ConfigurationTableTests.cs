using System.Globalization;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

public class ConfigurationTableTests
{
    private static string Render(bool readOnly)
    {
        var console = TestConsoleFactory.Create(width: 120);
        var ui = new ConsoleUi { RenderConsole = console };

        ui.Configuration(
            model: "copilot/test-model",
            workDirectory: "/repo",
            maxSteps: 25,
            enableBash: false,
            readOnly: readOnly,
            noEnvContext: false,
            confirmTools: ToolConfirmationMode.Auto,
            reasoning: null,
            contextTokens: 200_000,
            shell: SharpCoder.ShellPreference.Auto);

        return console.Output;
    }

    [Fact]
    public void Configuration_ReadOnlyDisabled_ReportsFileWritesEnabled()
    {
        var output = Render(readOnly: false);

        Assert.Contains("File writes", output);
        Assert.Contains("enabled", output);
        Assert.Contains("without confirmation", output);
    }

    [Fact]
    public void Configuration_ReadOnlyEnabled_ReportsFileWritesDisabled()
    {
        var output = Render(readOnly: true);

        Assert.Contains("File writes", output);
        Assert.Contains("disabled", output);
        Assert.Contains("--read-only", output);
    }

    [Theory]
    [InlineData(true, "on")]
    [InlineData(false, "off")]
    public void Configuration_ReportsHomeGuardState(bool guard, string expected)
    {
        var console = TestConsoleFactory.Create(width: 140);
        var ui = new ConsoleUi { RenderConsole = console };

        ui.Configuration(
            model: "copilot/test-model",
            workDirectory: "/repo",
            maxSteps: 25,
            enableBash: true,
            readOnly: false,
            noEnvContext: false,
            confirmTools: ToolConfirmationMode.Auto,
            reasoning: null,
            contextTokens: 200_000,
            shell: SharpCoder.ShellPreference.Auto,
            bashHomeGuard: guard);

        Assert.Contains("Home guard", console.Output);
        Assert.Contains("$HOME", console.Output);
        Assert.Contains(expected, console.Output);
    }

    [Theory]
    [InlineData(ToolConfirmationMode.Auto, "auto")]
    [InlineData(ToolConfirmationMode.Always, "always")]
    [InlineData(ToolConfirmationMode.Never, "off")]
    public void Configuration_ReportsToolConfirmationMode(ToolConfirmationMode mode, string expected)
    {
        var console = TestConsoleFactory.Create(width: 120);
        var ui = new ConsoleUi { RenderConsole = console };

        ui.Configuration(
            model: "copilot/test-model",
            workDirectory: "/repo",
            maxSteps: 25,
            enableBash: false,
            readOnly: false,
            noEnvContext: false,
            confirmTools: mode,
            reasoning: null,
            contextTokens: 200_000,
            shell: SharpCoder.ShellPreference.Auto);

        Assert.Contains("Tool confirmation", console.Output);
        Assert.Contains(expected, console.Output);
    }

    [Fact]
    public void Configuration_ReportsWebToolsAndBackend()
    {
        var enabled = RenderWebTools(enabled: true, webBackend: "https://web.example.test:8443");
        var disabled = RenderWebTools(enabled: false, webBackend: null);

        Assert.Contains("Web tools", enabled);
        Assert.Contains("enabled", enabled);
        Assert.Contains("web_search/web_fetch", enabled);
        Assert.Contains("https://web.example.test:8443", enabled);
        Assert.Contains("Web tools", disabled);
        Assert.Contains("disabled", disabled);
    }

    private static string RenderWebTools(bool enabled, string? webBackend)
    {
        var console = TestConsoleFactory.Create(width: 120);
        var ui = new ConsoleUi { RenderConsole = console };

        ui.Configuration(
            model: "copilot/test-model",
            workDirectory: "/repo",
            maxSteps: 25,
            enableBash: false,
            readOnly: false,
            noEnvContext: false,
            confirmTools: ToolConfirmationMode.Auto,
            reasoning: null,
            contextTokens: 200_000,
            shell: SharpCoder.ShellPreference.Auto,
            webToolsEnabled: enabled,
            webBackend: webBackend);

        return console.Output;
    }

    [Theory]
    [InlineData(true, "loaded")]
    [InlineData(false, "not found")]
    public void Configuration_ReportsConfigFileAndLoadedState(bool loaded, string expected)
    {
        var output = RenderConfigFile("/resolved/config.yaml", loaded);

        Assert.Contains("Config file", output, StringComparison.Ordinal);
        Assert.Contains("/resolved/config.yaml", output, StringComparison.Ordinal);
        Assert.Contains(expected, output, StringComparison.Ordinal);
    }

    private static string RenderConfigFile(string path, bool loaded)
    {
        var console = TestConsoleFactory.Create(width: 140);
        var ui = new ConsoleUi { RenderConsole = console };

        ui.Configuration(
            model: "copilot/test-model",
            workDirectory: "/repo",
            maxSteps: 25,
            enableBash: false,
            readOnly: false,
            noEnvContext: false,
            confirmTools: ToolConfirmationMode.Auto,
            reasoning: null,
            contextTokens: 200_000,
            shell: SharpCoder.ShellPreference.Auto,
            configPath: path,
            configFileLoaded: loaded);

        return console.Output;
    }

    [Fact]
    public void Configuration_UsesSuppliedCompactionThresholdNotHardCodedValue()
    {
        var console = TestConsoleFactory.Create(width: 120);
        var ui = new ConsoleUi { RenderConsole = console };

        ui.Configuration(
            model: "copilot/test-model",
            workDirectory: "/repo",
            maxSteps: 25,
            enableBash: false,
            readOnly: false,
            noEnvContext: false,
            confirmTools: ToolConfirmationMode.Auto,
            reasoning: null,
            contextTokens: 200_000,
            shell: SharpCoder.ShellPreference.Auto,
            compactionThreshold: 0.5);

        // 200,000 * 0.5 = 100,000; the old hard-coded 0.8 would have printed 160,000.
        // Culture comes from the test module initializer, but use its separator explicitly here.
        var separator = CultureInfo.CurrentCulture.NumberFormat.NumberGroupSeparator;
        Assert.Contains($"100{separator}000", console.Output);
        Assert.DoesNotContain($"160{separator}000", console.Output);
    }

    [Fact]
    public void ShowSessionStats_UsesSuppliedCompactionThreshold()
    {
        var console = TestConsoleFactory.Create(width: 120);
        var ui = new ConsoleUi { RenderConsole = console };
        var session = SharpCoder.AgentSession.Create("threshold-test");

        ui.ShowSessionStats(session, contextTokens: 200_000, compactionThreshold: 0.5);

        var separator = CultureInfo.CurrentCulture.NumberFormat.NumberGroupSeparator;
        Assert.Contains($"100{separator}000", console.Output);
        Assert.DoesNotContain($"160{separator}000", console.Output);
    }

    [Fact]
    public void ShowSessionStats_WithReportedCachedInputTokens_ShowsCumulativeCachedRow()
    {
        var console = TestConsoleFactory.Create(width: 120);
        var ui = new ConsoleUi { RenderConsole = console };
        var session = SharpCoder.AgentSession.Create("cached-usage-test");
        session.Usage.Add(new SharpCoder.UsageEvent(
            SharpCoder.UsageSource.Agent,
            "ollama-cloud/test",
            new SharpCoder.TokenUsage
            {
                InputTokens = 9_000,
                OutputTokens = 100,
                CachedInputTokens = 4_096,
                Calls = 2,
                CachedInputReportedCalls = 2,
            }));

        ui.ShowSessionStats(session);

        Assert.Contains("Cached input", console.Output);
        Assert.Contains($"4{CultureInfo.CurrentCulture.NumberFormat.NumberGroupSeparator}096", console.Output);
    }
}
