using SharpCoder;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Unit tests for the lock-protected status channel. Every test drives <c>Tick()</c>, the fake
/// clock, and the notice callbacks directly. Composition behavior (the render loop plus a
/// heartbeat) is covered explicitly by <c>Component/*CompositionTests</c>.
/// </summary>
public class TurnStatusIndicatorTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    /// <summary>Mutable clock shared by a test and its collaborators.</summary>
    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; set; } = Start;
    }

    [Fact]
    public void DelayedThinkingSpinner_IsClearedAndReArmedByNewOutput()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1),
            thinkingDelay: TimeSpan.FromSeconds(2))
        {
            InteractiveOverride = true,
        };

        status.ResetForTurn(clock.Now);
        clock.Now += TimeSpan.FromMilliseconds(1999);
        status.Tick();
        Assert.DoesNotContain("thinking…", console.Output);

        clock.Now += TimeSpan.FromMilliseconds(1);
        status.Tick();
        Assert.Contains("thinking…", console.Output);

        // A rendered widget clears the transient frame, then starts a fresh two-second delay.
        status.Pause(restartIdle: true);
        var afterClear = console.Output.Length;
        clock.Now += TimeSpan.FromSeconds(1);
        status.Tick();
        Assert.Equal(afterClear, console.Output.Length);
        clock.Now += TimeSpan.FromSeconds(1);
        status.Tick();
        Assert.Contains("thinking…", console.Output[afterClear..]);
    }

    [Fact]
    public void ConcurrentCompactionCallbacks_DoNotRestartIdleTimer()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        var clock = new FakeClock();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            HeartbeatFactory = null,
            StatusInteractiveOverride = true,
            StatusClock = () => clock.Now,
            ThinkingDelay = TimeSpan.FromSeconds(2),
            ForceCompactionNoticesToRenderConsole = true,
        };

        // A fresh turn arms the idle period. Overlapping compaction callbacks must preserve it
        // through ConsoleUi.Compacting's RestoreIdle path, so an explicit tick paints the spinner.
        ui.SharedStatus.ResetForTurn(clock.Now);
        clock.Now += TimeSpan.FromSeconds(3);
        ui.Compacting();
        ui.Compacting();
        ui.Compacted(new CompactionResult(100, 50, 4, 2));
        ui.SharedStatus.Tick();

        Assert.Contains("thinking…", console.Output);
    }

    [Fact]
    public void DelayedThinkingSpinner_IsSuppressedWhileToolCallIsDisplayed()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1),
            thinkingDelay: TimeSpan.Zero)
        {
            InteractiveOverride = true,
        };

        status.ResetForTurn(clock.Now);
        status.BeginToolCall("read_file: src/SlowTool.cs");
        for (var i = 0; i < 20; i++)
        {
            clock.Now += TurnStatusIndicator.SpinnerFrameInterval;
            status.Tick();
        }

        Assert.Contains("read_file: src/SlowTool.cs", console.Output);
        Assert.DoesNotContain("thinking…", console.Output);
        status.EndToolCall();
        clock.Now += TimeSpan.FromSeconds(3);
        status.Tick();
        Assert.DoesNotContain("thinking…", console.Output);
    }

    [Fact]
    public void NoteTextAfterToolRound_ReArmsIdleSpinnerWithoutAHeartbeat()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1),
            thinkingDelay: TimeSpan.FromSeconds(2))
        {
            InteractiveOverride = true,
        };

        status.ResetForTurn(clock.Now);
        status.BeginToolCall("read_file: src/Short.cs");
        for (var i = 0; i < 5; i++)
        {
            clock.Now += TurnStatusIndicator.SpinnerFrameInterval;
            status.Tick();
        }
        status.EndToolCall();
        Assert.DoesNotContain("thinking…", console.Output);

        // Explicit NoteWaiting mirrors the dispatcher's post-tool re-arm. One explicit tick past
        // the fake delay proves the spinner returns during a provider wait with no real timer.
        status.NoteWaiting(clock.Now);
        clock.Now += TimeSpan.FromSeconds(2) + TurnStatusIndicator.SpinnerFrameInterval;
        status.Tick();
        Assert.Contains("thinking…", console.Output);
    }

    [Fact]
    public void PromptPause_RestoresPriorPauseStateAndAllowsLaterStatus()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = true,
            EnableGenerationStatus = true,
        };

        status.NoteText(1);
        status.BeginPromptPause();
        clock.Now += TimeSpan.FromSeconds(2);
        status.Tick();
        Assert.Contains("… generating 1 chars", console.Output);
        Assert.DoesNotContain("… generating 1 chars · 2s", console.Output);

        status.EndPromptPause();
        status.NoteText(10);
        Assert.Contains("… generating 11 chars", console.Output);
    }

    [Fact]
    public void PromptPause_MutesExplicitTicks()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = true,
        };

        status.BeginToolCall("read_file: src/SlowTool.cs");
        var beforePause = console.Output.Length;
        status.BeginPromptPause();
        var pausedOutput = console.Output;
        Assert.True(pausedOutput.Length > beforePause); // the line was cleared
        for (var i = 0; i < 20; i++)
        {
            clock.Now += TurnStatusIndicator.SpinnerFrameInterval;
            status.Tick();
        }

        Assert.Equal(pausedOutput, console.Output);
        Assert.True(status.IsPromptPaused);
        status.EndPromptPause();
        Assert.False(status.IsPromptPaused);
    }

    [Fact]
    public void Heartbeats_DoNotPrintRepeatedToolStatusLines()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = false;
        console.Profile.Width = 80;
        var notices = new List<string>();
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = false,
            WriteToolNotice = notices.Add,
        };

        status.BeginToolCall("execute_bash_command: " + new string('x', 300));
        for (var i = 0; i < 20; i++)
        {
            clock.Now += TurnStatusIndicator.SpinnerFrameInterval;
            status.Tick();
        }
        status.EndToolCall();

        // No cursor repaints are possible here: one bounded start notice is enough, and the
        // heartbeat must not append a permanent line for each spinner frame.
        Assert.Single(notices);
        Assert.Contains("execute_bash_command", notices[0]);
        Assert.True(notices[0].Length <= 120);
        Assert.DoesNotContain("… generating", console.Output);
    }

    [Fact]
    public void ToolSpinner_RepaintsAtThinkingSpinnerCadenceWithoutNewlines()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Width = 80;
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = true,
        };

        status.BeginToolCall("execute_bash_command: sleep 10");
        for (var i = 0; i < 10; i++)
        {
            clock.Now += TurnStatusIndicator.SpinnerFrameInterval;
            status.Tick();
        }
        status.EndToolCall();

        var frames = console.Output
            .Split('\r', StringSplitOptions.RemoveEmptyEntries)
            .Where(frame => frame.Contains("sleep 10", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(TimeSpan.FromMilliseconds(80), TurnStatusIndicator.SpinnerFrameInterval);
        Assert.Equal(11, frames.Length); // one immediate frame plus ten heartbeat frames
        Assert.All(frames, frame => Assert.True(frame.Length < console.Profile.Width));
        Assert.DoesNotContain('\n', console.Output);
    }

    [Fact]
    public void LongToolStatus_FitsOnOneTerminalRow()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Width = 80;
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = true,
        };

        status.BeginToolCall("execute_bash_command: " + new string('x', 300));
        clock.Now += TimeSpan.FromSeconds(1);
        status.Tick();
        status.EndToolCall();

        var frames = console.Output.Split('\r', StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(frames);
        Assert.All(frames.Where(f => f.Contains("execute_bash_command", StringComparison.Ordinal)),
            frame =>
            {
                var visible = System.Text.RegularExpressions.Regex.Replace(frame, "\x1b\\[[0-9;]*[A-Za-z]", string.Empty);
                Assert.True(ToolDisplayFormatters.CellWidth(visible) < console.Profile.Width);
            });
        Assert.DoesNotContain('\n', console.Output);
    }

    [Fact]
    public void RepeatedTransientFrames_DoNotWriteLineBreaks()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = true,
            EnableGenerationStatus = true,
        };

        status.NoteText(100);
        clock.Now += TimeSpan.FromSeconds(1);
        status.NoteText(100);
        clock.Now += TimeSpan.FromSeconds(1);
        status.Tick();
        status.Clear();

        var output = console.Output;
        // Spectre's IAnsiConsole.Write(string) adds a newline to every frame. Raw status frames
        // repaint and clear with carriage returns only; the following normal output owns the LF.
        Assert.DoesNotContain('\n', output);
        Assert.Contains("… generating 100 chars · 0ms", output);
        Assert.Contains("… generating 200 chars · 1s", output);
        Assert.Contains("… generating 200 chars · 2s", output);
    }

    [Fact]
    public void SpinnerFrames_DoNotWriteLineBreaks()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;

        TerminalStatusWriter.WriteFrame(console, "⠋ thinking…");
        TerminalStatusWriter.WriteFrame(console, "⠙ thinking…");
        TerminalStatusWriter.ClearLine(console, length: 40);

        Assert.DoesNotContain('\n', console.Output);
        Assert.Contains("⠋ thinking…", console.Output);
        Assert.Contains("⠙ thinking…", console.Output);
    }

    [Fact]
    public void InteractiveCompaction_PaintsAndClearsOneTransientLine()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = true,
        };

        status.BeginCompaction();
        clock.Now += TimeSpan.FromSeconds(2);
        status.Tick();
        status.EndCompaction();

        var output = console.Output;
        // Raw status frames use literal carriage returns and padding-free ANSI erase on ANSI consoles.
        Assert.DoesNotContain('\n', output);
        Assert.Contains("↻ compacting context… 0ms", output);
        Assert.Contains("↻ compacting context… 2s", output);
        Assert.Contains("\x1b[0m\x1b[2K", output);

        // Non-ANSI consoles still fall back to clamped space overwriting.
        var plainConsole = TestConsoleFactory.Create();
        plainConsole.Profile.Capabilities.Interactive = true;
        plainConsole.Profile.Capabilities.Ansi = false;
        var plainStatus = new TurnStatusIndicator(plainConsole, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = true,
        };
        plainStatus.BeginCompaction();
        plainStatus.EndCompaction();
        Assert.DoesNotContain('\n', plainConsole.Output);
        Assert.Contains(new string(' ', 24), plainConsole.Output);
    }

    [Fact]
    public void GenerationProgress_UsesInjectedClockAndRefreshInterval()
    {
        var console = TestConsoleFactory.Create();
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            EnableGenerationStatus = true,
        };

        status.NoteText(600);
        clock.Now += TimeSpan.FromSeconds(1);
        status.NoteText(600);
        status.NoteText(600);
        clock.Now += TimeSpan.FromSeconds(1);
        status.NoteText(600);

        Assert.Contains("… generating 600 chars · 0ms", console.Output);
        Assert.Contains("… generating 1,200 chars · 1s", console.Output);
        Assert.Contains("… generating 1,800 chars · 1s", console.Output);
        Assert.Contains("… generating 2,400 chars · 2s", console.Output);
    }

    [Fact]
    public void GenericToolCompactionAndGeneration_UseCompactElapsedForSubSecondAndMultiMinute()
    {
        var console = TestConsoleFactory.Create(width: 100);
        console.Profile.Capabilities.Interactive = true;
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = true,
            EnableGenerationStatus = true,
        };

        // Generic one-line tool spinner (no BashToolStart/CompactToolStart preview)
        clock.Now += TimeSpan.FromMilliseconds(820);
        status.BeginToolCall("custom_tool: arg");
        clock.Now += TimeSpan.FromMilliseconds(820);
        status.Tick();
        clock.Now += TimeSpan.FromSeconds(124) - TimeSpan.FromMilliseconds(820);
        status.Tick();
        status.EndToolCall();

        // Compaction
        status.BeginCompaction();
        clock.Now += TimeSpan.FromSeconds(124);
        status.Tick();
        status.EndCompaction();

        // Generation
        status.NoteText(10);
        clock.Now += TimeSpan.FromSeconds(124);
        status.Tick();
        status.Clear();

        var output = console.Output;
        Assert.Contains("820ms", output, StringComparison.Ordinal);
        Assert.Contains("2m4s", output, StringComparison.Ordinal);
        Assert.DoesNotContain("124s", output, StringComparison.Ordinal);
    }

    [Fact]
    public void RawMode_StatusGatesSuppressRecordedAndTransientOutput()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        var status = new TurnStatusIndicator(console)
        {
            InteractiveOverride = true,
            EnableGenerationStatus = true,
            TransientAllowed = () => false,
            RecordedStatusAllowed = () => false,
        };

        status.ResetForTurn(Start);
        status.NoteText(100);
        status.BeginToolCall("write_file: a.cs");
        status.Tick();
        status.EndToolCall();
        status.Tick();

        Assert.Equal(string.Empty, console.Output);
    }
}
