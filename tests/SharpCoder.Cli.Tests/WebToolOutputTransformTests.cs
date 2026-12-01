namespace SharpCoder.Cli.Tests;

public class WebToolOutputTransformTests
{
    [Fact]
    public async Task ApplyAsync_CleanField_IsReturnedUnchanged()
    {
        const string value = "Title: naïve — 検索\r\nsecond\tline";

        var result = await WebToolOutputTransform.ApplyAsync(value, TestContext.Current.CancellationToken);

        Assert.Equal(value, result);
    }

    [Fact]
    public async Task ApplyAsync_RemovesTerminalEscapesAndControlCharacters()
    {
        const string value = "a\u001B[31mred\u001Bb\u0000c\u007Fd\u0085e\u2028f";

        var result = await WebToolOutputTransform.ApplyAsync(value, TestContext.Current.CancellationToken);

        // U+2028 is a separator, not a control character, so it is intentionally preserved.
        Assert.Equal("a[31mredbcde\u2028f", result);
    }

    [Fact]
    public async Task ApplyAsync_EmptyField_RemainsSuccessfulTransform()
    {
        var result = await WebToolOutputTransform.ApplyAsync(string.Empty, TestContext.Current.CancellationToken);

        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public async Task ApplyAsync_CancelledToken_Propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WebToolOutputTransform.ApplyAsync("clean text", cts.Token));
    }

    [Fact]
    public async Task ApplyAsync_LargeFieldWithLateControl_PreservesAllOtherText()
    {
        var value = new string('x', 5000) + "\u0007" + new string('y', 5000);

        var result = await WebToolOutputTransform.ApplyAsync(value, TestContext.Current.CancellationToken);

        Assert.Equal(new string('x', 5000) + new string('y', 5000), result);
    }
}
