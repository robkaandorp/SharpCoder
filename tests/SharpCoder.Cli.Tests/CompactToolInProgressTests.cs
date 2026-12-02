using SharpCoder;
using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Regression tests for the styled, finished-looking transient preview used by compact non-Bash
/// tool calls. The Bash two-row region has its own suite; these tests pin the shared layout,
/// colors, heartbeat repaints, prompt resumption, completion clearing and raw-mode fallback.
/// </summary>
public class CompactToolInProgressTests
{
    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    }

    /// <summary>Mimics the production terminal profile: interactive, ANSI, true color.</summary>
    private static TestConsole InteractiveConsole(int width = 100)
    {
        var console = TestConsoleFactory.Create(width);
        console.EmitAnsiSequences = true;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.Ansi = true;
        console.Colors(ColorSystem.TrueColor);
        return console;
    }

    private static TurnStatusIndicator Status(TestConsole console, FakeClock clock) =>
        new(console, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = true,
        };

    private static ToolCallUpdate Started(string name, IReadOnlyDictionary<string, object?> args) => new()
    {
        Name = name,
        CallId = "c1",
        Arguments = args,
    };

    [Theory]
    [InlineData("read_file", "filePath", "src/SlowTool.cs", "Read", "SlowTool.cs")]
    [InlineData("grep", "pattern", "FlushPending", "Grep", "FlushPending")]
    [InlineData("web_fetch", "url", "https://example.com/a", "Fetch", "https://example.com/a")]
    [InlineData(SessionArtifactTools.ReadToolName, "path", "nested/notes.md", "Artifact Read", "notes.md")]
    [InlineData(SessionArtifactTools.WriteToolName, "path", "nested/plan.md", "Artifact Write", "plan.md")]
    [InlineData(SessionArtifactTools.EditToolName, "path", "nested/plan.md", "Artifact Edit", "plan.md")]
    [InlineData(SessionArtifactTools.DeleteToolName, "path", "nested/old.md", "Artifact Delete", "old.md")]
    [InlineData(SessionArtifactTools.SearchToolName, "query", "compaction", "History Search", "compaction")]
    public void Started_UsesStyledCompactPreview(
        string name, string key, string value, string label, string subject)
    {
        var console = InteractiveConsole();
        var status = Status(console, new FakeClock());
        var renderer = new StructuredToolCallRenderer(console, ToolDisplayMode.Compact, false, status);

        renderer.Started(Started(name, new Dictionary<string, object?> { [key] = value }));
        var output = console.Output;

        Assert.Contains("\x1b[38;5;14m" + label, output); // cyan friendly label
        Assert.Contains("\x1b[38;5;11m", output);          // yellow spinner / running state
        Assert.Contains("running", output);
        Assert.Contains(subject, output);
        Assert.Contains("\r", output);
        Assert.DoesNotContain('\n', output);
        Assert.DoesNotContain(name + ": " + value, output); // no plain-text fallback label
    }

    [Fact]
    public void Heartbeats_RepaintStyledPreviewWithoutNewlines()
    {
        var console = InteractiveConsole();
        var clock = new FakeClock();
        var status = Status(console, clock);
        var renderer = new StructuredToolCallRenderer(console, ToolDisplayMode.Compact, false, status);

        renderer.Started(Started("read_file",
            new Dictionary<string, object?> { ["filePath"] = "src/SlowTool.cs" }));
        for (var i = 0; i < 10; i++)
        {
            clock.Now += TurnStatusIndicator.SpinnerFrameInterval;
            status.Tick();
        }
        status.EndToolCall();

        Assert.DoesNotContain('\n', console.Output);
        Assert.Contains("⠋", console.Output);
        Assert.Contains("⠙", console.Output);
        Assert.Contains("running", console.Output);
    }

    [Fact]
    public void Completion_ClearsTransientPreviewAndRendersFinalResultOnce()
    {
        var console = InteractiveConsole();
        var status = Status(console, new FakeClock());
        var renderer = new StructuredToolCallRenderer(console, ToolDisplayMode.Compact, false, status);
        var args = new Dictionary<string, object?> { ["filePath"] = "src/SlowTool.cs" };

        renderer.Started(Started("read_file", args));
        var initialLength = console.Output.Length;
        renderer.Finished(new ToolCallUpdate
        {
            Name = "read_file",
            CallId = "c1",
            Arguments = args,
            Result = "ok",
            Elapsed = TimeSpan.FromMilliseconds(8),
            Facts = new ToolCallFacts { StartLine = 1, EndLine = 2, CharactersRead = 10 },
        });

        var final = console.Output[initialLength..];
        Assert.Contains(new string(' ', 40), final); // transient row erased
        Assert.Equal(1, CountOccurrences(final, "✓"));
        Assert.Equal(1, CountOccurrences(final, "Read"));
        Assert.DoesNotContain("running", final);
    }

    [Fact]
    public void PromptPause_RestoresStyledPreviewImmediately()
    {
        var console = InteractiveConsole();
        var status = Status(console, new FakeClock());
        var renderer = new StructuredToolCallRenderer(console, ToolDisplayMode.Compact, false, status);

        renderer.Started(Started("write_file",
            new Dictionary<string, object?> { ["filePath"] = "a.cs" }));
        status.BeginPromptPause();
        var paused = console.Output;
        for (var i = 0; i < 10; i++)
            status.Tick();
        Assert.Equal(paused, console.Output);

        status.EndPromptPause();
        var resumed = console.Output[paused.Length..];
        Assert.Contains("\x1b[38;5;14mWrite", resumed);
        Assert.Contains("running", resumed);
        Assert.Contains("\r", resumed);
    }

    [Fact]
    public void RawMode_FallsBackToOnePlainNotice()
    {
        var console = TestConsoleFactory.Create(width: 100);
        console.Profile.Capabilities.Interactive = false;
        var notices = new List<string>();
        var status = new TurnStatusIndicator(console)
        {
            InteractiveOverride = false,
            WriteToolNotice = notices.Add,
        };
        var renderer = new StructuredToolCallRenderer(console, ToolDisplayMode.Compact, true, status);

        renderer.Started(Started("grep",
            new Dictionary<string, object?> { ["pattern"] = "TODO" }));
        status.EndToolCall();

        Assert.Equal(string.Empty, console.Output);
        Assert.Single(notices);
        Assert.Contains("grep", notices[0]);
        // Use the ordinal char overload: xUnit's string DoesNotContain is culture-sensitive,
        // and some cultures treat ESC as an ignorable character that "matches" at position 0.
        Assert.DoesNotContain('\u001B', string.Join("|", notices));
    }

    [Theory]
    [InlineData(40)]
    [InlineData(80)]
    [InlineData(120)]
    [InlineData(200)]
    public void BusyLine_UsesTheSameTwoColumnLayoutAsTheFinishedLine(int width)
    {
        var start = new CompactToolStart("Read", CompactSubject.Path("src/SlowTool.cs"));
        var line = CompactToolLineFormatter.Busy(
            TimeSpan.FromMilliseconds(1400), start, width, "⠋");
        var expectedWidth = Math.Max(40, width - 1);

        Assert.Equal(expectedWidth, ToolDisplayFormatters.CellWidth(line.Plain));
        Assert.Equal(expectedWidth, ToolDisplayFormatters.CellWidth(Markup.Remove(line.Markup)));
        Assert.EndsWith("running", line.Plain);
        Assert.Contains("Read", line.Markup);
        Assert.Contains("SlowTool.cs", line.Markup);
    }

    [Fact]
    public void BusyLine_UsesCompactElapsedFormatForSubSecondAndMultiMinuteCalls()
    {
        var start = new CompactToolStart("Artifact Read", CompactSubject.Path("nested/plan.md"));

        var subSecond = CompactToolLineFormatter.Busy(TimeSpan.FromMilliseconds(820), start, 100, "⠋");
        var multiMinute = CompactToolLineFormatter.Busy(TimeSpan.FromSeconds(124), start, 100, "⠋");

        Assert.Contains("820ms · running", subSecond.Plain, StringComparison.Ordinal);
        Assert.Contains("2m4s · running", multiMinute.Plain, StringComparison.Ordinal);
        Assert.DoesNotContain("124s", multiMinute.Plain, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}
