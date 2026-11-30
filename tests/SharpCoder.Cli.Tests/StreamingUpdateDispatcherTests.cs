using SharpCoder;
using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Synchronous unit tests for the extracted streaming-update dispatcher. Scripted updates are
/// handled directly; there is no render loop, heartbeat, real timer, or wall-clock wait.
/// </summary>
public class StreamingUpdateDispatcherTests
{
    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    }

    [Fact]
    public void Handle_TextThenToolStartThenFinishThenCompleted_PreservesOrderAndResult()
    {
        var console = TestConsoleFactory.Create(width: 120);
        var harness = new Harness(console);
        var result = new AgentResult { Status = "Success", Message = "done" };

        harness.Dispatcher.Handle(StreamingUpdate.TextDelta("Before.\n"));
        harness.Dispatcher.Handle(StreamingUpdate.ToolStarted(Tool("write_file")));
        harness.Dispatcher.Handle(StreamingUpdate.ToolFinished(Tool("write_file")));
        harness.Dispatcher.Handle(StreamingUpdate.Completed(result));

        var output = console.Output;
        var before = output.IndexOf("Before.", StringComparison.Ordinal);
        var tool = output.IndexOf("Write", StringComparison.Ordinal);
        Assert.True(before >= 0, "preceding prose must be rendered");
        Assert.True(tool > before, "tool widget must follow the prose that preceded it");
        Assert.Same(result, harness.Dispatcher.Result);
        Assert.True(harness.Dispatcher.ReceivedText);
        Assert.Equal(1, harness.Ticks); // exactly one tick, from ToolCallCompleted
    }

    [Fact]
    public void Handle_StructuredUpdates_SuppressLegacyToolNarration()
    {
        var console = TestConsoleFactory.Create(width: 120);
        var harness = new Harness(console);

        harness.Dispatcher.Handle(StreamingUpdate.ToolStarted(Tool("write_file")));
        harness.Dispatcher.Handle(StreamingUpdate.TextDelta("\n\n`🔧 write_file(filePath=\"a.cs\")`\n"));
        harness.Dispatcher.Handle(StreamingUpdate.TextDelta("> wrote 3 lines\n"));
        harness.Dispatcher.Handle(StreamingUpdate.ToolFinished(Tool("write_file")));
        harness.Dispatcher.Handle(StreamingUpdate.TextDelta("After.\n"));
        harness.Writer.Flush();

        Assert.DoesNotContain("`🔧", console.Output);
        Assert.DoesNotContain("> wrote", console.Output);
        Assert.Contains("After.", console.Output);
        Assert.Equal(3, harness.Ticks);
    }

    [Fact]
    public void Handle_TransientStatusIsClearedBeforeMarkdownWidget()
    {
        var console = TestConsoleFactory.Create(width: 120);
        console.Profile.Capabilities.Interactive = true;
        var harness = new Harness(console, interactive: true);
        harness.Status.ResetForTurn(harness.Clock.Now);
        harness.Clock.Now += TimeSpan.FromSeconds(3);
        harness.Status.Tick(); // paint a live thinking frame
        Assert.Contains("thinking…", console.Output);

        var lengthBefore = console.Output.Length;
        harness.Dispatcher.Handle(StreamingUpdate.TextDelta("Fresh prose\n"));
        harness.Writer.Flush();

        var tail = console.Output[lengthBefore..];
        Assert.Contains("\r", tail); // transient frame erased before the widget
        Assert.Contains("Fresh prose", tail);
    }

    [Fact]
    public void Handle_ToolRound_ReArmsIdlePeriod()
    {
        var console = TestConsoleFactory.Create(width: 120);
        console.Profile.Capabilities.Interactive = true;
        var harness = new Harness(console, interactive: true);
        harness.Status.ResetForTurn(harness.Clock.Now);

        harness.Dispatcher.Handle(StreamingUpdate.ToolStarted(Tool("read_file")));
        harness.Dispatcher.Handle(StreamingUpdate.ToolFinished(Tool("read_file")));

        // NoteWaiting after the completed widget re-arms the delayed spinner while the provider
        // request is outstanding. One explicit tick past the fake delay paints it again.
        harness.Clock.Now += TimeSpan.FromSeconds(2) + TurnStatusIndicator.SpinnerFrameInterval;
        harness.Status.Tick();
        Assert.Contains("thinking…", console.Output);
    }

    [Fact]
    public void Handle_RawMode_KeepsOnlyModelText()
    {
        var console = TestConsoleFactory.Create(width: 120);
        console.Profile.Capabilities.Interactive = false;
        var harness = new Harness(console, mode: MarkdownMode.Raw);

        harness.Dispatcher.Handle(StreamingUpdate.TextDelta("plain model text"));
        harness.Dispatcher.Handle(StreamingUpdate.ToolStarted(Tool("write_file")));
        harness.Dispatcher.Handle(StreamingUpdate.ToolFinished(Tool("write_file")));
        harness.Dispatcher.Handle(StreamingUpdate.Completed(
            new AgentResult { Status = "Success", Message = "plain model text" }));

        Assert.Equal("plain model text", console.Output);
        Assert.True(harness.Dispatcher.ReceivedText);
    }

    private static ToolCallUpdate Tool(string name) => new()
    {
        Name = name,
        CallId = "c1",
        Arguments = new Dictionary<string, object?> { ["filePath"] = "a.cs" },
        Result = "ok",
        Elapsed = TimeSpan.FromMilliseconds(4),
    };

    /// <summary>
    /// Wires the dispatcher to real render collaborators and recording consoles, plus an
    /// explicit tick counter instead of a heartbeat. All collaborators are synchronous.
    /// </summary>
    private sealed class Harness
    {
        private readonly object _gate = new();

        public Harness(
            TestConsole console,
            bool interactive = false,
            MarkdownMode mode = MarkdownMode.Live)
        {
            Clock = new FakeClock();
            Status = new TurnStatusIndicator(console, () => Clock.Now, TimeSpan.FromSeconds(1), _gate,
                thinkingDelay: TimeSpan.FromSeconds(2))
            {
                InteractiveOverride = interactive,
                EnableGenerationStatus = false,
            };
            Writer = new StreamingMarkdownWriter(console, mode, () =>
            {
                lock (_gate) Status.Pause(restartIdle: true);
            });
            ToolRenderer = new StructuredToolCallRenderer(
                console, ToolDisplayMode.Compact, Writer.EffectiveMode == MarkdownMode.Raw, Status);
            Dispatcher = new StreamingUpdateDispatcher(
                Writer, ToolRenderer, Status, _gate, () => Clock.Now, Tick);
        }

        public FakeClock Clock { get; }
        public TurnStatusIndicator Status { get; }
        public StreamingMarkdownWriter Writer { get; }
        public StructuredToolCallRenderer ToolRenderer { get; }
        public StreamingUpdateDispatcher Dispatcher { get; }
        public int Ticks { get; private set; }

        private void Tick()
        {
            Ticks++;
            lock (_gate) Status.Tick();
        }
    }
}
