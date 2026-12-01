namespace SharpCoder.Cli.Tests;

public class CliOptionsWebToolsTests
{
    [Fact]
    public void Parse_WithOllamaApiKey_EnablesWebTools()
    {
        var options = CliOptions.Parse(new[] { "run", "task" }, "test-key");

        Assert.True(options!.WebToolsEnabled);
        Assert.False(options.NoWebTools);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Parse_WithoutOllamaApiKey_DisablesWebTools(string? key)
    {
        var options = CliOptions.Parse(new[] { "run", "task" }, key);

        Assert.False(options!.WebToolsEnabled);
    }

    [Fact]
    public void Parse_NoWebTools_DisablesWebToolsEvenWithKey()
    {
        var options = CliOptions.Parse(new[] { "run", "--no-web-tools", "task" }, "test-key");

        Assert.True(options!.NoWebTools);
        Assert.False(options.WebToolsEnabled);
    }

    [Fact]
    public void Parse_ShowVersion_DoesNotEnableWebToolsWithoutCredential()
    {
        var options = CliOptions.Parse(new[] { "--version" }, null);

        Assert.True(options!.ShowVersion);
        Assert.False(options.WebToolsEnabled);
    }

    [Fact]
    public void HelpText_DocumentsWebToolFlagAndEnvironment()
    {
        Assert.Contains("--no-web-tools", CliOptions.HelpText);
        Assert.Contains("OLLAMA_WEB_URL", CliOptions.HelpText);
        Assert.Contains("web_search/web_fetch", CliOptions.HelpText);
    }
}
