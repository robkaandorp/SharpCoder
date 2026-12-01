namespace SharpCoder.Cli.Tests;

public class ConsoleUiWidgetTests
{
    [Fact]
    public void ShowBanner_WritesPanelWidgetToInjectedConsole()
    {
        var console = TestConsoleFactory.Create(width: 120);
        var ui = new ConsoleUi { RenderConsole = console };

        ui.ShowBanner("1.2.3");

        Assert.Contains("SharpCoder.Cli", console.Output, StringComparison.Ordinal);
        Assert.Contains("v1.2.3", console.Output, StringComparison.Ordinal);
        Assert.Contains("An autonomous coding agent", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("[bold", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void InfoAndError_WriteMarkupWidgetsToInjectedConsole()
    {
        var console = TestConsoleFactory.Create(width: 120);
        var ui = new ConsoleUi { RenderConsole = console };

        ui.Info("hello [world]");
        ui.Error("bad [input]");

        Assert.Contains("hello [world]", console.Output, StringComparison.Ordinal);
        Assert.Contains("error:", console.Output, StringComparison.Ordinal);
        Assert.Contains("bad [input]", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("[dim]", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void SessionRestored_WritesMarkupWidgetToInjectedConsole()
    {
        var console = TestConsoleFactory.Create(width: 120);
        var ui = new ConsoleUi { RenderConsole = console };
        var session = SharpCoder.AgentSession.Create("restored-session");

        ui.SessionRestored(session);

        Assert.Contains("Restored session", console.Output, StringComparison.Ordinal);
        Assert.Contains("restored-session", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("[green]", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void SessionForked_WritesSourceAndNewIdentityThroughWidget()
    {
        var console = TestConsoleFactory.Create(width: 120);
        var ui = new ConsoleUi { RenderConsole = console };
        var session = SharpCoder.AgentSession.Create("forked-id");
        var info = new ManagedSessionInfo(
            Name: "branch",
            Directory: Path.Combine("home", "sessions", "branch"),
            HomePath: "home",
            HomeSource: SharpCoderHomeSource.CommandLine,
            HistoryEnabled: true,
            Restored: false,
            Warning: null);

        ui.SessionForked(info, session, "review [1]");

        Assert.Contains("Forked session", console.Output, StringComparison.Ordinal);
        Assert.Contains("branch", console.Output, StringComparison.Ordinal);
        Assert.Contains("review [1]", console.Output, StringComparison.Ordinal);
        Assert.Contains("forked-id", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("[green]", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Warning_WritesPlainStderrWidgetAndLeavesRenderedOutputUntouched()
    {
        using var diagnostics = new StringWriter();
        var console = TestConsoleFactory.Create(width: 120);
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            StatusErrorWriter = diagnostics,
        };

        ui.Warning("checkpoint failed [details]");

        var text = diagnostics.ToString();
        Assert.Equal(string.Empty, console.Output);
        Assert.Contains("warning: checkpoint failed [details]", text, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001B', text);
    }

    [Fact]
    public void Compacted_RawMode_WritesPlainDiagnosticsThroughWidgetConsole()
    {
        using var diagnostics = new StringWriter();
        var console = TestConsoleFactory.Create(width: 120);
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Raw,
            RenderConsole = console,
            StatusErrorWriter = diagnostics,
            StatusInteractiveOverride = false,
        };

        ui.Compacted(new SharpCoder.CompactionResult(8_000, 2_000, 8, 2));

        var text = diagnostics.ToString();
        Assert.Equal(string.Empty, console.Output);
        Assert.StartsWith(Environment.NewLine, text, StringComparison.Ordinal);
        Assert.Contains("compacted 8 → 2 messages", text, StringComparison.Ordinal);
        Assert.EndsWith(Environment.NewLine + Environment.NewLine, text, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001B', text);
        Assert.DoesNotContain("[dim]", text, StringComparison.Ordinal);
    }
}
