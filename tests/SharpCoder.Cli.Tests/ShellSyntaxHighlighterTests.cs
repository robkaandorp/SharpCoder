namespace SharpCoder.Cli.Tests;

public class ShellSyntaxHighlighterTests
{
    [Fact]
    public void Highlight_ColorsCommandsFlagsStringsAndOperators()
    {
        var markup = ShellSyntaxHighlighter.Highlight("git status --short && echo \"ok\"");

        Assert.Contains("[bold cyan]git[/]", markup);
        Assert.Contains("[yellow]--short[/]", markup);
        Assert.Contains("[magenta]&&[/]", markup);
        Assert.Contains("[bold cyan]echo[/]", markup);
        Assert.Contains("[green]\"ok\"[/]", markup);
    }

    [Fact]
    public void Highlight_EscapesBracketsSoCommandsCannotInjectMarkup()
    {
        var markup = ShellSyntaxHighlighter.Highlight("echo [hello] && [red]");

        Assert.Contains("[[hello]]", markup);
        Assert.Contains("[[red]]", markup);
        Assert.Contains("[magenta]&&[/]", markup);
    }

    [Fact]
    public void Highlight_EmptyLine_ReturnsEmptyMarkup()
    {
        Assert.Equal(string.Empty, ShellSyntaxHighlighter.Highlight(string.Empty));
    }
}
