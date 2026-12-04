using System.Runtime.CompilerServices;
using SharpCoder;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests.Component;

/// <summary>
/// Explicit composition smoke tests for <c>ConsoleUi.RenderStreamAsync</c>. Each test injects a
/// manual or no-op heartbeat port, uses scripted streams with TCS gates, and never waits on
/// wall-clock time. Most stream behavior is covered by synchronous dispatcher unit tests.
/// </summary>
public class RenderStreamCompositionTests
{
    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    }

    private static ConsoleUi Ui(
        TestConsole console,
        IStatusHeartbeatFactory heartbeat,
        FakeClock? clock = null,
        MarkdownMode mode = MarkdownMode.Live,
        bool generationStatus = false,
        bool cursor = false) => new()
    {
        MarkdownMode = mode,
        RenderConsole = console,
        HeartbeatFactory = heartbeat,
        StatusClock = clock is null ? null : () => clock.Now,
        StatusInteractiveOverride = true,
        StatusRefreshInterval = TimeSpan.FromSeconds(1),
        ThinkingDelay = TimeSpan.FromSeconds(2),
        EnableGenerationStatus = generationStatus,
        StatusErrorWriter = new StringWriter(),
        EnableCursorVisibility = cursor,
        CursorVisibilityOverride = cursor,
    };

    [Fact]
    public async Task RenderStreamAsync_ManualHeartbeatTicksPaintSpinnerWithoutNewlines()
    {
        var console = CompositionConsole.Interactive();
        var clock = new FakeClock();
        var factory = new ManualStatusHeartbeatFactory();
        var ui = Ui(console, factory, clock);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var render = ui.RenderStreamAsync(
            WaitForGate(gate, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        // Before the two-second idle delay, explicit ticks must not add any transient bytes.
        await factory.Heartbeat.TickAsync();
        Assert.DoesNotContain("thinking…", console.Output);

        clock.Now += TimeSpan.FromSeconds(2) + TurnStatusIndicator.SpinnerFrameInterval;
        await factory.Heartbeat.TickAsync();
        var frame = console.Output;
        Assert.Contains("thinking…", frame);
        Assert.DoesNotContain('\n', frame);
        Assert.Equal(2, factory.Heartbeat.TickCount);

        gate.SetResult();
        await render.WaitAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain('\n', console.Output);
    }

    [Fact]
    public async Task RenderStreamAsync_NewOutputClearsLiveSpinnerBeforeWidget()
    {
        var console = CompositionConsole.Interactive();
        var clock = new FakeClock();
        var factory = new ManualStatusHeartbeatFactory();
        var ui = Ui(console, factory, clock);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var render = ui.RenderStreamAsync(
            GateThenText(gate, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        clock.Now += TimeSpan.FromSeconds(2) + TurnStatusIndicator.SpinnerFrameInterval;
        await factory.Heartbeat.TickAsync();
        var afterSpinner = console.Output.Length;
        Assert.Contains("thinking…", console.Output);

        gate.SetResult();
        await render.WaitAsync(TestContext.Current.CancellationToken);

        var tail = console.Output[afterSpinner..];
        var outputAt = tail.IndexOf("fresh output", StringComparison.Ordinal);
        Assert.True(outputAt >= 0, "expected newly rendered output");
        var clearSequence = tail[..outputAt];
        Assert.Contains("\r", clearSequence); // transient row erased before the widget
        Assert.DoesNotContain('\n', clearSequence);
    }

    [Fact]
    public async Task RenderStreamAsync_ManualTicksRepaintSlowToolSpinner()
    {
        var console = CompositionConsole.Interactive();
        var clock = new FakeClock();
        var factory = new ManualStatusHeartbeatFactory();
        var ui = Ui(console, factory, clock);
        var firstUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var render = ui.RenderStreamAsync(
            SlowToolScript(firstUpdate, finish, clock, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        await firstUpdate.Task.WaitAsync(TestContext.Current.CancellationToken);
        var whileRunning = console.Output;
        Assert.Contains("Read", whileRunning);
        Assert.Contains("SlowTool.cs", whileRunning);
        Assert.Contains("running", whileRunning);

        // Explicit ticks prove repaints happen while no stream updates are produced.
        for (var i = 0; i < 5; i++)
        {
            clock.Now += TurnStatusIndicator.SpinnerFrameInterval;
            await factory.Heartbeat.TickAsync();
        }
        Assert.True(console.Output.Length > whileRunning.Length);

        finish.SetResult();
        await render.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(5, factory.Heartbeat.TickCount);
    }

    [Fact]
    public async Task RenderStreamAsync_ProviderWaitAfterToolRound_ReAppearsOnExplicitTick()
    {
        var console = CompositionConsole.Interactive();
        var clock = new FakeClock();
        var factory = new ManualStatusHeartbeatFactory();
        var ui = Ui(console, factory, clock);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var render = ui.RenderStreamAsync(
            ToolThenProviderWaitScript(ready, nextRequest, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Contains("Read", console.Output);
        Assert.DoesNotContain("thinking…", console.Output);

        clock.Now += TimeSpan.FromSeconds(2) + TurnStatusIndicator.SpinnerFrameInterval;
        await factory.Heartbeat.TickAsync();
        Assert.Contains("thinking…", console.Output);

        nextRequest.SetResult();
        await render.WaitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RenderStreamAsync_CancellationStopsHeartbeatBeforeFinalFlush()
    {
        var console = CompositionConsole.Interactive();
        var factory = new ManualStatusHeartbeatFactory();
        var ui = Ui(console, factory);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pending = new TaskCompletionSource<StreamingUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);

        // This test deliberately cancels its own in-flight stream.
#pragma warning disable xUnit1051
        var render = ui.RenderStreamAsync(WaitForCancel(pending, cts.Token), cts.Token);
#pragma warning restore xUnit1051
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => render);

        // The port is disposed in the render loop's finally; ticks after cancellation are inert.
        await factory.Heartbeat.TickAsync();
        Assert.Equal(0, factory.Heartbeat.TickCount);
        Assert.DoesNotContain("thinking…", console.Output);
    }

    [Fact]
    public async Task RenderStreamAsync_ExceptionStillRestoresCursor()
    {
        var console = CompositionConsole.Interactive();
        var ui = Ui(console, NoOpStatusHeartbeatFactory.Instance, cursor: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ui.RenderStreamAsync(
                ThrowingStream(TestContext.Current.CancellationToken),
                TestContext.Current.CancellationToken));

        Assert.Contains("\x1b[?25l", console.Output);
        Assert.Contains("\x1b[?25h", console.Output);
    }

    [Fact]
    public async Task RenderStreamAsync_RawModeKeepsModelTextBytePure()
    {
        var console = CompositionConsole.Recording();
        var ui = Ui(console, NoOpStatusHeartbeatFactory.Instance, mode: MarkdownMode.Raw);
        await ui.RenderStreamAsync(
            TextScript("plain model text", TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        Assert.Equal("plain model text\n", console.Output);
        Assert.DoesNotContain("generating", console.Output);
        // Ordinal check: xUnit's string DoesNotContain is culture-sensitive, and ESC is
        // ignorable in some cultures.
        Assert.Equal(-1, console.Output.IndexOf("\x1b[?", StringComparison.Ordinal));
        Assert.DoesNotContain("\r", console.Output); // no transient repaints
    }

    [Fact]
    public async Task RenderStreamAsync_LongBufferedStreamRecordsGenerationProgress()
    {
        var console = CompositionConsole.Recording();
        var clock = new FakeClock();
        var ui = Ui(console, NoOpStatusHeartbeatFactory.Instance, clock,
            mode: MarkdownMode.Full, generationStatus: true);

        await ui.RenderStreamAsync(
            LongBufferedScript(clock, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        Assert.Contains("… generating 600 chars · 0ms", console.Output);
        Assert.Contains("… generating 1,200 chars · 0ms", console.Output);
        Assert.Contains("… generating 1,800 chars · 1s", console.Output);
        Assert.Contains("… generating 2,400 chars · 1s", console.Output);
        Assert.Equal(1, CountOccurrences(console.Output, "long response"));
    }

    [Fact]
    public async Task RenderStreamAsync_CompactionCallbacksKeepPriorityAndCompletionNotice()
    {
        var console = CompositionConsole.Recording();
        var clock = new FakeClock();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Full,
            RenderConsole = console,
            HeartbeatFactory = NoOpStatusHeartbeatFactory.Instance,
            EnableGenerationStatus = true,
            StatusClock = () => clock.Now,
            StatusRefreshInterval = TimeSpan.FromSeconds(1),
            ForceCompactionNoticesToRenderConsole = true,
        };

        await ui.RenderStreamAsync(
            CompactionScript(ui, clock, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        var output = console.Output;
        Assert.Contains("… generating 10 chars · 0ms", output);
        Assert.Contains("↻ compacting context…", output);
        Assert.Contains("context compacted", output);
        Assert.Contains("compacted 8 → 2 messages", output);
        var compacting = output.IndexOf("↻ compacting context…", StringComparison.Ordinal);
        var completed = output.IndexOf("compacted 8 → 2 messages", StringComparison.Ordinal);
        Assert.True(compacting >= 0 && completed > compacting);
    }

    private static async IAsyncEnumerable<StreamingUpdate> WaitForGate(
        TaskCompletionSource gate,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await gate.Task.WaitAsync(ct);
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = string.Empty });
    }

    private static async IAsyncEnumerable<StreamingUpdate> GateThenText(
        TaskCompletionSource gate,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await gate.Task.WaitAsync(ct);
        yield return StreamingUpdate.TextDelta("fresh output\n");
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = "fresh output" });
    }

    private static async IAsyncEnumerable<StreamingUpdate> SlowToolScript(
        TaskCompletionSource firstUpdate,
        TaskCompletionSource finish,
        FakeClock clock,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return StreamingUpdate.ToolStarted(StreamingScript.ReadStarted());
        firstUpdate.TrySetResult();
        await finish.Task.WaitAsync(ct);
        clock.Now += TimeSpan.FromSeconds(2);
        yield return StreamingUpdate.ToolFinished(StreamingScript.ReadFinished());
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = string.Empty });
    }

    private static async IAsyncEnumerable<StreamingUpdate> ToolThenProviderWaitScript(
        TaskCompletionSource ready,
        TaskCompletionSource nextRequest,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return StreamingUpdate.ToolStarted(StreamingScript.ReadStarted("src/Short.cs"));
        yield return StreamingUpdate.ToolFinished(StreamingScript.ReadFinished("src/Short.cs"));
        ready.TrySetResult();
        // After the tool round the render loop is awaiting MoveNextAsync; only explicit heartbeat
        // ticks (driven by the test) can animate the delayed spinner.
        await nextRequest.Task.WaitAsync(ct);
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = string.Empty });
    }

    private static async IAsyncEnumerable<StreamingUpdate> TextScript(
        string text,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        yield return StreamingUpdate.TextDelta(text);
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = text });
    }

    private static async IAsyncEnumerable<StreamingUpdate> ThrowingStream(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        yield return StreamingUpdate.TextDelta("Hello");
        throw new InvalidOperationException("stream failed");
    }

    private static async IAsyncEnumerable<StreamingUpdate> WaitForCancel(
        TaskCompletionSource<StreamingUpdate> pending,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await pending.Task.WaitAsync(ct);
        yield return StreamingUpdate.TextDelta("unreachable");
    }

    private static async IAsyncEnumerable<StreamingUpdate> LongBufferedScript(
        FakeClock clock,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        var text = "long response " + new string('x', 2_386);
        var chunkIndex = 0;
        foreach (var chunk in Chunk(text, 600))
        {
            ct.ThrowIfCancellationRequested();
            if (chunkIndex++ == 2)
                clock.Now += TimeSpan.FromSeconds(1);
            yield return StreamingUpdate.TextDelta(chunk);
        }
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = text });
    }

    private static async IAsyncEnumerable<StreamingUpdate> CompactionScript(
        ConsoleUi ui,
        FakeClock clock,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        yield return StreamingUpdate.TextDelta("0123456789");
        ui.Compacting();
        clock.Now += TimeSpan.FromSeconds(3);
        yield return StreamingUpdate.TextDelta("x");
        ui.Compacted(new CompactionResult(8_000, 2_000, 8, 2));
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = "done" });
    }

    private static IEnumerable<string> Chunk(string text, int size)
    {
        for (var i = 0; i < text.Length; i += size)
            yield return text.Substring(i, Math.Min(size, text.Length - i));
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
