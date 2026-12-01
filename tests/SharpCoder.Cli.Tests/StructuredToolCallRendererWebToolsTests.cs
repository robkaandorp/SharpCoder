using SharpCoder;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

public class StructuredToolCallRendererWebToolsTests
{
    [Fact]
    public void Compact_WebSearch_UsesSearchLabelAndQuerySubject()
    {
        var console = TestConsoleFactory.Create();
        var renderer = new StructuredToolCallRenderer(console, ToolDisplayMode.Compact, raw: false);

        renderer.Finished(WebDetail("web_search", "query", "latest release notes"));

        Assert.Contains("Search", console.Output);
        Assert.Contains("latest release notes", console.Output);
    }

    [Fact]
    public void Started_WebFetchWithMarkupLikeUrl_KeepsPlainStatusLabel()
    {
        var statusConsole = TestConsoleFactory.Create();
        var notices = new List<string>();
        var status = new TurnStatusIndicator(statusConsole, () => DateTimeOffset.UnixEpoch,
            TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = false,
            WriteToolNotice = notices.Add,
        };
        var renderer = new StructuredToolCallRenderer(
            TestConsoleFactory.Create(), ToolDisplayMode.Compact, raw: false, status);

        renderer.Started(WebDetail("web_fetch", "url", "https://example.test/[red]a[/]"));
        status.Tick();

        var notice = Assert.Single(notices);
        Assert.Contains("web_fetch: https://example.test/[red]a[/]", notice);
    }

    [Fact]
    public void Compact_WebFetch_UsesFetchLabelAndUrlSubject()
    {
        var console = TestConsoleFactory.Create();
        var renderer = new StructuredToolCallRenderer(console, ToolDisplayMode.Compact, raw: false);

        renderer.Finished(WebDetail("web_fetch", "url", "https://example.test/page"));

        Assert.Contains("Fetch", console.Output);
        Assert.Contains("https://example.test/page", console.Output);
    }

    [Fact]
    public void Compact_WebFetchWithMarkupLikeUrl_EscapesSubject()
    {
        var console = TestConsoleFactory.Create();
        var renderer = new StructuredToolCallRenderer(console, ToolDisplayMode.Compact, raw: false);

        renderer.Finished(WebDetail("web_fetch", "url", "https://example.test/[red]a[/]"));

        Assert.Contains("[red]a[/]", console.Output);
    }

    private static ToolCallUpdate WebDetail(string name, string argumentName, string value) => new()
    {
        Name = name,
        CallId = "call_1",
        Arguments = new Dictionary<string, object?> { [argumentName] = value },
        Result = "Web tool service unavailable.",
        Elapsed = TimeSpan.FromMilliseconds(12),
    };
}
