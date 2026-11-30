using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

public class CliOptionsEnvFileTests
{
    [Theory]
    [InlineData("--env")]
    [InlineData("-e")]
    public void Parse_EnvOption_StoresPath(string option)
    {
        var options = CliOptions.Parse(["run", option, "secrets.env", "task"])!;

        Assert.Equal("secrets.env", options.EnvFilePath);
        Assert.Equal(0, options.EnvFileAppliedVariables);
        Assert.Equal(0, options.EnvFileSkippedVariables);
    }

    [Fact]
    public void Parse_AssignmentForm_StoresPath()
    {
        var options = CliOptions.Parse(["--env=secrets.env", "run", "task"])!;

        Assert.Equal("secrets.env", options.EnvFilePath);
    }

    [Fact]
    public void Parse_WithAppliedEnvFileResult_StoresResolvedPathAndCounts()
    {
        var result = new EnvFileLoadResult("/resolved/secrets.env", AppliedCount: 3, SkippedExistingCount: 1);

        var options = CliOptions.Parse(
            ["run", "--env", "secrets.env", "task"],
            ollamaApiKey: "from-file",
            envFile: result)!;

        Assert.Equal("/resolved/secrets.env", options.EnvFilePath);
        Assert.Equal(3, options.EnvFileAppliedVariables);
        Assert.Equal(1, options.EnvFileSkippedVariables);
        Assert.True(options.WebToolsEnabled);
    }

    [Fact]
    public void Parse_DuplicateEnvOption_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            CliOptions.Parse(["--env", "one.env", "--env=two.env", "run", "task"]));
    }

    [Fact]
    public void Parse_MissingOrEmptyEnvPath_Throws()
    {
        Assert.Contains("Missing value", Assert.Throws<ArgumentException>(
            () => CliOptions.Parse(["run", "--env"])).Message, StringComparison.Ordinal);
        Assert.Contains("non-empty", Assert.Throws<ArgumentException>(
            () => CliOptions.Parse(["--env=", "run", "task"])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void HelpText_DocumentsEnvFileOptionAndPrecedence()
    {
        Assert.Contains("-e, --env <file>", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("--env=<file>", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("Existing non-blank process", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("take precedence", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("OLLAMA_API_KEY", CliOptions.HelpText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShowConfiguration_IncludesEnvFileSummaryWithoutValues()
    {
        var console = TestConsoleFactory.Create(width: 140);
        var ui = new ConsoleUi { RenderConsole = console };
        var options = CliOptions.Parse(
            ["run", "--env", "secrets.env", "task"],
            ollamaApiKey: null,
            envFile: new EnvFileLoadResult("/resolved/secrets.env", 2, 1))!;

        await using var factory = new AgentFactory(options, ui);
        factory.ShowConfiguration();

        Assert.Contains("Env file", console.Output, StringComparison.Ordinal);
        Assert.Contains("/resolved/secrets.env", console.Output, StringComparison.Ordinal);
        Assert.Contains("2 applied", console.Output, StringComparison.Ordinal);
        Assert.Contains("1 existing kept", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("GH_TOKEN=", console.Output, StringComparison.Ordinal);
    }
}
