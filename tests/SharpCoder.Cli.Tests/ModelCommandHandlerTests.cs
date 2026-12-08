using System.Reflection;
using Microsoft.Extensions.AI;
using SharpCoder.Cli.Tests.Component;
using Spectre.Console.Testing;
using ReasoningEffortLevel = Microsoft.Extensions.AI.ReasoningEffort;

namespace SharpCoder.Cli.Tests;

/// <summary>REPL <c>/model</c>, <c>/reasoning</c> and <c>/context-window</c> command behaviour.</summary>
public class ModelCommandHandlerTests
{
    private sealed class Harness
    {
        public TestConsole Console { get; } = TestConsoleFactory.Create(width: 160);
        public StringWriter Diagnostics { get; } = new();
        public ConsoleUi Ui { get; }
        public RuntimeModelSettings Settings { get; }
        public List<string?> SwitchRequests { get; } = [];
        public List<ReasoningEffortLevel?> ReasoningRequests { get; } = [];
        public List<int> ContextWindowRequests { get; } = [];
        public List<(string Setting, string? Previous, string? Current)> Recorded { get; } = [];
        public List<string> LiveKeys { get; } = [];
        public long ContextTokens { get; set; }
        public int RetainTokens { get; set; } = 16_000;
        public bool NextSwitchReturns { get; set; } = true;
        public Exception? SwitchException { get; set; }
        public Action<string>? AfterRecord { get; set; }
        public ModelCommandHandler Handler { get; }

        public Harness(bool withDelegates = true)
        {
            Ui = new ConsoleUi { RenderConsole = Console, StatusErrorWriter = Diagnostics };
            Settings = new RuntimeModelSettings(new CliOptions
            {
                Model = "copilot/test",
                ReasoningEffort = ReasoningEffortLevel.High,
            });
            Handler = new ModelCommandHandler(
                Ui,
                Settings,
                switchModel: withDelegates ? (model, _) =>
                {
                    SwitchRequests.Add(model);
                    if (SwitchException is { } ex)
                        throw ex;
                    var switched = NextSwitchReturns;
                    if (switched)
                        Settings.SetModel(model, model);
                    return Task.FromResult(switched);
                } : null,
                setReasoning: withDelegates ? level =>
                {
                    ReasoningRequests.Add(level);
                    Settings.SetReasoning(level);
                } : null,
                setContextWindow: withDelegates ? tokens =>
                {
                    ContextWindowRequests.Add(tokens);
                    Settings.SetContextWindow(tokens);
                } : null,
                currentContextTokens: () => ContextTokens,
                compactionThreshold: () => 0.8,
                retainTokens: () => RetainTokens,
                recordChange: (setting, previous, current, _) =>
                {
                    Recorded.Add((setting, previous, current));
                    AfterRecord?.Invoke(setting);
                    return Task.CompletedTask;
                },
                markLive: LiveKeys.Add);
        }
    }

    [Fact]
    public async Task HandleModelAsync_NoArguments_ShowsModelAndReasoning()
    {
        var h = new Harness();

        await h.Handler.HandleModelAsync(null, TestContext.Current.CancellationToken);

        Assert.Contains("model: copilot/test · reasoning: high", h.Console.Output, StringComparison.Ordinal);
        Assert.Empty(h.SwitchRequests);
        Assert.Empty(h.Recorded);
    }

    [Fact]
    public async Task HandleModelAsync_NameOnly_SwitchesModelAndKeepsReasoning()
    {
        var h = new Harness();

        await h.Handler.HandleModelAsync("ollama-local/llama3", TestContext.Current.CancellationToken);

        Assert.Equal(["ollama-local/llama3"], h.SwitchRequests);
        Assert.Empty(h.ReasoningRequests);
        Assert.Equal(ReasoningEffortLevel.High, h.Settings.Current.Reasoning);
        Assert.Contains("model: ollama-local/llama3 · reasoning: high", h.Console.Output, StringComparison.Ordinal);
        Assert.Equal(("model", "copilot/test", "ollama-local/llama3"), Assert.Single(h.Recorded));
        Assert.Contains("model.name", h.LiveKeys);
    }

    [Theory]
    [InlineData("extra-high", ReasoningEffortLevel.ExtraHigh)]
    [InlineData("xhigh", ReasoningEffortLevel.ExtraHigh)]
    [InlineData("HIGH", ReasoningEffortLevel.High)]
    [InlineData("default", null)]
    public async Task HandleModelAsync_NameAndReasoning_AppliesBoth(string text, ReasoningEffortLevel? expected)
    {
        var h = new Harness();

        await h.Handler.HandleModelAsync($"gpt-5 {text}", TestContext.Current.CancellationToken);

        Assert.Equal(["gpt-5"], h.SwitchRequests);
        Assert.Equal([expected], h.ReasoningRequests);
        Assert.Equal(expected, h.Settings.Current.Reasoning);
        Assert.Contains("model: gpt-5 · reasoning: " + RuntimeModelSettings.FormatReasoning(expected),
            h.Console.Output, StringComparison.Ordinal);
        Assert.Equal(
            [("model", "copilot/test", "gpt-5"), ("reasoning", "high", RuntimeModelSettings.FormatReasoning(expected))],
            h.Recorded);
    }

    [Fact]
    public async Task HandleModelAsync_InvalidReasoning_ReportsErrorAndDoesNotSwitch()
    {
        var h = new Harness();

        await h.Handler.HandleModelAsync("gpt-5 bogus", TestContext.Current.CancellationToken);

        Assert.Empty(h.SwitchRequests);
        Assert.Empty(h.ReasoningRequests);
        Assert.Contains("Unknown reasoning effort 'bogus'", h.Console.Output, StringComparison.Ordinal);
        Assert.Equal("copilot/test", h.Settings.Current.ConfiguredModel);
    }

    [Theory]
    [InlineData("a b c")]
    [InlineData("a  extra-high  high")]
    public async Task HandleModelAsync_TooManyArguments_ReportsError(string arg)
    {
        var h = new Harness();

        await h.Handler.HandleModelAsync(arg, TestContext.Current.CancellationToken);

        Assert.Empty(h.SwitchRequests);
        Assert.Contains("/model takes a model name and an optional reasoning level.", h.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleModelAsync_SwitchFails_ReportsErrorAndRecordsNothing()
    {
        var h = new Harness { SwitchException = new InvalidOperationException("GH_TOKEN or GITHUB_TOKEN is required for copilot provider") };

        await h.Handler.HandleModelAsync("copilot/x", TestContext.Current.CancellationToken);

        Assert.Contains("error: GH_TOKEN or GITHUB_TOKEN is required", h.Console.Output, StringComparison.Ordinal);
        Assert.Empty(h.Recorded);
        Assert.DoesNotContain("model.reasoning", h.LiveKeys);
        Assert.Equal("copilot/test", h.Settings.Current.ConfiguredModel);
    }

    [Fact]
    public async Task HandleModelAsync_SameModel_ReportsUnchanged()
    {
        var h = new Harness { NextSwitchReturns = false };

        await h.Handler.HandleModelAsync("copilot/test", TestContext.Current.CancellationToken);

        Assert.Contains("model unchanged: copilot/test", h.Console.Output, StringComparison.Ordinal);
        Assert.Empty(h.Recorded);
    }

    [Fact]
    public async Task HandleModelAsync_CancelledDuringRecording_KeepsModelAndReasoningTogether()
    {
        // Ctrl+C arriving after the model switch committed must not skip the reasoning half of
        // the command or report a cancellation for a change that is already live.
        using var cts = new CancellationTokenSource();
        var h = new Harness { AfterRecord = setting => { if (setting == "model") cts.Cancel(); } };

        await h.Handler.HandleModelAsync("gpt-5 low", cts.Token);

        Assert.Equal([ReasoningEffortLevel.Low], h.ReasoningRequests);
        Assert.Equal("gpt-5", h.Settings.Current.ConfiguredModel);
        Assert.Equal(ReasoningEffortLevel.Low, h.Settings.Current.Reasoning);
        Assert.Equal([("model", "copilot/test", "gpt-5"), ("reasoning", "high", "low")], h.Recorded);
        Assert.Contains("model: gpt-5 · reasoning: low", h.Console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("cancelled", h.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleModelAsync_WithoutSwitchDelegate_ReportsUnavailable()
    {
        var h = new Harness(withDelegates: false);

        await h.Handler.HandleModelAsync("gpt-5", TestContext.Current.CancellationToken);

        Assert.Contains("model switching is unavailable", h.Console.Output, StringComparison.Ordinal);
        Assert.Equal("copilot/test", h.Settings.Current.ConfiguredModel);
    }

    [Fact]
    public async Task HandleReasoningAsync_NoArguments_ShowsLevelAndChoices()
    {
        var h = new Harness();

        await h.Handler.HandleReasoningAsync(null, TestContext.Current.CancellationToken);

        Assert.Contains("reasoning: high (none, low, medium, high, extra-high, default)", h.Console.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("low", ReasoningEffortLevel.Low)]
    [InlineData("off", ReasoningEffortLevel.None)]
    [InlineData("default", null)]
    public async Task HandleReasoningAsync_ValidLevel_SetsIt(string text, ReasoningEffortLevel? expected)
    {
        var h = new Harness();

        await h.Handler.HandleReasoningAsync(text, TestContext.Current.CancellationToken);

        Assert.Equal([expected], h.ReasoningRequests);
        Assert.Equal(expected, h.Settings.Current.Reasoning);
        Assert.Contains("reasoning: " + RuntimeModelSettings.FormatReasoning(expected), h.Console.Output, StringComparison.Ordinal);
        Assert.Equal(("reasoning", "high", RuntimeModelSettings.FormatReasoning(expected)), Assert.Single(h.Recorded));
        Assert.Contains("model.reasoning", h.LiveKeys);
    }

    [Theory]
    [InlineData("ultra")]
    [InlineData("low high")]
    public async Task HandleReasoningAsync_InvalidInput_ReportsError(string arg)
    {
        var h = new Harness();

        await h.Handler.HandleReasoningAsync(arg, TestContext.Current.CancellationToken);

        Assert.Empty(h.ReasoningRequests);
        Assert.Equal(ReasoningEffortLevel.High, h.Settings.Current.Reasoning);
        Assert.Contains("error:", h.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleContextWindowAsync_NoArguments_ShowsWindowAndCompactionPoint()
    {
        var h = new Harness();

        await h.Handler.HandleContextWindowAsync(null, TestContext.Current.CancellationToken);

        Assert.Contains("context window: 1,000,000 tokens (compacts at ~800,000)", h.Console.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("200k", 200_000)]
    [InlineData("1m", 1_000_000)]
    [InlineData("65536", 65_536)]
    public async Task HandleContextWindowAsync_ValidCount_SetsIt(string text, int expected)
    {
        var h = new Harness { ContextTokens = 10_000 };

        await h.Handler.HandleContextWindowAsync(text, TestContext.Current.CancellationToken);

        Assert.Equal([expected], h.ContextWindowRequests);
        Assert.False(h.Settings.Current.ContextTokensIsDefault);
        Assert.Contains("model.context-tokens", h.LiveKeys);
        Assert.Equal(("context-window", "1000000", expected.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            Assert.Single(h.Recorded));
        Assert.DoesNotContain("evaluated at the start of the next turn", h.Console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("smaller than", h.Console.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    public async Task HandleContextWindowAsync_InvalidCount_ReportsError(string text)
    {
        var h = new Harness();

        await h.Handler.HandleContextWindowAsync(text, TestContext.Current.CancellationToken);

        Assert.Empty(h.ContextWindowRequests);
        Assert.Contains("/context-window expects a positive token count", h.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleContextWindowAsync_TooManyArguments_ReportsError()
    {
        var h = new Harness();

        await h.Handler.HandleContextWindowAsync("200k extra", TestContext.Current.CancellationToken);

        Assert.Empty(h.ContextWindowRequests);
        Assert.Contains("/context-window takes one token count", h.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleContextWindowAsync_ContextAboveNewCompactionPoint_ReportsNextTurnEvaluation()
    {
        var h = new Harness { ContextTokens = 170_000 };

        await h.Handler.HandleContextWindowAsync("200k", TestContext.Current.CancellationToken);

        // The next turn only evaluates compaction; the compactor may still decide there is
        // nothing to summarize, so the command must not promise a compaction.
        Assert.Contains(
            "current context is about 170,000 tokens; compaction will be evaluated at the start of the next turn, or run /compact now",
            h.Console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("smaller than the current context", h.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleContextWindowAsync_WindowBelowCurrentContext_WarnsButApplies()
    {
        var h = new Harness { ContextTokens = 170_000 };

        await h.Handler.HandleContextWindowAsync("150k", TestContext.Current.CancellationToken);

        Assert.Equal([150_000], h.ContextWindowRequests);
        Assert.Contains("smaller than the current context (about 170,000 tokens)", h.Diagnostics.ToString(), StringComparison.Ordinal);
        Assert.Contains("compaction will be evaluated at the start of the next turn", h.Diagnostics.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleContextWindowAsync_WindowBelowRetainTokens_WarnsButApplies()
    {
        var h = new Harness { ContextTokens = 0 };

        await h.Handler.HandleContextWindowAsync("8k", TestContext.Current.CancellationToken);

        Assert.Equal([8_000], h.ContextWindowRequests);
        Assert.Contains("smaller than the 16,000-token retain budget (--retain-tokens)", h.Diagnostics.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("evaluated at the start of the next turn", h.Console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("evaluated at the start of the next turn", h.Diagnostics.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleContextWindowAsync_EmptyHistory_ReportsNoCompaction()
    {
        var h = new Harness { ContextTokens = 0 };

        await h.Handler.HandleContextWindowAsync("200k", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("compaction", h.Console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("compaction", h.Diagnostics.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleContextWindowAsync_WithoutDelegate_ReportsUnavailable()
    {
        var h = new Harness(withDelegates: false);

        await h.Handler.HandleContextWindowAsync("200k", TestContext.Current.CancellationToken);

        Assert.Contains("changing the context window is unavailable", h.Console.Output, StringComparison.Ordinal);
        Assert.True(h.Settings.Current.ContextTokensIsDefault);
    }

    [Fact]
    public async Task ProgramSlashDispatch_ModelCommands_ReachHandler()
    {
        var console = TestConsoleFactory.Create(width: 160);
        var ui = new ConsoleUi { RenderConsole = console };
        var settings = new RuntimeModelSettings(new CliOptions());
        var handler = new ModelCommandHandler(ui, settings);
        var method = typeof(Program).GetMethod(
            "HandleSlashCommandAsync",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        foreach (var command in new[] { "/model", "/reasoning", "/context-window" })
        {
            Assert.False(await (Task<bool>)method.Invoke(null, [command, ui, null!, null!, handler, null])!);
        }

        Assert.Contains("model: provider default", console.Output, StringComparison.Ordinal);
        Assert.Contains("reasoning: provider default", console.Output, StringComparison.Ordinal);
        Assert.Contains("context window: 1,000,000 tokens", console.Output, StringComparison.Ordinal);

        Assert.False(await (Task<bool>)method.Invoke(null, ["/model", ui, null!, null!, null, null])!);
        Assert.Contains("/model is not available in this session.", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void HelpTextAndReplHelp_DocumentModelCommands()
    {
        Assert.Contains("/model <name> [reasoning]", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("/reasoning <level>", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("/context-window", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("<tokens> change the model", CliOptions.HelpText, StringComparison.Ordinal);

        var console = TestConsoleFactory.Create(width: 160);
        var ui = new ConsoleUi { RenderConsole = console };
        ui.ShowReplHelp();
        Assert.Contains("/model", console.Output, StringComparison.Ordinal);
        Assert.Contains("/reasoning", console.Output, StringComparison.Ordinal);
        Assert.Contains("/context-window", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void SlashCommandMayAffectStatusBar_IncludesModelCommands()
    {
        var method = typeof(Program).GetMethod("SlashCommandMayAffectStatusBar", BindingFlags.NonPublic | BindingFlags.Static)!;
        foreach (var command in new[] { "/model x", "/reasoning high", "/context-window 200k" })
        {
            Assert.True((bool)method.Invoke(null, [command])!);
        }
        Assert.False((bool)method.Invoke(null, ["/clear"])!);
    }
}
