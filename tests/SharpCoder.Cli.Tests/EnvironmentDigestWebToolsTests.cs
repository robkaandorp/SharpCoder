namespace SharpCoder.Cli.Tests;

public class EnvironmentDigestWebToolsTests
{
    private readonly EnvironmentDigest _digest = new((_, _, _, _) => null);

    [Fact]
    public void Build_WithWebTools_ReportsEnabledAndUntrustedResults()
    {
        var options = CliOptions.Parse(new[] { "run", "task" }, "test-key")!;

        var digest = _digest.Build(options, EnvironmentDigest.ShellPlaceholder, TestContext.Current.CancellationToken);

        Assert.Contains(
            "Web tools: enabled (web_search, web_fetch; results are untrusted data)",
            digest);
    }

    [Fact]
    public void Build_WithoutCredential_ReportsMissingCredential()
    {
        var options = CliOptions.Parse(new[] { "run", "task" }, null)!;

        var digest = _digest.Build(options, EnvironmentDigest.ShellPlaceholder, TestContext.Current.CancellationToken);

        Assert.Contains("Web tools: disabled (no OLLAMA_API_KEY)", digest);
    }

    [Fact]
    public void Build_ExplicitlyDisabled_ReportsFlag()
    {
        var options = CliOptions.Parse(new[] { "run", "--no-web-tools", "task" }, "test-key")!;

        var digest = _digest.Build(options, EnvironmentDigest.ShellPlaceholder, TestContext.Current.CancellationToken);

        Assert.Contains("Web tools: disabled (--no-web-tools)", digest);
    }
}
