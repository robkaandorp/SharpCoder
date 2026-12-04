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
    public void ShowSessionArtifacts_RendersBoundedTableAndUntrustedNoticeThroughWidget()
    {
        var console = TestConsoleFactory.Create(width: 160);
        var ui = new ConsoleUi { RenderConsole = console };
        var result = new SessionArtifactListResult(
        [
            new SessionArtifactEntry("plan [draft].md", 1234, new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero)),
        ],
        Truncated: true,
        Warning: "Some artifact metadata was unreadable and omitted.");

        ui.ShowSessionArtifacts(result);

        Assert.Contains("plan [draft].md", console.Output, StringComparison.Ordinal);
        Assert.Contains("1,234", console.Output, StringComparison.Ordinal);
        Assert.Contains("untrusted data", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("truncated", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Some artifact metadata", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("[dim]", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowSessionCheckpoints_RendersBoundedMetadataAndUntrustedNotice()
    {
        var console = TestConsoleFactory.Create(width: 180);
        var ui = new ConsoleUi { RenderConsole = console };
        var result = new SessionCheckpointListResult(
        [
            new SessionCheckpointEntry(
                1,
                "pre-compaction",
                "compacted",
                new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero),
                "000001-pre [draft].json",
                2048,
                "Threshold",
                10,
                4,
                60,
                null),
        ],
        Truncated: true,
        Warning: "Some checkpoint metadata was unreadable and omitted.");

        ui.ShowSessionCheckpoints(result);

        Assert.Contains("000001", console.Output, StringComparison.Ordinal);
        Assert.Contains("000001-pre [draft].json", console.Output, StringComparison.Ordinal);
        Assert.Contains("compacted", console.Output, StringComparison.Ordinal);
        Assert.Contains("2,048", console.Output, StringComparison.Ordinal);
        Assert.Contains("untrusted data", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("truncated", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Some checkpoint metadata", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("[dim]", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowSessionPruneResult_RendersCountsAndNothingPrunedNotice()
    {
        var console = TestConsoleFactory.Create(width: 140);
        var ui = new ConsoleUi { RenderConsole = console };
        var result = new SessionPruneResult(0, 0, 0, 0, "No retention policy is configured.");

        ui.ShowSessionPruneResult(result);

        Assert.Contains("Checkpoint files deleted", console.Output, StringComparison.Ordinal);
        Assert.Contains("Nothing was pruned", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("No retention policy", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("[dim]", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowResult_StartsWithBlankLineAndGreyRuleBeforeStatusAndStats()
    {
        var console = TestConsoleFactory.Create(width: 60);
        var ui = new ConsoleUi { RenderConsole = console };
        var session = SharpCoder.AgentSession.Create("result-session");
        var result = new SharpCoder.AgentResult { Status = "Success", Message = "done", ModelId = "test/model", ToolCallCount = 1 };

        ui.ShowResult(result, session);

        var lines = console.Output.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        // Blank line, full-width dark grey rule, then the three outcome rows and one trailing blank line.
        Assert.Equal(string.Empty, lines[0]);
        Assert.Equal(new string('─', 60), lines[1]);
        Assert.Contains("✓ Success", lines[2], StringComparison.Ordinal);
        Assert.Contains("model: test/model", lines[2], StringComparison.Ordinal);
        Assert.StartsWith("turn: in", lines[3], StringComparison.Ordinal);
        Assert.Contains("1 tool call(s)", lines[3], StringComparison.Ordinal);
        Assert.StartsWith("session: in", lines[4], StringComparison.Ordinal);
        Assert.Equal(string.Empty, lines[5]);
    }

    [Fact]
    public void ShowResult_NonSuccess_OutcomeIsAlsoSeparatedByRule()
    {
        var console = TestConsoleFactory.Create(width: 40);
        var ui = new ConsoleUi { RenderConsole = console };
        var session = SharpCoder.AgentSession.Create("result-session");

        ui.ShowResult(new SharpCoder.AgentResult { Status = "Failed", Message = "boom" }, session);

        var lines = console.Output.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        Assert.Equal(string.Empty, lines[0]);
        Assert.Equal(new string('─', 40), lines[1]);
        Assert.Contains("✗ Failed", lines[2], StringComparison.Ordinal);
        Assert.Contains("boom", lines[3], StringComparison.Ordinal);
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
