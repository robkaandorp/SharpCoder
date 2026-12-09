using System;
using SharpCoder;

namespace SharpCoder.Tests;

public class RuntimeDurationFormatterTests
{
    [Theory]
    [InlineData(-5, "0ms")]
    [InlineData(0, "0ms")]
    [InlineData(0.9, "0ms")]
    [InlineData(1, "1ms")]
    [InlineData(42, "42ms")]
    [InlineData(820, "820ms")]
    [InlineData(999, "999ms")]
    [InlineData(1000, "1s")]
    [InlineData(1400, "1.4s")]
    [InlineData(12000, "12s")]
    [InlineData(59940, "59.9s")]
    [InlineData(59960, "1m")]
    [InlineData(60000, "1m")]
    [InlineData(125000, "2m5s")]
    [InlineData(3599960, "1h")]
    [InlineData(3600000, "1h")]
    [InlineData(3900000, "1h5m")]
    [InlineData(90000000, "25h")]
    public void FormatDuration_HandlesAllBoundariesWithoutZeroPadding(double ms, string expected)
    {
        var duration = TimeSpan.FromMilliseconds(ms);
        Assert.Equal(expected, RuntimeDurationFormatter.FormatDuration(duration));
    }

    [Theory]
    [InlineData(0, "0ms")]
    [InlineData(-1000, "0ms")]
    [InlineData(820, "820ms")]
    [InlineData(59960, "1m")]
    [InlineData(125000, "2m5s")]
    [InlineData(3900000, "1h5m")]
    public void FormatElapsedGap_Under24h_MatchesFormatDuration(double ms, string expected)
    {
        Assert.Equal(expected, RuntimeDurationFormatter.FormatElapsedGap(TimeSpan.FromMilliseconds(ms)));
    }

    [Fact]
    public void FormatElapsedGap_RollsOverCleanlyToDays()
    {
        // 23h59m29s stays under 24h
        Assert.Equal("23h59m", RuntimeDurationFormatter.FormatElapsedGap(
            new TimeSpan(0, 23, 59, 29)));

        // 23h59m30s rounds up to 24h -> 1d
        Assert.Equal("1d", RuntimeDurationFormatter.FormatElapsedGap(
            new TimeSpan(0, 23, 59, 30)));

        // 25h -> 1d1h
        Assert.Equal("1d1h", RuntimeDurationFormatter.FormatElapsedGap(
            TimeSpan.FromHours(25)));

        // 3d4h -> 3d4h
        Assert.Equal("3d4h", RuntimeDurationFormatter.FormatElapsedGap(
            new TimeSpan(3, 4, 0, 0)));

        // FormatDuration still preserves 25h for tool/turn durations
        Assert.Equal("25h", RuntimeDurationFormatter.FormatDuration(TimeSpan.FromHours(25)));
    }
}
