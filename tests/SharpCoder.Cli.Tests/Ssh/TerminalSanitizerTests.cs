namespace SharpCoder.Cli.Tests.Ssh;

public sealed class TerminalSanitizerTests
{
    [Fact]
    public void SanitizeForDisplay_StripsAnsiCsiOscC1AndBidiControls()
    {
        var input = "hello\x1b[31m red\x1b[0m \x1b]0;title\x07\u009d0;c1osc\u009c\u0090dcs-body\u009c\u202Eevil\u202C\r\nworld\t!";
        var sanitized = TerminalSanitizer.SanitizeForDisplay(input, preserveNewlines: false);
        Assert.Equal("hello red evil world !", sanitized);
    }

    [Fact]
    public void SanitizeForDisplay_NormalizesUnicodeLineSeparators()
    {
        var input = "line1\u2028line2\u2029line3";
        Assert.Equal("line1 line2 line3", TerminalSanitizer.SanitizeForDisplay(input, preserveNewlines: false));
        Assert.Equal("line1\nline2\nline3", TerminalSanitizer.SanitizeForDisplay(input, preserveNewlines: true));
    }

    [Fact]
    public void SanitizeForDisplay_PreservesNewlinesWhenRequested()
    {
        var input = "line1\r\nline2\x1b[2K\nline3";
        var sanitized = TerminalSanitizer.SanitizeForDisplay(input, preserveNewlines: true);
        Assert.Equal("line1\nline2\nline3", sanitized);
    }

    [Fact]
    public void SanitizeSingleLine_ClipsWithoutSplittingSurrogatePairs()
    {
        Assert.Equal("abcdef…", TerminalSanitizer.SanitizeSingleLine("abcdefghijk", 7));
        Assert.Equal("…", TerminalSanitizer.SanitizeSingleLine("abc", 1));

        // "ab😀cd" has UTF-16 length 6: a(0) b(1) hi(2) lo(3) c(4) d(5)
        // maxChars=4 -> limit=3 would land between hi(2) and lo(3), so it must back off to "ab…"
        var clipped = TerminalSanitizer.SanitizeSingleLine("ab\U0001F600cd", 4);
        Assert.Equal("ab…", clipped);
        Assert.DoesNotContain(clipped, char.IsSurrogate);
    }

    [Fact]
    public void RenderVisibleEscapes_UnambiguouslySeparatesLiteralBackslashesFromRealControls()
    {
        var input = "echo \\x1b \x1b[31mhi\r\t\u202e\nnext";
        var rendered = TerminalSanitizer.RenderVisibleEscapes(input, out var hadControls);
        Assert.True(hadControls);
        Assert.Equal("echo \\\\x1b \\x1b[31mhi\\r\\t\\u202e\nnext", rendered);
    }

    [Fact]
    public void RenderVisibleEscapes_CleanMultilineInputReturnsVerbatimWithFlagFalse()
    {
        var input = "ls -la \\foo\npwd";
        var rendered = TerminalSanitizer.RenderVisibleEscapes(input, out var hadControls);
        Assert.False(hadControls);
        Assert.Equal(input, rendered);
    }
}
