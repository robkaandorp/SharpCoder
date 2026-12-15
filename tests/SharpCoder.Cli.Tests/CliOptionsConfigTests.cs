using ReasoningEffortLevel = Microsoft.Extensions.AI.ReasoningEffort;

namespace SharpCoder.Cli.Tests;

public class CliOptionsConfigTests
{
    private const string FullConfigYaml =
        """
        env: .env
        model:
          name: copilot/from-config
          reasoning: high
          max-steps: 40
          context-tokens: 1m
          retain-tokens: 32k
        markdown: raw
        verbose: true
        bash: true
        read-only: true
        shell: pwsh
        bash-timeout: 45000
        no-env-context: true
        no-web-tools: true
        confirm-tools: never
        show-cursor: true
        """;

    [Fact]
    public void Parse_ConfigOptionForms_StorePath()
    {
        var separate = CliOptions.Parse(
            ["--config", "work.yaml", "chat"],
            ollamaApiKey: null)!;
        var assigned = CliOptions.Parse(
            ["--config=work.yaml", "chat"],
            ollamaApiKey: null)!;

        Assert.Equal("work.yaml", separate.ConfigPath);
        Assert.Equal("work.yaml", assigned.ConfigPath);
        Assert.False(separate.ConfigFileLoaded);
        Assert.False(assigned.ConfigFileLoaded);
    }

    [Fact]
    public void Parse_WithConfigLoadResult_StoresResolvedPathAndLoadedState()
    {
        var loaded = new ConfigLoadResult(
            "/resolved/config.yaml",
            "/resolved",
            new ConfigFile { Env = ".env" });
        var missing = new ConfigLoadResult(
            "/resolved/missing.yaml",
            "/resolved",
            null);
        string[] args = ["--config", "work.yaml", "chat"];

        var loadedOptions = CliOptions.Parse(args, null, null, loaded)!;
        var missingOptions = CliOptions.Parse(args, null, null, missing)!;

        Assert.Equal("/resolved/config.yaml", loadedOptions.ConfigPath);
        Assert.True(loadedOptions.ConfigFileLoaded);
        Assert.Equal("/resolved/missing.yaml", missingOptions.ConfigPath);
        Assert.False(missingOptions.ConfigFileLoaded);
    }

    [Fact]
    public void Parse_DuplicateConfigOption_Throws()
    {
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(
            ["--config", "one.yaml", "--config=two.yaml", "chat"],
            ollamaApiKey: null));
    }

    [Fact]
    public void Parse_MissingOrEmptyConfigPath_Throws()
    {
        Assert.Contains("Missing value", Assert.Throws<ArgumentException>(() =>
            CliOptions.Parse(["chat", "--config"], ollamaApiKey: null)).Message, StringComparison.Ordinal);
        Assert.Contains("non-empty", Assert.Throws<ArgumentException>(() =>
            CliOptions.Parse(["--config=", "chat"], ollamaApiKey: null)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfigArgs_WithoutCliOverrides_BecomeEffectiveDefaults()
    {
        var file = ConfigFile.Deserialize(FullConfigYaml)!;
        var args = file.ToCliArgs().Concat(["chat"]).ToArray();

        var options = CliOptions.Parse(args, "api-key", null, null)!;

        Assert.Equal("copilot/from-config", options.Model);
        Assert.Equal(ReasoningEffortLevel.High, options.ReasoningEffort!.Value);
        Assert.Equal(40, options.MaxSteps);
        Assert.Equal(1_000_000, options.ContextTokens!.Value);
        Assert.Equal(32_000, options.RetainTokens!.Value);
        Assert.Equal(MarkdownMode.Raw, options.Markdown);
        Assert.True(options.VerboseToolResults);
        Assert.True(options.EnableBash);
        Assert.True(options.ReadOnly);
        Assert.Equal(SharpCoder.ShellPreference.Pwsh, options.Shell);
        Assert.Equal(45_000, options.BashTimeoutMs!.Value);
        Assert.True(options.NoEnvContext);
        Assert.True(options.NoWebTools);
        Assert.False(options.WebToolsEnabled);
        Assert.Equal(ToolConfirmationMode.Never, options.ConfirmTools);
        Assert.False(options.HideCursor);
        Assert.Equal(Command.Chat, options.Command);
    }

    [Fact]
    public void ConfigArgs_ExplicitCliFlagsWinOverConfigDefaults()
    {
        var file = ConfigFile.Deserialize(FullConfigYaml)!;
        string[] cliArgs =
        [
            "--model", "copilot/from-cli",
            "--reasoning", "low",
            "--max-steps", "9",
            "--context-tokens", "200k",
            "--retain-tokens", "8k",
            "--markdown", "live",
            "--no-verbose",
            "--no-bash",
            "--writes",
            "--shell", "bash",
            "--bash-timeout", "60000",
            "--env-context",
            "--web-tools",
            "--confirm-tools", "always",
            "--hide-cursor",
            "run",
            "task",
        ];
        var args = file.ToCliArgs().Concat(cliArgs).ToArray();

        var options = CliOptions.Parse(args, "api-key", null, null)!;

        Assert.Equal("copilot/from-cli", options.Model);
        Assert.Equal(ReasoningEffortLevel.Low, options.ReasoningEffort!.Value);
        Assert.Equal(9, options.MaxSteps);
        Assert.Equal(200_000, options.ContextTokens!.Value);
        Assert.Equal(8_000, options.RetainTokens!.Value);
        Assert.Equal(MarkdownMode.Live, options.Markdown);
        Assert.False(options.VerboseToolResults);
        Assert.False(options.EnableBash);
        Assert.False(options.ReadOnly);
        Assert.Equal(SharpCoder.ShellPreference.Bash, options.Shell);
        Assert.Equal(60_000, options.BashTimeoutMs!.Value);
        Assert.False(options.NoEnvContext);
        Assert.False(options.NoWebTools);
        Assert.True(options.WebToolsEnabled);
        Assert.Equal(ToolConfirmationMode.Always, options.ConfirmTools);
        Assert.True(options.HideCursor);
        Assert.Equal(Command.Run, options.Command);
        Assert.Equal("task", options.Task);
    }

    [Fact]
    public void Parse_NegativeOverrideFlags_SelectSafeDefaults()
    {
        var options = CliOptions.Parse(
            ["--compact", "--no-bash", "--writes", "--env-context", "--web-tools", "--hide-cursor", "chat"],
            ollamaApiKey: "api-key")!;

        Assert.False(options.VerboseToolResults);
        Assert.False(options.EnableBash);
        Assert.False(options.ReadOnly);
        Assert.False(options.NoEnvContext);
        Assert.False(options.NoWebTools);
        Assert.True(options.WebToolsEnabled);
        Assert.True(options.HideCursor);
    }

    [Fact]
    public void HelpText_DocumentsConfigSchemaPrecedenceAndCommands()
    {
        Assert.Contains("--config <file>", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("CONFIG FILE", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("model:", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("name:", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("reasoning:", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("max-steps:", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("context-tokens:", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("retain-tokens:", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("/config save [file]", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("single-key y/N prompt", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("no Enter needed", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("repl, session, cli, env, config or default", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("Bare --config", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("k/m suffixes", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("relative to the config file's directory", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("--env overrides it", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("current folder", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("Unknown/duplicate keys", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("--no-bash", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("--config work.yaml chat", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("session-retention-days", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("session-max-checkpoints", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("SHARPCODER_SESSION_RETENTION_DAYS", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("SHARPCODER_SESSION_MAX_CHECKPOINTS", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("/session checkpoints", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("/session prune", CliOptions.HelpText, StringComparison.Ordinal);
    }

    [Fact]
    public void HelpText_ConfigExampleOmitsDefaults()
    {
        Assert.DoesNotContain("max-steps: 25", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.DoesNotContain("context-tokens: 1000000", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.DoesNotContain("retain-tokens: 16000", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.DoesNotContain("markdown: auto", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.DoesNotContain("shell: auto", CliOptions.HelpText, StringComparison.Ordinal);
    }
}
