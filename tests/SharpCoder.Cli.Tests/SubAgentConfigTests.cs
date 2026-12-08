using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.AI;
using Spectre.Console.Testing;
using ReasoningEffortLevel = Microsoft.Extensions.AI.ReasoningEffort;

namespace SharpCoder.Cli.Tests;

public class SubAgentConfigTests
{
    private const string SubAgentYaml =
        """
        sub-agents:
          enabled: true
          max-concurrent: 3
          default-timeout: 120
          max-timeout: 600
          max-steps: 20
          models:
            - id: reviewer
              name: copilot/claude-sonnet-4.6
              description: "  Thorough code review.  "
              reasoning: high
              max-steps: 30
              context-tokens: 200k
              retain-tokens: 16k
              supports-vision: true
            - name: ollama-local/qwen3-coder:30b
              description: Fast local model.
              reasoning: low
              context-tokens: 128k
        """;

    [Fact]
    public void Parse_SubAgentYaml_Resolves_Models_And_Limits()
    {
        var file = ConfigFile.Deserialize(SubAgentYaml)!;
        var config = SubAgentConfigParser.Resolve(file.SubAgents, cliOverride: null);

        Assert.True(config.Enabled);
        Assert.Equal(3, config.MaxConcurrent);
        Assert.Equal(TimeSpan.FromSeconds(120), config.DefaultTimeout);
        Assert.Equal(TimeSpan.FromSeconds(600), config.MaxTimeout);
        Assert.Equal(20, config.MaxSteps);
        Assert.Equal(2, config.Models.Count);

        var reviewer = config.Models[0];
        Assert.Equal("reviewer", reviewer.Id);
        Assert.Equal("copilot/claude-sonnet-4.6", reviewer.ModelName);
        Assert.Equal("Thorough code review.", reviewer.Description);
        Assert.Equal(ReasoningEffortLevel.High, reviewer.ReasoningEffort);
        Assert.Equal(30, reviewer.MaxSteps);
        Assert.Equal(200_000, reviewer.ContextTokens);
        Assert.Equal(16_000, reviewer.RetainTokens);
        Assert.True(reviewer.SupportsVision);
        Assert.True(reviewer.HasExplicitId);

        var local = config.Models[1];
        Assert.Equal("ollama-local/qwen3-coder:30b", local.Id);
        Assert.False(local.HasExplicitId);
        Assert.Equal(128_000, local.ContextTokens);
        Assert.False(local.SupportsVision);
    }

    [Fact]
    public void Parse_SubAgentYaml_AutoEnables_When_Models_Configured()
    {
        var file = ConfigFile.Deserialize(
            """
            sub-agents:
              models:
                - name: copilot/model-a
            """)!;
        var config = SubAgentConfigParser.Resolve(file.SubAgents, cliOverride: null);
        Assert.True(config.Enabled);
    }

    [Fact]
    public void Parse_SubAgentYaml_Defaults_Disabled_Without_Models()
    {
        var config = SubAgentConfigParser.Resolve(null, cliOverride: null);
        Assert.False(config.Enabled);
        Assert.Empty(config.Models);
        Assert.Equal(4, config.MaxConcurrent);
        Assert.Equal(25, config.MaxSteps);
        Assert.Equal(TimeSpan.FromSeconds(600), config.DefaultTimeout);
        Assert.Equal(TimeSpan.FromSeconds(1800), config.MaxTimeout);
    }

    [Fact]
    public void Resolve_Activation_Precedence()
    {
        var enabledYaml = ConfigFile.Deserialize("sub-agents:\n  enabled: true")!.SubAgents;
        var disabledYaml = ConfigFile.Deserialize("sub-agents:\n  enabled: false")!.SubAgents;
        var modelsYaml = ConfigFile.Deserialize(
            "sub-agents:\n  models:\n    - name: copilot/a")!.SubAgents;

        Assert.False(SubAgentConfigParser.Resolve(enabledYaml, cliOverride: false).Enabled);
        Assert.True(SubAgentConfigParser.Resolve(disabledYaml, cliOverride: true).Enabled);
        Assert.True(SubAgentConfigParser.Resolve(modelsYaml, cliOverride: null).Enabled);
        Assert.False(SubAgentConfigParser.Resolve(null, cliOverride: false).Enabled);
        Assert.True(SubAgentConfigParser.Resolve(null, cliOverride: true).Enabled);
    }

    [Theory]
    [InlineData("sub-agents:\n  max-concurrent: 0", "max-concurrent")]
    [InlineData("sub-agents:\n  default-timeout: 0", "default-timeout")]
    [InlineData("sub-agents:\n  max-timeout: 0", "max-timeout")]
    [InlineData("sub-agents:\n  default-timeout: 900\n  max-timeout: 60", "max-timeout")]
    [InlineData("sub-agents:\n  max-steps: 0", "max-steps")]
    [InlineData("sub-agents:\n  models:\n    - id: x", "name")]
    [InlineData("sub-agents:\n  models:\n    - name: a\n    - name: A", "Duplicate")]
    [InlineData("sub-agents:\n  models:\n    - name: a\n      max-steps: 0", "max-steps")]
    [InlineData("sub-agents:\n  models:\n    - name: a\n      context-tokens: nope", "context-tokens")]
    [InlineData("sub-agents:\n  models:\n    - name: a\n      retain-tokens: 0", "retain-tokens")]
    [InlineData("sub-agents:\n  models:\n    - name: a\n      reasoning: ultra", "reasoning")]
    public void Resolve_Invalid_Values_Throw_With_Key(string yaml, string expectedKey)
    {
        var file = ConfigFile.Deserialize(yaml)!;
        var ex = Assert.Throws<ArgumentException>(() =>
            SubAgentConfigParser.Resolve(file.SubAgents, cliOverride: null));
        Assert.Contains(expectedKey, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Resolve_Explicit_Ids_Are_Case_Insensitive_Unique()
    {
        var file = ConfigFile.Deserialize(
            """
            sub-agents:
              models:
                - id: review
                  name: copilot/a
                - id: REVIEW
                  name: copilot/b
            """)!;
        var ex = Assert.Throws<ArgumentException>(() =>
            SubAgentConfigParser.Resolve(file.SubAgents, cliOverride: null));
        Assert.Contains("Duplicate", ex.Message, StringComparison.Ordinal);
        Assert.Contains("REVIEW", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildModelCatalog_Carries_Overrides()
    {
        var file = ConfigFile.Deserialize(SubAgentYaml)!;
        var config = SubAgentConfigParser.Resolve(file.SubAgents, cliOverride: null);
        var catalog = SubAgentConfigParser.BuildModelCatalog(config);
        var reviewer = catalog.Single(m => m.Id == "reviewer");

        Assert.Equal("copilot/claude-sonnet-4.6", config.Models[0].ModelName);
        Assert.Equal("Thorough code review.", reviewer.Description);
        Assert.Equal(200_000, reviewer.ContextWindow);
        Assert.Equal(ReasoningEffortLevel.High, reviewer.ReasoningEffort);
        Assert.Equal(30, reviewer.MaxSteps);
        Assert.Equal(16_000, reviewer.CompactionRetainTokens);
        Assert.True(reviewer.SupportsVision);
    }

    [Fact]
    public void CliOptions_Flags_Override_SubAgent_Activation_LastWins()
    {
        var file = ConfigFile.Deserialize(SubAgentYaml)!;
        var config = new ConfigLoadResult("/x/config.yaml", "/x", file);

        var off = CliOptions.Parse(["--no-sub-agents", "chat"], null, null, config)!;
        Assert.False(off.SubAgents.Enabled);
        Assert.Equal(2, off.SubAgents.Models.Count); // catalog preserved even while disabled

        var on = CliOptions.Parse(["--sub-agents", "chat"], null, null, config)!;
        Assert.True(on.SubAgents.Enabled);

        var lastWins = CliOptions.Parse(
            ["--sub-agents", "--no-sub-agents", "chat"], null, null, config)!;
        Assert.False(lastWins.SubAgents.Enabled);

        var reversed = CliOptions.Parse(
            ["--no-sub-agents", "--sub-agents", "chat"], null, null, config)!;
        Assert.True(reversed.SubAgents.Enabled);
    }

    [Fact]
    public void CliOptions_Without_Config_Has_Disabled_SubAgents()
    {
        var options = CliOptions.Parse(["chat"], null)!;
        Assert.False(options.SubAgents.Enabled);
        Assert.Empty(options.SubAgents.Models);

        var forced = CliOptions.Parse(["--sub-agents", "chat"], null)!;
        Assert.True(forced.SubAgents.Enabled);
        Assert.Empty(forced.SubAgents.Models); // uses main model
    }

    [Fact]
    public void ConfigFile_ToCliArgs_Does_Not_Include_SubAgents()
    {
        var file = ConfigFile.Deserialize(SubAgentYaml)!;
        Assert.DoesNotContain(file.ToCliArgs(), a => a.Contains("sub-agent", StringComparison.Ordinal));
    }

    [Fact]
    public void ConfigFile_Validate_Rejects_Invalid_SubAgent_Config()
    {
        var path = Path.Combine(Path.GetTempPath(), "subagent-config-" + Guid.NewGuid().ToString("N") + ".yaml");
        File.WriteAllText(path, "sub-agents:\n  max-concurrent: 0\n");
        try
        {
            var ex = Assert.Throws<ArgumentException>(() => ConfigFile.LoadFromCommandLine(
                ["--config", path, "chat"]));
            Assert.Contains("Invalid --config file", ex.Message, StringComparison.Ordinal);
            Assert.Contains("max-concurrent", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ConfigManager_Show_And_Save_RoundTrip_Preserves_Model_Catalog()
    {
        var dir = Path.Combine(Path.GetTempPath(), "subagent-config-mgr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var configPath = Path.Combine(dir, "config.yaml");
            var file = ConfigFile.Deserialize(SubAgentYaml)!;
            var resolved = SubAgentConfigParser.Resolve(file.SubAgents, cliOverride: null);
            var options = new CliOptions
            {
                ConfigPath = configPath,
                ConfigFileLoaded = true,
                SubAgents = resolved,
                SubAgentsYaml = file.SubAgents
            };
            var console = TestConsoleFactory.Create(width: 240);
            var ui = new ConsoleUi { RenderConsole = console };
            var manager = new ConfigManager(
                options,
                ui,
                new ConfigLoadResult(configPath, dir, file),
                ["--no-sub-agents"]);

            manager.Show();
            Assert.Contains("sub-agents", console.Output, StringComparison.Ordinal);
            Assert.Contains("off", console.Output, StringComparison.Ordinal);
            Assert.Contains("reviewer", console.Output, StringComparison.Ordinal);

            manager.Save(null);
            var yaml = File.ReadAllText(configPath);
            Assert.Contains("sub-agents:", yaml, StringComparison.Ordinal);
            Assert.Contains("reviewer", yaml, StringComparison.Ordinal);
            Assert.Contains("ollama-local/qwen3-coder:30b", yaml, StringComparison.Ordinal);
            Assert.Contains("context-tokens: 200k", yaml, StringComparison.Ordinal);
            Assert.Contains("enabled: false", yaml, StringComparison.Ordinal);

            var roundTrip = ConfigFile.Deserialize(yaml)!;
            Assert.NotNull(roundTrip.SubAgents);
            Assert.Equal(2, roundTrip.SubAgents!.Models!.Count);
            var reResolved = SubAgentConfigParser.Resolve(roundTrip.SubAgents, cliOverride: null);
            Assert.False(reResolved.Enabled);
            Assert.Equal("reviewer", reResolved.Models[0].Id);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void ConfigManager_Save_EnabledWithoutCatalog_Writes_Enabled_Only()
    {
        var dir = Path.Combine(Path.GetTempPath(), "subagent-config-save-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var configPath = Path.Combine(dir, "config.yaml");
            var options = new CliOptions
            {
                ConfigPath = configPath,
                SubAgents = SubAgentConfigParser.Resolve(null, cliOverride: true)
            };
            var console = TestConsoleFactory.Create(width: 200);
            var manager = new ConfigManager(
                options,
                new ConsoleUi { RenderConsole = console },
                new ConfigLoadResult(configPath, dir, null),
                ["--sub-agents"]);

            manager.Save(null);
            var yaml = File.ReadAllText(configPath);
            Assert.Contains("sub-agents:", yaml, StringComparison.Ordinal);
            Assert.Contains("enabled: true", yaml, StringComparison.Ordinal);
            Assert.DoesNotContain("models:", yaml, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}