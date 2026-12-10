namespace SharpCoder.Cli.Tests.Ssh;

public sealed class TerminalSanitizerTests
{
    [Fact]
    public void SanitizeForDisplay_StripsAnsiCsiOscAndBidiControls()
    {
        var input = "hello\x1b[31m red\x1b[0m \x1b]0;title\x07\u202Eevil\u202C\r\nworld\t!";
        var sanitized = TerminalSanitizer.SanitizeForDisplay(input, preserveNewlines: false);
        Assert.Equal("hello red evil  world !", sanitized);
    }

    [Fact]
    public void SanitizeForDisplay_PreservesNewlinesWhenRequested()
    {
        var input = "line1\r\nline2\x1b[2K\nline3";
        var sanitized = TerminalSanitizer.SanitizeForDisplay(input, preserveNewlines: true);
        Assert.Equal("line1\nline2\nline3", sanitized);
    }

    [Fact]
    public void SanitizeSingleLine_TruncatesWithEllipsis()
    {
        Assert.Equal("abcdef…", TerminalSanitizer.SanitizeSingleLine("abcdefghijk", 7));
        Assert.Equal("…", TerminalSanitizer.SanitizeSingleLine("abc", 1));
    }

    [Fact]
    public void RenderVisibleEscapes_RendersControlsAndBidiVisiblyWithoutStripping()
    {
        var input = "echo \x1b[31mhi\r\t\u202e\nnext";
        var rendered = TerminalSanitizer.RenderVisibleEscapes(input, out var hadControls);
        Assert.True(hadControls);
        Assert.Equal("echo \\x1b[31mhi\\r\\t\\u202e\nnext", rendered);
    }

    [Fact]
    public void RenderVisibleEscapes_CleanMultilineInputSetsFlagFalse()
    {
        var input = "ls -la\npwd";
        var rendered = TerminalSanitizer.RenderVisibleEscapes(input, out var hadControls);
        Assert.False(hadControls);
        Assert.Equal(input, rendered);
    }
}
