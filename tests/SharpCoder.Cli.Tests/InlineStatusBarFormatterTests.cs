using System.Text.RegularExpressions;
using Spectre.Console;

namespace SharpCoder.Cli.Tests;

/// <summary>Pure formatter regressions: width, alignment, colors, sanitization and degradation.</summary>
public class InlineStatusBarFormatterTests
{
    private const string TrueColorBackground = "\u001b[48;2;24;34;48m";
    private const string EightBitBackground = "\u001b[48;5;236m";
    private const string Good = "\u001b[38;5;10m";
    private const string Dim = "\u001b[38;5;244m";
    private const string Warn = "\u001b[38;5;11m";
    private const string Bad = "\u001b[38;5;9m";

    [Fact]
    public void Format_WideConsole_AlignsSegmentsAndFillsExactlyOneSpareCell()
    {
        var snapshot = Snapshot();

        var output = InlineStatusBarFormatter.Format(snapshot, 100, ColorSystem.TrueColor)!;

        Assert.NotNull(output);
        Assert.Contains(TrueColorBackground, output, StringComparison.Ordinal);
        Assert.Contains("\u001b[0K", output, StringComparison.Ordinal);
        Assert.EndsWith("\u001b[0m", output, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', output);
        Assert.DoesNotContain('\r', output);

        var plain = StripAnsi(output);
        Assert.StartsWith(" copilot/test (high) │ \u25A1 host │ review-1 │ idle", plain, StringComparison.Ordinal);
        Assert.EndsWith("ctx 12k/100k (12%) ", plain, StringComparison.Ordinal);
        Assert.Equal(99, ToolDisplayFormatters.CellWidth(plain));
    }

    [Theory]
    [InlineData(ColorSystem.TrueColor, TrueColorBackground)]
    [InlineData(ColorSystem.EightBit, EightBitBackground)]
    [InlineData(ColorSystem.Standard, EightBitBackground)]
    public void Format_ColorSystem_SelectsBackground(ColorSystem colorSystem, string expected)
    {
        var output = InlineStatusBarFormatter.Format(Snapshot(), 80, colorSystem)!;

        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.DoesNotContain(colorSystem == ColorSystem.TrueColor ? EightBitBackground : TrueColorBackground,
            output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(20_000, 100_000, Good)]   // 20%
    [InlineData(60_000, 100_000, Warn)]  // 60%
    [InlineData(80_000, 100_000, Bad)]   // 80%
    public void Format_ContextThresholds_UseGreenYellowRed(long used, int maximum, string expectedColor)
    {
        var output = InlineStatusBarFormatter.Format(
            Snapshot() with { ContextTokens = used, MaxContextTokens = maximum },
            100,
            ColorSystem.TrueColor)!;

        Assert.Contains(expectedColor, output, StringComparison.Ordinal);
    }

    [Fact]
    public void Format_AtConfiguredCompactionThreshold_UsesRedBeforeEightyPercent()
    {
        var output = InlineStatusBarFormatter.Format(
            Snapshot() with
            {
                ContextTokens = 60_000,
                MaxContextTokens = 100_000,
                CompactionThreshold = 0.5,
            },
            100,
            ColorSystem.TrueColor)!;

        Assert.Contains(Bad, output, StringComparison.Ordinal);
    }

    [Fact]
    public void Format_NarrowConsole_DropsOptionalSegmentsAndNeverWraps()
    {
        var snapshot = Snapshot() with
        {
            Model = new string('m', 120),
            Reasoning = "extra-high",
            SessionName = new string('s', 80),
        };

        var output = InlineStatusBarFormatter.Format(snapshot, 40, ColorSystem.TrueColor)!;

        Assert.Contains("ctx", output, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', output);
        Assert.DoesNotContain('\r', output);
        var plain = StripAnsi(output);
        Assert.True(ToolDisplayFormatters.CellWidth(plain) <= 39,
            $"bar wrapped: {ToolDisplayFormatters.CellWidth(plain)} cells");
    }

    [Theory]
    [InlineData(SandboxMode.Container, "\u25A3 container")]
    [InlineData(SandboxMode.Docker, "\u25A3 docker")]
    [InlineData(SandboxMode.Podman, "\u25A3 podman")]
    public void Format_SandboxEnabled_ShowsFilledBoxModeBetweenModelAndSessionInGoodColor(
        SandboxMode sandbox, string expected)
    {
        var output = InlineStatusBarFormatter.Format(Snapshot() with { Sandbox = sandbox }, 100, ColorSystem.TrueColor)!;

        var plain = StripAnsi(output);
        Assert.StartsWith($" copilot/test (high) │ {expected} │ review-1 │ idle", plain, StringComparison.Ordinal);
        Assert.Equal(99, ToolDisplayFormatters.CellWidth(plain));
        Assert.Contains(Good + expected, output, StringComparison.Ordinal);
    }

    [Fact]
    public void Format_SandboxDisabled_ShowsEmptyBoxHostInDimColor()
    {
        var output = InlineStatusBarFormatter.Format(Snapshot() with { Sandbox = SandboxMode.Off }, 100, ColorSystem.TrueColor)!;

        var plain = StripAnsi(output);
        Assert.StartsWith(" copilot/test (high) │ \u25A1 host │ review-1 │ idle", plain, StringComparison.Ordinal);
        Assert.Contains(Dim + "\u25A1 host", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Format_NarrowConsole_DropsSandboxIndicatorBeforeRightHandContextMetric()
    {
        // A very long model name forces the most compact left segment, which keeps only the
        // activity; the sandbox indicator must never push the bar past the spare cell.
        var snapshot = Snapshot() with
        {
            Model = new string('m', 20),
            Reasoning = null,
            SessionName = new string('s', 20),
            Sandbox = SandboxMode.Docker,
        };

        var output = InlineStatusBarFormatter.Format(snapshot, 40, ColorSystem.TrueColor)!;

        var plain = StripAnsi(output);
        Assert.Contains("idle", plain, StringComparison.Ordinal);
        Assert.Contains("ctx", plain, StringComparison.Ordinal);
        Assert.True(ToolDisplayFormatters.CellWidth(plain) <= 39,
            $"bar wrapped: {ToolDisplayFormatters.CellWidth(plain)} cells");
    }

    [Fact]
    public void Format_WideUnicode_UsesCellWidthAndDoesNotWrap()
    {
        var snapshot = Snapshot() with
        {
            Model = "模型🔧",
            SessionName = "会话",
        };

        var output = InlineStatusBarFormatter.Format(snapshot, 40, ColorSystem.TrueColor)!;

        var plain = StripAnsi(output);
        Assert.Contains("模型🔧", plain, StringComparison.Ordinal);
        Assert.True(ToolDisplayFormatters.CellWidth(plain) <= 39,
            $"bar wrapped: {ToolDisplayFormatters.CellWidth(plain)} cells");
    }

    [Fact]
    public void Format_ControlCharactersInDynamicText_AreStripped()
    {
        var snapshot = Snapshot() with
        {
            Model = "evil\u001b[31m\nname",
            SessionName = "review\r\u001b[2J",
            Activity = "tool\u0007",
        };

        var output = InlineStatusBarFormatter.Format(snapshot, 100, ColorSystem.TrueColor)!;

        Assert.DoesNotContain("\u001b[31m", output, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b[2J", output, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', output);
        Assert.DoesNotContain('\r', output);
        Assert.DoesNotContain('\u0007', output);
    }

    [Fact]
    public void Format_ActivityElapsed_UsesCompactElapsedFormatting()
    {
        var snapshot = Snapshot() with
        {
            Activity = "tool: Read",
            ActivityElapsed = TimeSpan.FromSeconds(124),
        };

        var output = InlineStatusBarFormatter.Format(snapshot, 100, ColorSystem.TrueColor)!;

        Assert.Contains("tool: Read", output, StringComparison.Ordinal);
        Assert.Contains("2m4s", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Format_NoColorsOrTooNarrow_ReturnsNull()
    {
        Assert.Null(InlineStatusBarFormatter.Format(
            Snapshot(), 100, ColorSystem.NoColors));
        Assert.Null(InlineStatusBarFormatter.Format(
            Snapshot(), InlineStatusBarFormatter.MinimumWidth - 1, ColorSystem.TrueColor));
    }

    private static StatusBarSnapshot Snapshot() => new(
        "copilot/test",
        "high",
        "review-1",
        12_000,
        100_000,
        0.8);

    private static string StripAnsi(string value) =>
        Regex.Replace(value, "\u001b\\[[0-9;]*[A-Za-z]", string.Empty);
}
