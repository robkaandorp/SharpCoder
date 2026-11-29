using System.Runtime.CompilerServices;
using SharpCoder;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

public class TurnStatusIndicatorTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    /// <summary>Mutable clock shared by a test and its async stream (which cannot take ref args).</summary>
    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; set; } = Start;
    }

    [Fact]
    public void Compacting_UsesInjectedConsoleAndShowsCompletionDetails()
    {
        var console = TestConsoleFactory.Create();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            ForceCompactionNoticesToRenderConsole = true,
        };

        ui.Compacting();
        ui.Compacted(new CompactionResult(10_000, 4_000, 12, 3));

        Assert.Contains("↻ compacting context…", console.Output);
        Assert.Contains("compacted 12 → 3 messages", console.Output);
        Assert.Contains("10,000 → 4,000 tokens", console.Output);
        Assert.Contains("-60%", console.Output);
    }

    [Fact]
    public async Task LongBufferedStream_RecordsProgressWithoutWaitingForRenderedBlocks()
    {
        var console = TestConsoleFactory.Create();
        var clock = new FakeClock();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Full,
            RenderConsole = console,
            EnableGenerationStatus = true,
            StatusClock = () => clock.Now,
            StatusRefreshInterval = TimeSpan.FromSeconds(1),
        };

        await ui.RenderStreamAsync(
            LongBufferedScript(clock, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        // Full markdown mode buffers the prose until the end, but generation progress must
        // still reflect all received deltas, even though no complete markdown block exists yet.
        Assert.Contains("… generating 600 chars · 0s", console.Output);
        Assert.Contains("… generating 1,200 chars · 0s", console.Output);
        Assert.Contains("… generating 1,800 chars · 1s", console.Output);
        Assert.Contains("… generating 2,400 chars · 1s", console.Output);
        Assert.Equal(1, CountOccurrences(console.Output, "long response"));
    }

    [Fact]
    public async Task LongLine_PartialMarkdownIsNotRenderedBeforeFinalFlush()
    {
        var console = TestConsoleFactory.Create();
        var clock = new FakeClock();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Full,
            RenderConsole = console,
            EnableGenerationStatus = true,
            StatusClock = () => clock.Now,
        };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var render = ui.RenderStreamAsync(
            WaitForGateThenLongLine(gate, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        Assert.Contains("generating", console.Output);
        Assert.DoesNotContain("long response", console.Output);
        gate.SetResult();
        await render;
        Assert.Equal(1, CountOccurrences(console.Output, "long response"));
    }

    [Fact]
    public async Task CompactionTakesPriorityOverGenerationAndShowsCompletionNotice()
    {
        var console = TestConsoleFactory.Create();
        var clock = new FakeClock();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Full,
            RenderConsole = console,
            EnableGenerationStatus = true,
            StatusClock = () => clock.Now,
            StatusRefreshInterval = TimeSpan.FromSeconds(1),
        };

        await ui.RenderStreamAsync(
            CompactionScript(ui, clock, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        var output = console.Output;
        Assert.Contains("… generating 10 chars · 0s", output);
        Assert.Contains("↻ compacting context…", output);
        Assert.Contains("compacted 8 → 2 messages", output);

        var compacting = output.IndexOf("↻ compacting context…", StringComparison.Ordinal);
        var completed = output.IndexOf("compacted 8 → 2 messages", StringComparison.Ordinal);
        Assert.True(compacting >= 0 && completed > compacting,
            "completion notice must follow the compaction start notice");
    }

    [Fact]
    public async Task RawMode_KeepsGenerationAndCompactionStatusOutOfRecordedOutput()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = false;
        using var diagnostics = new StringWriter();
        var clock = new FakeClock();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Raw,
            RenderConsole = console,
            EnableGenerationStatus = true,
            StatusClock = () => clock.Now,
            StatusErrorWriter = diagnostics,
        };

        ui.Compacting();
        ui.Compacted(new CompactionResult(100, 50, 4, 2));
        // Diagnostics go to stderr in production raw mode; only the model text reaches stdout.
        await ui.RenderStreamAsync(
            TextScript("plain model text", TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        Assert.Contains("compacting context", diagnostics.ToString());
        Assert.Contains("plain model text", console.Output);
        Assert.DoesNotContain("generating", console.Output);
        Assert.Equal("plain model text\n", console.Output);
    }

    [Fact]
    public async Task InteractiveSpinner_RepaintsOneLineWithoutNewlines()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        var clock = new FakeClock();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Full,
            RenderConsole = console,
            StatusInteractiveOverride = true,
            StatusClock = () => clock.Now,
            ThinkingDelay = TimeSpan.FromSeconds(2),
        };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var render = ui.RenderStreamAsync(
            WaitForGate(gate, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        // The first two seconds of provider latency must not add any transient output. Yield
        // once to the render loop's heartbeat before advancing the deterministic clock.
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("thinking…", console.Output);
        clock.Now += TimeSpan.FromSeconds(2) + TurnStatusIndicator.SpinnerFrameInterval;
        var frame = await WaitForStatusFrameAsync(console, " thinking…", TestContext.Current.CancellationToken);
        Assert.DoesNotContain('\n', frame);
        gate.SetResult();
        await render;
        Assert.DoesNotContain('\n', console.Output);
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
            StatusInteractiveOverride = true,
            StatusClock = () => clock.Now,
            ThinkingDelay = TimeSpan.FromSeconds(2),
        };

        ui.Compacting();
        clock.Now += TimeSpan.FromSeconds(3);
        // A second compaction callback from a background task must not postpone the spinner;
        // its completion can race with the next turn's idle timer.
        ui.Compacting();
        ui.Compacted(new CompactionResult(100, 50, 4, 2));
        ui.StatusForTests.Tick();

        Assert.Contains("thinking…", console.Output);
    }

    [Fact]
    public async Task NewOutput_ClearsLiveSpinnerBeforeItIsRendered()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        var clock = new FakeClock();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            StatusInteractiveOverride = true,
            StatusClock = () => clock.Now,
            ThinkingDelay = TimeSpan.FromSeconds(2),
        };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var render = ui.RenderStreamAsync(
            SpinnerThenOutputScript(gate, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        clock.Now += TimeSpan.FromSeconds(2);
        await WaitForStatusFrameAsync(console, "thinking…", TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var afterSpinner = console.Output.Length;
        gate.SetResult();
        await render.WaitAsync(cts.Token);

        var tail = console.Output[afterSpinner..];
        var outputAt = tail.IndexOf("fresh output", StringComparison.Ordinal);
        Assert.True(outputAt >= 0, "expected newly rendered output");
        var clearSequence = tail[..outputAt];
        // The transient row must be erased before the new widget is rendered.
        Assert.Contains("\r", clearSequence);
        Assert.DoesNotContain('\n', clearSequence);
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
        status.BeginToolCall("read_file: src/LongRunning.cs");
        for (var i = 0; i < 20; i++)
        {
            clock.Now += TurnStatusIndicator.SpinnerFrameInterval;
            status.Tick();
        }

        Assert.Contains("read_file: src/LongRunning.cs", console.Output);
        Assert.DoesNotContain("thinking…", console.Output);
        status.EndToolCall();
        clock.Now += TimeSpan.FromSeconds(3);
        status.Tick();
        Assert.DoesNotContain("thinking…", console.Output);
    }

    [Fact]
    public async Task ProviderWaitAfterToolRound_ShowsDelayedSpinnerAgain()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        var clock = new FakeClock();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            StatusInteractiveOverride = true,
            StatusClock = () => clock.Now,
            ThinkingDelay = TimeSpan.FromSeconds(2),
        };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var render = ui.RenderStreamAsync(
            ToolThenProviderWaitScript(ready, nextRequest, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
        await WaitForStatusFrameAsync(console, "Read", TestContext.Current.CancellationToken);

        // While waiting for the next provider request, the tool line is gone and a fresh two-second
        // idle period brings the thinking spinner back without any streaming updates.
        Assert.DoesNotContain("thinking…", console.Output);
        clock.Now += TimeSpan.FromSeconds(2) + TurnStatusIndicator.SpinnerFrameInterval;
        await WaitForStatusFrameAsync(console, "thinking…", TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        nextRequest.SetResult();
        await render.WaitAsync(cts.Token);
    }

    [Fact]
    public async Task InFlightToolCall_ShowsTransientNameAndElapsedTime()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = true,
        };

        status.BeginToolCall("execute_bash_command: dotnet test");
        clock.Now += TimeSpan.FromSeconds(2);
        status.Tick();
        status.EndToolCall();

        Assert.Contains("execute_bash_command: dotnet test", console.Output);
        Assert.DoesNotContain('\n', console.Output);

        // A slow tool call must keep repainting even when the agent emits no streaming updates.
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            StatusInteractiveOverride = true,
        };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var render = ui.RenderStreamAsync(
            StructuredToolScript(gate, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        await Task.Delay(650, TestContext.Current.CancellationToken);
        var whileRunning = console.Output;
        Assert.Contains("read_file: src/LongRunning.cs", whileRunning);
        gate.SetResult();
        await render;
    }

    [Fact]
    public async Task InteractivePrompt_ClearsToolStatusAndMutesHeartbeat()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Width = 80;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            StatusInteractiveOverride = true,
            StatusErrorWriter = new StringWriter(),
        };

        var render = ui.RenderStreamAsync(
            StructuredToolScript(gate, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        var startedOutput = await WaitForStatusFrameAsync(
            console,
            "read_file: src/LongRunning.cs",
            TestContext.Current.CancellationToken);

        // The prompt must own the terminal: clear the transient line, then suppress every
        // heartbeat repaint until the human has answered.
        var promptConsole = TestConsoleFactory.Create();
        var promptEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompter = new SpectreToolConfirmationPrompter(
            promptConsole,
            ct =>
            {
                promptEntered.TrySetResult();
                answer.Task.WaitAsync(ct).GetAwaiter().GetResult();
                return 'y';
            },
            ui.BeginInteractivePromptAction,
            ui.EndInteractivePromptAction);
        var beforePrompt = console.Output.Length;
        var prompt = BlockingPromptTestHelpers.AskOnDedicatedThreadAsync(
            prompter,
            AuthorizationContext("execute_bash_command", ("command", "printf '%s\n' 'HEAD' && git log -3")),
            TestContext.Current.CancellationToken);
        await promptEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var renderedOutput = console.Output;

        Assert.Contains("tool authorization: execute_bash_command", promptConsole.Output);
        Assert.True(renderedOutput.Length > beforePrompt);
        Assert.Contains("read_file: src/LongRunning.cs", startedOutput);
        Assert.EndsWith("\r", renderedOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("read_file: src/LongRunning.cs",
            renderedOutput[beforePrompt..], StringComparison.Ordinal);

        await Task.Delay(1_400, TestContext.Current.CancellationToken);
        Assert.Equal(renderedOutput, console.Output);
        answer.SetResult();
        await prompt;

        gate.SetResult();
        await render;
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
            frame => Assert.True(frame.Length < console.Profile.Width));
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
        Assert.Contains("… generating 100 chars · 0s", output);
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
        // Raw status frames use literal carriage returns, including when clearing the line.
        Assert.DoesNotContain('\n', output);
        Assert.Contains("↻ compacting context… 0s", output);
        Assert.Contains("↻ compacting context… 2s", output);
        Assert.Contains(new string(' ', 24), output);
    }

    [Fact]
    public async Task Cancellation_ClearsTransientStatusAndPropagates()
    {
        var console = TestConsoleFactory.Create();
        console.Profile.Capabilities.Interactive = true;
        var clock = new FakeClock();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            StatusInteractiveOverride = true,
            EnableGenerationStatus = true,
            StatusClock = () => clock.Now,
        };
        using var cts = new CancellationTokenSource();
        var pending = new TaskCompletionSource<StreamingUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);

        // This test deliberately uses its own token source to cancel an in-flight stream.
#pragma warning disable xUnit1051
        var render = ui.RenderStreamAsync(WaitForCancel(pending, cts.Token), cts.Token);
#pragma warning restore xUnit1051
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => render);

        // Cancelling before the delayed spinner appears must leave the terminal untouched.
        Assert.DoesNotContain('\n', console.Output);
        Assert.DoesNotContain("thinking…", console.Output);
    }

    private static async IAsyncEnumerable<StreamingUpdate> LongBufferedScript(
        FakeClock clock,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        var text = "long response " + new string('x', 2_386);
        // A markdown block with no trailing newline stays buffered in Full mode. Advance the
        // injectable clock halfway through to exercise the elapsed-time refresh boundary.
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

    private static async Task<string> WaitForStatusFrameAsync(
        TestConsole console,
        string expected,
        CancellationToken ct)
    {
        for (var i = 0; i < 50; i++)
        {
            var output = console.Output;
            if (output.Contains(expected, StringComparison.Ordinal))
                return output;
            await Task.Delay(20, ct);
        }
        Assert.Fail($"status frame '{expected}' was not rendered");
        return string.Empty;
    }

    private static ToolAuthorizationContext AuthorizationContext(
        string toolName,
        params (string Name, object? Value)[] args)
    {
        var ctor = typeof(ToolAuthorizationContext).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            new[] { typeof(string), typeof(string), typeof(IReadOnlyDictionary<string, object?>) },
            modifiers: null)!;
        var dictionary = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in args)
            dictionary[name] = value;
        return (ToolAuthorizationContext)ctor.Invoke(new object?[]
        {
            toolName, "test-correlation", dictionary,
        });
    }

    private static async IAsyncEnumerable<StreamingUpdate> StructuredToolScript(
        TaskCompletionSource gate,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return StreamingUpdate.ToolStarted(new ToolCallUpdate
        {
            Name = "read_file",
            CallId = "call-1",
            Arguments = new Dictionary<string, object?> { ["filePath"] = "src/LongRunning.cs" },
        });
        await gate.Task.WaitAsync(ct);
        yield return StreamingUpdate.ToolFinished(new ToolCallUpdate
        {
            Name = "read_file",
            CallId = "call-1",
            Arguments = new Dictionary<string, object?> { ["filePath"] = "src/LongRunning.cs" },
            Result = "ok",
            Elapsed = TimeSpan.FromSeconds(2),
        });
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = string.Empty });
    }

    private static async IAsyncEnumerable<StreamingUpdate> SpinnerThenOutputScript(
        TaskCompletionSource gate,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await gate.Task.WaitAsync(ct);
        yield return StreamingUpdate.TextDelta("fresh output\n");
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = "fresh output" });
    }

    private static async IAsyncEnumerable<StreamingUpdate> ToolThenProviderWaitScript(
        TaskCompletionSource ready,
        TaskCompletionSource nextRequest,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return StreamingUpdate.ToolStarted(new ToolCallUpdate
        {
            Name = "read_file",
            CallId = "call-1",
            Arguments = new Dictionary<string, object?> { ["filePath"] = "src/Short.cs" },
        });
        yield return StreamingUpdate.ToolFinished(new ToolCallUpdate
        {
            Name = "read_file",
            CallId = "call-1",
            Arguments = new Dictionary<string, object?> { ["filePath"] = "src/Short.cs" },
            Result = "ok",
            Elapsed = TimeSpan.FromMilliseconds(10),
        });
        ready.TrySetResult();
        // The provider request after the tool round produces no streaming updates. The render
        // loop is awaiting MoveNextAsync here, so only its heartbeat can animate the spinner.
        await nextRequest.Task.WaitAsync(ct);
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = string.Empty });
    }

    private static async IAsyncEnumerable<StreamingUpdate> WaitForGate(
        TaskCompletionSource gate,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await gate.Task.WaitAsync(ct);
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = string.Empty });
    }

    private static async IAsyncEnumerable<StreamingUpdate> WaitForGateThenLongLine(
        TaskCompletionSource gate,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return StreamingUpdate.TextDelta(new string('x', 600));
        await gate.Task.WaitAsync(ct);
        yield return StreamingUpdate.TextDelta(" long response " + new string('y', 600));
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = "done" });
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
        // A callback-driven text update from the stream proves a long compaction can refresh
        // without waiting for its completion callback.
        yield return StreamingUpdate.TextDelta("x"); // triggers a render-loop Tick while compacting
        ui.Compacted(new CompactionResult(8_000, 2_000, 8, 2));
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = "done" });
    }

    private static async IAsyncEnumerable<StreamingUpdate> TextScript(
        string text,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        yield return StreamingUpdate.TextDelta(text);
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = text });
    }

    private static async IAsyncEnumerable<StreamingUpdate> WaitForCancel(
        TaskCompletionSource<StreamingUpdate> pending,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await pending.Task.WaitAsync(ct);
        yield return StreamingUpdate.TextDelta("unreachable");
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

    private static IEnumerable<string> Chunk(string text, int size)
    {
        for (var i = 0; i < text.Length; i += size)
            yield return text.Substring(i, Math.Min(size, text.Length - i));
    }
}
