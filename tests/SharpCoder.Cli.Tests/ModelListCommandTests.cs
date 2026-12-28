using Microsoft.Extensions.AI;
using SharpCoder.Providers;
using Spectre.Console.Testing;
using static SharpCoder.Cli.Tests.FakeModelCatalog;
using ReasoningEffortLevel = Microsoft.Extensions.AI.ReasoningEffort;

namespace SharpCoder.Cli.Tests;

/// <summary><c>/models</c>, the <c>/model</c> validation, the detail view and the reasoning notices.</summary>
public class ModelListCommandTests
{
    private sealed class Harness
    {
        public TestConsole Console { get; } = TestConsoleFactory.Create(width: 180);
        public StringWriter Diagnostics { get; } = new();
        public FakeModelCatalog Catalog { get; } = new();
        public RuntimeModelSettings Settings { get; }
        public ConsoleUi Ui { get; }
        public ModelCommandHandler Handler { get; }
        public List<string?> SwitchRequests { get; } = [];
        public Func<string?, bool> SwitchResult { get; set; } = _ => true;

        private int _mark;

        /// <summary>Console output printed since the last <see cref="Mark"/>.</summary>
        public string Output => Console.Output[_mark..];

        /// <summary>Starts a fresh output window; earlier output is ignored by <see cref="Output"/>.</summary>
        public void Mark() => _mark = Console.Output.Length;

        public Harness(string model = "copilot/claude-sonnet-4.6", ReasoningEffortLevel? reasoning = null)
        {
            Ui = new ConsoleUi { RenderConsole = Console, StatusErrorWriter = Diagnostics };
            // Only the active provider is "set up" unless a test adds more; a bare /models lists the configured ones.
            Catalog.Configured.Clear();
            Catalog.Configured.Add(Catalog.ParseProviderAndModel(model).Provider);
            Settings = new RuntimeModelSettings(new CliOptions { Model = model, ReasoningEffort = reasoning });
            Handler = new ModelCommandHandler(
                Ui,
                Settings,
                switchModel: (m, _) =>
                {
                    SwitchRequests.Add(m);
                    var switched = SwitchResult(m);
                    if (switched)
                        Settings.SetModel(m, m);
                    return Task.FromResult(switched);
                },
                setReasoning: level => Settings.SetReasoning(level),
                setContextWindow: tokens => Settings.SetContextWindow(tokens),
                catalog: Catalog);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IReadOnlyList<ProviderModelInfo> CopilotList() =>
    [
        Chat("claude-sonnet-4.6", context: 200_000, prompt: 128_000, reasoning: Levels("low", "medium", "high")),
        Chat("gpt-5.2", context: 264_000, prompt: 128_000, reasoning: Levels("low", "medium", "high", "xhigh")),
        Chat("gpt-5.4-nano", hidden: true, context: 128_000, prompt: 64_000, reasoning: Levels("none", "low", "high")),
        Chat("gpt-4o", hidden: true, context: 128_000, prompt: 64_000, reasoning: NotSupported()),
        OfType("text-embedding-3-small", "embeddings"),
    ];

    // ── /models table ───────────────────────────────────────────────────────

    [Fact]
    public async Task Models_WithOneConfiguredProvider_ListsIt_HidesHiddenAndCountsThem()
    {
        var h = new Harness();
        h.Catalog.Lists["copilot"] = CopilotList();

        await h.Handler.HandleModelsAsync(null, Ct);

        Assert.Contains("copilot — 2 models (+2 hidden; /models copilot all)", h.Output);
        Assert.Contains("claude-sonnet-4.6", h.Output);
        Assert.Contains("gpt-5.2", h.Output);
        Assert.DoesNotContain("gpt-5.4-nano", h.Output);
        Assert.DoesNotContain("gpt-4o", h.Output);
        Assert.DoesNotContain("text-embedding", h.Output);
        Assert.Contains("200,000", h.Output);
        Assert.Contains("128,000", h.Output);
        Assert.Contains("low, medium, high", h.Output);
        Assert.Contains("active", h.Output);
        Assert.Equal(["list:copilot"], h.Catalog.Calls);
        Assert.Contains("not configured: ollama-cloud, ollama-local, mistral", h.Output);
    }

    [Fact]
    public async Task Models_WithoutAProvider_ListsEveryConfiguredProvider_ActiveFirst_AndNamesTheRest()
    {
        var h = new Harness("ollama-cloud/gpt-oss:120b");
        h.Catalog.Configured.Add("copilot");
        h.Catalog.Lists["copilot"] = CopilotList();
        h.Catalog.Lists["ollama-cloud"] = [Chat("gpt-oss:120b"), Chat("glm-5.4")];

        await h.Handler.HandleModelsAsync(null, Ct);

        Assert.Contains("ollama-cloud — 2 models", h.Output);
        Assert.Contains("copilot — 2 models (+2 hidden; /models copilot all)", h.Output);
        Assert.True(h.Output.IndexOf("ollama-cloud — ", StringComparison.Ordinal) < h.Output.IndexOf("copilot — ", StringComparison.Ordinal));
        Assert.Contains("glm-5.4", h.Output);
        Assert.Contains("claude-sonnet-4.6", h.Output);
        Assert.Equal(["ollama-cloud", "copilot"], h.Catalog.Calls.Select(c => c["list:".Length..]).OrderByDescending(c => c == "ollama-cloud").ToArray());
        Assert.Contains("not configured: ollama-local, mistral (name one, for example /models ollama-local, to list it anyway).", h.Output);
        Assert.DoesNotContain("list:ollama-local", string.Join(',', h.Catalog.Calls));
        // "active" marks only the active provider's own row.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(h.Output, "active"));
    }

    [Fact]
    public async Task Models_WithoutAProvider_AllConfigured_ListsAllFour_AndNoNotConfiguredLine()
    {
        var h = new Harness();
        h.Catalog.Configured.Add("ollama-cloud");
        h.Catalog.Configured.Add("ollama-local");
        h.Catalog.Configured.Add("mistral");
        h.Catalog.Lists["copilot"] = CopilotList();
        h.Catalog.Lists["ollama-cloud"] = [Chat("glm-5.4")];
        h.Catalog.Lists["ollama-local"] = [Chat("llama3:latest")];
        h.Catalog.Lists["mistral"] = [Chat("mistral-5-flash")];

        await h.Handler.HandleModelsAsync(null, Ct);

        Assert.Contains("copilot — ", h.Output);
        Assert.Contains("ollama-cloud — 1 model", h.Output);
        Assert.Contains("ollama-local — 1 model", h.Output);
        Assert.Contains("mistral — 1 model", h.Output);
        Assert.DoesNotContain("not configured", h.Output);
    }

    [Fact]
    public async Task Models_WithoutAProvider_OneProviderFailing_StillListsTheOthers()
    {
        var h = new Harness();
        h.Catalog.Configured.Add("ollama-local");
        h.Catalog.Lists["copilot"] = CopilotList();
        h.Catalog.ListFailures["ollama-local"] = new HttpRequestException("connection refused");

        await h.Handler.HandleModelsAsync(null, Ct);

        Assert.Contains("copilot — 2 models", h.Output);
        Assert.Contains("error: could not list ollama-local models: connection refused", h.Output);
    }

    [Fact]
    public async Task Models_WithoutAProvider_TextFilterSearchesEveryConfiguredProvider()
    {
        var h = new Harness();
        h.Catalog.Configured.Add("ollama-cloud");
        h.Catalog.Lists["copilot"] = CopilotList();
        h.Catalog.Lists["ollama-cloud"] = [Chat("gpt-oss:120b"), Chat("glm-5.4")];

        await h.Handler.HandleModelsAsync("gpt", Ct);

        Assert.Contains("copilot — 1 model matching 'gpt' (+2 hidden", h.Output);
        Assert.Contains("ollama-cloud — 1 model matching 'gpt'", h.Output);
        Assert.DoesNotContain("glm-5.4", h.Output);

        h.Mark();
        await h.Handler.HandleModelsAsync("zzz", Ct);
        Assert.Contains("no copilot, ollama-cloud model matches 'zzz'.", h.Output);
    }

    [Fact]
    public async Task Models_WithoutAProvider_ActiveProviderIsAlwaysListed_EvenWhenNotConfigured()
    {
        // The user runs a model, so its provider's error is the useful answer, not silence.
        var h = new Harness("ollama-local/llama3");
        h.Catalog.Configured.Clear();
        h.Catalog.ListFailures["ollama-local"] = new HttpRequestException("connection refused");

        await h.Handler.HandleModelsAsync(null, Ct);

        Assert.Contains("error: could not list ollama-local models: connection refused", h.Output);
        Assert.Equal(["list:ollama-local"], h.Catalog.Calls);
        Assert.Contains("not configured: copilot, ollama-cloud, mistral", h.Output);
    }

    [Fact]
    public async Task Models_Mistral_HidesSecondaryAliasesByDefault_ShowsWithAll_AndRefreshDetailFetchesOnce()
    {
        var h = new Harness("mistral/mistral-5-flash");
        h.Catalog.Credentialed.Add("mistral");
        h.Catalog.Configured.Add("mistral");
        h.Catalog.Lists["mistral"] =
        [
            Chat("mistral-5-flash", context: 1_000_000, reasoning: Levels("low", "high", "max")),
            Chat("mistral-5-flash-2603", hidden: true, context: 1_000_000, reasoning: Levels("low", "high", "max")),
            OfType("mistral-embed", "embedding"),
        ];

        await h.Handler.HandleModelsAsync("mistral", Ct);
        Assert.Contains("mistral — 1 model (+1 hidden; /models mistral all)", h.Output);
        Assert.Contains("mistral-5-flash", h.Output);
        Assert.DoesNotContain("mistral-5-flash-2603", h.Output);
        Assert.DoesNotContain("mistral-embed", h.Output);

        h.Mark();
        await h.Handler.HandleModelsAsync("mistral all", Ct);
        Assert.Contains("mistral-5-flash-2603", h.Output);
        Assert.Contains("hidden", h.Output);

        var callsBefore = h.Catalog.Calls.Count;
        await h.Handler.HandleModelsAsync("mistral mistral-5-flash refresh", Ct);
        var refreshCalls = h.Catalog.Calls.Skip(callsBefore).ToList();
        Assert.Equal(["list:mistral:refresh"], refreshCalls);

        // Mistral IDs are case-sensitive: wrong-case spelling is refused with closest suggestion.
        h.Mark();
        await h.Handler.HandleModelAsync("mistral/MISTRAL-5-FLASH", Ct);
        Assert.Contains("is not offered by mistral", h.Output);
        Assert.Contains("Closest: mistral-5-flash", h.Output);

        // Empty suffix "mistral/" validates the provider's default model ("mistral-5-flash").
        h.Mark();
        h.Catalog.Lists["mistral"] = [Chat("mistral-small-latest")];
        await h.Handler.HandleModelAsync("mistral/", Ct);
        Assert.Contains("'mistral-5-flash' is not offered by mistral", h.Output);
    }

    [Fact]
    public async Task Models_NamingAProvider_ListsOnlyThatOne_EvenWhenOthersAreConfigured()
    {
        var h = new Harness();
        h.Catalog.Configured.Add("ollama-cloud");
        h.Catalog.Lists["ollama-cloud"] = [Chat("glm-5.4")];

        await h.Handler.HandleModelsAsync("ollama-cloud", Ct);

        Assert.Equal(["list:ollama-cloud"], h.Catalog.Calls);
        Assert.DoesNotContain("not configured", h.Output);
    }

    [Fact]
    public async Task Models_WithoutAProvider_CancellationPropagatesFromAnyProvider()
    {
        var h = new Harness();
        h.Catalog.Configured.Add("ollama-local");
        h.Catalog.HangList = true;
        using var cts = new CancellationTokenSource();

        var pending = h.Handler.HandleModelsAsync(null, cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task Models_All_ShowsHiddenAfterTheOthers_MarkedHidden_AndNeverNonChat()
    {
        var h = new Harness();
        h.Catalog.Lists["copilot"] = CopilotList();

        await h.Handler.HandleModelsAsync("copilot all", Ct);

        Assert.Contains("copilot — 4 models (all)", h.Output);
        Assert.True(h.Output.IndexOf("gpt-5.2", StringComparison.Ordinal) < h.Output.IndexOf("gpt-5.4-nano", StringComparison.Ordinal));
        Assert.Contains("hidden", h.Output);
        Assert.DoesNotContain("text-embedding", h.Output);
    }

    [Fact]
    public async Task Models_Ollama_HidesToolless_AndNeverListsDecisionModels_ShowsUnknownCapabilities()
    {
        var h = new Harness("ollama-cloud/gpt-oss:120b");
        h.Catalog.Lists["ollama-cloud"] =
        [
            Chat("gpt-oss:120b"),
            Chat("embed-ish", tools: false),
            OfType("clef:27b", "decision"),
            new ProviderModelInfo("llama3:latest"), // no capabilities at all: shown
        ];

        await h.Handler.HandleModelsAsync(null, Ct);
        Assert.Contains("ollama-cloud — 2 models (+1 without tools; /models ollama-cloud all)", h.Output);
        Assert.Contains("llama3:latest", h.Output);
        Assert.DoesNotContain("embed-ish", h.Output);
        Assert.DoesNotContain("clef", h.Output);

        h.Mark();
        await h.Handler.HandleModelsAsync("all", Ct);
        Assert.Contains("embed-ish", h.Output);
        Assert.Contains("no tools", h.Output);
        Assert.DoesNotContain("clef", h.Output);
    }

    [Fact]
    public async Task Models_OtherProvider_Filter_Refresh_AndNoMatch()
    {
        var h = new Harness();
        h.Catalog.Lists["ollama-local"] = [Chat("llama3:latest"), Chat("qwen3:8b")];

        await h.Handler.HandleModelsAsync("ollama-local QWEN refresh", Ct);
        Assert.Equal(["list:ollama-local:refresh"], h.Catalog.Calls);
        Assert.Contains("ollama-local — 1 model matching 'QWEN'", h.Output);
        Assert.Contains("qwen3:8b", h.Output);
        Assert.DoesNotContain("llama3", h.Output);
        Assert.DoesNotContain("active", h.Output); // the active model is on another provider

        h.Mark();
        await h.Handler.HandleModelsAsync("ollama-local nothing-like-it", Ct);
        Assert.Contains("no ollama-local model matches 'nothing-like-it'.", h.Output);
    }

    [Fact]
    public async Task Models_AreSortedAlphabetically_IgnoringCase_WithTheLeftOutGroupAfterwards()
    {
        var h = new Harness("ollama-local/zeta");
        h.Catalog.Lists["ollama-local"] =
        [
            Chat("zeta"), Chat("Beta"), Chat("alpha"), Chat("gamma"),
            Chat("delta-notools", tools: false), Chat("Aardvark-notools", tools: false),
        ];

        await h.Handler.HandleModelsAsync(null, Ct);
        AssertInOrder(h.Output, "alpha", "Beta", "gamma", "zeta");

        h.Mark();
        await h.Handler.HandleModelsAsync("all", Ct);
        AssertInOrder(h.Output, "alpha", "Beta", "gamma", "zeta", "Aardvark-notools", "delta-notools");
    }

    [Fact]
    public async Task Models_SortWorksAcrossProviders_EachListOnItsOwn()
    {
        var h = new Harness("ollama-cloud/cloud-b");
        h.Catalog.Configured.Add("copilot");
        h.Catalog.Lists["ollama-cloud"] = [Chat("cloud-c"), Chat("cloud-b"), Chat("cloud-a")];
        h.Catalog.Lists["copilot"] = [Chat("z-model"), Chat("m-model")];

        await h.Handler.HandleModelsAsync(null, Ct);

        // Providers stay active-first; the order inside each is alphabetical.
        AssertInOrder(h.Output, "ollama-cloud — ", "cloud-a", "cloud-b", "cloud-c", "copilot — ", "m-model", "z-model");
    }

    private static void AssertInOrder(string output, params string[] items)
    {
        var at = -1;
        foreach (var item in items)
        {
            var next = output.IndexOf(item, at + 1, StringComparison.Ordinal);
            Assert.True(next > at, $"'{item}' is not after the previous item in:\n{output}");
            at = next;
        }
    }

    [Fact]
    public async Task Models_RowCap_ShowsFooter()
    {
        var h = new Harness("ollama-local/m0");
        h.Catalog.Lists["ollama-local"] = Enumerable.Range(0, 52).Select(i => Chat($"m{i:D2}")).ToList();

        await h.Handler.HandleModelsAsync(null, Ct);

        Assert.Contains("… 12 more; narrow with /models <text>", h.Output);
        Assert.Contains("m39", h.Output);
        Assert.DoesNotContain("m40", h.Output);
    }

    [Fact]
    public async Task Models_NeutralisesTerminalControlCharacters_AndMarkupInRemoteNames()
    {
        var h = new Harness("ollama-local/x");
        h.Catalog.Lists["ollama-local"] = [Chat("evil[red]name\u001b[2J")];

        await h.Handler.HandleModelsAsync(null, Ct);

        Assert.DoesNotContain('\u001b', h.Output);
        Assert.Contains("evil[red]name[2J", h.Output);
    }

    [Fact]
    public async Task Models_FailuresAreOneErrorLine_AndCancellationPropagates()
    {
        var h = new Harness();
        h.Catalog.ListFailures["copilot"] = new HttpRequestException("HTTP 401");
        await h.Handler.HandleModelsAsync(null, Ct);
        Assert.Contains("error: could not list copilot models: HTTP 401", h.Output);

        h.Mark();
        h.Catalog.ListFailures["copilot"] = new InvalidOperationException("GH_TOKEN or GITHUB_TOKEN is required for copilot provider");
        await h.Handler.HandleModelsAsync(null, Ct);
        Assert.Contains("error: GH_TOKEN or GITHUB_TOKEN is required for copilot provider", h.Output);

        h.Catalog.ListFailures.Clear();
        h.Catalog.HangList = true;
        using var cts = new CancellationTokenSource();
        var pending = h.Handler.HandleModelsAsync(null, cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    // ── detail view ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Models_ExactId_ShowsDetailWithPromptBudgetAndReasoningTable()
    {
        var h = new Harness();
        h.Catalog.Lists["copilot"] = CopilotList();

        await h.Handler.HandleModelsAsync("GPT-5.2", Ct);

        Assert.Contains("copilot/gpt-5.2", h.Output);
        Assert.Contains("264,000 tokens", h.Output);
        Assert.Contains("128,000 tokens", h.Output);
        Assert.Contains("extra-high", h.Output);
        Assert.Contains("xhigh", h.Output);
        Assert.Contains("✓", h.Output);
        Assert.Contains("✗", h.Output);
    }

    [Fact]
    public async Task Models_ExactId_OllamaDetailFetchesContextLength_AndFailureIsADimLine()
    {
        var h = new Harness("ollama-cloud/gpt-oss:120b");
        h.Catalog.Lists["ollama-cloud"] = [Chat("gpt-oss:120b", reasoning: NoLevels())];
        h.Catalog.Details["ollama-cloud/gpt-oss:120b"] = Chat("gpt-oss:120b", context: 131_072, reasoning: Levels("low", "medium", "high"));

        await h.Handler.HandleModelsAsync("gpt-oss:120b", Ct);
        Assert.Contains("131,072 tokens", h.Output);

        h.Mark();
        h.Catalog.DetailFailure = new TimeoutException("timed out after 5 s");
        await h.Handler.HandleModelsAsync("gpt-oss:120b", Ct);
        Assert.Contains("model details unavailable (timed out after 5 s)", h.Output);
        Assert.Contains("ollama-cloud/gpt-oss:120b", h.Output);
    }

    [Fact]
    public async Task BareModel_KeepsItsFirstLine_AndAddsTheDetail()
    {
        var h = new Harness(reasoning: ReasoningEffortLevel.High);
        h.Catalog.Lists["copilot"] = CopilotList();

        await h.Handler.HandleModelAsync(null, Ct);

        Assert.Contains("model: copilot/claude-sonnet-4.6 · reasoning: high", h.Output);
        Assert.Contains("200,000 tokens", h.Output);
        Assert.Empty(h.SwitchRequests);
    }

    [Fact]
    public async Task BareModel_DetailFailureStillPrintsTheFirstLine()
    {
        var h = new Harness();
        h.Catalog.DetailFailure = new HttpRequestException("connection refused");

        await h.Handler.HandleModelAsync(null, Ct);

        Assert.Contains("model: copilot/claude-sonnet-4.6", h.Output);
        Assert.Contains("model details unavailable (connection refused)", h.Output);
    }

    // ── /model validation ───────────────────────────────────────────────────

    [Fact]
    public async Task Model_Present_Switches()
    {
        var h = new Harness();
        h.Catalog.Lists["copilot"] = CopilotList();

        await h.Handler.HandleModelAsync("copilot/GPT-5.2", Ct);

        Assert.Equal(["copilot/GPT-5.2"], h.SwitchRequests);
    }

    [Fact]
    public async Task Model_HiddenCopilotModel_IsAccepted()
    {
        var h = new Harness();
        h.Catalog.Lists["copilot"] = CopilotList();

        await h.Handler.HandleModelAsync("gpt-5.4-nano", Ct);

        Assert.Equal(["gpt-5.4-nano"], h.SwitchRequests);
    }

    [Fact]
    public async Task Model_OllamaToollessModel_AndLatestTag_AreAccepted()
    {
        var h = new Harness("ollama-local/llama3");
        h.Catalog.Lists["ollama-local"] = [Chat("llama3:latest", tools: false)];

        await h.Handler.HandleModelAsync("ollama-local/llama3", Ct);

        Assert.Equal(["ollama-local/llama3"], h.SwitchRequests);
    }

    [Fact]
    public async Task Model_Absent_IsRefusedWithClosestNames_AndTheSwitchIsNeverCalled()
    {
        var h = new Harness();
        h.Catalog.Lists["copilot"] = CopilotList();

        await h.Handler.HandleModelAsync("gpt-5.3", Ct);

        Assert.Empty(h.SwitchRequests);
        Assert.Contains("error: 'gpt-5.3' is not offered by copilot. Closest: gpt-5.2", h.Output);
        Assert.Contains("Run /models copilot.", h.Output);
        Assert.Equal("copilot/claude-sonnet-4.6", h.Settings.Current.DisplayModel);
    }

    [Fact]
    public async Task Model_NotAChatModel_IsRefusedWithItsOwnMessage()
    {
        var h = new Harness("ollama-cloud/gpt-oss:120b");
        h.Catalog.Lists["ollama-cloud"] = [Chat("gpt-oss:120b"), OfType("clef:27b", "decision")];
        h.Catalog.Lists["copilot"] = CopilotList();

        await h.Handler.HandleModelAsync("ollama-cloud/clef:27b", Ct);
        Assert.Contains("error: 'clef:27b' is a decision model, not a chat model.", h.Output);

        h.Mark();
        await h.Handler.HandleModelAsync("copilot/text-embedding-3-small", Ct);
        Assert.Contains("'text-embedding-3-small' is not a chat model (type: embeddings).", h.Output);
        Assert.Empty(h.SwitchRequests);
    }

    [Fact]
    public async Task Model_ListUnavailable_WarnsAndSwitchesAnyway()
    {
        var h = new Harness();
        h.Catalog.ListFailures["copilot"] = new HttpRequestException("HTTP 503");

        await h.Handler.HandleModelAsync("brand-new-model", Ct);

        Assert.Equal(["brand-new-model"], h.SwitchRequests);
        var warning = h.Diagnostics.ToString();
        Assert.Contains("warning: could not verify 'brand-new-model' (HTTP 503); switching anyway.", warning);
    }

    [Fact]
    public async Task Model_ListWithoutChatEntries_ProvesNothing_WarnsAndSwitches()
    {
        var h = new Harness();
        h.Catalog.Lists["copilot"] = [OfType("text-embedding-3-small", "embeddings")];

        await h.Handler.HandleModelAsync("anything", Ct);

        Assert.Equal(["anything"], h.SwitchRequests);
        Assert.Contains("no chat models were listed", h.Diagnostics.ToString());
    }

    [Fact]
    public async Task Model_TimeoutOfTheLookup_WarnsAndSwitches()
    {
        var previous = ModelCommandHandler.LookupTimeout;
        ModelCommandHandler.LookupTimeout = TimeSpan.FromMilliseconds(50);
        try
        {
            var h = new Harness();
            h.Catalog.HangListIgnoringCancellation = true;

            await h.Handler.HandleModelAsync("slow-model", Ct);

            Assert.Equal(["slow-model"], h.SwitchRequests);
            Assert.Contains("could not verify 'slow-model' (timed out after 0.05 s)", h.Diagnostics.ToString());
        }
        finally
        {
            ModelCommandHandler.LookupTimeout = previous;
        }
    }

    [Fact]
    public async Task Model_ValidatesAgainstThePrefixProvider_NotTheActiveOne()
    {
        var h = new Harness();
        h.Catalog.Lists["ollama-local"] = [Chat("llama3:latest")];

        await h.Handler.HandleModelAsync("ollama-local/llama3", Ct);

        Assert.Equal(["list:ollama-local", "get:ollama-local/llama3"], h.Catalog.Calls.Take(2));
        Assert.Equal(["ollama-local/llama3"], h.SwitchRequests);
    }

    [Fact]
    public async Task Model_CancelledDuringValidation_ChangesNothing()
    {
        var h = new Harness();
        h.Catalog.HangList = true;
        using var cts = new CancellationTokenSource();

        var pending = h.Handler.HandleModelAsync("gpt-5.2", cts.Token);
        await cts.CancelAsync();
        await pending;

        Assert.Empty(h.SwitchRequests);
        Assert.Contains("cancelled.", h.Output);
    }

    [Fact]
    public async Task Model_MissingCredentials_SkipValidation_AndLeaveTheErrorToTheSwitch()
    {
        var h = new Harness();
        h.Catalog.Credentialed.Remove("copilot");

        await h.Handler.HandleModelAsync("gpt-5.2", Ct);

        Assert.Equal(["gpt-5.2"], h.SwitchRequests);
        Assert.Empty(h.Catalog.Calls);
    }

    // ── context hint ────────────────────────────────────────────────────────

    [Fact]
    public async Task Model_Switch_PrintsTheContextHint_UsingThePromptBudget()
    {
        var h = new Harness();
        h.Catalog.Lists["copilot"] = CopilotList();

        await h.Handler.HandleModelAsync("gpt-5.2", Ct);

        Assert.Contains(
            "copilot reports a 128,000-token prompt budget for this model; the live context window is 1,000,000 (use /context-window 128k).",
            h.Output);
    }

    [Fact]
    public async Task Model_Switch_NoHintWhenTheWindowMatches_OrNothingIsReported()
    {
        var h = new Harness();
        h.Settings.SetContextWindow(128_000);
        h.Catalog.Lists["copilot"] = [Chat("claude-sonnet-4.6", prompt: 128_000), Chat("bare")];

        await h.Handler.HandleModelAsync("claude-sonnet-4.6", Ct);
        await h.Handler.HandleModelAsync("bare", Ct);

        Assert.DoesNotContain("reports a", h.Output);
    }

    [Fact]
    public async Task Model_Switch_NeverChangesTheContextWindowOrReasoningByItself()
    {
        var h = new Harness(reasoning: ReasoningEffortLevel.High);
        h.Catalog.Lists["copilot"] = CopilotList();
        var window = h.Settings.Current.MaxContextTokens;

        await h.Handler.HandleModelAsync("gpt-5.2", Ct);

        Assert.Equal(window, h.Settings.Current.MaxContextTokens);
        Assert.Equal(ReasoningEffortLevel.High, h.Settings.Current.Reasoning);
    }

    // ── reasoning notices ───────────────────────────────────────────────────

    [Fact]
    public async Task Reasoning_UnsupportedLevel_WarnsButStillApplies()
    {
        var h = new Harness("ollama-cloud/gpt-oss:120b");
        h.Catalog.Lists["ollama-cloud"] = [Chat("gpt-oss:120b", reasoning: Levels("low", "medium", "high"))];

        await h.Handler.HandleReasoningAsync("extra-high", Ct);

        Assert.Equal(ReasoningEffortLevel.ExtraHigh, h.Settings.Current.Reasoning);
        Assert.Contains("warning: gpt-oss:120b does not list 'max' (extra-high); it offers low, medium, high. Applied anyway.", h.Diagnostics.ToString());
    }

    [Fact]
    public async Task Reasoning_CopilotExtraHigh_IsCheckedAsXhigh()
    {
        var h = new Harness();
        h.Catalog.Lists["copilot"] = [Chat("claude-sonnet-4.6", reasoning: Levels("low", "high", "max"))];

        await h.Handler.HandleReasoningAsync("extra-high", Ct);

        Assert.Contains("does not list 'xhigh' (extra-high); it offers low, high, max", h.Diagnostics.ToString());
    }

    [Fact]
    public async Task Reasoning_NoneOnAModelThatCannotDisable_Warns()
    {
        var h = new Harness("ollama-cloud/gpt-oss:120b");
        h.Catalog.Lists["ollama-cloud"] = [Chat("gpt-oss:120b", reasoning: Levels("low", "medium", "high"))];

        await h.Handler.HandleReasoningAsync("none", Ct);

        Assert.Contains("gpt-oss:120b cannot disable thinking; 'none' may be ignored or rejected. Applied anyway.", h.Diagnostics.ToString());
    }

    [Fact]
    public async Task Reasoning_OnOffModel_GivesAnInfoLine_NotAWarning()
    {
        var h = new Harness("ollama-cloud/kimi-k2.6");
        h.Catalog.Lists["ollama-cloud"] = [Chat("kimi-k2.6", reasoning: OnOff())];

        await h.Handler.HandleReasoningAsync("high", Ct);

        Assert.Contains("kimi-k2.6 only supports thinking on/off; 'high' is sent as on.", h.Output);
        Assert.DoesNotContain("warning", h.Diagnostics.ToString());
    }

    [Fact]
    public async Task Reasoning_AlwaysWarnsWhenSupportIsNotReported()
    {
        var h = new Harness("copilot/gpt-4o");
        h.Catalog.Lists["copilot"] = [Chat("gpt-4o", reasoning: NotSupported())];
        await h.Handler.HandleReasoningAsync("high", Ct);
        Assert.Contains("gpt-4o does not report reasoning support; 'high' may be ignored or rejected. Applied anyway.", h.Diagnostics.ToString());

        var m = new Harness("ollama-cloud/mistral-large-4");
        m.Catalog.Lists["ollama-cloud"] = [Chat("mistral-large-4", reasoning: NoLevels())];
        await m.Handler.HandleReasoningAsync("high", Ct);
        Assert.Contains("mistral-large-4 supports thinking but does not report its levels; 'high' may be ignored. Applied anyway.", m.Diagnostics.ToString());
    }

    [Fact]
    public async Task Reasoning_DefaultNeverWarns_AndAFailedLookupIsSilent()
    {
        var h = new Harness("copilot/gpt-4o");
        h.Catalog.Lists["copilot"] = [Chat("gpt-4o", reasoning: NotSupported())];

        await h.Handler.HandleReasoningAsync("default", Ct);
        Assert.Equal(string.Empty, h.Diagnostics.ToString());
        Assert.DoesNotContain("get:", string.Join(",", h.Catalog.Calls));

        h.Catalog.DetailFailure = new HttpRequestException("offline");
        await h.Handler.HandleReasoningAsync("high", Ct);
        Assert.Equal(ReasoningEffortLevel.High, h.Settings.Current.Reasoning);
        Assert.Equal(string.Empty, h.Diagnostics.ToString());
    }

    [Fact]
    public async Task Reasoning_UnknownProviderData_IsSilent()
    {
        var h = new Harness("ollama-local/llama3");
        h.Catalog.Lists["ollama-local"] = [new ProviderModelInfo("llama3:latest")];

        await h.Handler.HandleReasoningAsync("high", Ct);

        Assert.Equal(string.Empty, h.Diagnostics.ToString());
    }

    [Fact]
    public async Task Model_WithLevel_ChecksTheNewModel()
    {
        var h = new Harness();
        h.Catalog.Lists["copilot"] = CopilotList();

        await h.Handler.HandleModelAsync("gpt-5.2 none", Ct);

        Assert.Equal(["gpt-5.2"], h.SwitchRequests);
        Assert.Equal(ReasoningEffortLevel.None, h.Settings.Current.Reasoning);
        Assert.DoesNotContain("not offered by", h.Diagnostics.ToString()); // not the stranded wording: a level was given
        Assert.Contains("gpt-5.2 cannot disable thinking", h.Diagnostics.ToString());
    }

    [Fact]
    public async Task Model_KeptLevelThatTheNewModelDoesNotList_WarnsAsStranded()
    {
        var h = new Harness(reasoning: ReasoningEffortLevel.ExtraHigh);
        h.Catalog.Lists["copilot"] =
        [
            Chat("claude-sonnet-4.6", reasoning: Levels("low", "medium", "high", "xhigh")),
            Chat("kimi-k3", reasoning: Levels("low", "high", "max")),
        ];

        await h.Handler.HandleModelAsync("kimi-k3", Ct);

        Assert.Equal(["kimi-k3"], h.SwitchRequests);
        Assert.Equal(ReasoningEffortLevel.ExtraHigh, h.Settings.Current.Reasoning);
        Assert.Contains("warning: reasoning 'extra-high' is not offered by kimi-k3 (low, high, max). Use /reasoning to change it.", h.Diagnostics.ToString());
    }

    [Fact]
    public async Task Model_Unchanged_DoesNotRepeatTheStrandedWarning()
    {
        var h = new Harness(reasoning: ReasoningEffortLevel.ExtraHigh);
        h.Catalog.Lists["copilot"] = [Chat("claude-sonnet-4.6", reasoning: Levels("low", "high", "max"))];
        h.SwitchResult = _ => false;

        await h.Handler.HandleModelAsync("claude-sonnet-4.6", Ct);

        Assert.Contains("model unchanged", h.Output);
        Assert.Equal(string.Empty, h.Diagnostics.ToString());
    }

    [Fact]
    public async Task Model_NoReasoningLevelInUse_PrintsNoReasoningNotice()
    {
        var h = new Harness();
        h.Catalog.Lists["copilot"] = CopilotList();

        await h.Handler.HandleModelAsync("gpt-4o", Ct);

        Assert.Equal(string.Empty, h.Diagnostics.ToString());
    }

    // ── pure helpers ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("gpt-5.3", "gpt-5.2")]
    [InlineData("claud-sonnet-4.6", "claude-sonnet-4.6")]
    public void Closest_FindsNearIds(string requested, string expected)
    {
        var list = CopilotList();
        Assert.Contains(expected, ModelListFormatter.Closest(list, requested));
    }

    [Fact]
    public void Closest_OmitsNothingCloseAndNonChatEntries()
    {
        var list = CopilotList();
        Assert.Empty(ModelListFormatter.Closest(list, "zzzzzzzzzzzz"));
        Assert.DoesNotContain("text-embedding-3-small", ModelListFormatter.Closest(list, "text-embedding-3-smal"));
    }

    [Fact]
    public void ModelAvailability_SharedRules()
    {
        var list = CopilotList();
        Assert.Equal(ModelAvailabilityKind.Available, ModelAvailability.Evaluate("copilot", "GPT-5.4-NANO", list).Kind);
        Assert.Equal(ModelAvailabilityKind.NotChat, ModelAvailability.Evaluate("copilot", "text-embedding-3-small", list).Kind);
        Assert.Equal(ModelAvailabilityKind.NotFound, ModelAvailability.Evaluate("copilot", "nope", list).Kind);
        Assert.Equal(ModelAvailabilityKind.Unverifiable, ModelAvailability.Evaluate("copilot", "x", [OfType("e", "embeddings")]).Kind);
        Assert.Equal(ModelAvailabilityKind.Available, ModelAvailability.Evaluate("ollama-local", "llama3", [Chat("llama3:latest")]).Kind);
        Assert.Equal(ModelAvailabilityKind.NotFound, ModelAvailability.Evaluate("copilot", "claude-sonnet-4.6:latest", [Chat("claude-sonnet-4.6")]).Kind);
    }

    [Fact]
    public void ContextHint_PrefersThePromptBudget_AndFallsBackToTheWindow()
    {
        Assert.Contains("128,000-token prompt budget", ModelListFormatter.ContextHint("copilot", Chat("m", context: 264_000, prompt: 128_000), 1_000_000));
        Assert.Contains("131,072-token context window", ModelListFormatter.ContextHint("ollama-cloud", Chat("m", context: 131_072), 1_000_000));
        Assert.Contains("(use /context-window 131072)", ModelListFormatter.ContextHint("ollama-cloud", Chat("m", context: 131_072), 1_000_000));
        Assert.Null(ModelListFormatter.ContextHint("copilot", Chat("m", prompt: 128_000), 128_000));
        Assert.Null(ModelListFormatter.ContextHint("copilot", Chat("m"), 1_000_000));
    }

    [Fact]
    public async Task Models_DetailTable_ShowsPdfCapabilityAndMediaLimits()
    {
        var h = new Harness("copilot/claude-pdf");
        h.Catalog.Lists["copilot"] =
        [
            new ProviderModelInfo("claude-pdf", Capabilities: ["tools", "vision"], SupportsTools: true, Type: "chat")
            {
                Media = new ProviderMediaCapabilities(
                    SupportsVision: true,
                    SupportedMediaTypes: ["image/png", "image/jpeg", "application/pdf"],
                    MaxPromptImages: 5,
                    MaxPromptImageSizeBytes: 3 * 1024 * 1024)
            }
        ];

        await h.Handler.HandleModelsAsync("copilot claude-pdf", Ct);

        Assert.Contains("tools, vision, pdf", h.Output);
        Assert.Contains("Media types", h.Output);
        Assert.Contains("image/png, image/jpeg, application/pdf", h.Output);
        Assert.Contains("Max images", h.Output);
        Assert.Contains("5", h.Output);
        Assert.Contains("Max image size", h.Output);
        Assert.Contains("3 MiB", h.Output);
    }

    [Fact]
    public void FormatCapabilities_DerivesPdfStrictlyFromExplicitlySupportsPdf()
    {
        var spoofed = new ProviderModelInfo("spoofed", Capabilities: ["tools", "vision", "pdf"]);
        Assert.Equal(["tools", "vision"], ModelListFormatter.FormatCapabilities(spoofed));

        var real = new ProviderModelInfo("real", Capabilities: ["tools", "vision"])
        {
            Media = new ProviderMediaCapabilities(
                SupportsVision: true,
                SupportedMediaTypes: ["image/png", "application/pdf"])
        };
        Assert.Equal(["tools", "vision", "pdf"], ModelListFormatter.FormatCapabilities(real));
    }
}
