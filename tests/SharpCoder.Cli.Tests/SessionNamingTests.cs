namespace SharpCoder.Cli.Tests;

public class SessionNamingTests
{
    [Fact]
    public void Generate_LocalTimestamp_UsesInvariantSixDigitFormat()
    {
        var local = new DateTimeOffset(2026, 11, 30, 15, 7, 13, TimeSpan.FromHours(2));

        Assert.Equal("20261130-150713", SessionNaming.Generate(local));
    }

    [Fact]
    public void ValidateExplicit_SafeName_KeepsDisplayAndCanonicalSpelling()
    {
        var name = SessionNaming.ValidateExplicit("My-Session_42");

        Assert.Equal("My-Session_42", name.Canonical);
        Assert.Equal("My-Session_42", name.DisplayName);
        Assert.True(SessionNaming.IsValidFolderName(name.Canonical, out _));
    }

    [Fact]
    public void ValidateExplicit_UnicodeName_StoresUserSpellingAndCanonicalForm()
    {
        var decomposed = "Cafe\u0301";
        var name = SessionNaming.ValidateExplicit(decomposed);

        Assert.Equal(decomposed, name.DisplayName);
        Assert.Equal("Café", name.Canonical);
        Assert.True(SessionNaming.IsValidFolderName(name.Canonical, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("my session")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(".hidden")]
    [InlineData("name.")]
    [InlineData("name ")]
    [InlineData("parent/child")]
    [InlineData("parent\\child")]
    [InlineData("C:drive")]
    [InlineData("name?")]
    [InlineData("bad\u0001name")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("LPT9.log")]
    public void IsValidFolderName_UnsafeName_ReturnsActionableError(string name)
    {
        Assert.False(SessionNaming.IsValidFolderName(name, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void IsValidFolderName_TooLong_IsRejected()
    {
        Assert.False(SessionNaming.IsValidFolderName(new string('a', SessionNaming.MaxLength + 1), out var error));
        Assert.Contains("at most", error, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateExplicit_UnsafeName_ThrowsArgumentException()
    {
        var ex = Assert.Throws<ArgumentException>(() => SessionNaming.ValidateExplicit("my session"));

        Assert.Contains("Invalid session name", ex.Message, StringComparison.Ordinal);
        Assert.Contains("whitespace", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FormatCheckpoint_UsesMonotonicSixDigitPrefix()
    {
        Assert.Equal("000000-initial.json", SessionNaming.FormatCheckpoint(0, "initial"));
        Assert.Equal("000012-pre-compaction.json", SessionNaming.FormatCheckpoint(12, "pre-compaction"));
        Assert.Equal("123456-fork-source.json", SessionNaming.FormatCheckpoint(123_456, "fork-source"));
    }

    [Theory]
    [InlineData(-1)]
    public void FormatCheckpoint_NegativeNumber_Throws(int number)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SessionNaming.FormatCheckpoint(number, "initial"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("with space")]
    [InlineData("../escape")]
    public void FormatCheckpoint_UnsafeSuffix_Throws(string suffix)
    {
        Assert.Throws<ArgumentException>(() => SessionNaming.FormatCheckpoint(1, suffix));
    }
}
