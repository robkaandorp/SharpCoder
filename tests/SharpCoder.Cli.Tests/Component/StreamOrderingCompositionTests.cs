using System.Runtime.CompilerServices;
using SharpCoder;
using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests.Component;

/// <summary>
/// Composition smoke tests for the composed render loop's output ordering. A no-op heartbeat
/// port keeps these deterministic: no timer or wall-clock wait is involved. The same ordering
/// rules are also asserted synchronously in <c>StreamingUpdateDispatcherTests</c>.
/// </summary>
public class StreamOrderingCompositionTests
{
    private static async IAsyncEnumerable<StreamingUpdate> Script(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        yield return StreamingUpdate.TextDelta("Before.\n");
        yield return StreamingUpdate.ToolStarted(Structured("write_file"));
        // Legacy narration (what CodingAgent still emits for other hosts).
        yield return StreamingUpdate.TextDelta("\n\n`🔧 write_file(filePath=\"a.cs\")`\n");
        yield return StreamingUpdate.ToolFinished(Structured("write_file"));
        yield return StreamingUpdate.TextDelta("> wrote 3 lines\n");
        yield return StreamingUpdate.RoundProgress(new RoundProgressUpdate
        {
            Round = 0, ToolCallsSoFar = 1, MaxSteps = 25,
        });
        yield return StreamingUpdate.TextDelta("After.\n");
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = "After." });
    }

    [Fact]
    public async Task RawMode_ContainsOnlyModelText()
    {
        var console = CompositionConsole.Recording();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Raw,
            RenderConsole = console,
            HeartbeatFactory = NoOpStatusHeartbeatFactory.Instance,
            StatusErrorWriter = new StringWriter(),
        };

        var result = await ui.RenderStreamAsync(Script(TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Contains("Before.", console.Output);
        Assert.Contains("After.", console.Output);
        Assert.DoesNotContain("🔧", console.Output);
        Assert.DoesNotContain("> wrote", console.Output);
        Assert.DoesNotContain("round 1", console.Output);
    }

    [Fact]
    public async Task LiveMode_RendersStructuredLinesNotLegacyNarration()
    {
        var console = CompositionConsole.Recording(width: 160);
        console.Profile.Capabilities.Interactive = true;
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            ToolDisplay = ToolDisplayMode.Verbose,
            RenderConsole = console,
            HeartbeatFactory = NoOpStatusHeartbeatFactory.Instance,
        };

        var result = await ui.RenderStreamAsync(Script(TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Contains("write_file", console.Output);
        Assert.Contains("filePath:", console.Output);
        Assert.Contains("a.cs", console.Output);
        Assert.Contains("wrote 3 lines", console.Output);
        Assert.Contains("round 1", console.Output);
        Assert.DoesNotContain("`🔧", console.Output);
        Assert.DoesNotContain("> wrote", console.Output);
    }

    [Fact]
    public async Task LiveMode_ProseBeforeToolCallIsRenderedBeforeTheToolLine()
    {
        var console = CompositionConsole.Recording();
        console.Profile.Capabilities.Interactive = true;
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            HeartbeatFactory = NoOpStatusHeartbeatFactory.Instance,
            StatusErrorWriter = new StringWriter(),
        };

        await ui.RenderStreamAsync(Script(TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        var output = console.Output;
        var before = output.IndexOf("Before.", StringComparison.Ordinal);
        var toolLine = output.IndexOf("🔧", StringComparison.Ordinal);
        var after = output.IndexOf("After.", StringComparison.Ordinal);
        Assert.True(before >= 0 && toolLine > before && after > toolLine,
            "reasoning → tool line → following prose must keep stream order");
    }

    [Fact]
    public async Task VerboseMode_ShowsSecondResultLine()
    {
        var console = CompositionConsole.Recording();
        console.Profile.Capabilities.Interactive = true;
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            VerboseToolResults = true,
            RenderConsole = console,
            HeartbeatFactory = NoOpStatusHeartbeatFactory.Instance,
        };

        await ui.RenderStreamAsync(Script(TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        Assert.Contains("second line", console.Output);
    }

    private static ToolCallUpdate Structured(string name) => new()
    {
        Name = name,
        CallId = "c1",
        Arguments = new Dictionary<string, object?> { ["filePath"] = "a.cs" },
        Result = "wrote 3 lines\nsecond line",
        Elapsed = TimeSpan.FromMilliseconds(4),
    };
}
