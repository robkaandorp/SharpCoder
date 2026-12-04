using Microsoft.Extensions.AI;
using SharpCoder.Providers;
using Spectre.Console;
using Spectre.Console.Testing;
using static SharpCoder.Cli.Tests.FakeModelCatalog;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// The picker key loop (<see cref="ModelPicker"/>) over a scripted key source and a virtual terminal screen,
/// and the bare <c>/model</c> flow in <see cref="ModelCommandHandler"/> over a fake picker.
/// </summary>
public class ModelPickerTests
{
    // ── keys and screens ────────────────────────────────────────────────────

    private static ReplKeyEvent K(ConsoleKey key, char ch = '\0', bool ctrl = false)
        => ReplKeyEvent.FromKey(new ConsoleKeyInfo(ch, key, shift: false, alt: false, control: ctrl));

    private static ReplKeyEvent Up => K(ConsoleKey.UpArrow);
    private static ReplKeyEvent Down => K(ConsoleKey.DownArrow);
    private static ReplKeyEvent Right => K(ConsoleKey.RightArrow);
    private static ReplKeyEvent Left => K(ConsoleKey.LeftArrow);
    private static ReplKeyEvent Enter => K(ConsoleKey.Enter, '\r');
    private static ReplKeyEvent Esc => K(ConsoleKey.Escape, '\x1b');
    private static ReplKeyEvent Tab => K(ConsoleKey.Tab, '\t');
    private static ReplKeyEvent CtrlC => K(ConsoleKey.C, '\x03', ctrl: true);

    private static IEnumerable<ReplKeyEvent> Type(string text)
        => text.Select(c => ReplKeyEvent.FromKey(new ConsoleKeyInfo(c, ConsoleKey.NoName, false, false, false)));

    private sealed class Script(IEnumerable<ReplKeyEvent> events) : IReplKeySource
    {
        private readonly Queue<ReplKeyEvent> _queue = new(events);

        public int Reads { get; private set; }

        public Action<int>? OnRead { get; init; }

        public ReplKeyEvent ReadNext()
        {
            Reads++;
            OnRead?.Invoke(Reads);
            return _queue.Count > 0 ? _queue.Dequeue() : ReplKeyEvent.Eof;
        }
    }

    private sealed class Rig
    {
        public TestConsole Console { get; }
        public ConsoleUi Ui { get; }
        public InlineStatusBarPromptTests.MiniVtScreen Screen { get; }
        public List<bool> CtrlCInput { get; } = [];
        private int _consumed;

        public Rig(int width = 80, int height = 24)
        {
            Console = new TestConsole();
            Console.Profile.Width = width;
            Console.Profile.Height = height;
            Console.Profile.Capabilities.Interactive = true;
            Console.Profile.Capabilities.Ansi = true;
            Console.Profile.Capabilities.ColorSystem = ColorSystem.TrueColor;
            Ui = new ConsoleUi { RenderConsole = Console, StatusInteractiveOverride = true, EnableCursorVisibility = false };
            Screen = new InlineStatusBarPromptTests.MiniVtScreen(width, height);
        }

        public ModelPicker Picker(Script keys, bool terminal = true)
            => new(Ui, keys, v => CtrlCInput.Add(v), () => terminal);

        /// <summary>Feeds everything written since the last call to the virtual terminal.</summary>
        public void Flush()
        {
            Screen.Feed(Console.Output[_consumed..]);
            _consumed = Console.Output.Length;
        }

        public string Row(int row) => Screen.RowText(row).TrimEnd();
    }

    private static IReadOnlyList<PickerProvider> Providers() =>
    [
        new("copilot", [Chat("claude-sonnet-4.6", context: 200_000, prompt: 128_000), Chat("gpt-5.2"), Chat("gpt-4o", hidden: true)]),
        new("ollama-cloud", [Chat("glm-5.4"), Chat("gpt-oss:120b")]),
    ];

    private static ModelPickerModel Tree() => new(Providers(), "copilot", "claude-sonnet-4.6");

    // ── tree step ───────────────────────────────────────────────────────────

    [Fact]
    public void Tree_ArrowsThenEnter_ChoosesThatModel()
    {
        var rig = new Rig();
        var tree = Tree();

        var exit = rig.Picker(new Script([Down, Enter])).ChooseModel(tree, "copilot/claude-sonnet-4.6", "high");

        Assert.Equal(PickerExit.Chosen, exit);
        Assert.Equal("gpt-5.2", tree.Current!.Model!.Id);
        Assert.Equal("copilot", tree.Current.Provider);
    }

    [Fact]
    public void Tree_RightUnfoldsAProvider_AndTheModelInsideIsChosen()
    {
        var rig = new Rig();
        var tree = Tree();

        var exit = rig.Picker(new Script([Down, Down, Right, Right, Enter])).ChooseModel(tree, "copilot/claude-sonnet-4.6", "high");

        Assert.Equal(PickerExit.Chosen, exit);
        Assert.Equal("ollama-cloud", tree.Current!.Provider);
        Assert.Equal("glm-5.4", tree.Current.Model!.Id);
    }

    [Fact]
    public void Tree_TypeToFilter_ThenEnter_ChoosesTheFirstMatch()
    {
        var rig = new Rig();
        var tree = Tree();

        var exit = rig.Picker(new Script([.. Type("oss"), Enter])).ChooseModel(tree, "copilot/claude-sonnet-4.6", "high");

        Assert.Equal(PickerExit.Chosen, exit);
        Assert.Equal("gpt-oss:120b", tree.Current!.Model!.Id);
        Assert.Equal("oss", tree.Filter);
    }

    [Fact]
    public void Tree_Paste_GoesIntoTheFilter_WithoutLineBreaks()
    {
        var rig = new Rig();
        var tree = Tree();

        rig.Picker(new Script([ReplKeyEvent.FromPaste("  gpt-\r\noss\n"), Enter])).ChooseModel(tree, "m", "high");

        Assert.Equal("gpt-oss", tree.Filter);
    }

    [Fact]
    public void Tree_BackspaceAndCtrlU_EditTheFilter()
    {
        var rig = new Rig();
        var tree = Tree();

        rig.Picker(new Script([.. Type("gptx"), K(ConsoleKey.Backspace, '\b'), K(ConsoleKey.U, '\x15', ctrl: true), .. Type("glm"), Enter]))
            .ChooseModel(tree, "m", "high");

        Assert.Equal("glm", tree.Filter);
        Assert.Equal("glm-5.4", tree.Current!.Model!.Id);
    }

    [Fact]
    public void Tree_Tab_TogglesHiddenModels()
    {
        var rig = new Rig();
        var tree = Tree();

        rig.Picker(new Script([Tab, Down, Down, Enter])).ChooseModel(tree, "m", "high");

        Assert.True(tree.ShowAll);
        Assert.Equal("gpt-4o", tree.Current!.Model!.Id);
    }

    [Fact]
    public void Tree_EscClearsTheFilterFirst_ThenCancels()
    {
        var rig = new Rig();
        var tree = Tree();
        var keys = new Script([.. Type("gpt"), Esc, Esc]);

        var exit = rig.Picker(keys).ChooseModel(tree, "m", "high");

        Assert.Equal(PickerExit.Cancelled, exit);
        Assert.Equal(string.Empty, tree.Filter);
        Assert.Equal(5, keys.Reads); // three letters and two Esc: the first Esc only cleared the filter
    }

    [Fact]
    public void Tree_CtrlC_CancelsImmediately_EvenWithAFilter()
    {
        var rig = new Rig();
        var tree = Tree();

        Assert.Equal(PickerExit.Cancelled, rig.Picker(new Script([.. Type("gpt"), CtrlC, Enter])).ChooseModel(tree, "m", "high"));
    }

    [Fact]
    public void Tree_EndOfInput_Cancels()
    {
        var rig = new Rig();

        Assert.Equal(PickerExit.Cancelled, rig.Picker(new Script([Down])).ChooseModel(Tree(), "m", "high"));
    }

    [Fact]
    public void Tree_EnterOnAProviderRow_TogglesItInsteadOfChoosing()
    {
        var rig = new Rig();
        var tree = Tree();

        var exit = rig.Picker(new Script([K(ConsoleKey.Home), Enter, Esc])).ChooseModel(tree, "m", "high");

        Assert.Equal(PickerExit.Cancelled, exit);
        Assert.False(tree.Visible[0].Expanded);
    }

    [Fact]
    public void Tree_EnterWithNothingMatching_DoesNothing()
    {
        var rig = new Rig();

        var exit = rig.Picker(new Script([.. Type("zzz"), Enter, Esc, Esc])).ChooseModel(Tree(), "m", "high");

        Assert.Equal(PickerExit.Cancelled, exit);
    }

    // ── painting ────────────────────────────────────────────────────────────

    [Fact]
    public void Painting_ShowsTheTree_RepaintsInPlace_AndLeavesEarlierOutputUntouched()
    {
        var rig = new Rig(80, 24);
        rig.Screen.Feed("earlier output\r\n");
        var snapshots = new List<string[]>();
        var keys = new Script([Down, Enter])
        {
            OnRead = _ =>
            {
                rig.Flush();
                snapshots.Add(Enumerable.Range(0, 12).Select(rig.Row).ToArray());
            },
        };

        rig.Picker(keys).ChooseModel(Tree(), "copilot/claude-sonnet-4.6", "high");
        rig.Flush();

        // Before the first key the region is fully painted below the earlier output.
        Assert.Equal("earlier output", snapshots[0][0]);
        Assert.StartsWith("model: copilot/claude-sonnet-4.6 · reasoning: high", snapshots[0][1]);
        Assert.Contains("▾ copilot — 2 models, +1 hidden", snapshots[0][2]);
        Assert.Contains("▶     claude-sonnet-4.6   active", snapshots[0][3]);
        Assert.Contains("▸ ollama-cloud — 2 models", snapshots[0][5]);
        // After Down the cursor moved on the same rows (no scrolling, no duplicate region).
        Assert.Contains("▶     gpt-5.2", snapshots[1][4]);
        Assert.DoesNotContain("▶", snapshots[1][3]);
        Assert.Equal("earlier output", snapshots[1][0]);
        // After Enter the region is gone and only the earlier output is left.
        Assert.Equal("earlier output", rig.Row(0));
        for (var r = 1; r < 24; r++)
            Assert.Equal(string.Empty, rig.Row(r));
        Assert.Equal(1, rig.Screen.CursorRow); // the cursor is back where the region began
    }

    [Fact]
    public void Painting_TrueColorBackgrounds_TrackSelectionAndClearCleanly()
    {
        var rig = new Rig(80, 24);
        rig.Screen.Feed("earlier output\r\n");
        const string headerBg = "48;2;24;34;48";
        const string selectBg = "48;2;25;53;86";
        var headerBeforeMove = false;
        var row3SelectedBeforeMove = false;
        var row4SelectedBeforeMove = false;
        var row3SelectedAfterMove = false;
        var row4SelectedAfterMove = false;

        var keys = new Script([Down, Esc])
        {
            OnRead = n =>
            {
                rig.Flush();
                if (n == 1)
                {
                    headerBeforeMove = rig.Screen.RowHasBackground(1, headerBg);
                    row3SelectedBeforeMove = rig.Screen.RowHasBackground(3, selectBg);
                    row4SelectedBeforeMove = rig.Screen.RowHasBackground(4, selectBg);
                }
                else if (n == 2)
                {
                    row3SelectedAfterMove = rig.Screen.RowHasBackground(3, selectBg);
                    row4SelectedAfterMove = rig.Screen.RowHasBackground(4, selectBg);
                }
            },
        };

        rig.Picker(keys).ChooseModel(Tree(), "copilot/claude-sonnet-4.6", "high");
        rig.Flush();

        Assert.True(headerBeforeMove);
        Assert.True(row3SelectedBeforeMove);
        Assert.False(row4SelectedBeforeMove);
        Assert.False(row3SelectedAfterMove);
        Assert.True(row4SelectedAfterMove);
        // After Esc every row has no leftover header or selection background.
        for (var r = 0; r < 24; r++)
        {
            Assert.False(rig.Screen.RowHasBackground(r, headerBg), $"stray header bg on row {r}");
            Assert.False(rig.Screen.RowHasBackground(r, selectBg), $"stray select bg on row {r}");
        }
    }

    [Fact]
    public void Painting_ErasesTheRegion_OnCancelAndOnEndOfInput_Too()
    {
        foreach (var script in new[] { new[] { Esc }, [CtrlC], Array.Empty<ReplKeyEvent>() })
        {
            var rig = new Rig();
            rig.Screen.Feed("keep me\r\n");

            rig.Picker(new Script(script)).ChooseModel(Tree(), "m", "high");
            rig.Flush();

            Assert.Equal("keep me", rig.Row(0));
            for (var r = 1; r < 24; r++)
                Assert.Equal(string.Empty, rig.Row(r));
        }
    }

    [Fact]
    public void Painting_ErasesAndRestoresCtrlC_WhenTheKeySourceThrows()
    {
        var rig = new Rig();
        rig.Screen.Feed("keep me\r\n");
        var keys = new Script([Down]) { OnRead = n => { if (n == 2) throw new InvalidOperationException("boom"); } };

        Assert.Throws<InvalidOperationException>(() => rig.Picker(keys).ChooseModel(Tree(), "m", "high"));
        rig.Flush();

        Assert.Equal("keep me", rig.Row(0));
        Assert.Equal(string.Empty, rig.Row(1));
        Assert.Equal([true, false], rig.CtrlCInput);
    }

    [Fact]
    public void CtrlC_IsInputWhileThePickerReads_AndRestoredAfterwards_ForBothSteps()
    {
        var rig = new Rig();
        var reasoning = new ReasoningStepModel("copilot", Chat("m", reasoning: Levels("low", "high")), null,
            (p, m, e) => ChatClientFactory.CheckReasoning(p, m, e));

        rig.Picker(new Script([Enter])).ChooseModel(Tree(), "m", "high");
        rig.Picker(new Script([Enter])).ChooseReasoning(reasoning, "high");

        Assert.Equal([true, false, true, false], rig.CtrlCInput);
    }

    [Fact]
    public void ReasoningStep_ArrowsEnter_ChoosesALevel_EscGoesBack_CtrlCCancels()
    {
        ReasoningStepModel Step() => new("copilot", Chat("m", reasoning: Levels("low", "medium", "high")), ReasoningEffort.High,
            (p, m, e) => ChatClientFactory.CheckReasoning(p, m, e));

        var rig = new Rig();
        var step = Step();
        Assert.Equal(PickerExit.Chosen, rig.Picker(new Script([Up, Up, Enter])).ChooseReasoning(step, "high"));
        Assert.Equal(ReasoningEffort.Low, step.Selected.Level);

        Assert.Equal(PickerExit.Back, rig.Picker(new Script([Down, Esc])).ChooseReasoning(Step(), "high"));
        Assert.Equal(PickerExit.Cancelled, rig.Picker(new Script([CtrlC])).ChooseReasoning(Step(), "high"));
        Assert.Equal(PickerExit.Cancelled, rig.Picker(new Script([])).ChooseReasoning(Step(), "high"));

        var end = Step();
        rig.Picker(new Script([K(ConsoleKey.End), Enter])).ChooseReasoning(end, "high");
        Assert.Equal(ReasoningEffort.ExtraHigh, end.Selected.Level);
        var start = Step();
        rig.Picker(new Script([K(ConsoleKey.Home), Enter])).ChooseReasoning(start, "high");
        Assert.Null(start.Selected.Level);
    }

    [Fact]
    public void ReasoningStep_Paints_TheVerdicts()
    {
        var rig = new Rig();
        var step = new ReasoningStepModel("copilot", Chat("claude-sonnet-4.6", reasoning: Levels("low", "medium", "high")), ReasoningEffort.High,
            (p, m, e) => ChatClientFactory.CheckReasoning(p, m, e));
        string[]? first = null;
        var keys = new Script([Esc]) { OnRead = _ => { rig.Flush(); first ??= Enumerable.Range(0, 10).Select(rig.Row).ToArray(); } };

        rig.Picker(keys).ChooseReasoning(step, "high");

        Assert.Equal("copilot/claude-sonnet-4.6 — reasoning (current: high)", first![0]);
        Assert.Contains("▶ high", first[5]);
        Assert.Contains("extra-high  ✗ not offered", first[6]);
    }

    // ── vendor grouping (phase 2) ───────────────────────────────────────────

    private static ModelPickerModel VendorTree(string model = "claude-sonnet-4.6") => new(
        [
            new PickerProvider("copilot",
            [
                Chat("claude-sonnet-4.6", vendor: "Anthropic"), Chat("claude-opus-5.5", vendor: "Anthropic"),
                Chat("gpt-5.2", vendor: "OpenAI"), Chat("grok-4.7", vendor: "xAI"),
            ]),
        ],
        "copilot", model);

    [Fact]
    public void Vendors_RealKeys_UnfoldAVendorWithRight_AndPickAModelInsideIt()
    {
        var rig = new Rig();
        var tree = VendorTree();

        // Rows: copilot, Anthropic, opus, sonnet (cursor), OpenAI, xAI. Down reaches the OpenAI vendor row,
        // Right unfolds it, a second Right steps into its first model, Enter picks.
        var exit = rig.Picker(new Script([Down, Right, Right, Enter])).ChooseModel(tree, "copilot/claude-sonnet-4.6", "high");

        Assert.Equal(PickerExit.Chosen, exit);
        Assert.Equal("gpt-5.2", tree.Current!.Model!.Id);
        Assert.Equal("OpenAI", tree.Current.Vendor);
    }

    [Fact]
    public void Vendors_EnterOnAVendorRow_FoldsItInsteadOfChoosing_AndTheScreenShowsTheLevels()
    {
        var rig = new Rig();
        var tree = VendorTree();
        var screens = new List<string[]>();
        var keys = new Script([Up, Up, Up, Enter, Esc])
        {
            OnRead = _ => { rig.Flush(); screens.Add(Enumerable.Range(0, 12).Select(rig.Row).ToArray()); },
        };

        var exit = rig.Picker(keys).ChooseModel(tree, "copilot/claude-sonnet-4.6", "high");

        Assert.Equal(PickerExit.Cancelled, exit);
        var before = string.Join('\n', screens[0]);
        Assert.Contains("▾ copilot — 4 models", before);
        Assert.Contains("  ▾ Anthropic — 2 models", before);
        Assert.Contains("▶       claude-sonnet-4.6   active", before);
        Assert.Contains("  ▸ OpenAI — 1 model", before);
        Assert.Contains("  ▸ xAI — 1 model", before);
        Assert.Contains("▶       claude-opus-5.5", string.Join('\n', screens[1])); // after the first Up
        Assert.Contains("▶   ▾ Anthropic", string.Join('\n', screens[2])); // after the second: the vendor row
        Assert.Contains("▶ ▾ copilot", string.Join('\n', screens[3])); // after the third: the provider row
        Assert.Contains("▸ copilot", string.Join('\n', screens[4])); // Enter on the provider folded it
    }

    [Fact]
    public void Vendors_EnterOnTheVendorRow_FoldsIt()
    {
        var rig = new Rig();
        var tree = VendorTree();

        rig.Picker(new Script([Up, Up, Enter, Esc])).ChooseModel(tree, "m", "high");

        Assert.False(tree.Visible.Single(n => n.Kind == PickerNodeKind.Vendor && n.Vendor == "Anthropic").Expanded);
        Assert.DoesNotContain(tree.Visible, n => n.Model?.Id == "claude-opus-5.5");
    }

    // ── eligibility ─────────────────────────────────────────────────────────

    [Fact]
    public void CanOpen_NeedsAnInteractiveAnsiTerminal_NotRedirected_AndRoomToDraw()
    {
        var rig = new Rig(80, 24);
        Assert.True(rig.Picker(new Script([])).CanOpen);
        Assert.False(rig.Picker(new Script([]), terminal: false).CanOpen);

        Assert.False(new Rig(39, 24).Picker(new Script([])).CanOpen);
        Assert.True(new Rig(40, 24).Picker(new Script([])).CanOpen);
        Assert.False(new Rig(80, ModelPicker.MinHeight - 1).Picker(new Script([])).CanOpen);
        Assert.True(new Rig(80, ModelPicker.MinHeight).Picker(new Script([])).CanOpen);

        var plain = new Rig();
        plain.Console.Profile.Capabilities.Ansi = false;
        Assert.False(plain.Picker(new Script([])).CanOpen);

        var nonInteractive = new Rig();
        nonInteractive.Console.Profile.Capabilities.Interactive = false;
        var ui = new ConsoleUi { RenderConsole = nonInteractive.Console };
        Assert.False(new ModelPicker(ui, new Script([])).CanOpen);
    }

    private static ProviderReasoningInfo Levels(params string[] values)
        => new(ReasoningReporting.Levels, values, values.Contains("none") || values.Contains("false"));
}

/// <summary>Bare <c>/model</c> on an interactive terminal: fetch, pick, reasoning, then the normal switch path.</summary>
public class ModelPickerCommandTests
{
    /// <summary>A scripted picker: each step answers from a queue and records what it was shown.</summary>
    private sealed class FakePicker : IModelPicker
    {
        public bool Open { get; set; } = true;
        public Queue<Func<ModelPickerModel, PickerExit>> TreeSteps { get; } = new();
        public Queue<Func<ReasoningStepModel, PickerExit>> ReasoningSteps { get; } = new();
        public List<string> Log { get; } = [];
        public List<ModelPickerModel> Trees { get; } = [];
        public List<ReasoningStepModel> Steps { get; } = [];
        public List<string> HeaderModels { get; } = [];
        public List<string> HeaderReasoning { get; } = [];

        public bool CanOpen => Open;

        public PickerExit ChooseModel(ModelPickerModel model, string currentModel, string currentReasoning)
        {
            Log.Add("tree");
            Trees.Add(model);
            HeaderModels.Add(currentModel);
            HeaderReasoning.Add(currentReasoning);
            return TreeSteps.Dequeue()(model);
        }

        public PickerExit ChooseReasoning(ReasoningStepModel step, string currentReasoning)
        {
            Log.Add("reasoning");
            Steps.Add(step);
            return ReasoningSteps.Dequeue()(step);
        }
    }

    private sealed class Harness
    {
        public TestConsole Console { get; } = TestConsoleFactory.Create(width: 180);
        public StringWriter Diagnostics { get; } = new();
        public FakeModelCatalog Catalog { get; } = new();
        public FakePicker Picker { get; } = new();
        public RuntimeModelSettings Settings { get; }
        public ModelCommandHandler Handler { get; }
        public List<string?> SwitchRequests { get; } = [];
        public List<ReasoningEffort?> ReasoningApplied { get; } = [];
        private int _mark;

        public string Output => Console.Output[_mark..];

        public void Mark() => _mark = Console.Output.Length;

        public Harness(string model = "copilot/claude-sonnet-4.6", ReasoningEffort? reasoning = ReasoningEffort.High, bool withSwitch = true)
        {
            var ui = new ConsoleUi { RenderConsole = Console, StatusErrorWriter = Diagnostics };
            Settings = new RuntimeModelSettings(new CliOptions { Model = model, ReasoningEffort = reasoning });
            Catalog.Configured.Clear();
            Catalog.Configured.Add("copilot");
            Catalog.Lists["copilot"] =
            [
                Chat("claude-sonnet-4.6", context: 200_000, prompt: 128_000, reasoning: Levels("low", "medium", "high")),
                Chat("gpt-5.2", reasoning: Levels("low", "medium", "high", "xhigh")),
                Chat("gpt-4o", hidden: true, reasoning: NotSupported()),
            ];
            Handler = new ModelCommandHandler(
                ui,
                Settings,
                switchModel: withSwitch
                    ? (m, _) =>
                    {
                        SwitchRequests.Add(m);
                        Settings.SetModel(m, m);
                        return Task.FromResult(true);
                    }
                    : null,
                setReasoning: level =>
                {
                    ReasoningApplied.Add(level);
                    Settings.SetReasoning(level);
                },
                catalog: Catalog,
                picker: Picker);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Func<ModelPickerModel, PickerExit> Pick(string id) => tree =>
    {
        // Walk the tree like the arrow keys would: unfold each provider and step down until the model is under the cursor.
        tree.MoveToStart();
        for (var guard = 0; guard < 200; guard++)
        {
            if (tree.Current is { Kind: PickerNodeKind.Model } node && node.Model!.Id == id)
                return PickerExit.Chosen;

            var before = tree.Cursor;
            tree.Expand();
            if (tree.Cursor == before)
                tree.Move(1);
            if (tree.Cursor == before)
                break;
        }

        throw new InvalidOperationException($"model {id} not reachable");
    };

    private static Func<ReasoningStepModel, PickerExit> Level(ReasoningEffort? level) => step =>
    {
        // The step starts on the current level, so walk from the top; never loop forever on a missing level.
        step.MoveToStart();
        for (var i = 0; i < ReasoningStepModel.RowCount && step.Selected.Level != level; i++)
            step.Move(1);
        Assert.Equal(level, step.Selected.Level);
        return PickerExit.Chosen;
    };

    private static ProviderReasoningInfo Levels(params string[] values)
        => new(ReasoningReporting.Levels, values, values.Contains("none") || values.Contains("false"));

    private static ProviderReasoningInfo NotSupported() => new(ReasoningReporting.NotSupported, []);

    // ── the happy path ──────────────────────────────────────────────────────

    [Fact]
    public async Task Bare_OpensThePicker_AndAppliesModelAndLevelThroughTheNormalCommand()
    {
        var h = new Harness();
        h.Picker.TreeSteps.Enqueue(Pick("gpt-5.2"));
        h.Picker.ReasoningSteps.Enqueue(Level(ReasoningEffort.Low));

        await h.Handler.HandleModelAsync(null, Ct);

        Assert.Equal(["tree", "reasoning"], h.Picker.Log);
        Assert.Equal(["copilot/gpt-5.2"], h.SwitchRequests);
        Assert.Equal([ReasoningEffort.Low], h.ReasoningApplied);
        Assert.Contains("fetching models…", h.Output);
        Assert.Contains("model: copilot/gpt-5.2 · reasoning: low", h.Output);
        Assert.Equal("copilot/claude-sonnet-4.6", h.Picker.HeaderModels[0]);
        Assert.Equal("high", h.Picker.HeaderReasoning[0]);
    }

    [Fact]
    public async Task Bare_KeepingTheCurrentLevel_SwitchesTheModelOnly_AndTheStrandedNoticeStillRuns()
    {
        var h = new Harness(reasoning: ReasoningEffort.ExtraHigh);
        h.Picker.TreeSteps.Enqueue(Pick("claude-sonnet-4.6")); // unsupported 'xhigh' on this model
        h.Picker.ReasoningSteps.Enqueue(step => PickerExit.Chosen); // the cursor starts on the current level

        await h.Handler.HandleModelAsync(null, Ct);

        Assert.Empty(h.ReasoningApplied); // no explicit level: the command is the one-argument form
        Assert.Equal(["copilot/claude-sonnet-4.6"], h.SwitchRequests.ToArray()); // the plain one-argument form: no level in the argument
        Assert.Contains("reasoning 'extra-high' is not offered by claude-sonnet-4.6", h.Diagnostics.ToString() + h.Output);
    }

    [Fact]
    public async Task Bare_PickingDefault_ResetsReasoningToTheProviderDefault()
    {
        var h = new Harness();
        h.Picker.TreeSteps.Enqueue(Pick("gpt-5.2"));
        h.Picker.ReasoningSteps.Enqueue(Level(null));

        await h.Handler.HandleModelAsync(null, Ct);

        Assert.Equal([(ReasoningEffort?)null], h.ReasoningApplied);
        Assert.Contains("reasoning: provider default", h.Output);
    }

    [Fact]
    public async Task Bare_AnUnsupportedLevelIsStillApplied_WithTheUsualWarning()
    {
        var h = new Harness();
        h.Picker.TreeSteps.Enqueue(Pick("claude-sonnet-4.6"));
        h.Picker.ReasoningSteps.Enqueue(Level(ReasoningEffort.ExtraHigh));

        await h.Handler.HandleModelAsync(null, Ct);

        Assert.Equal([ReasoningEffort.ExtraHigh], h.ReasoningApplied);
        Assert.Contains("does not list 'xhigh' (extra-high)", h.Diagnostics.ToString() + h.Output);
    }

    [Fact]
    public async Task Bare_AModelWithNoReasoningSupport_SkipsTheReasoningStep()
    {
        var h = new Harness();
        h.Picker.TreeSteps.Enqueue(tree =>
        {
            tree.ToggleShowAll();
            return Pick("gpt-4o")(tree);
        });

        await h.Handler.HandleModelAsync(null, Ct);

        Assert.Equal(["tree"], h.Picker.Log);
        Assert.Equal(["copilot/gpt-4o"], h.SwitchRequests);
        Assert.Empty(h.ReasoningApplied);
    }

    [Fact]
    public async Task Bare_EscInTheReasoningStep_GoesBackToTheTree_WithItsStateKept()
    {
        var h = new Harness();
        h.Picker.TreeSteps.Enqueue(tree =>
        {
            tree.AppendFilter("gpt");
            return Pick("gpt-5.2")(tree);
        });
        h.Picker.ReasoningSteps.Enqueue(_ => PickerExit.Back);
        h.Picker.TreeSteps.Enqueue(tree => { Assert.Equal("gpt", tree.Filter); return Pick("gpt-5.2")(tree); });
        h.Picker.ReasoningSteps.Enqueue(Level(ReasoningEffort.Medium));

        await h.Handler.HandleModelAsync(null, Ct);

        Assert.Equal(["tree", "reasoning", "tree", "reasoning"], h.Picker.Log);
        Assert.Same(h.Picker.Trees[0], h.Picker.Trees[1]);
        Assert.Equal(["copilot/gpt-5.2"], h.SwitchRequests.ToArray());
        Assert.Equal([ReasoningEffort.Medium], h.ReasoningApplied);
    }

    [Fact]
    public async Task Bare_PickingFromAVendorGroup_AppliesTheProviderAndModelIdNotTheVendor()
    {
        var h = new Harness();
        h.Catalog.Lists["copilot"] =
        [
            Chat("claude-sonnet-4.6", vendor: "Anthropic", reasoning: Levels("low", "medium", "high")),
            Chat("grok-4.7", vendor: "xAI", reasoning: Levels("low", "medium", "high")),
        ];
        h.Picker.TreeSteps.Enqueue(Pick("grok-4.7"));
        h.Picker.ReasoningSteps.Enqueue(Level(ReasoningEffort.Medium));

        await h.Handler.HandleModelAsync(null, Ct);

        Assert.Equal(["copilot/grok-4.7"], h.SwitchRequests.ToArray());
        Assert.Equal([ReasoningEffort.Medium], h.ReasoningApplied);
    }

    // ── cancel, errors and fallbacks ────────────────────────────────────────

    [Fact]
    public async Task Bare_CancelInEitherStep_ChangesNothing()
    {
        var tree = new Harness();
        tree.Picker.TreeSteps.Enqueue(_ => PickerExit.Cancelled);
        await tree.Handler.HandleModelAsync(null, Ct);
        Assert.Empty(tree.SwitchRequests);
        Assert.Contains("model unchanged: copilot/claude-sonnet-4.6 · reasoning: high", tree.Output);

        var step = new Harness();
        step.Picker.TreeSteps.Enqueue(Pick("gpt-5.2"));
        step.Picker.ReasoningSteps.Enqueue(_ => PickerExit.Cancelled);
        await step.Handler.HandleModelAsync(null, Ct);
        Assert.Empty(step.SwitchRequests);
        Assert.Empty(step.ReasoningApplied);
        Assert.Contains("model unchanged", step.Output);
    }

    [Fact]
    public async Task Bare_NotAnInteractiveTerminal_KeepsTheOldOutput_AndNeverTouchesThePicker()
    {
        var h = new Harness();
        h.Picker.Open = false;

        await h.Handler.HandleModelAsync(null, Ct);

        Assert.Empty(h.Picker.Log);
        Assert.Contains("model: copilot/claude-sonnet-4.6 · reasoning: high", h.Output);
        Assert.DoesNotContain("fetching models", h.Output);
    }

    [Fact]
    public async Task Bare_WithoutASwitchDelegate_KeepsTheOldOutput()
    {
        var h = new Harness(withSwitch: false);

        await h.Handler.HandleModelAsync(null, Ct);

        Assert.Empty(h.Picker.Log);
        Assert.Contains("model: copilot/claude-sonnet-4.6", h.Output);
    }

    [Fact]
    public async Task NamedForms_NeverOpenThePicker()
    {
        var h = new Harness();

        await h.Handler.HandleModelAsync("gpt-5.2", Ct);
        await h.Handler.HandleModelAsync("gpt-5.2 low", Ct);
        await h.Handler.HandleModelsAsync(null, Ct);

        Assert.Empty(h.Picker.Log);
    }

    [Fact]
    public async Task Bare_AFailingProvider_IsShownAsAnErrorRow_AndTheOthersStayUsable()
    {
        var h = new Harness();
        h.Catalog.Configured.Add("ollama-cloud");
        h.Catalog.ListFailures["ollama-cloud"] = new HttpRequestException("HTTP 401");
        h.Picker.TreeSteps.Enqueue(tree =>
        {
            Assert.Contains(tree.Visible, n => n.Kind == PickerNodeKind.Error && n.Provider == "ollama-cloud" && n.Text == "could not list ollama-cloud models: HTTP 401");
            return PickerExit.Cancelled;
        });

        await h.Handler.HandleModelAsync(null, Ct);

        Assert.Equal(["tree"], h.Picker.Log);
    }

    [Fact]
    public async Task Bare_EveryProviderFailing_ExplainsAndFallsBackWithoutOpeningThePicker()
    {
        var h = new Harness();
        h.Catalog.ListFailures["copilot"] = new HttpRequestException("HTTP 500");

        await h.Handler.HandleModelAsync(null, Ct);

        Assert.Empty(h.Picker.Log);
        Assert.Contains("error: could not list copilot models: HTTP 500", h.Output);
        Assert.Contains("model: copilot/claude-sonnet-4.6 · reasoning: high", h.Output);
    }

    [Fact]
    public async Task Bare_OnlyConfiguredProvidersAppear_AndTheActiveOneIsAlwaysThere()
    {
        var h = new Harness();
        h.Catalog.Configured.Add("ollama-local");
        h.Catalog.Lists["ollama-local"] = [Chat("llama3:latest")];
        h.Picker.TreeSteps.Enqueue(tree =>
        {
            Assert.Equal(["copilot", "ollama-local"], tree.Visible.Where(n => n.Kind == PickerNodeKind.Provider).Select(n => n.Provider).ToArray());
            return PickerExit.Cancelled;
        });

        await h.Handler.HandleModelAsync(null, Ct);

        Assert.DoesNotContain("list:ollama-cloud", string.Join(',', h.Catalog.Calls));
    }

    [Fact]
    public async Task Bare_CtrlCWhileFetching_CancelsAndNeverOpensThePicker()
    {
        var h = new Harness();
        h.Catalog.HangList = true;
        using var cts = new CancellationTokenSource();

        var pending = h.Handler.HandleModelAsync(null, cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(h.Picker.Log);
        Assert.Empty(h.SwitchRequests);
    }

    [Fact]
    public async Task Bare_TheNormalValidationStillApplies_ARefusedModelStaysRefused()
    {
        // The picker only chooses; the typed-command path decides. A model that vanished between fetch
        // and apply is refused exactly as /model <name> would refuse it.
        var h = new Harness();
        h.Picker.TreeSteps.Enqueue(tree =>
        {
            h.Catalog.Lists["copilot"] = [Chat("claude-sonnet-4.6")]; // gpt-5.2 disappears after the picker's fetch
            return Pick("gpt-5.2")(tree);
        });
        h.Picker.ReasoningSteps.Enqueue(_ => PickerExit.Chosen);

        await h.Handler.HandleModelAsync(null, Ct);

        Assert.Empty(h.SwitchRequests);
        Assert.Contains("is not offered by copilot", h.Output);
    }

    [Fact]
    public async Task Bare_SettingsChangedRowsAreRecordedLikeTheTypedCommand()
    {
        var recorded = new List<(string Kind, string? From, string? To)>();
        var h = new Harness();
        var handler = new ModelCommandHandler(
            new ConsoleUi { RenderConsole = h.Console, StatusErrorWriter = h.Diagnostics },
            h.Settings,
            switchModel: (m, _) => { h.Settings.SetModel(m, m); return Task.FromResult(true); },
            setReasoning: l => h.Settings.SetReasoning(l),
            recordChange: (kind, from, to, _) => { recorded.Add((kind, from, to)); return Task.CompletedTask; },
            catalog: h.Catalog,
            picker: h.Picker);
        h.Picker.TreeSteps.Enqueue(Pick("gpt-5.2"));
        h.Picker.ReasoningSteps.Enqueue(Level(ReasoningEffort.Low));

        await handler.HandleModelAsync(null, Ct);

        Assert.Equal([("model", "copilot/claude-sonnet-4.6", "copilot/gpt-5.2"), ("reasoning", "high", "low")], recorded.ToArray());
    }
}
