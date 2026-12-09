using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Virtual-screen and scripted-key tests for <see cref="TerminalQuestionPrompter"/> covering all
/// four prompt types, <c>Other…</c> inline entry, <c>Ctrl+E</c> external editor, <c>Esc</c> vs.
/// <c>Ctrl+C</c>, cleanup in <c>finally</c>, and plain-TTY fallbacks.
/// </summary>
public class TerminalQuestionPrompterTests
{
    private static ReplKeyEvent K(ConsoleKey key, char ch = '\0', bool shift = false, bool alt = false, bool ctrl = false)
        => ReplKeyEvent.FromKey(new ConsoleKeyInfo(ch, key, shift, alt, ctrl));

    private static ReplKeyEvent Up => K(ConsoleKey.UpArrow);
    private static ReplKeyEvent Down => K(ConsoleKey.DownArrow);
    private static ReplKeyEvent Left => K(ConsoleKey.LeftArrow);
    private static ReplKeyEvent Right => K(ConsoleKey.RightArrow);
    private static ReplKeyEvent Tab => K(ConsoleKey.Tab, '\t');
    private static ReplKeyEvent Space => K(ConsoleKey.Spacebar, ' ');
    private static ReplKeyEvent Enter => K(ConsoleKey.Enter, '\r');
    private static ReplKeyEvent ShiftEnter => K(ConsoleKey.Enter, '\r', shift: true);
    private static ReplKeyEvent Esc => K(ConsoleKey.Escape, '\x1b');
    private static ReplKeyEvent CtrlC => K(ConsoleKey.C, '\x03', ctrl: true);
    private static ReplKeyEvent CtrlE => K(ConsoleKey.E, '\x05', ctrl: true);
    private static ReplKeyEvent Char(char ch) => K(ConsoleKey.NoName, ch);

    private static IEnumerable<ReplKeyEvent> Type(string text)
        => text.Select(c => K(ConsoleKey.NoName, c));

    private sealed class Script(IEnumerable<ReplKeyEvent> events) : IReplKeySource
    {
        private readonly Queue<ReplKeyEvent> _queue = new(events);
        public Action<int>? OnRead { get; init; }
        public int Reads { get; private set; }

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

        public Rig(int width = 80, int height = 24, bool ansi = true, bool interactive = true)
        {
            Console = new TestConsole();
            Console.Profile.Width = width;
            Console.Profile.Height = height;
            Console.Profile.Capabilities.Interactive = interactive;
            Console.Profile.Capabilities.Ansi = ansi;
            Console.Profile.Capabilities.ColorSystem = ansi ? ColorSystem.TrueColor : ColorSystem.NoColors;
            Ui = new ConsoleUi
            {
                RenderConsole = Console,
                StatusInteractiveOverride = interactive,
                EnableCursorVisibility = false,
            };
            Screen = new InlineStatusBarPromptTests.MiniVtScreen(width, height);
        }

        public TerminalQuestionPrompter Prompter(
            IReplKeySource keys,
            bool isTerminal = true,
            Func<string, CancellationToken, Task<ExternalEditorLauncher.EditResult>>? openEditor = null,
            Func<string?>? readFallbackLine = null,
            Func<CancellationToken, ValueTask<char?>>? readFallbackKey = null)
            => new(
                Ui,
                keys,
                openEditor: openEditor,
                setTreatControlCAsInput: v => CtrlCInput.Add(v),
                isTerminal: () => isTerminal,
                readFallbackLine: readFallbackLine,
                readFallbackKey: readFallbackKey);

        public void Flush()
        {
            Screen.Feed(Console.Output[_consumed..]);
            _consumed = Console.Output.Length;
        }

        public string AllRowsText() =>
            string.Join('\n', Enumerable.Range(0, Console.Profile.Height).Select(r => Screen.RowText(r).TrimEnd()));
    }

    // ── confirm ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Confirm_ArrowAndEnter_ReturnsNo_AndErasesInteractiveRegionLeavingPanel()
    {
        var rig = new Rig();
        var (req, _) = QuestionRequestValidator.TryValidate("confirm", "Deploy to production?", title: "Deploy");
        var keys = new Script([Right, Enter]);

        var result = await rig.Prompter(keys).AskAsync(req!, TestContext.Current.CancellationToken);

        Assert.Equal(UserQuestionStatus.Answered, result.Status);
        Assert.False(result.ConfirmValue);
        Assert.Equal([true, false], rig.CtrlCInput);

        rig.Flush();
        var screen = rig.AllRowsText();
        Assert.Contains("Deploy to production?", screen); // panel stays in scrollback
        Assert.DoesNotContain("[ Yes ]", screen);        // interactive button bar erased
        Assert.DoesNotContain("←→/Tab switch", screen);  // hint line erased
    }

    [Fact]
    public async Task Confirm_ShortcutKeysAndEscWork()
    {
        var rig = new Rig();
        var (req, _) = QuestionRequestValidator.TryValidate("confirm", "Continue?");

        var yes = await rig.Prompter(new Script([Char('y')])).AskAsync(req!, TestContext.Current.CancellationToken);
        Assert.True(yes.ConfirmValue);

        var cancelled = await rig.Prompter(new Script([Esc])).AskAsync(req!, TestContext.Current.CancellationToken);
        Assert.Equal(UserQuestionStatus.Cancelled, cancelled.Status);
    }

    // ── single_select ───────────────────────────────────────────────────────

    [Fact]
    public async Task SingleSelect_NumberShortcutAndOtherSubModeWork()
    {
        var rig = new Rig();
        var (req, _) = QuestionRequestValidator.TryValidate(
            "single_select", "Pick a database",
            options: [new("SQLite", Id: "sqlite"), new("Redis", Id: "redis")],
            allowOther: true);

        // Press '2' to pick Redis immediately.
        var r1 = await rig.Prompter(new Script([Char('2')])).AskAsync(req!, TestContext.Current.CancellationToken);
        Assert.Equal("redis", r1.SelectedValue);
        Assert.False(r1.IsOther);

        // Navigate to Other…, press Enter, hit Esc to go back, then enter Other… again and type custom answer.
        var script = new Script([
            Down, Down, Enter, // enter Other…
            Esc,               // back to list
            Enter,             // enter Other… again
            ..Type("PostgreSQL"),
            Enter,
        ]);
        var r2 = await rig.Prompter(script).AskAsync(req!, TestContext.Current.CancellationToken);
        Assert.Equal(UserQuestionStatus.Answered, r2.Status);
        Assert.True(r2.IsOther);
        Assert.Equal("PostgreSQL", r2.CustomText);

        // Verify bracketed paste was disabled on exit (ESC[?2004l emitted after ESC[?2004h).
        var lastEnable = rig.Console.Output.LastIndexOf("\u001b[?2004h", StringComparison.Ordinal);
        var lastDisable = rig.Console.Output.LastIndexOf("\u001b[?2004l", StringComparison.Ordinal);
        Assert.True(lastEnable >= 0 && lastDisable > lastEnable);
    }

    // ── multi_select ────────────────────────────────────────────────────────

    [Fact]
    public async Task MultiSelect_SpaceTogglesAndMinValidationBlocksPrematureEnter()
    {
        var rig = new Rig();
        var (req, _) = QuestionRequestValidator.TryValidate(
            "multi_select", "Select suites",
            options: [new("Unit", Id: "unit"), new("Integration", Id: "int"), new("PTY", Id: "pty")],
            allowOther: false,
            minSelections: 2);

        // Enter with 0 selected does not exit; toggle 1 & 2 then Enter succeeds.
        var script = new Script([Enter, Space, Down, Space, Enter]);
        var result = await rig.Prompter(script).AskAsync(req!, TestContext.Current.CancellationToken);

        Assert.Equal(UserQuestionStatus.Answered, result.Status);
        Assert.Equal(["unit", "int"], result.SelectedValues);
        Assert.Equal([true, false], rig.CtrlCInput);
    }

    [Fact]
    public async Task SingleSelect_LongDescriptionWrapsInFull_RepaintsCleanly_AndErasesCompletely()
    {
        var rig = new Rig(width: 60, height: 24);
        const string longDesc =
            "Keeps every checkpoint on disk in an isolated per-session directory so restarts " +
            "recover cleanly without losing message history or corrupting concurrent terminals.";
        var (req, _) = QuestionRequestValidator.TryValidate(
            "single_select",
            "Choose persistence mode",
            options:
            [
                new("Disk-backed", Id: "disk", Description: longDesc),
                new("Ephemeral", Id: "mem", Description: "In-memory only."),
            ],
            allowOther: false);

        string screenOnFirstOption = string.Empty;
        string screenOnSecondOption = string.Empty;
        var script = new Script([Down, Enter])
        {
            OnRead = read =>
            {
                rig.Flush();
                if (read == 1)
                    screenOnFirstOption = rig.AllRowsText();
                else if (read == 2)
                    screenOnSecondOption = rig.AllRowsText();
            },
        };

        var result = await rig.Prompter(script).AskAsync(req!, TestContext.Current.CancellationToken);
        Assert.Equal("mem", result.SelectedValue);

        // Full multi-line description is readable on option 1 (every word intact across wrapped lines).
        var renderedDesc1 = string.Join(' ', screenOnFirstOption
            .Split('\n')
            .Where(l => l.Contains('│'))
            .Select(l => l[(l.IndexOf('│') + 1)..].Trim()));
        Assert.Equal(longDesc, renderedDesc1);

        // Moving to option 2 replaces the explanation without leaving stale trailing lines.
        Assert.Contains("In-memory only.", screenOnSecondOption);
        Assert.DoesNotContain("concurrent terminals.", screenOnSecondOption);
        Assert.DoesNotContain("Keeps every checkpoint", screenOnSecondOption);

        // Final screen erases the entire expanded region while leaving the question panel intact.
        rig.Flush();
        var after = rig.AllRowsText();
        Assert.Contains("Choose persistence mode", after);
        Assert.DoesNotContain("In-memory only.", after);
        Assert.DoesNotContain("Enter select", after);
    }

    [Fact]
    public async Task MultiSelect_LongDescriptionWrapsInFull_AndErasesCompletely()
    {
        var rig = new Rig(width: 60, height: 24);
        const string longDesc =
            "Executes every provider wire fixture and container sandbox regression check to " +
            "confirm request payloads, streaming deltas, and error recovery remain compatible.";
        var (req, _) = QuestionRequestValidator.TryValidate(
            "multi_select",
            "Select checks",
            options:
            [
                new("Full verification", Id: "full", Description: longDesc),
                new("Quick lint", Id: "lint"),
            ],
            allowOther: false);

        string screenOnFirstOption = string.Empty;
        string screenOnSecondOption = string.Empty;
        var script = new Script([Space, Down, Enter])
        {
            OnRead = read =>
            {
                rig.Flush();
                if (read == 1)
                    screenOnFirstOption = rig.AllRowsText();
                else if (read == 3)
                    screenOnSecondOption = rig.AllRowsText();
            },
        };

        var result = await rig.Prompter(script).AskAsync(req!, TestContext.Current.CancellationToken);
        Assert.Equal(["full"], result.SelectedValues);

        // Entire wrapped description plus dedicated Selected counter visible on option 1.
        var renderedDesc1 = string.Join(' ', screenOnFirstOption
            .Split('\n')
            .Where(l => l.Contains('│'))
            .Select(l => l[(l.IndexOf('│') + 1)..].Trim()));
        Assert.Equal(longDesc, renderedDesc1);
        Assert.Contains("Selected: 0", screenOnFirstOption);

        // Moving to option 2 (no description) clears all detail lines and shows updated selection count.
        Assert.Contains("Selected: 1", screenOnSecondOption);
        Assert.DoesNotContain('│', screenOnSecondOption);

        // Final screen erases the entire multi-line region cleanly.
        rig.Flush();
        var after = rig.AllRowsText();
        Assert.Contains("Select checks", after);
        Assert.DoesNotContain("Selected: 1", after);
        Assert.DoesNotContain("Enter confirm", after);
    }

    // ── text (single-line, multiline, paste, Ctrl+E) ────────────────────────

    [Fact]
    public async Task Text_MultilineShiftEnterAndPasteAndExternalEditorWork()
    {
        var rig = new Rig();
        var (req, _) = QuestionRequestValidator.TryValidate(
            "text", "Describe the rollout plan", multiline: true);

        var editorCalled = false;
        string? editorInput = null;
        Task<ExternalEditorLauncher.EditResult> FakeEditor(string initial, CancellationToken _)
        {
            editorCalled = true;
            editorInput = initial;
            // While editor runs, TreatControlCAsInput must have been restored to false!
            Assert.False(rig.CtrlCInput[^1]);
            return Task.FromResult(new ExternalEditorLauncher.EditResult(true, initial + "\nLine 3 from editor"));
        }

        var script = new Script([
            ..Type("Line 1"),
            ShiftEnter,
            ReplKeyEvent.FromPaste("Line 2 pasted"),
            CtrlE,
            Enter,
        ]);

        var result = await rig.Prompter(script, openEditor: FakeEditor)
            .AskAsync(req!, TestContext.Current.CancellationToken);

        Assert.True(editorCalled);
        Assert.Equal("Line 1\nLine 2 pasted", editorInput);
        Assert.Equal(UserQuestionStatus.Answered, result.Status);
        Assert.Equal("Line 1\nLine 2 pasted\nLine 3 from editor", result.TextValue);
        Assert.False(rig.CtrlCInput[^1]); // always restored false on exit
    }

    [Fact]
    public async Task Text_Multiline_CtrlJ_AndCtrlEnter_InsertNewlineAcrossAllTerminalEncodings()
    {
        var rig = new Rig();
        var (req, _) = QuestionRequestValidator.TryValidate("text", "Enter lines", multiline: true);

        var ctrlJWin32 = K(ConsoleKey.J, '\n', ctrl: true);
        var ctrlJConPty = K(ConsoleKey.Enter, '\n', ctrl: true);
        var ctrlJRawLf = K(ConsoleKey.Enter, '\n', ctrl: false);

        var script = new Script([
            ..Type("a"),
            ctrlJWin32,
            ..Type("b"),
            ctrlJConPty,
            ..Type("c"),
            ctrlJRawLf,
            ..Type("d"),
            Enter,
        ]);

        var result = await rig.Prompter(script).AskAsync(req!, TestContext.Current.CancellationToken);

        Assert.Equal(UserQuestionStatus.Answered, result.Status);
        Assert.Equal("a\nb\nc\nd", result.TextValue);
    }

    [Fact]
    public async Task RichRegion_KeepsHardwareCursorHidden_AndShowsItOnlyForExternalEditor()
    {
        const string ShowCursor = "\x1b[?25h";
        const string HideCursor = "\x1b[?25l";

        var console = new TestConsole();
        console.Profile.Width = 80;
        console.Profile.Height = 24;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Capabilities.ColorSystem = ColorSystem.TrueColor;
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            StatusInteractiveOverride = true,
            EnableCursorVisibility = true,
            CursorVisibilityOverride = true,
        };

        var acquired = ui.BeginCursorHiddenTurn();
        try
        {
            var beforePrompt = console.Output.Length;
            var showedBeforeEditor = false;
            var showedDuringEditor = false;

            Task<ExternalEditorLauncher.EditResult> FakeEditor(string initial, CancellationToken _)
            {
                var segment = console.Output[beforePrompt..];
                showedDuringEditor = segment.LastIndexOf(ShowCursor, StringComparison.Ordinal) >
                                     segment.LastIndexOf(HideCursor, StringComparison.Ordinal);
                return Task.FromResult(new ExternalEditorLauncher.EditResult(true, initial + " edited"));
            }

            var keys = new Script([..Type("hi"), CtrlE, Enter])
            {
                OnRead = readCount =>
                {
                    if (readCount == 1)
                        showedBeforeEditor = console.Output[beforePrompt..].Contains(ShowCursor, StringComparison.Ordinal);
                },
            };

            var (req, _) = QuestionRequestValidator.TryValidate("text", "Feedback?");
            var prompter = new TerminalQuestionPrompter(ui, keys, openEditor: FakeEditor, isTerminal: () => true);
            var result = await prompter.AskAsync(req!, TestContext.Current.CancellationToken);

            Assert.Equal("hi edited", result.TextValue);
            Assert.False(showedBeforeEditor); // no blinking hardware cursor alongside inline caret
            Assert.True(showedDuringEditor);  // hardware cursor restored while external editor owns terminal
            var afterSegment = console.Output[beforePrompt..];
            Assert.True(afterSegment.LastIndexOf(HideCursor, StringComparison.Ordinal) >
                        afterSegment.LastIndexOf(ShowCursor, StringComparison.Ordinal));
        }
        finally
        {
            ui.EndCursorHiddenTurn(acquired);
        }
    }

    // ── Ctrl+C cancellation & throwing key source cleanup ───────────────────

    [Fact]
    public async Task CtrlC_CancelsWholeTurn_ErasesRegion_AndRestoresTerminalState()
    {
        var rig = new Rig();
        var (req, _) = QuestionRequestValidator.TryValidate("confirm", "Delete cache?");
        var script = new Script([CtrlC]);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            rig.Prompter(script).AskAsync(req!, TestContext.Current.CancellationToken));

        Assert.Equal([true, false], rig.CtrlCInput);
        rig.Flush();
        Assert.DoesNotContain("[ Yes ]", rig.AllRowsText());
    }

    [Fact]
    public async Task ThrowingKeySource_StillErasesRegion_AndRestoresCtrlCAndPaste()
    {
        var rig = new Rig();
        var (req, _) = QuestionRequestValidator.TryValidate("text", "Name?");
        var script = new Script([])
        {
            OnRead = _ => throw new InvalidOperationException("simulated key failure"),
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rig.Prompter(script).AskAsync(req!, TestContext.Current.CancellationToken));

        Assert.Equal([true, false], rig.CtrlCInput);
        var lastEnable = rig.Console.Output.LastIndexOf("\u001b[?2004h", StringComparison.Ordinal);
        var lastDisable = rig.Console.Output.LastIndexOf("\u001b[?2004l", StringComparison.Ordinal);
        Assert.True(lastEnable >= 0 && lastDisable > lastEnable);
        rig.Flush();
        Assert.DoesNotContain("Enter submit", rig.AllRowsText());
    }

    // ── plain / no-ANSI / narrow interactive TTY fallback ───────────────────

    [Fact]
    public async Task PlainFallback_WorksForAllFourTypesWithoutAnsi()
    {
        var rig = new Rig(width: 60, height: 24, ansi: false, interactive: true);
        var dummyKeys = new Script([]);

        // Confirm via single-key fallback
        var (confirmReq, _) = QuestionRequestValidator.TryValidate("confirm", "Continue?");
        var confirmPrompter = rig.Prompter(dummyKeys, readFallbackKey: _ => ValueTask.FromResult<char?>('y'));
        Assert.True(confirmPrompter.IsAvailable);
        Assert.False(confirmPrompter.CanUseRichRegion);
        var cRes = await confirmPrompter.AskAsync(confirmReq!, TestContext.Current.CancellationToken);
        Assert.True(cRes.ConfirmValue);

        // Single-select via ReadLine fallback (invalid entry then '2')
        var lines1 = new Queue<string?>(["99", "2"]);
        var (singleReq, _) = QuestionRequestValidator.TryValidate(
            "single_select", "Pick", options: [new("Alpha", Id: "a"), new("Beta", Id: "b")], allowOther: false);
        var sRes = await rig.Prompter(dummyKeys, readFallbackLine: () => lines1.Dequeue())
            .AskAsync(singleReq!, TestContext.Current.CancellationToken);
        Assert.Equal("b", sRes.SelectedValue);

        // Multi-select via comma-separated ReadLine fallback (also displays option descriptions)
        var lines2 = new Queue<string?>(["1, 2"]);
        var (multiReq, _) = QuestionRequestValidator.TryValidate(
            "multi_select", "Pick many",
            options: [new("Alpha", Id: "a", Description: "First detailed choice"), new("Beta", Id: "b")],
            allowOther: false);
        var mRes = await rig.Prompter(dummyKeys, readFallbackLine: () => lines2.Dequeue())
            .AskAsync(multiReq!, TestContext.Current.CancellationToken);
        Assert.Equal(["a", "b"], mRes.SelectedValues);
        Assert.Contains("First detailed choice", rig.Console.Output);

        // Text via ReadLine fallback
        var lines3 = new Queue<string?>(["hello from plain tty"]);
        var (textReq, _) = QuestionRequestValidator.TryValidate("text", "Say hi");
        var tRes = await rig.Prompter(dummyKeys, readFallbackLine: () => lines3.Dequeue())
            .AskAsync(textReq!, TestContext.Current.CancellationToken);
        Assert.Equal("hello from plain tty", tRes.TextValue);
    }

    [Fact]
    public async Task AskAsync_PausesTurnStatusIndicatorDuringPrompt_AndResumesAfterward()
    {
        var console = new TestConsole();
        console.Profile.Width = 80;
        console.Profile.Height = 24;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Capabilities.ColorSystem = ColorSystem.TrueColor;

        var clock = DateTimeOffset.UtcNow;
        var heartbeat = new Component.ManualStatusHeartbeatFactory();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            HeartbeatFactory = heartbeat,
            StatusClock = () => clock,
            StatusInteractiveOverride = true,
            EnableCursorVisibility = false,
        };

        var ct = TestContext.Current.CancellationToken;
        var prompterGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (req, _) = QuestionRequestValidator.TryValidate("confirm", "Continue?");

        var outputBeforeTicks = 0;
        var outputAfterTicksWhileOpen = 0;
        var keys = new Script([Char('y')])
        {
            OnRead = _ =>
            {
                outputBeforeTicks = console.Output.Length;
                clock = clock.AddSeconds(5);
                heartbeat.Heartbeat.TickAsync().GetAwaiter().GetResult();
                heartbeat.Heartbeat.TickAsync().GetAwaiter().GetResult();
                outputAfterTicksWhileOpen = console.Output.Length;
            },
        };
        var prompter = new TerminalQuestionPrompter(ui, keys, isTerminal: () => true);

        async IAsyncEnumerable<StreamingUpdate> Stream()
        {
            yield return StreamingUpdate.ToolStarted(new ToolCallUpdate
            {
                Name = UserQuestionTools.AskUserToolName,
                CallId = "q1",
                Arguments = new Dictionary<string, object?> { ["question"] = "Continue?" },
            });
            await prompterGate.Task.WaitAsync(ct);
            yield return StreamingUpdate.ToolFinished(new ToolCallUpdate
            {
                Name = UserQuestionTools.AskUserToolName,
                CallId = "q1",
                Arguments = new Dictionary<string, object?> { ["question"] = "Continue?" },
                Result = "{\"status\":\"answered\"}",
                Elapsed = TimeSpan.FromSeconds(1),
            });
            yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = "done" });
        }

        var renderTask = ui.RenderStreamAsync(Stream(), ct);

        // Prompt pauses heartbeat while open.
        var res = await prompter.AskAsync(req!, ct);
        Assert.True(res.ConfirmValue);
        Assert.Equal(outputBeforeTicks, outputAfterTicksWhileOpen);

        // Once AskAsync returns, heartbeat pause is released and ticking paints again.
        var afterPrompt = console.Output.Length;
        clock = clock.AddSeconds(5);
        await heartbeat.Heartbeat.TickAsync();
        Assert.True(console.Output.Length > afterPrompt);

        prompterGate.SetResult();
        await renderTask;
    }

    [Fact]
    public void IsAvailable_FalseWhenRedirectedOrRaw()
    {
        var rig = new Rig();
        var dummyKeys = new Script([]);
        Assert.True(rig.Prompter(dummyKeys, isTerminal: true).IsAvailable);
        Assert.False(rig.Prompter(dummyKeys, isTerminal: false).IsAvailable);

        var rawConsole = new TestConsole();
        rawConsole.Profile.Capabilities.Interactive = true;
        rawConsole.Profile.Capabilities.Ansi = true;
        var rawUi = new ConsoleUi { RenderConsole = rawConsole, MarkdownMode = MarkdownMode.Raw };
        var rawPrompter = new TerminalQuestionPrompter(rawUi, dummyKeys, isTerminal: () => true);
        Assert.False(rawPrompter.IsAvailable);
    }
}
