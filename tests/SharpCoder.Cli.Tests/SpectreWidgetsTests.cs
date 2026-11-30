using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

public class SpectreWidgetsTests
{
    [Fact]
    public void WriteMarkupLine_RendersMarkupWidgetAndLineBreak()
    {
        var console = TestConsoleFactory.Create(width: 80);

        SpectreWidgets.WriteMarkupLine(console, "[green]ok[/]");

        Assert.Contains("ok", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("[green]", console.Output, StringComparison.Ordinal);
        Assert.EndsWith("\n", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void WritePlainLine_EscapesSpectreMarkup()
    {
        var console = TestConsoleFactory.Create(width: 80);

        SpectreWidgets.WritePlainLine(console, "[red]literal[/]");

        Assert.Contains("[red]literal[/]", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void WriteTextLine_PreservesLiteralTextAndLineBreaks()
    {
        var console = TestConsoleFactory.Create(width: 80);

        SpectreWidgets.WriteTextLine(console, "line one\nline [red]two[/]");

        Assert.Contains("line one", console.Output, StringComparison.Ordinal);
        Assert.Contains("line [red]two[/]", console.Output, StringComparison.Ordinal);
        Assert.EndsWith("\n", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void WriteWidgetLine_RendersWidgetFollowedByLineBreak()
    {
        var console = TestConsoleFactory.Create(width: 80);

        SpectreWidgets.WriteWidgetLine(console, new Text("widget"));

        Assert.Equal("widget\n", console.Output);
    }

    [Fact]
    public void WriteRaw_AnsiConsole_EmitsExactControlFrame()
    {
        var console = TestConsoleFactory.Create(width: 80);
        console.EmitAnsiSequences = true;
        console.Profile.Capabilities.Ansi = true;

        SpectreWidgets.WriteRaw(console, "\x1b[31mX\x1b[0m\r");

        Assert.Equal("\x1b[31mX\x1b[0m\r", console.Output);
    }

    [Fact]
    public void WriteRaw_NonAnsiConsole_StripsEscapeSequences()
    {
        var console = TestConsoleFactory.Create(width: 80);
        console.Profile.Capabilities.Ansi = false;

        SpectreWidgets.WriteRaw(console, "\x1b[31mX\x1b[0m\r");

        Assert.Equal("X\r", console.Output);
        Assert.DoesNotContain('\u001B', console.Output);
    }

    [Fact]
    public void WriteRaw_RecordingConsoleWithAnsiCapability_PreservesRawFrame()
    {
        var console = TestConsoleFactory.Create(width: 80);
        console.Profile.Capabilities.Ansi = true;

        SpectreWidgets.WriteRaw(console, "\x1b[2m\rframe\r");

        Assert.Equal("\x1b[2m\rframe\r", console.Output);
    }

    [Fact]
    public void CreatePlainTextConsole_WritesLiteralTextWidgetWithoutAnsi()
    {
        using var writer = new StringWriter();
        var console = SpectreWidgets.CreatePlainTextConsole(writer);

        SpectreWidgets.WriteTextLine(console, "[red]literal[/]");

        Assert.Equal("[red]literal[/]" + Environment.NewLine, writer.ToString());
        Assert.DoesNotContain('\u001B', writer.ToString());
    }
}
