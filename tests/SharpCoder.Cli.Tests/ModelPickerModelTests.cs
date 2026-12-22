using Microsoft.Extensions.AI;
using SharpCoder.Providers;
using Spectre.Console;
using static SharpCoder.Cli.Tests.FakeModelCatalog;

namespace SharpCoder.Cli.Tests;

/// <summary>The pure picker state (<see cref="ModelPickerModel"/>, <see cref="ReasoningStepModel"/>) and its view.</summary>
public class ModelPickerModelTests
{
    private static IReadOnlyList<PickerProvider> TwoProviders() =>
    [
        new("copilot",
        [
            Chat("gpt-5.2", context: 264_000, prompt: 128_000),
            Chat("claude-sonnet-4.6", context: 200_000, prompt: 128_000),
            Chat("gpt-4o", hidden: true),
            OfType("text-embedding-3-small", "embeddings"),
        ]),
        new("ollama-cloud", [Chat("glm-5.4"), Chat("gpt-oss:120b"), Chat("notools", tools: false)]),
    ];

    private static ModelPickerModel Tree(string active = "copilot", string? activeModel = "claude-sonnet-4.6", IReadOnlyList<PickerProvider>? providers = null)
        => new(providers ?? TwoProviders(), active, activeModel);

    private static string[] Rows(ModelPickerModel m) => m.Visible.Select(n => n.Kind switch
    {
        PickerNodeKind.Provider => (n.Expanded ? "v " : "> ") + n.Provider,
        PickerNodeKind.Error => "! " + n.Provider,
        _ => "  " + n.Model!.Id,
    }).ToArray();

    // ── start state ─────────────────────────────────────────────────────────

    [Fact]
    public void Start_ActiveProviderIsExpanded_OthersCollapsed_CursorOnTheActiveModel_SortedAndFiltered()
    {
        var m = Tree();

        Assert.Equal(["v copilot", "  claude-sonnet-4.6", "  gpt-5.2", "> ollama-cloud"], Rows(m));
        Assert.Equal("claude-sonnet-4.6", m.Current!.Model!.Id);
        Assert.True(m.Current.Active);
        Assert.Equal("2 models, +1 hidden", m.Visible[0].Text);
        Assert.Equal("2 models, +1 without tools", Tree().Visible[^1].Text); // ollama-cloud: glm-5.4, gpt-oss:120b, and one without tools
    }

    [Fact]
    public void Start_WhenTheActiveModelIsNotListed_CursorLandsOnItsProvider()
    {
        var m = Tree(activeModel: "something-else");

        Assert.Equal(PickerNodeKind.Provider, m.Current!.Kind);
        Assert.Equal("copilot", m.Current.Provider);
    }

    [Fact]
    public void Start_ActiveModelMatchingIgnoresCaseAndTheLatestTagOnOllama()
    {
        var providers = new List<PickerProvider> { new("ollama-local", [Chat("llama3:latest"), Chat("qwen3:8b")]) };

        var m = Tree("ollama-local", "LLAMA3", providers);

        Assert.Equal("llama3:latest", m.Current!.Model!.Id);
        Assert.True(m.Current.Active);
    }

    [Fact]
    public void NonChatModels_AreNeverListed_OllamaToollessCountAsLeftOut()
    {
        var m = Tree("ollama-cloud", "glm-5.4");

        Assert.Equal(["> copilot", "v ollama-cloud", "  glm-5.4", "  gpt-oss:120b"], Rows(m));
        Assert.Equal("2 models, +1 without tools", m.Visible[1].Text);
        Assert.DoesNotContain("text-embedding", string.Join(' ', Rows(m)));
    }

    [Fact]
    public void Mistral_IsFlat_UsesHiddenFilter_AndRevealsAliasesOnTab()
    {
        var providers = new List<PickerProvider>
        {
            new("mistral",
            [
                Chat("mistral-5-flash", context: 1_000_000, reasoning: Levels("low", "high", "max"), vendor: null),
                Chat("mistral-5-flash-2603", hidden: true, context: 1_000_000, reasoning: Levels("low", "high", "max"), vendor: null),
                OfType("mistral-embed", "embedding"),
            ]),
        };

        var m = Tree("mistral", "mistral-5-flash-2603", providers);
        Assert.False(m.IsProviderGrouped("mistral"));
        Assert.Equal(["v mistral", "  mistral-5-flash"], Rows(m));
        Assert.Equal("1 model, +1 hidden", m.Visible[0].Text);

        m.ToggleShowAll();
        Assert.Equal(["v mistral", "  mistral-5-flash", "  mistral-5-flash-2603"], Rows(m));
        Assert.Equal("hidden", m.Visible[2].Note);
        Assert.True(m.Visible[2].Active);

        var step = new ReasoningStepModel("mistral", providers[0].Models[0], null, ChatClientFactory.CheckReasoning);
        var xhigh = step.Rows.Single(r => r.Level == ReasoningEffort.ExtraHigh);
        Assert.Equal(ReasoningCheckKind.Supported, xhigh.Check!.Kind);
        Assert.Equal("max", xhigh.Check.WireValue);
        var none = step.Rows.Single(r => r.Level == ReasoningEffort.None);
        Assert.Equal(ReasoningCheckKind.Unsupported, none.Check!.Kind);
    }

    // ── movement ────────────────────────────────────────────────────────────

    [Fact]
    public void Move_StopsAtTheEnds_AndSkipsErrorRows()
    {
        var providers = new List<PickerProvider>
        {
            new("copilot", [Chat("a"), Chat("b")]),
            new("ollama-cloud", [], "HTTP 401"),
            new("ollama-local", [Chat("z")]),
        };
        var m = Tree("copilot", "a", providers);
        m.Expand(); // no-op on a model
        Assert.Equal("a", m.Current!.Model!.Id);

        m.Move(1);
        Assert.Equal("b", m.Current!.Model!.Id);
        m.Move(1); // next row is the error row: skipped, lands on the collapsed provider after it
        Assert.Equal("ollama-local", m.Current!.Provider);
        Assert.Equal(PickerNodeKind.Provider, m.Current.Kind);
        m.Move(5);
        Assert.Equal("ollama-local", m.Current!.Provider);
        m.Move(-1);
        Assert.Equal("b", m.Current!.Model!.Id);

        m.MoveToStart();
        Assert.Equal(PickerNodeKind.Provider, m.Current!.Kind);
        m.MoveToEnd();
        Assert.Equal("ollama-local", m.Current!.Provider);
        Assert.Equal(["v copilot", "  a", "  b", "! ollama-cloud", "> ollama-local"], Rows(m));
    }

    [Fact]
    public void EnsureVisible_ScrollsTheWindow_AndKeepsTheProviderHeaderAboveItsFirstModel()
    {
        var models = Enumerable.Range(0, 30).Select(i => Chat($"m{i:D2}")).ToList();
        var m = Tree("ollama-local", "m00", [new PickerProvider("ollama-local", models)]);

        m.EnsureVisible(5);
        Assert.Equal(0, m.Top);

        m.MoveToEnd();
        m.EnsureVisible(5);
        Assert.Equal(m.Visible.Count - 5, m.Top);
        Assert.Equal("m29", m.Visible[m.Cursor].Model!.Id);

        m.MoveToStart();
        m.Move(1); // first model
        m.EnsureVisible(5);
        Assert.Equal(0, m.Top); // the header is on screen with it

        m.Move(7);
        m.EnsureVisible(5);
        Assert.InRange(m.Cursor, m.Top, m.Top + 4);
    }

    // ── folding ─────────────────────────────────────────────────────────────

    [Fact]
    public void RightAndLeft_FoldAndUnfold_AndLeftOnAModelGoesToItsProvider()
    {
        var m = Tree();
        m.Move(2); // ollama-cloud
        Assert.Equal("ollama-cloud", m.Current!.Provider);

        m.Expand();
        Assert.Equal(["v copilot", "  claude-sonnet-4.6", "  gpt-5.2", "v ollama-cloud", "  glm-5.4", "  gpt-oss:120b"], Rows(m));
        Assert.Equal("ollama-cloud", m.Current!.Provider);
        m.Expand(); // already open: step into the first model
        Assert.Equal("glm-5.4", m.Current!.Model!.Id);

        m.Collapse(); // from a model: up to its provider
        Assert.Equal(PickerNodeKind.Provider, m.Current!.Kind);
        m.Collapse(); // now fold it
        Assert.Equal(["v copilot", "  claude-sonnet-4.6", "  gpt-5.2", "> ollama-cloud"], Rows(m));
        Assert.Equal("ollama-cloud", m.Current!.Provider);
    }

    [Fact]
    public void Enter_OnAProvider_Toggles()
    {
        var m = Tree();
        m.MoveToStart();
        Assert.Equal(PickerNodeKind.Provider, m.Current!.Kind);

        m.ToggleCurrentGroup();
        Assert.Equal(["> copilot", "> ollama-cloud"], Rows(m));
        m.ToggleCurrentGroup();
        Assert.Equal(4, m.Visible.Count);
    }

    // ── filter ──────────────────────────────────────────────────────────────

    [Fact]
    public void Filter_ExpandsEveryProviderWithMatches_HidesTheOthers_AndIgnoresCase()
    {
        var m = Tree();

        m.AppendFilter("GPT");

        Assert.Equal(["v copilot", "  gpt-5.2", "v ollama-cloud", "  gpt-oss:120b"], Rows(m));
        Assert.Equal("1 model matching, +1 hidden", m.Visible[0].Text);
        Assert.Equal("gpt-5.2", m.Current!.Model!.Id); // the active model no longer matches: first match
    }

    [Fact]
    public void Filter_KeepsTheHighlightedModel_WhenItStillMatches_AndMatchesTheDisplayName()
    {
        var named = new ProviderModelInfo("x1", "Fancy Name", Type: "chat", SupportsTools: true);
        var m = Tree("ollama-local", "x1", [new PickerProvider("ollama-local", [Chat("alpha"), named, Chat("beta")])]);
        Assert.Equal("x1", m.Current!.Model!.Id);

        m.AppendFilter("fan");

        Assert.Equal("x1", m.Current!.Model!.Id);
        Assert.Equal(["v ollama-local", "  x1"], Rows(m));
    }

    [Fact]
    public void Filter_NoMatch_LeavesNoRows_AndBackspaceBringsTheTreeBack()
    {
        var m = Tree();

        m.AppendFilter("zzz");
        Assert.Empty(m.Visible);
        Assert.Null(m.Current);
        m.Move(1); // harmless
        m.Expand();

        m.Backspace();
        m.Backspace();
        m.Backspace();
        Assert.Equal(string.Empty, m.Filter);
        Assert.Equal(["v copilot", "  claude-sonnet-4.6", "  gpt-5.2", "> ollama-cloud"], Rows(m));
        Assert.NotNull(m.Current);
    }

    [Fact]
    public void Filter_IsSanitizedAndCapped_AndFoldKeysDoNothingWhileFiltering()
    {
        var m = Tree();

        m.AppendFilter("  g\u001b[2Jpt");
        Assert.Equal("g[2Jpt", m.Filter); // leading spaces and the control character are gone
        m.AppendFilter(new string('x', 200));
        Assert.Equal(ModelPickerModel.MaxFilterLength, m.Filter.Length);

        m.ClearFilter();
        m.AppendFilter("gpt");
        var before = Rows(m);
        m.MoveToStart();
        m.Collapse();
        m.ToggleCurrentGroup();
        Assert.Equal(before, Rows(m));

        Assert.True(m.ClearFilter());
        Assert.False(m.ClearFilter());
    }

    [Fact]
    public void ShowAll_AddsHiddenAndToollessModelsAfterTheOthers_AndMarksThem()
    {
        var m = Tree();
        m.AppendFilter("gpt");
        m.ClearFilter();
        Assert.Equal(["v copilot", "  claude-sonnet-4.6", "  gpt-5.2", "> ollama-cloud"], Rows(m));

        m.ToggleShowAll();

        Assert.True(m.ShowAll);
        Assert.Equal(["v copilot", "  claude-sonnet-4.6", "  gpt-5.2", "  gpt-4o", "> ollama-cloud"], Rows(m));
        Assert.Equal("hidden", m.Visible[3].Note);
        Assert.Equal("3 models", m.Visible[0].Text);
        Assert.Equal("gpt-5.2", m.Current!.Model!.Id); // the cursor stays on its model (the filter step moved it here)

        m.ToggleShowAll();
        Assert.Equal(4, m.Visible.Count);
    }

    [Fact]
    public void ErrorRows_AreNotSelectable_AndCarryTheReason()
    {
        var m = Tree("copilot", "a", [new PickerProvider("copilot", [Chat("a")]), new PickerProvider("ollama-local", [], "connection refused")]);

        var error = m.Visible.Single(n => n.Kind == PickerNodeKind.Error);

        Assert.False(error.Selectable);
        Assert.Equal("connection refused", error.Text);
        m.MoveToEnd();
        Assert.Equal("a", m.Current!.Model!.Id);
    }

    // ── reasoning step ──────────────────────────────────────────────────────

    private static ReasoningStepModel Step(ProviderModelInfo model, ReasoningEffort? current, string provider = "copilot")
        => new(provider, model, current, (p, mod, e) => ChatClientFactory.CheckReasoning(p, mod, e));

    [Fact]
    public void ReasoningStep_ListsDefaultAndFiveLevels_StartsOnTheCurrentLevel_AndRatesEach()
    {
        var model = Chat("claude-sonnet-4.6", reasoning: Levels("low", "medium", "high"));

        var step = Step(model, ReasoningEffort.High);

        Assert.Equal(ReasoningStepModel.RowCount, step.Rows.Count);
        Assert.Equal(["default", "none", "low", "medium", "high", "extra-high"], step.Rows.Select(r => r.Label).ToArray());
        Assert.Equal("high", step.Selected.Label);
        Assert.Equal("provider decides", ReasoningStepModel.Verdict(step.Rows[0]));
        Assert.StartsWith("✗ cannot be disabled", ReasoningStepModel.Verdict(step.Rows[1]));
        Assert.Equal("✓", ReasoningStepModel.Verdict(step.Rows[2]));
        Assert.Equal("✓", ReasoningStepModel.Verdict(step.Rows[4]));
        Assert.Equal("✗ not offered (sends 'xhigh'; lists low, medium, high)", ReasoningStepModel.Verdict(step.Rows[5]));
    }

    [Fact]
    public void ReasoningStep_StartsOnDefault_WhenNoLevelIsSet_AndMovementIsClamped()
    {
        var step = Step(Chat("m", reasoning: Levels("low", "high")), null);
        Assert.Equal("default", step.Selected.Label);

        step.Move(-3);
        Assert.Equal(0, step.Cursor);
        step.MoveToEnd();
        Assert.Equal("extra-high", step.Selected.Label);
        step.Move(4);
        Assert.Equal(ReasoningStepModel.RowCount - 1, step.Cursor);
        step.MoveToStart();
        Assert.Equal(0, step.Cursor);
    }

    [Fact]
    public void ReasoningStep_OnOffModels_ShowOn_AndLevelsNotReportedIsExplained()
    {
        var onOff = Step(new ProviderModelInfo("kimi-k2.6", Type: "chat", Reasoning: new ProviderReasoningInfo(ReasoningReporting.OnOffOnly, ["false", "true"], true)),
            null, "ollama-cloud");
        Assert.Equal("✓", ReasoningStepModel.Verdict(onOff.Rows[1])); // none = off
        Assert.StartsWith("on (", ReasoningStepModel.Verdict(onOff.Rows[4]));

        var vague = Step(new ProviderModelInfo("mistral-large-4", Type: "chat", Reasoning: new ProviderReasoningInfo(ReasoningReporting.SupportedNoLevels, [])),
            null, "ollama-cloud");
        Assert.Equal("levels not reported", ReasoningStepModel.Verdict(vague.Rows[3]));
    }

    [Fact]
    public void ReasoningStep_IsNeeded_ExceptWhenNoReasoningSupportIsReported()
    {
        Assert.False(ReasoningStepModel.IsNeeded(Chat("gpt-4o", reasoning: NotSupported())));
        Assert.True(ReasoningStepModel.IsNeeded(Chat("m", reasoning: Levels("low"))));
        Assert.True(ReasoningStepModel.IsNeeded(new ProviderModelInfo("unknown"))); // not known to lack it
    }

    // ── view ────────────────────────────────────────────────────────────────

    private static string Plain(string s) => System.Text.RegularExpressions.Regex.Replace(s, "\u001b\\[[0-9;]*[mK]", string.Empty);

    [Fact]
    public void View_TreeHasHeaderWindowDetailAndHint_AllFittingTheWidth()
    {
        var m = Tree();
        const int Width = 80, Window = 6;

        var lines = ModelPickerView.RenderTree(m, "copilot/claude-sonnet-4.6", "high", Width, Window);

        Assert.Equal(ModelPickerView.RegionRows(Window), lines.Count);
        Assert.StartsWith("model: copilot/claude-sonnet-4.6 · reasoning: high", Plain(lines[0]));
        Assert.EndsWith("filter: _", Plain(lines[0]));
        Assert.Contains("▾ copilot — 2 models, +1 hidden", Plain(lines[1]));
        Assert.Contains("▶     claude-sonnet-4.6   active", Plain(lines[2]));
        Assert.Contains("\u001b[7m", lines[2]); // the cursor row is reverse video
        Assert.Contains("claude-sonnet-4.6 · ctx 200,000 · prompt 128,000", Plain(lines[^2]));
        Assert.Contains("Enter pick", Plain(lines[^1]));
        Assert.All(lines, l => Assert.True(ToolDisplayFormatters.CellWidth(Plain(l)) <= Width - 1, Plain(l)));
    }

    [Fact]
    public void View_NarrowTerminal_ClipsEveryLine_AndShortensTheHint()
    {
        var m = Tree();

        var lines = ModelPickerView.RenderTree(m, "copilot/claude-sonnet-4.6", "provider default", 40, 6);

        Assert.All(lines, l => Assert.True(ToolDisplayFormatters.CellWidth(Plain(l)) <= 39, Plain(l)));
        Assert.Equal("Enter pick · Esc cancel", Plain(lines[^1]));
    }

    [Fact]
    public void View_WideCharactersAndControlCharacters_NeverBreakTheLine()
    {
        var evil = Chat("ev\u001b[2Jil日本語日本語日本語日本語日本語日本語[red]");
        var m = Tree("ollama-local", "x", [new PickerProvider("ollama-local", [evil])]);

        var lines = ModelPickerView.RenderTree(m, "ollama-local/x", "high", 40, 4);

        // Ordinal: a culture-sensitive search ignores the ESC character and would find "[2J" anywhere.
        Assert.DoesNotContain("\u001b[2J", string.Concat(lines), StringComparison.Ordinal);
        Assert.All(lines, l => Assert.True(ToolDisplayFormatters.CellWidth(Plain(l)) <= 39, Plain(l)));
        Assert.Contains("ev[2Jil", Plain(string.Concat(lines)), StringComparison.Ordinal); // the ESC is dropped, the rest is text
    }

    [Fact]
    public void View_NoMatches_AndErrors_AreShown()
    {
        var m = Tree("copilot", "a", [new PickerProvider("copilot", [Chat("a")]), new PickerProvider("ollama-local", [], "connection refused")]);
        var lines = ModelPickerView.RenderTree(m, "copilot/a", "high", 80, 5);
        Assert.Contains("! ollama-local — error: connection refused", Plain(string.Concat(lines.Select(l => l + "\n"))));
        Assert.Contains("\u001b[91m", string.Concat(lines)); // red

        m.AppendFilter("zzz");
        var empty = ModelPickerView.RenderTree(m, "copilot/a", "high", 80, 5);
        Assert.Contains("no model matches 'zzz'", Plain(empty[1]));
        Assert.Contains("filter: zzz_", Plain(empty[0]));
    }

    [Fact]
    public void View_LongFilter_KeepsItsTail_AndAllIsShownInTheHeader()
    {
        var m = Tree();
        m.AppendFilter(new string('a', 30) + "TAIL");
        m.ToggleShowAll();

        var header = Plain(ModelPickerView.RenderTree(m, "copilot/claude-sonnet-4.6", "high", 50, 4)[0]);

        Assert.Contains("TAIL_", header);
        Assert.Contains("[all]", header);
        Assert.True(ToolDisplayFormatters.CellWidth(header) <= 49, header);
    }

    [Fact]
    public void View_ReasoningStep_ShowsLevelsVerdictsAndTheKeyHint()
    {
        var step = Step(Chat("claude-sonnet-4.6", reasoning: Levels("low", "medium", "high")), ReasoningEffort.High);

        var lines = ModelPickerView.RenderReasoning(step, "high", 80, ReasoningStepModel.RowCount);

        Assert.Equal(ModelPickerView.RegionRows(ReasoningStepModel.RowCount), lines.Count);
        Assert.Equal("copilot/claude-sonnet-4.6 — reasoning (current: high)", Plain(lines[0]));
        Assert.Contains("default     provider decides", Plain(lines[1]));
        Assert.Contains("▶ high        ✓", Plain(lines[5]));
        Assert.Contains("extra-high  ✗ not offered", Plain(lines[6]));
        Assert.Contains("Enter apply", Plain(lines[^1]));
        Assert.All(lines, l => Assert.True(ToolDisplayFormatters.CellWidth(Plain(l)) <= 79, Plain(l)));
    }

    [Fact]
    public void View_FunctionalColors_DistinguishProvidersActivePreviewHiddenAndSelectedRows()
    {
        var providers = new List<PickerProvider>
        {
            new("copilot",
            [
                Chat("claude-sonnet-4.6", context: 200_000, reasoning: Levels("low", "high")),
                Chat("gpt-5.3-preview", preview: true),
                Chat("gpt-4o", hidden: true),
            ]),
            new("ollama-cloud", [Chat("qwen-plain", tools: false)]),
        };
        var m = new ModelPickerModel(providers, "copilot", "claude-sonnet-4.6");
        m.ToggleShowAll();
        m.Move(1); // move cursor to gpt-5.3-preview so claude-sonnet-4.6 is visible unselected

        var lines = ModelPickerView.RenderTree(m, "copilot/claude-sonnet-4.6", "high", 90, 8, colorSystem: ColorSystem.TrueColor);

        // Header: dark-slate bar, cyan active model, yellow filter/all badge, ends cleanly with 0K + reset.
        Assert.Contains(ModelPickerView.TrueColorHeaderBg, lines[0], StringComparison.Ordinal);
        Assert.Contains("\u001b[38;5;14m", lines[0], StringComparison.Ordinal); // cyan model
        Assert.Contains("\u001b[38;5;11m", lines[0], StringComparison.Ordinal); // yellow filter / [all]
        Assert.EndsWith("\u001b[0K\u001b[0m", lines[0], StringComparison.Ordinal);

        // Provider row: cyan accent + bold, dim summary.
        Assert.Contains("\u001b[96m", lines[1], StringComparison.Ordinal);
        Assert.Contains("\u001b[2m", lines[1], StringComparison.Ordinal);

        // Unselected active model: green ID + green active tag.
        Assert.Contains("claude-sonnet-4.6", Plain(lines[2]), StringComparison.Ordinal);
        Assert.Contains("\u001b[32m", lines[2], StringComparison.Ordinal);

        // Selected preview model: cobalt highlight bar keeping bright yellow preview badge alive.
        Assert.Contains("gpt-5.3-preview", Plain(lines[3]), StringComparison.Ordinal);
        Assert.Contains(ModelPickerView.TrueColorSelectBg, lines[3], StringComparison.Ordinal);
        Assert.Contains("\u001b[38;5;11m", lines[3], StringComparison.Ordinal); // bright yellow preview
        Assert.EndsWith("\u001b[0K\u001b[0m", lines[3], StringComparison.Ordinal);

        // Hidden model: dimmed ID and dimmed hidden tag.
        Assert.Contains("gpt-4o", Plain(lines[4]), StringComparison.Ordinal);
        Assert.Contains("\u001b[2mgpt-4o", lines[4], StringComparison.Ordinal);

        // Hint line: cyan key caps + dim descriptions.
        Assert.Contains("\u001b[96mEnter\u001b[0m", lines[^1], StringComparison.Ordinal);
        Assert.All(lines, l => Assert.True(ToolDisplayFormatters.CellWidth(Plain(l)) <= 89, Plain(l)));
    }

    [Fact]
    public void View_ReasoningStep_ColorsSupportedUnsupportedAndCaveatVerdicts()
    {
        var step = Step(Chat("claude-sonnet-4.6", reasoning: Levels("low", "medium", "high")), ReasoningEffort.High);
        var lines = ModelPickerView.RenderReasoning(step, "high", 80, ReasoningStepModel.RowCount, ColorSystem.TrueColor);

        // Header uses the slate bar.
        Assert.Contains(ModelPickerView.TrueColorHeaderBg, lines[0], StringComparison.Ordinal);
        // Supported unselected row ('low'): green ✓.
        Assert.Contains("\u001b[32m✓", lines[3], StringComparison.Ordinal);
        // Selected current supported row ('high'): cobalt bar with bright green label and ✓.
        Assert.Contains(ModelPickerView.TrueColorSelectBg, lines[5], StringComparison.Ordinal);
        Assert.Contains("\u001b[38;5;10m", lines[5], StringComparison.Ordinal);
        // Unsupported row ('extra-high'): red ✗.
        Assert.Contains("\u001b[91m✗", lines[6], StringComparison.Ordinal);
        // Detail line reflects the selected verdict color (green for ✓).
        Assert.Contains("\u001b[32m✓", lines[^2], StringComparison.Ordinal);

        // On/off caveat ('on (...)') is yellow.
        var onOff = Step(new ProviderModelInfo("kimi-k2.6", Type: "chat",
            Reasoning: new ProviderReasoningInfo(ReasoningReporting.OnOffOnly, ["false", "true"], true)),
            null, "ollama-cloud");
        var onOffLines = ModelPickerView.RenderReasoning(onOff, "provider default", 80, ReasoningStepModel.RowCount, ColorSystem.TrueColor);
        Assert.Contains("\u001b[93mon (", onOffLines[3], StringComparison.Ordinal);
    }

    [Fact]
    public void View_NoColors_EmitsZeroColorSequences_AndEightBitUses256ColorBars()
    {
        var m = VendorTree();
        var plainLines = ModelPickerView.RenderTree(m, "copilot/claude-sonnet-4.6", "high", 80, 8, colorSystem: ColorSystem.NoColors);
        var step = Step(Chat("claude-sonnet-4.6", reasoning: Levels("low", "high")), ReasoningEffort.High);
        var plainReasoning = ModelPickerView.RenderReasoning(step, "high", 80, ReasoningStepModel.RowCount, ColorSystem.NoColors);

        // Only structural SGR (0 reset, 1 bold, 2 dim, 7 reverse) may appear when ColorSystem is NoColors.
        var colorCodePattern = new System.Text.RegularExpressions.Regex("\u001b\\[(?:3[0-9]|4[0-9]|9[0-7])");
        Assert.All(plainLines.Concat(plainReasoning), line =>
            Assert.False(colorCodePattern.IsMatch(line), $"Unexpected color SGR in NoColors mode: {line}"));
        Assert.Contains("\u001b[7m", string.Concat(plainLines), StringComparison.Ordinal);

        // EightBit uses 256-color header and selection bars, not 24-bit RGB sequences.
        var eightBit = ModelPickerView.RenderTree(m, "copilot/claude-sonnet-4.6", "high", 80, 8, colorSystem: ColorSystem.EightBit);
        Assert.Contains(ModelPickerView.EightBitHeaderBg, eightBit[0], StringComparison.Ordinal);
        Assert.Contains(ModelPickerView.EightBitSelectBg, string.Concat(eightBit), StringComparison.Ordinal);
        Assert.DoesNotContain("48;2;", string.Concat(eightBit), StringComparison.Ordinal);
    }

    [Fact]
    public void View_TrueColor_NarrowAndWideCharacters_NeverExceedWidthOrSplitEscapes()
    {
        var evil = Chat("ev\u001b[2Jil日本語日本語日本語日本語日本語日本語", preview: true);
        var m = Tree("ollama-local", "x", [new PickerProvider("ollama-local", [evil])]);
        m.AppendFilter("日本");

        var lines = ModelPickerView.RenderTree(m, "ollama-local/ev日本語日本語", "high", 40, 5, colorSystem: ColorSystem.TrueColor);

        Assert.DoesNotContain("\u001b[2J", string.Concat(lines), StringComparison.Ordinal);
        Assert.All(lines, l => Assert.True(ToolDisplayFormatters.CellWidth(Plain(l)) <= 39, Plain(l)));
    }

    // ── vendor grouping (phase 2) ───────────────────────────────────────────

    /// <summary>A small catalog shaped like the recorded Copilot one: several vendors, hidden entries, one model with no vendor.</summary>
    private static IReadOnlyList<PickerProvider> VendorProviders() =>
    [
        new("copilot",
        [
            Chat("gpt-5.2", vendor: "OpenAI"),
            Chat("claude-sonnet-4.6", vendor: "Anthropic"),
            Chat("claude-opus-5.5", vendor: "Anthropic"),
            Chat("gemini-4-argon", vendor: "Google"),
            Chat("grok-4.7", vendor: "xAI"),
            Chat("gpt-4o", hidden: true, vendor: "Azure OpenAI"),
            Chat("gpt-5.4-nano", hidden: true, vendor: "OpenAI"),
            Chat("mystery"),
            OfType("text-embedding-3-small", "embeddings"),
        ]),
        new("ollama-cloud", [Chat("glm-5.4"), Chat("gpt-oss:120b")]),
    ];

    private static ModelPickerModel VendorTree(string active = "copilot", string? model = "claude-sonnet-4.6")
        => new(VendorProviders(), active, model);

    private static string[] VRows(ModelPickerModel m) => m.Visible.Select(n => n.Kind switch
    {
        PickerNodeKind.Provider => (n.Expanded ? "v " : "> ") + n.Provider,
        PickerNodeKind.Vendor => (n.Expanded ? "  v " : "  > ") + n.Vendor,
        PickerNodeKind.Error => "! " + n.Provider,
        _ => new string(' ', n.Depth * 2 + 2) + n.Model!.Id,
    }).ToArray();

    [Fact]
    public void Vendors_CopilotIsGroupedByVendor_SortedByName_OtherLast_AndOllamaStaysFlat()
    {
        var m = VendorTree();

        Assert.Equal(
            [
                "v copilot",
                "  v Anthropic", "      claude-opus-5.5", "      claude-sonnet-4.6",
                "  > Google", "  > OpenAI", "  > xAI", "  > Other",
                "> ollama-cloud",
            ],
            VRows(m));
        Assert.Equal("1 model", m.Visible.First(n => n.Vendor == "Google").Text);
        Assert.Equal("1 model", m.Visible.First(n => n.Vendor == "Other").Text);
        Assert.Equal("6 models, +2 hidden", m.Visible[0].Text); // 4 vendors' worth shown (5 + the vendor-less one), 2 hidden
    }

    [Fact]
    public void Vendors_OnlyTheActiveModelsVendorStartsUnfolded_AndTheCursorIsOnTheModel()
    {
        var m = VendorTree(model: "grok-4.7");

        Assert.Equal(["v copilot", "  > Anthropic", "  > Google", "  > OpenAI", "  v xAI", "      grok-4.7", "  > Other", "> ollama-cloud"], VRows(m));
        Assert.Equal("grok-4.7", m.Current!.Model!.Id);
        Assert.True(m.Current.Active);
        Assert.Equal("xAI", m.Current.Vendor);
        Assert.Equal(2, m.Current.Depth);
    }

    [Fact]
    public void Vendors_RightLeftAndEnter_FoldAtEachLevel_AndLeftWalksUpOneLevelAtATime()
    {
        var m = VendorTree();
        var anthropic = m.Visible.ToList().FindIndex(n => n.Vendor == "Anthropic" && n.Kind == PickerNodeKind.Vendor);
        m.MoveToStart();
        m.Move(anthropic);
        Assert.Equal(PickerNodeKind.Vendor, m.Current!.Kind);

        m.Collapse(); // fold the vendor
        Assert.DoesNotContain("claude-opus-5.5", VRows(m).Select(r => r.Trim()));
        m.Expand();
        m.Expand(); // already unfolded: step into the first model
        Assert.Equal("claude-opus-5.5", m.Current!.Model!.Id);

        m.Collapse(); // model -> its vendor
        Assert.Equal(PickerNodeKind.Vendor, m.Current!.Kind);
        m.Collapse(); // fold it
        m.Collapse(); // vendor already folded -> provider
        Assert.Equal(PickerNodeKind.Provider, m.Current!.Kind);
        m.Collapse(); // fold the provider
        Assert.Equal(["> copilot", "> ollama-cloud"], VRows(m));

        m.ToggleCurrentGroup(); // Enter on the provider unfolds it again, keeping the vendor state
        Assert.Equal("v copilot", VRows(m)[0]);
        m.Move(1);
        Assert.Equal(PickerNodeKind.Vendor, m.Current!.Kind);
        m.ToggleCurrentGroup();
        Assert.Equal("  v Anthropic", VRows(m)[1]);
    }

    [Fact]
    public void Vendors_AFilterUnfoldsEveryMatchingVendor_HidesTheOthers_AndFoldKeysAreInert()
    {
        var m = VendorTree();

        m.AppendFilter("gpt");

        Assert.Equal(
            ["v copilot", "  v OpenAI", "      gpt-5.2", "v ollama-cloud", "    gpt-oss:120b"],
            VRows(m));
        Assert.DoesNotContain(m.Visible, n => n.Vendor == "Anthropic");

        var before = VRows(m);
        m.MoveToStart();
        m.Move(1);
        Assert.Equal(PickerNodeKind.Vendor, m.Current!.Kind);
        m.Collapse();
        m.ToggleCurrentGroup();
        Assert.Equal(before, VRows(m));
    }

    [Fact]
    public void Vendors_ShowAll_AddsHiddenModelsInsideTheirVendor_AfterTheShownOnes_AndCreatesVendorsOnlyTheyHave()
    {
        var m = VendorTree();
        m.ToggleShowAll();

        var vendors = m.Visible.Where(n => n.Kind == PickerNodeKind.Vendor).Select(n => n.Vendor).ToArray();
        Assert.Equal(["Anthropic", "Azure OpenAI", "Google", "OpenAI", "xAI", "Other"], vendors); // Azure OpenAI exists only through a hidden model

        var openAi = m.Visible.ToList().FindIndex(n => n.Kind == PickerNodeKind.Vendor && n.Vendor == "OpenAI");
        m.MoveToStart();
        m.Move(openAi);
        m.Expand();
        var shown = m.Visible.Where(n => n.Kind == PickerNodeKind.Model && n.Vendor == "OpenAI").Select(n => n.Model!.Id).ToArray();
        Assert.Equal(["gpt-5.2", "gpt-5.4-nano"], shown); // shown first, then the hidden one
        Assert.Equal("hidden", m.Visible.First(n => n.Model?.Id == "gpt-5.4-nano").Note);
    }

    [Fact]
    public void Vendors_ALeftOutModelStaysAfterEveryShownOne_EvenWhenItsIdSortsFirst()
    {
        // "aaa-old" is hidden but sorts before "zzz-new": shown models must still come first.
        var providers = new List<PickerProvider>
        {
            new("copilot", [Chat("zzz-new", vendor: "Acme"), Chat("aaa-old", hidden: true, vendor: "Acme"), Chat("mmm", vendor: "Acme")]),
        };
        var m = new ModelPickerModel(providers, "copilot", "mmm");

        m.ToggleShowAll();

        var ids = m.Visible.Where(n => n.Kind == PickerNodeKind.Model).Select(n => n.Model!.Id).ToArray();
        Assert.Equal(["mmm", "zzz-new", "aaa-old"], ids);
        Assert.Equal("hidden", m.Visible.Last().Note);
    }

    [Fact]
    public void Vendors_APreviouslyChosenCursor_SurvivesFoldingAndTheTabToggle()
    {
        var m = VendorTree();
        Assert.Equal("claude-sonnet-4.6", m.Current!.Model!.Id);

        m.ToggleShowAll();
        Assert.Equal("claude-sonnet-4.6", m.Current!.Model!.Id);
        m.ToggleShowAll();
        Assert.Equal("claude-sonnet-4.6", m.Current!.Model!.Id);
    }

    [Fact]
    public void Vendors_AProviderWithoutAnyVendor_StaysFlat_EvenWhenItIsCopilot()
    {
        var m = Tree(); // the original fixture: Copilot entries with no vendor at all

        Assert.DoesNotContain(m.Visible, n => n.Kind == PickerNodeKind.Vendor);
        Assert.Equal(1, m.Visible.First(n => n.Kind == PickerNodeKind.Model).Depth);
    }

    [Fact]
    public void Vendors_VendorNamesAreSanitized_AndGroupedCaseInsensitively()
    {
        var providers = new List<PickerProvider>
        {
            new("copilot", [Chat("a", vendor: "Acme\u001b[2J"), Chat("b", vendor: "ACME[2J"), Chat("c", vendor: "  ")]),
        };

        var m = new ModelPickerModel(providers, "copilot", "a");

        var vendors = m.Visible.Where(n => n.Kind == PickerNodeKind.Vendor).Select(n => n.Vendor).ToArray();
        Assert.Equal(2, vendors.Length); // "Acme[2J" and "ACME[2J" are one vendor; the blank one is Other
        Assert.All(vendors, v => Assert.DoesNotContain('\u001b', v!));
        Assert.Equal("Other", vendors[^1]);
    }

    [Fact]
    public void Vendors_MaxRows_CoversTheFullyUnfoldedTree()
    {
        var m = VendorTree();

        m.ToggleShowAll();
        m.AppendFilter("o"); // matches nearly everything: every vendor is unfolded
        var unfolded = m.Visible.Count;

        Assert.True(m.MaxRows >= unfolded, $"{m.MaxRows} < {unfolded}");
        // copilot: 1 provider + 6 vendors + 8 chat models (the embedding is not chat); ollama-cloud: 1 + 2 models.
        Assert.Equal(1 + 6 + 8 + 1 + 2, m.MaxRows);
    }

    [Fact]
    public void Vendors_ViewIndentsModelsUnderTheirVendor_AndShowsTheVendorInTheFooter()
    {
        var m = VendorTree();
        const int Width = 90, Window = 12;

        var lines = ModelPickerView.RenderTree(m, "copilot/claude-sonnet-4.6", "high", Width, Window).Select(Plain).ToArray();

        Assert.Contains("▾ copilot", lines[1]);
        Assert.Contains("  ▾ Anthropic — 2 models", lines[2]);
        Assert.Contains("▶       claude-sonnet-4.6   active", lines.First(l => l.Contains("claude-sonnet-4.6 ") && l.Contains("▶")));
        Assert.Contains("  ▸ Google — 1 model", string.Join('\n', lines));
        Assert.All(lines, l => Assert.True(ToolDisplayFormatters.CellWidth(l) <= Width - 1, l));

        m.MoveToStart();
        m.Move(1); // the Anthropic row
        var detail = Plain(ModelPickerView.RenderTree(m, "m", "high", Width, Window)[^2]);
        Assert.Equal("copilot · Anthropic · 2 models · Enter or →/← to collapse", detail);
    }

    [Fact]
    public void Vendors_ScrollingKeepsTheVendorAndProviderHeadersAboveTheFirstModelInTheWindow()
    {
        var models = Enumerable.Range(0, 20).Select(i => Chat($"m{i:D2}", vendor: "Acme")).ToList();
        var m = new ModelPickerModel([new PickerProvider("copilot", models)], "copilot", "m00");

        m.MoveToEnd();
        m.EnsureVisible(5);
        Assert.Equal("m19", m.Current!.Model!.Id);

        m.MoveToStart();
        m.Move(2); // first model: provider, vendor, then it
        m.EnsureVisible(5);
        Assert.Equal(0, m.Top);
        m.Move(10);
        m.EnsureVisible(5);
        Assert.InRange(m.Cursor, m.Top, m.Top + 4);
    }
}
