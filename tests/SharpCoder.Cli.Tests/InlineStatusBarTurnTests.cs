using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Deterministic N-row transient-region regressions: the status bar is always the final row,
/// row-count changes clear first, and raw/plain consoles remain byte-pure.
/// </summary>
public class InlineStatusBarTurnTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private const string BarBackground = "\u001b[48;2;24;34;48m";
    private const string EraseEntireLine = "\u001b[2K";

    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; set; } = Start;
    }

    [Fact]
    public void Thinking_WithStatusBarEnabled_RendersSolidSingleRowBarAtOneSecondCadenceWithoutSpinner()
    {
        var console = InteractiveConsole();
        var clock = new FakeClock();
        var status = Status(console, clock);

        // Turn start paints the solid 1-row thinking bar immediately (no 2-second blank wait and
        // no duplicate "⠋ thinking…" spinner row).
        status.ResetForTurn(clock.Now, showStatusBarImmediately: true);
        var initial = console.Output;
        Assert.Equal(0, CountOccurrences(initial, "\n"));
        Assert.DoesNotContain("thinking…", initial, StringComparison.Ordinal);
        Assert.DoesNotContain("⠋", initial, StringComparison.Ordinal);
        Assert.Contains("thinking", initial, StringComparison.Ordinal);
        Assert.Contains("ctx", initial, StringComparison.Ordinal);
        Assert.Contains(BarBackground, initial, StringComparison.Ordinal);

        // Sub-second 80 ms heartbeats must emit zero bytes so the bar never flickers.
        var afterInitial = console.Output.Length;
        for (var i = 0; i < 10; i++)
        {
            clock.Now += TurnStatusIndicator.SpinnerFrameInterval;
            status.Tick();
        }
        Assert.Equal(afterInitial, console.Output.Length);

        // Buffered text deltas must not erase the solid thinking bar.
        status.NoteText(42);
        Assert.Equal(afterInitial, console.Output.Length);

        // At 1 second, the bar updates elapsed time in place without a flash-to-black ESC[2K erase.
        clock.Now = Start + TimeSpan.FromSeconds(1);
        status.Tick();
        var oneSecondFrame = console.Output[afterInitial..];
        Assert.Contains("1s", oneSecondFrame, StringComparison.Ordinal);
        Assert.DoesNotContain(EraseEntireLine, oneSecondFrame, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', oneSecondFrame);

        var beforeClear = console.Output.Length;
        status.Clear();
        var clear = console.Output[beforeClear..];
        Assert.DoesNotContain('\n', clear);
        Assert.Contains(EraseEntireLine, clear, StringComparison.Ordinal);
        Assert.DoesNotContain("ctx", clear, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RenderStreamAsync_WithStatusBarEnabled_KeepsBarSolidAcrossBufferingBlocksAndTools()
    {
        var console = InteractiveConsole(width: 100);
        var clock = new FakeClock();
        var heartbeat = new ManualHeartbeat();
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            MarkdownMode = MarkdownMode.Live,
            EnableCursorVisibility = false,
            StatusInteractiveOverride = true,
            StatusClock = () => clock.Now,
            StatusBarEnabled = true,
            StatusBarSnapshotProvider = Snapshot,
            HeartbeatFactory = new FixedHeartbeatFactory(heartbeat),
        };
        var vt = new InlineStatusBarPromptTests.MiniVtScreen(cols: 100, rows: 20);
        var consumed = 0;

        void FlushToVt()
        {
            var chunk = console.Output[consumed..];
            consumed = console.Output.Length;
            vt.Feed(chunk);
        }

        async IAsyncEnumerable<SharpCoder.StreamingUpdate> Updates()
        {
            // 1. Immediately after turn start (0s), the solid 1-row thinking bar is already painted.
            FlushToVt();
            Assert.Contains("thinking", vt.RowText(0), StringComparison.Ordinal);
            Assert.Contains("ctx 12k/100k", vt.RowText(0), StringComparison.Ordinal);
            Assert.DoesNotContain("thinking…", vt.AllText(), StringComparison.Ordinal);

            // 2. Partial tokens buffer while the bar ticks to 2s and remains solid.
            yield return SharpCoder.StreamingUpdate.TextDelta("First paragraph ");
            clock.Now += TimeSpan.FromSeconds(2);
            await heartbeat.TickOnceAsync();
            FlushToVt();
            Assert.Contains("2s", vt.RowText(0), StringComparison.Ordinal);

            // 3. Completing the paragraph renders it permanently and immediately repaints the bar
            //    underneath with elapsed time preserved (still 2s).
            yield return SharpCoder.StreamingUpdate.TextDelta("complete.\n\n");
            FlushToVt();
            Assert.Contains("First paragraph complete.", vt.RowText(0), StringComparison.Ordinal);
            Assert.Contains("thinking", vt.RowText(vt.CursorRow), StringComparison.Ordinal);
            Assert.Contains("2s", vt.RowText(vt.CursorRow), StringComparison.Ordinal);

            // 4. Tool call transitions cleanly to [tool, bar] and returns to [bar] after completion.
            var call = new SharpCoder.ToolCallUpdate
            {
                Name = "read_file",
                CallId = "call-1",
                Arguments = new Dictionary<string, object?> { ["filePath"] = "a.cs" },
                Result = "ok",
                Elapsed = TimeSpan.FromMilliseconds(8),
                Facts = new SharpCoder.ToolCallFacts { StartLine = 1, EndLine = 5, CharactersRead = 40 },
            };
            yield return SharpCoder.StreamingUpdate.ToolStarted(call);
            FlushToVt();
            Assert.Contains("tool: Read", vt.AllText(), StringComparison.Ordinal);

            yield return SharpCoder.StreamingUpdate.ToolFinished(call);
            FlushToVt();
            Assert.Contains("✓", vt.AllText(), StringComparison.Ordinal);
            Assert.Contains("thinking", vt.RowText(vt.CursorRow), StringComparison.Ordinal);

            yield return SharpCoder.StreamingUpdate.Completed(new SharpCoder.AgentResult
            {
                Status = "Success",
                Message = "First paragraph complete.",
            });
        }

        await ui.RenderStreamAsync(Updates(), TestContext.Current.CancellationToken);
        FlushToVt();

        // End of turn must erase the bar cleanly so zero stale status-bar cells remain.
        Assert.Contains("First paragraph complete.", vt.AllText(), StringComparison.Ordinal);
        Assert.DoesNotContain("thinking…", vt.AllText(), StringComparison.Ordinal);
        for (var r = 0; r < 20; r++)
        {
            Assert.DoesNotContain("ctx 12k/100k", vt.RowText(r), StringComparison.Ordinal);
            Assert.False(vt.RowHasBackground(r, "48;2;24;34;48"), $"Row {r} retained status-bar background");
        }
    }

    [Fact]
    public void CompactToolBashAndCompaction_ChangeRowsWithoutLineDrift()
    {
        var console = InteractiveConsole();
        var clock = new FakeClock();
        var status = Status(console, clock);

        status.BeginToolCall("read_file: a.cs",
            new CompactToolStart("Read", CompactSubject.Path("a.cs")));
        var compact = console.Output;
        Assert.Equal(1, CountOccurrences(compact, "\n")); // compact row + bar
        Assert.Contains("tool: Read", compact, StringComparison.Ordinal);
        Assert.Contains("ctx", compact, StringComparison.Ordinal);
        status.EndToolCall();

        var beforeBash = console.Output.Length;
        status.BeginToolCall("execute_bash_command: sleep 10",
            new BashToolStart("sleep 10", 120_000, true));
        var bash = console.Output[beforeBash..];
        Assert.Equal(2, CountOccurrences(bash, "\n")); // Bash summary + command + bar
        Assert.Contains("Bash", bash, StringComparison.Ordinal);
        Assert.Contains("sleep 10", bash, StringComparison.Ordinal);
        Assert.Contains("ctx", bash, StringComparison.Ordinal);
        status.EndToolCall();

        var beforeCompaction = console.Output.Length;
        status.BeginCompaction();
        var compaction = console.Output[beforeCompaction..];
        // The bar alone carries `compacting`; the separate `↻ compacting context…` row is suppressed.
        Assert.Equal(0, CountOccurrences(compaction, "\n")); // bar only, one row
        Assert.Contains("compacting", compaction, StringComparison.Ordinal);
        Assert.DoesNotContain("compacting context", compaction, StringComparison.Ordinal);
        Assert.Contains("ctx", compaction, StringComparison.Ordinal);

        var beforePause = console.Output.Length;
        status.BeginPromptPause();
        var paused = console.Output[beforePause..];
        Assert.DoesNotContain('\n', paused);
        Assert.Contains(EraseEntireLine, paused, StringComparison.Ordinal);
        Assert.DoesNotContain("ctx", paused, StringComparison.Ordinal);
        status.EndPromptPause();
        status.EndCompaction();
    }

    [Fact]
    public void Compaction_WithoutStatusBar_KeepsOneLineCompactingLabel()
    {
        var console = InteractiveConsole();
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = true,
            StatusBarLine = null, // bar disabled: the standalone label must not be suppressed
        };

        status.BeginCompaction();
        clock.Now += TimeSpan.FromSeconds(3);
        status.Tick();

        Assert.Contains("compacting context", console.Output, StringComparison.Ordinal);
        Assert.Contains("3s", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("ctx", console.Output, StringComparison.Ordinal);

        status.EndCompaction();
        Assert.Contains(EraseEntireLine, console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Compaction_WithStatusBar_RepaintsBarInPlaceUntilEndCompactionClearsIt()
    {
        var console = InteractiveConsole();
        var clock = new FakeClock();
        var status = Status(console, clock);

        status.BeginCompaction();
        clock.Now += TimeSpan.FromSeconds(2);
        status.Tick();
        clock.Now += TimeSpan.FromSeconds(1);
        status.Tick();

        var painted = console.Output;
        Assert.DoesNotContain("compacting context", painted, StringComparison.Ordinal);
        Assert.Equal(0, CountOccurrences(painted, "\n")); // single-row region throughout
        Assert.Contains("2s", painted, StringComparison.Ordinal);
        Assert.Contains("3s", painted, StringComparison.Ordinal);

        status.EndCompaction();
        var cleared = console.Output[painted.Length..];
        Assert.DoesNotContain('\n', cleared);
        Assert.Contains(EraseEntireLine, cleared, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolBar_UsesFriendlyLabelAndCompactElapsedTime()
    {
        var console = InteractiveConsole();
        var clock = new FakeClock();
        var status = Status(console, clock);

        status.BeginToolCall("read_file: src/LongFile.cs",
            new CompactToolStart("Read", CompactSubject.Path("src/LongFile.cs")));
        clock.Now += TimeSpan.FromSeconds(124);
        status.Tick();

        Assert.Contains("tool: Read", console.Output, StringComparison.Ordinal);
        Assert.Contains("2m4s", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void RawMode_DoesNotEmitStatusBarBytes()
    {
        var console = InteractiveConsole();
        var clock = new FakeClock();
        var status = Status(
            console,
            clock,
            transientAllowed: () => false,
            recordedStatusAllowed: () => false);

        status.ResetForTurn(clock.Now);
        status.BeginCompaction();
        clock.Now += TimeSpan.FromSeconds(2);
        status.Tick();
        status.Clear();

        Assert.DoesNotContain("ctx", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(BarBackground, console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void NoColorsOrNarrowConsole_DoNotEmitStatusBarBytes()
    {
        var noColors = InteractiveConsole();
        noColors.Colors(ColorSystem.NoColors);
        var noColorStatus = Status(noColors, new FakeClock());
        noColorStatus.BeginCompaction();
        noColorStatus.Clear();
        Assert.DoesNotContain("ctx", noColors.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(BarBackground, noColors.Output, StringComparison.Ordinal);

        var narrow = InteractiveConsole(width: InlineStatusBarFormatter.MinimumWidth - 1);
        var narrowStatus = Status(narrow, new FakeClock());
        narrowStatus.BeginCompaction();
        narrowStatus.Clear();
        Assert.DoesNotContain("ctx", narrow.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(BarBackground, narrow.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void BashPreview_ResizeBelowSixtyWithBarOff_ClearsTwoRowRegionBeforeFallingBackToOneRow()
    {
        var console = InteractiveConsole(width: 80);
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(
            console, () => clock.Now, TimeSpan.FromSeconds(1), thinkingDelay: TimeSpan.FromSeconds(2))
        {
            InteractiveOverride = true,
            StatusBarLine = null,
        };

        status.BeginToolCall("execute_bash_command: sleep 10",
            new BashToolStart("sleep 10", 120_000, true));
        Assert.Equal(1, CountOccurrences(console.Output, "\n")); // 2-row Bash region reserved

        // Resize below 60 columns while the Bash call is still running.
        console.Profile.Width = 50;
        clock.Now += TurnStatusIndicator.SpinnerFrameInterval;
        var beforeResizeTick = console.Output.Length;
        status.Tick();
        var resizeTick = console.Output[beforeResizeTick..];

        // ClearRegion(2 rows) moves down 1, erases row 2, moves up 1 before painting the 1-row spinner.
        Assert.Contains("\u001b[1B", resizeTick, StringComparison.Ordinal);
        Assert.Contains("\u001b[1A", resizeTick, StringComparison.Ordinal);
        Assert.Contains("execute_bash_command: sleep 10", resizeTick, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', resizeTick);

        status.EndToolCall();
    }

    [Fact]
    public void BashPreview_ResizeAboveSixtyWithBarOff_ClearsOneRowBeforeReservingTwoRowRegion()
    {
        var console = InteractiveConsole(width: 50);
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(
            console, () => clock.Now, TimeSpan.FromSeconds(1), thinkingDelay: TimeSpan.FromSeconds(2))
        {
            InteractiveOverride = true,
            StatusBarLine = null,
        };

        status.BeginToolCall("execute_bash_command: sleep 10",
            new BashToolStart("sleep 10", 120_000, true));
        Assert.DoesNotContain('\n', console.Output); // 1-row fallback at width 50

        // Resize wide enough for the 2-row Bash region.
        console.Profile.Width = 80;
        clock.Now += TurnStatusIndicator.SpinnerFrameInterval;
        var beforeResizeTick = console.Output.Length;
        status.Tick();
        var resizeTick = console.Output[beforeResizeTick..];

        // Must reserve the 2nd row with one newline (BeginRegion, not RepaintRegion).
        Assert.Equal(1, CountOccurrences(resizeTick, "\n"));
        Assert.Contains("sleep 10", resizeTick, StringComparison.Ordinal);

        var beforeEnd = console.Output.Length;
        status.EndToolCall();
        var clear = console.Output[beforeEnd..];
        Assert.Contains("\u001b[1B", clear, StringComparison.Ordinal);
        Assert.Contains("\u001b[1A", clear, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BashPreview_WidthShrinkWithLongEchoLabel_FitsFallbackAndKeepsCleanScreenAndPermanentPlacement(
        bool statusBarEnabled)
    {
        var console = InteractiveConsole(width: 80);
        var clock = new FakeClock();
        var status = statusBarEnabled
            ? Status(console, clock)
            : new TurnStatusIndicator(
                console, () => clock.Now, TimeSpan.FromSeconds(1), thinkingDelay: TimeSpan.FromSeconds(2))
            {
                InteractiveOverride = true,
                StatusBarLine = null,
            };

        var vt = new InlineStatusBarPromptTests.MiniVtScreen(cols: 80, rows: 20);
        var consumed = 0;

        string FlushToVt()
        {
            var chunk = console.Output[consumed..];
            consumed = console.Output.Length;
            vt.Feed(chunk);
            return chunk;
        }

        // Row 0 holds permanent prior output; the transient region starts at row 1.
        vt.Feed("Prior output\r\n");
        Assert.Equal(1, vt.CursorRow);

        var longCommand = "echo " + new string('a', 90);
        status.BeginToolCall("execute_bash_command: " + longCommand,
            new BashToolStart(longCommand, 120_000, true));
        FlushToVt();
        Assert.Equal(1, vt.CursorRow);
        Assert.Contains("Bash", vt.RowText(1), StringComparison.Ordinal);
        Assert.Contains("echo", vt.RowText(2), StringComparison.Ordinal);
        if (statusBarEnabled)
            Assert.Contains("ctx 12k/100k", vt.RowText(3), StringComparison.Ordinal);

        // Shrink terminal from 80 to 50 columns mid-command so Bash falls back to a 1-row spinner
        // (plus 1 footer row when the status bar is enabled).
        console.Profile.Width = 50;
        vt.Resize(50);

        clock.Now += TurnStatusIndicator.SpinnerFrameInterval;
        status.Tick();
        var resizeChunk = FlushToVt();

        // Transition on an ANSI terminal must never emit space-padding runs that could wrap at 50 cols.
        Assert.DoesNotContain(new string(' ', 20), resizeChunk, StringComparison.Ordinal);

        // Cursor must return cleanly to row 1 (col 0) and no stale preview rows may remain below.
        Assert.Equal(1, vt.CursorRow);
        Assert.Equal(0, vt.CursorCol);
        Assert.Equal("Prior output", vt.RowText(0).TrimEnd());
        Assert.Contains("execute_bash_command:", vt.RowText(1), StringComparison.Ordinal);
        Assert.Contains("80ms", vt.RowText(1), StringComparison.Ordinal);

        if (statusBarEnabled)
        {
            Assert.Contains("ctx 12k/100k", vt.RowText(2), StringComparison.Ordinal);
            Assert.Equal(string.Empty, vt.RowText(3).Trim());
            Assert.False(vt.RowHasBackground(3, "48;2;24;34;48"));
        }
        else
        {
            Assert.Equal(string.Empty, vt.RowText(2).Trim());
            Assert.Equal(string.Empty, vt.RowText(3).Trim());
        }

        // A second repaint at 50 columns must also keep row alignment exact.
        clock.Now += TimeSpan.FromSeconds(1);
        status.Tick();
        FlushToVt();
        Assert.Equal(1, vt.CursorRow);
        Assert.Equal(0, vt.CursorCol);
        Assert.Contains("1s", vt.RowText(1), StringComparison.Ordinal);

        // Ending the tool call clears all transient rows and returns cursor to row 1.
        status.EndToolCall();
        FlushToVt();
        Assert.Equal(1, vt.CursorRow);
        Assert.Equal(0, vt.CursorCol);
        for (var r = 1; r < 20; r++)
        {
            Assert.Equal(string.Empty, vt.RowText(r).Trim());
            Assert.False(vt.RowHasBackground(r, "48;2;24;34;48"), $"Row {r} retained status-bar background");
        }

        // Subsequent permanent output must land cleanly on row 1 right below row 0.
        vt.Feed("✓ Bash final result\r\n");
        Assert.Equal("Prior output", vt.RowText(0).TrimEnd());
        Assert.Equal("✓ Bash final result", vt.RowText(1).TrimEnd());
        Assert.Equal(string.Empty, vt.RowText(2).Trim());
        Assert.Equal(2, vt.CursorRow);
    }

    [Fact]
    public async Task RenderStreamAsync_FaultingHeartbeatDisposal_StillClearsTransientRegionAndFlushesMarkdown()
    {
        var console = InteractiveConsole(width: 100);
        var clock = new FakeClock();
        var heartbeat = new FaultingOnDisposeHeartbeat();
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            MarkdownMode = MarkdownMode.Live,
            EnableCursorVisibility = false,
            StatusInteractiveOverride = true,
            StatusClock = () => clock.Now,
            StatusBarEnabled = true,
            StatusBarSnapshotProvider = Snapshot,
            HeartbeatFactory = new FixedHeartbeatFactory(heartbeat),
        };

        async IAsyncEnumerable<SharpCoder.StreamingUpdate> Updates()
        {
            // Advance past thinking delay and paint a 2-row thinking+bar transient region.
            clock.Now += TimeSpan.FromSeconds(3);
            await heartbeat.TickOnceAsync();
            // Emit buffered markdown text without a trailing blank line so Flush() is required.
            yield return SharpCoder.StreamingUpdate.TextDelta("Final buffered reply");
            yield return SharpCoder.StreamingUpdate.Completed(new SharpCoder.AgentResult
            {
                Status = "Success",
                Message = "Final buffered reply",
            });
        }

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await ui.RenderStreamAsync(Updates(), TestContext.Current.CancellationToken));

        // Even though heartbeat.DisposeAsync threw, the inner finally must still flush the text.
        Assert.Contains("Final buffered reply", console.Output, StringComparison.Ordinal);
    }

    private sealed class FixedHeartbeatFactory(IStatusHeartbeat heartbeat) : IStatusHeartbeatFactory
    {
        public IStatusHeartbeat Create() => heartbeat;
    }

    private sealed class ManualHeartbeat : IStatusHeartbeat
    {
        private Func<CancellationToken, ValueTask>? _onTick;

        public ValueTask StartAsync(Func<CancellationToken, ValueTask> onTick, CancellationToken ct)
        {
            _onTick = onTick;
            return ValueTask.CompletedTask;
        }

        public ValueTask TickOnceAsync() =>
            _onTick is null ? ValueTask.CompletedTask : _onTick(CancellationToken.None);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FaultingOnDisposeHeartbeat : IStatusHeartbeat
    {
        private Func<CancellationToken, ValueTask>? _onTick;

        public ValueTask StartAsync(Func<CancellationToken, ValueTask> onTick, CancellationToken ct)
        {
            _onTick = onTick;
            return ValueTask.CompletedTask;
        }

        public ValueTask TickOnceAsync() =>
            _onTick is null ? ValueTask.CompletedTask : _onTick(CancellationToken.None);

        public ValueTask DisposeAsync() =>
            ValueTask.FromException(new InvalidOperationException("simulated heartbeat failure"));
    }

    private static TestConsole InteractiveConsole(int width = 100)
    {
        var console = TestConsoleFactory.Create(width);
        console.EmitAnsiSequences = true;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.Ansi = true;
        console.Colors(ColorSystem.TrueColor);
        return console;
    }

    private static TurnStatusIndicator Status(
        TestConsole console,
        FakeClock clock,
        Func<bool>? transientAllowed = null,
        Func<bool>? recordedStatusAllowed = null) =>
        new(console, () => clock.Now, TimeSpan.FromSeconds(1), thinkingDelay: TimeSpan.FromSeconds(2))
        {
            InteractiveOverride = true,
            TransientAllowed = transientAllowed,
            RecordedStatusAllowed = recordedStatusAllowed,
            StatusBarLine = (activity, elapsed) => InlineStatusBarFormatter.Format(
                Snapshot().WithActivity(activity, elapsed),
                console.Profile.Width,
                console.Profile.Capabilities.ColorSystem),
        };

    private static StatusBarSnapshot Snapshot() => new(
        "copilot/test",
        "high",
        "review-1",
        12_000,
        100_000,
        0.8);

    private static int CountOccurrences(string value, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = value.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}
