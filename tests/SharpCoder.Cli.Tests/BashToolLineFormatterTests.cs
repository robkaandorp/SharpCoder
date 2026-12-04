using SharpCoder;
using Spectre.Console;

namespace SharpCoder.Cli.Tests;

public class BashToolLineFormatterTests
{
    [Theory]
    [InlineData(60)]
    [InlineData(80)]
    [InlineData(120)]
    [InlineData(200)]
    public void BusyAndCompleted_UseTheSameWidthAndRightMargin(int width)
    {
        var command = "dotnet build SharpCoder.slnx --configuration Release";

        var busy = BashToolLineFormatter.Busy(
            TimeSpan.FromMilliseconds(1400), 120000, true, command, width, "⠋");
        var completed = BashToolLineFormatter.Completed(
            "[green]✓[/]", "Bash",
            new ToolCallFacts { TimeoutMs = 120000, TimeoutIsDefault = true, ExitCode = 0 },
            new Dictionary<string, object?> { ["command"] = command },
            "1.4s", width);

        Assert.Equal(Math.Max(40, width - 1), ToolDisplayFormatters.CellWidth(busy.SummaryPlain));
        Assert.Equal(width, ToolDisplayFormatters.CellWidth(
            Markup.Remove(completed.SummaryMarkup)));
        Assert.True(ToolDisplayFormatters.CellWidth(busy.CommandPlain) < width);
        Assert.Contains("running", busy.SummaryPlain);
        Assert.Contains("exit 0", completed.SummaryMarkup);
        Assert.Contains("running", busy.SummaryAnsi);
        Assert.Contains("2m (default) timeout", busy.SummaryPlain);
        Assert.Contains("2m (default) timeout", completed.SummaryMarkup);
        Assert.StartsWith("dotnet build", busy.CommandPlain.TrimStart(), StringComparison.Ordinal);
    }

    [Fact]
    public void LongCommand_IsClippedToOneRow()
    {
        var command = "sleep " + new string('x', 300);

        var lines = BashToolLineFormatter.Busy(
            TimeSpan.Zero, 5000, false, command, 80, "⠋");

        Assert.DoesNotContain('\n', lines.SummaryPlain);
        Assert.DoesNotContain('\n', lines.CommandPlain);
        Assert.True(ToolDisplayFormatters.CellWidth(lines.CommandPlain) < 80);
        Assert.Contains("…", lines.CommandPlain);
        Assert.Contains("5s timeout", lines.SummaryPlain);
        Assert.DoesNotContain("(default)", lines.SummaryPlain);
    }

    [Fact]
    public void BusyCommand_EscapesSpectreMarkupLikeTheCompletedResult()
    {
        const string command = "echo [hello] && [red]";

        var lines = BashToolLineFormatter.Busy(
            TimeSpan.Zero, 5000, false, command, 80, "⠋");

        Assert.Contains("echo [hello] && [red]", lines.CommandPlain);
        Assert.Contains("echo [hello] && [red]", lines.CommandAnsi);
        Assert.DoesNotContain("[[hello]]", lines.CommandAnsi);
        Assert.DoesNotContain("[[red]]", lines.CommandAnsi);
        Assert.Equal(lines.CommandPlain.Length,
            System.Text.RegularExpressions.Regex.Replace(
                lines.CommandAnsi, "\x1b\\[[0-9;]*m", string.Empty).Length);
    }

    [Fact]
    public void Refused_UsesRefusedStateInsteadOfAnExitCode()
    {
        var refused = BashToolLineFormatter.Completed(
            "[red]✗[/]", "Bash",
            new ToolCallFacts { TimeoutMs = 120000, TimeoutIsDefault = true, Refused = true },
            new Dictionary<string, object?> { ["command"] = "Remove-Item -Recurse -Force $HOME" },
            "1ms", 100);

        Assert.Contains("refused", refused.SummaryMarkup);
        Assert.Contains("refused", refused.SummaryPlain);
        Assert.DoesNotContain("exit", refused.SummaryPlain);
        Assert.Contains("✗", refused.SummaryMarkup);
    }

    [Fact]
    public void ErrorAndTimeout_UseFinalStates()
    {
        var error = BashToolLineFormatter.Completed(
            "[red]✗[/]", "Bash",
            new ToolCallFacts { TimeoutMs = 5000, TimeoutIsDefault = false, ExitCode = 2 },
            new Dictionary<string, object?> { ["command"] = "false" },
            "8ms", 80);
        var timedOut = BashToolLineFormatter.Completed(
            "[red]✗[/]", "Bash",
            new ToolCallFacts { TimeoutMs = 5000, TimeoutIsDefault = false, TimedOut = true },
            new Dictionary<string, object?> { ["command"] = "sleep 10" },
            "5s", 80);

        Assert.Contains("✗", error.SummaryMarkup);
        Assert.Contains("exit 2", error.SummaryMarkup);
        Assert.Contains("timed out", timedOut.SummaryMarkup);
        Assert.Equal(80, ToolDisplayFormatters.CellWidth(Markup.Remove(error.SummaryMarkup)));
        Assert.Equal(80, ToolDisplayFormatters.CellWidth(Markup.Remove(timedOut.SummaryMarkup)));
    }

    [Fact]
    public void Busy_FormatsSubSecondAndMultiMinuteElapsedTime()
    {
        var subSecond = BashToolLineFormatter.Busy(
            TimeSpan.FromMilliseconds(820), 120000, true, "sleep 10", 100, "⠋");
        var multiMinute = BashToolLineFormatter.Busy(
            TimeSpan.FromSeconds(124), 120000, true, "sleep 180", 100, "⠋");

        Assert.Contains("820ms · running", subSecond.SummaryPlain, StringComparison.Ordinal);
        Assert.Contains("2m4s · running", multiMinute.SummaryPlain, StringComparison.Ordinal);
        Assert.DoesNotContain("124s", multiMinute.SummaryPlain, StringComparison.Ordinal);
    }
}
