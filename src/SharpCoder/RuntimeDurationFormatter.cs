using System;
using System.Globalization;

namespace SharpCoder;

/// <summary>
/// Culture-invariant compact duration formatting shared by runtime-context footers and sub-agent
/// tool payloads. Matches the CLI's compact unit style (<c>0ms</c>, <c>820ms</c>, <c>1.4s</c>,
/// <c>2m5s</c>, <c>1h5m</c>, <c>25h</c>) without spaces or zero-padding, plus multi-day formatting
/// for inter-turn gaps.
/// </summary>
internal static class RuntimeDurationFormatter
{
    /// <summary>
    /// Formats a tool, turn, or timeout duration in compact units (<c>0ms</c> .. <c>25h</c>).
    /// Sub-second durations floor to whole milliseconds; 1s–&lt;60s round to one decimal stripping
    /// <c>.0</c>; 1m+ derive from the rounded total seconds so boundary values roll over cleanly.
    /// </summary>
    public static string FormatDuration(TimeSpan value)
    {
        if (value.TotalMilliseconds < 1)
            return "0ms";

        if (value.TotalMilliseconds < 1000)
            return $"{(long)value.TotalMilliseconds}ms";

        var shownSeconds = Math.Round(value.TotalSeconds, 1, MidpointRounding.AwayFromZero);
        if (shownSeconds < 60)
        {
            var seconds = shownSeconds.ToString("0.0", CultureInfo.InvariantCulture);
            return seconds.EndsWith(".0", StringComparison.Ordinal)
                ? seconds.Substring(0, seconds.Length - 2) + "s"
                : seconds + "s";
        }

        var total = (long)Math.Round(shownSeconds, MidpointRounding.AwayFromZero);
        var hours = total / 3600;
        var minutes = total % 3600 / 60;
        var secs = total % 60;

        if (hours > 0)
            return NonZeroUnits(("h", hours), ("m", minutes));

        return NonZeroUnits(("m", minutes), ("s", secs));
    }

    /// <summary>
    /// Formats an inter-turn elapsed gap. Uses <see cref="FormatDuration"/> below 24h and
    /// <c>{d}d</c> / <c>{d}d{h}h</c> from rounded total minutes for gaps &gt;= 24h (so e.g.
    /// <c>23h59m30s</c> rolls cleanly to <c>1d</c>).
    /// </summary>
    public static string FormatElapsedGap(TimeSpan value)
    {
        if (value <= TimeSpan.Zero)
            return "0ms";

        // 1439.5 minutes == 23h59m30s, which rounds to 1440 minutes == 24h == 1d.
        if (value.TotalMinutes >= 1439.5)
        {
            var totalMinutes = (long)Math.Round(value.TotalMinutes, MidpointRounding.AwayFromZero);
            var totalHours = totalMinutes / 60;
            var days = totalHours / 24;
            var hours = totalHours % 24;
            return NonZeroUnits(("d", days), ("h", hours));
        }

        return FormatDuration(value);
    }

    private static string NonZeroUnits((string Unit, long Value) first, (string Unit, long Value) second) =>
        second.Value == 0
            ? $"{first.Value.ToString(CultureInfo.InvariantCulture)}{first.Unit}"
            : $"{first.Value.ToString(CultureInfo.InvariantCulture)}{first.Unit}{second.Value.ToString(CultureInfo.InvariantCulture)}{second.Unit}";
}
