using SharpCoder;

namespace SharpCoder.Cli.Tests;

public class CompactionSeparatorTests
{
    [Fact]
    public void Compacted_InteractiveConsole_ShowsRuleBlankLinesAndStatistics()
    {
        var console = TestConsoleFactory.Create(width: 100);
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            ForceCompactionNoticesToRenderConsole = true,
            StatusInteractiveOverride = false,
        };

        ui.Compacted(new CompactionResult(8_000, 2_000, 8, 2));

        var output = console.Output;
        Assert.Contains("context compacted", output);
        Assert.Contains("compacted 8 → 2 messages", output);
        Assert.Contains("8,000 → 2,000 tokens", output);
        Assert.Contains("-75%", output);
        Assert.Contains("─", output); // horizontal rule
        var lines = output.Split('\n');
        Assert.Contains(string.Empty, lines[..2]);  // blank line before the rule
        Assert.Contains(string.Empty, lines[^2..]); // blank line after the summary
    }

    [Fact]
    public void Compacted_RawMode_WritesPlainStderrOnly()
    {
        using var diagnostics = new StringWriter();
        var console = TestConsoleFactory.Create();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Raw,
            RenderConsole = console,
            StatusErrorWriter = diagnostics,
            StatusInteractiveOverride = false,
        };

        ui.Compacted(new CompactionResult(8_000, 2_000, 8, 2));

        var text = diagnostics.ToString();
        Assert.Equal(string.Empty, console.Output);
        Assert.Contains("compacted 8 → 2 messages", text);
        // Use the ordinal char overload: xUnit's string DoesNotContain is culture-sensitive,
        // and some cultures treat ESC as an ignorable character that "matches" at position 0.
        Assert.DoesNotContain('\u001B', text);
        Assert.DoesNotContain("[dim]", text);
    }
}
