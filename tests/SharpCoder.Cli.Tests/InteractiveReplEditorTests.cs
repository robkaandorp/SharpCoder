using System.Diagnostics;
using System.Text;
using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Comprehensive regressions for the interactive REPL line editor: <see cref="ReplInputBuffer"/>,
/// <see cref="ReplHistory"/>, <see cref="ExternalEditorLauncher"/>, <see cref="ConsoleReplKeySource"/>
/// (bracketed paste, burst paste, modified CSI keys), <see cref="InteractiveReplReader"/> with
/// <see cref="InlineStatusBarPromptTests.MiniVtScreen"/>, CLI/YAML <c>--editor</c> configuration,
/// and real Linux PTY end-to-end tests for multiline paste and <c>Ctrl+E</c>.
/// </summary>
public class InteractiveReplEditorTests
{
    // ── ReplInputBuffer ──────────────────────────────────────────────────

    [Fact]
    public void ReplInputBuffer_ShortSingleLinePaste_InsertsInline()
    {
        var buf = new ReplInputBuffer();
        buf.InsertText("open ");
        buf.InsertPaste("src/Program.cs");

        Assert.Equal("open src/Program.cs", buf.Expand());
        var display = buf.BuildDisplay();
        Assert.Equal("open src/Program.cs", display.Text);
        Assert.Empty(display.PlaceholderSpans);
    }

    [Fact]
    public void ReplInputBuffer_MultilinePaste_CollapsesToAtomicPlaceholderAndExpandsFullText()
    {
        var buf = new ReplInputBuffer();
        buf.InsertText("Explain: ");
        buf.InsertPaste("line 1\r\nline 2\r\nline 3");
        buf.InsertText(" please");

        var display = buf.BuildDisplay();
        Assert.Equal("Explain: [Pasted text #1 +2 lines] please", display.Text);
        Assert.Single(display.PlaceholderSpans);
        Assert.Equal("Explain: line 1\nline 2\nline 3 please", buf.Expand());

        // Second paste increments the placeholder counter independently.
        buf.InsertText(" vs ");
        buf.InsertPaste("a\nb");
        Assert.Equal(
            "Explain: [Pasted text #1 +2 lines] please vs [Pasted text #2 +1 line]",
            buf.BuildDisplay().Text);
        Assert.Equal(2, buf.BuildDisplay().PlaceholderSpans.Count);
        Assert.Equal("Explain: line 1\nline 2\nline 3 please vs a\nb", buf.Expand());
    }

    [Fact]
    public void ReplInputBuffer_LongSingleLinePaste_CollapsesWithCharCount()
    {
        var buf = new ReplInputBuffer();
        var longText = new string('x', ReplInputBuffer.InlineLengthThreshold + 45);
        buf.InsertPaste(longText);

        var display = buf.BuildDisplay();
        Assert.Equal($"[Pasted text #1 ({longText.Length} chars)]", display.Text);
        Assert.Single(display.PlaceholderSpans);
        Assert.Equal(longText, buf.Expand());
    }

    [Fact]
    public void ReplInputBuffer_PlaceholderAtom_NavigationAndSingleKeyBackspace()
    {
        var buf = new ReplInputBuffer();
        buf.InsertText("a ");
        buf.InsertPaste("one\ntwo");
        buf.InsertText(" b");

        // Move left across 'b', ' ', and the entire paste atom in 3 steps.
        Assert.True(buf.MoveLeft());
        Assert.True(buf.MoveLeft());
        Assert.True(buf.MoveLeft());
        Assert.Equal(2, buf.CursorIndex);

        // Delete removes the entire paste atom in one keystroke.
        Assert.True(buf.Delete());
        Assert.Equal("a  b", buf.Expand());
        Assert.Empty(buf.BuildDisplay().PlaceholderSpans);

        // Backspace over a paste atom removes it atomically too.
        buf.MoveEnd();
        buf.InsertPaste("x\ny");
        Assert.True(buf.Backspace());
        Assert.Equal("a  b", buf.Expand());
    }

    [Fact]
    public void ReplInputBuffer_WordNavigationAndWordDeletion()
    {
        var buf = new ReplInputBuffer();
        buf.InsertText("alpha beta_two   gamma");

        Assert.True(buf.MoveWordLeft());
        Assert.Equal(17, buf.CursorIndex); // start of "gamma"
        Assert.True(buf.MoveWordLeft());
        Assert.Equal(6, buf.CursorIndex); // start of "beta_two"
        Assert.True(buf.MoveWordRight());
        Assert.Equal(14, buf.CursorIndex); // end of "beta_two"

        // Ctrl+Backspace deletes "beta_two".
        Assert.True(buf.DeleteWordBackward());
        Assert.Equal("alpha    gamma", buf.Expand());

        // Ctrl+Delete deletes whitespace + "gamma".
        Assert.True(buf.DeleteWordForward());
        Assert.Equal("alpha ", buf.Expand());
    }

    [Fact]
    public void ReplInputBuffer_LineDeletionAndMultilineUpDownNavigation()
    {
        var buf = new ReplInputBuffer();
        buf.InsertText("first line");
        buf.InsertNewline();
        buf.InsertText("second");
        buf.InsertNewline();
        buf.InsertText("third line");

        Assert.True(buf.MoveHome());
        Assert.Equal(18, buf.CursorIndex); // start of "third line"
        Assert.True(buf.MoveEnd());
        Assert.Equal(28, buf.CursorIndex);

        // Up from col 10 on line 3 clamps to end of shorter line 2 ("second").
        Assert.True(buf.MoveUp());
        Assert.Equal(17, buf.CursorIndex);
        Assert.True(buf.MoveUp());
        Assert.Equal(6, buf.CursorIndex); // col 6 on "first line"
        Assert.False(buf.MoveUp()); // already on first line -> caller falls back to history

        Assert.True(buf.MoveDown());
        Assert.Equal(17, buf.CursorIndex);
        Assert.True(buf.MoveDown());
        Assert.Equal(24, buf.CursorIndex);
        Assert.False(buf.MoveDown());

        // Ctrl+K / Ctrl+U operate within the current logical line.
        Assert.True(buf.DeleteToLineEnd());
        Assert.Equal("first line\nsecond\nthird ", buf.Expand());
        Assert.True(buf.DeleteToLineStart());
        Assert.Equal("first line\nsecond\n", buf.Expand());
    }

    [Fact]
    public void ReplInputBuffer_SetFromEditor_CollapsesMultilineAndKeepsShortSingleLineInline()
    {
        var buf = new ReplInputBuffer();
        buf.SetFromEditor("quick prompt");
        Assert.Equal("quick prompt", buf.BuildDisplay().Text);
        Assert.Empty(buf.BuildDisplay().PlaceholderSpans);

        buf.SetFromEditor("line 1\r\nline 2\r\nline 3");
        Assert.Equal("[Edited text +2 lines]", buf.BuildDisplay().Text);
        Assert.Single(buf.BuildDisplay().PlaceholderSpans);
        Assert.Equal("line 1\nline 2\nline 3", buf.Expand());
    }

    [Fact]
    public void ReplInputBuffer_TryContinueBackslashNewline_ReplacesTrailingBackslashWithNewline()
    {
        var buf = new ReplInputBuffer();
        buf.InsertText(@"hello\");
        Assert.True(buf.TryContinueBackslashNewline());
        Assert.Equal("hello\n", buf.Expand());
        Assert.False(buf.TryContinueBackslashNewline());
    }

    // ── ReplHistory ──────────────────────────────────────────────────────

    [Fact]
    public void ReplHistory_NavigatesPreservingUnsentDraftAndDeduplicatesConsecutiveEntries()
    {
        var history = new ReplHistory(maxEntries: 3);
        history.Record("one");
        history.Record("one"); // consecutive duplicate ignored
        history.Record("two");
        history.Record("three");
        history.Record("four"); // evicts "one"

        Assert.Equal(3, history.Count);
        Assert.True(history.TryMovePrevious("my draft", out var v1));
        Assert.Equal("four", v1);
        Assert.True(history.TryMovePrevious("ignored", out var v2));
        Assert.Equal("three", v2);
        Assert.True(history.TryMovePrevious("ignored", out var v3));
        Assert.Equal("two", v3);
        Assert.False(history.TryMovePrevious("ignored", out _));

        Assert.True(history.TryMoveNext(out var n1));
        Assert.Equal("three", n1);
        Assert.True(history.TryMoveNext(out var n2));
        Assert.Equal("four", n2);
        Assert.True(history.TryMoveNext(out var restored));
        Assert.Equal("my draft", restored);
        Assert.False(history.TryMoveNext(out _));
    }

    // ── ExternalEditorLauncher ───────────────────────────────────────────

    [Fact]
    public void ExternalEditorLauncher_ResolvePrecedenceAndDefaults()
    {
        static Func<string, string?> Env(Dictionary<string, string?> values) =>
            k => values.TryGetValue(k, out var v) ? v : null;

        Assert.Equal("code --wait", ExternalEditorLauncher.ResolveEditorCommand(
            "code --wait",
            Env(new() { ["SHARPCODER_EDITOR"] = "nvim", ["VISUAL"] = "hx", ["EDITOR"] = "vi" }),
            isWindows: true));

        Assert.Equal("nvim", ExternalEditorLauncher.ResolveEditorCommand(
            null,
            Env(new() { ["SHARPCODER_EDITOR"] = "nvim", ["VISUAL"] = "hx", ["EDITOR"] = "vi" }),
            isWindows: false));

        Assert.Equal("hx", ExternalEditorLauncher.ResolveEditorCommand(
            null,
            Env(new() { ["VISUAL"] = "hx", ["EDITOR"] = "vi" }),
            isWindows: false));

        Assert.Equal("vi", ExternalEditorLauncher.ResolveEditorCommand(
            null,
            Env(new() { ["EDITOR"] = "vi" }),
            isWindows: false));

        Assert.Equal("notepad.exe", ExternalEditorLauncher.ResolveEditorCommand(
            null, Env(new()), isWindows: true));

        Assert.Equal("nano", ExternalEditorLauncher.ResolveEditorCommand(
            null,
            Env(new() { ["PATH"] = "/usr/bin:/bin" }),
            isWindows: false,
            fileExists: p => p.Replace('\\', '/') == "/usr/bin/nano"));

        Assert.Equal("vi", ExternalEditorLauncher.ResolveEditorCommand(
            null,
            Env(new() { ["PATH"] = "/usr/bin" }),
            isWindows: false,
            fileExists: _ => false));
    }

    [Fact]
    public void ExternalEditorLauncher_SplitCommandLineAndWindowsCmdShimResolution()
    {
        var (exe, args) = ExternalEditorLauncher.SplitCommandLine(
            "\"C:\\Program Files\\Notepad++\\notepad++.exe\" -multiInst -nosession");
        Assert.Equal(@"C:\Program Files\Notepad++\notepad++.exe", exe);
        Assert.Equal(["-multiInst", "-nosession"], args);

        var (nvim, nvimArgs) = ExternalEditorLauncher.SplitCommandLine("nvim -c \"set wrap\"");
        Assert.Equal("nvim", nvim);
        Assert.Equal(["-c", "set wrap"], nvimArgs);

        // Windows .cmd shim (e.g. VS Code's code.cmd) routes through cmd.exe /d /s /c.
        var codeCmd = Path.Combine(@"C:\Users\dev\VSCode\bin", "code.cmd");
        var psi = ExternalEditorLauncher.BuildProcessStartInfo(
            "code --wait",
            @"C:\Temp\prompt.md",
            isWindows: true,
            pathEnv: @"C:\Users\dev\VSCode\bin",
            pathExtEnv: ".EXE;.CMD;.BAT",
            fileExists: p => string.Equals(p, codeCmd, StringComparison.OrdinalIgnoreCase));
        Assert.Contains("cmd", psi.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/d /s /c", psi.Arguments, StringComparison.Ordinal);
        Assert.Contains("code.cmd", psi.Arguments, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--wait", psi.Arguments, StringComparison.Ordinal);
        Assert.Contains("prompt.md", psi.Arguments, StringComparison.Ordinal);

        // Trailing single POSIX newline from editors is stripped cleanly.
        Assert.Equal("hello\nworld", ExternalEditorLauncher.NormalizeEditedContent("hello\r\nworld\r\n"));
        Assert.Equal("single", ExternalEditorLauncher.NormalizeEditedContent("single\n"));
    }

    [Fact]
    public async Task ExternalEditorLauncher_RoundTripsTempFileOnUnix()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var scriptPath = Path.Combine(Path.GetTempPath(), $"sharpcoder-editor-test-{Guid.NewGuid():N}.sh");
        await File.WriteAllTextAsync(
            scriptPath,
            "#!/bin/sh\nprintf 'edited: ' > \"$1.tmp\"\ncat \"$1\" >> \"$1.tmp\"\nprintf '\\nsecond line\\n' >> \"$1.tmp\"\nmv \"$1.tmp\" \"$1\"\n",
            TestContext.Current.CancellationToken);
        File.SetUnixFileMode(scriptPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var result = await ExternalEditorLauncher.EditAsync(
                "initial draft",
                configuredEditor: scriptPath,
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(result.Succeeded, result.ErrorMessage);
            Assert.Equal("edited: initial draft\nsecond line", result.Content);
        }
        finally
        {
            if (File.Exists(scriptPath))
                File.Delete(scriptPath);
        }
    }

    // ── ConsoleReplKeySource (bracketed paste, burst paste, CSI keys) ────

    [Fact]
    public void ConsoleReplKeySource_DecodesBracketedPaste_WindowsEscapeAndUnixAltBracket()
    {
        // Pattern A: Windows ConPTY / Escape + [200~ ... Escape + [201~ with \r\n line endings
        var winKeys = new List<ConsoleKeyInfo>();
        winKeys.Add(Key(ConsoleKey.Escape, '\x1b'));
        winKeys.AddRange(TextKeys("[200~line 1\r\nline 2"));
        winKeys.Add(Key(ConsoleKey.Escape, '\x1b'));
        winKeys.AddRange(TextKeys("[201~"));

        var winSource = new ConsoleReplKeySource(
            new ScriptedRawKeyReader(winKeys),
            escapeTimeout: TimeSpan.Zero,
            pasteChunkTimeout: TimeSpan.FromMilliseconds(50),
            burstCoalesceTimeout: TimeSpan.Zero);

        var winEvt = winSource.ReadNext();
        Assert.Equal(ReplKeyEventKind.Paste, winEvt.Kind);
        // \r\n must normalize to a single \n (never double-spaced).
        Assert.Equal("line 1\nline 2", winEvt.PasteText);

        // Pattern B: Unix .NET StdInReader fallback (Alt+'[' + 200~ ... Alt+'[' + 201~)
        var unixKeys = new List<ConsoleKeyInfo>();
        unixKeys.Add(new ConsoleKeyInfo('[', ConsoleKey.Oem4, shift: false, alt: true, control: false));
        unixKeys.AddRange(TextKeys("200~alpha\nbeta\ngamma"));
        unixKeys.Add(new ConsoleKeyInfo('[', ConsoleKey.Oem4, shift: false, alt: true, control: false));
        unixKeys.AddRange(TextKeys("201~"));

        var unixSource = new ConsoleReplKeySource(
            new ScriptedRawKeyReader(unixKeys),
            escapeTimeout: TimeSpan.Zero,
            pasteChunkTimeout: TimeSpan.FromMilliseconds(50),
            burstCoalesceTimeout: TimeSpan.Zero);

        var unixEvt = unixSource.ReadNext();
        Assert.Equal(ReplKeyEventKind.Paste, unixEvt.Kind);
        Assert.Equal("alpha\nbeta\ngamma", unixEvt.PasteText);
    }

    [Fact]
    public void ConsoleReplKeySource_BurstPaste_DetectsMultilineWithoutSwallowingSingleLineEnterCommand()
    {
        // Genuine multiline paste without bracketed paste markers -> single Paste event.
        var multilineSource = new ConsoleReplKeySource(
            new ScriptedRawKeyReader(TextKeys("first\nsecond\nthird")),
            escapeTimeout: TimeSpan.Zero,
            burstCoalesceTimeout: TimeSpan.Zero);
        var paste = multilineSource.ReadNext();
        Assert.Equal(ReplKeyEventKind.Paste, paste.Kind);
        Assert.Equal("first\nsecond\nthird", paste.PasteText);

        // Scripted single-line command with trailing Enter ("/statusbar on\n") -> individual keys + Enter.
        var cmdSource = new ConsoleReplKeySource(
            new ScriptedRawKeyReader(TextKeys("/statusbar on\n")),
            escapeTimeout: TimeSpan.Zero,
            burstCoalesceTimeout: TimeSpan.Zero);
        var collected = new List<ReplKeyEvent>();
        while (true)
        {
            var e = cmdSource.ReadNext();
            if (e.Kind == ReplKeyEventKind.Eof)
                break;
            collected.Add(e);
        }

        Assert.All(collected, e => Assert.Equal(ReplKeyEventKind.Key, e.Kind));
        Assert.Equal(ConsoleKey.Enter, collected[^1].Key.Key);
    }

    [Fact]
    public void ConsoleReplKeySource_DecodesModifiedCsiKeys()
    {
        var keys = new List<ConsoleKeyInfo>();
        // Shift+Enter via CSI-u
        keys.Add(Key(ConsoleKey.Escape, '\x1b'));
        keys.AddRange(TextKeys("[13;2u"));
        // Ctrl+Backspace via CSI-u
        keys.Add(new ConsoleKeyInfo('[', ConsoleKey.Oem4, shift: false, alt: true, control: false));
        keys.AddRange(TextKeys("127;5u"));
        // Ctrl+Left via xterm CSI
        keys.Add(Key(ConsoleKey.Escape, '\x1b'));
        keys.AddRange(TextKeys("[1;5D"));

        var source = new ConsoleReplKeySource(
            new ScriptedRawKeyReader(keys),
            escapeTimeout: TimeSpan.Zero,
            burstCoalesceTimeout: TimeSpan.Zero);

        var shiftEnter = source.ReadNext();
        Assert.Equal(ConsoleKey.Enter, shiftEnter.Key.Key);
        Assert.True(shiftEnter.Key.Modifiers.HasFlag(ConsoleModifiers.Shift));

        var ctrlBs = source.ReadNext();
        Assert.Equal(ConsoleKey.Backspace, ctrlBs.Key.Key);
        Assert.True(ctrlBs.Key.Modifiers.HasFlag(ConsoleModifiers.Control));

        var ctrlLeft = source.ReadNext();
        Assert.Equal(ConsoleKey.LeftArrow, ctrlLeft.Key.Key);
        Assert.True(ctrlLeft.Key.Modifiers.HasFlag(ConsoleModifiers.Control));
    }

    // ── InteractiveReplReader + MiniVtScreen ─────────────────────────────

    [Fact]
    public async Task InteractiveReplReader_MultilinePasteAndWordEditing_RendersCompactPillAndSubmitsExpanded()
    {
        var console = InteractiveConsole(width: 80, height: 24);
        var ui = Ui(console);
        var vt = new InlineStatusBarPromptTests.MiniVtScreen(cols: 80, rows: 24);
        var consumed = 0;
        void Flush()
        {
            vt.Feed(console.Output[consumed..]);
            consumed = console.Output.Length;
        }

        var events = new List<ReplKeyEvent>();
        events.AddRange(TextEvents("Fix wrong "));
        events.Add(ReplKeyEvent.FromKey(new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, control: true)));
        events.AddRange(TextEvents("this: "));
        events.Add(ReplKeyEvent.FromPaste("err 1\nerr 2\nerr 3"));
        events.Add(ReplKeyEvent.FromKey(Key(ConsoleKey.Enter, '\r')));

        var reader = new InteractiveReplReader(
            ui,
            new ScriptedReplKeySource(events),
            new ReplHistory(),
            (_, _) => Task.FromResult(new ExternalEditorLauncher.EditResult(true, string.Empty)));

        ui.WriteReplPrompt();
        Flush();
        var result = await reader.ReadAsync(cancellationToken: TestContext.Current.CancellationToken);
        ui.EndReplInput(result.Line is not null, result.DisplayText, result.EndedWithNewline, result.RenderedRows);
        Flush();

        Assert.Equal("Fix this: err 1\nerr 2\nerr 3", result.Line);
        Assert.Equal("Fix this: [Pasted text #1 +2 lines]", result.DisplayText);
        Assert.True(result.EndedWithNewline);
        Assert.Equal(1, result.RenderedRows);

        // Idle status bar on row 0 must have been blanked cleanly; row 1 retains the compact prompt.
        Assert.Equal(string.Empty, vt.RowText(0).TrimEnd());
        Assert.Equal("❯ Fix this: [Pasted text #1 +2 lines]", vt.RowText(1).TrimEnd());
        Assert.Contains("\x1b[96m[Pasted text #1 +2 lines]", console.Output, StringComparison.Ordinal);
        // Bracketed paste must be enabled at start and disabled at exit.
        Assert.Contains("\u001b[?2004h", console.Output, StringComparison.Ordinal);
        Assert.Contains("\u001b[?2004l", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InteractiveReplReader_CtrlE_ExpandsToEditorAndLoadsResultForReviewBeforeSubmit()
    {
        var console = InteractiveConsole(width: 80, height: 24);
        var ui = Ui(console);
        var vt = new InlineStatusBarPromptTests.MiniVtScreen(cols: 80, rows: 24);
        var consumed = 0;
        void Flush()
        {
            vt.Feed(console.Output[consumed..]);
            consumed = console.Output.Length;
        }

        string? receivedByEditor = null;
        var events = new List<ReplKeyEvent>();
        events.AddRange(TextEvents("seed "));
        events.Add(ReplKeyEvent.FromPaste("a\nb"));
        events.Add(ReplKeyEvent.FromKey(new ConsoleKeyInfo('\x05', ConsoleKey.E, false, false, control: true)));
        // User reviews the loaded "[Edited text +2 lines]" pill, adds a suffix, then hits Enter.
        events.AddRange(TextEvents(" -- thanks"));
        events.Add(ReplKeyEvent.FromKey(Key(ConsoleKey.Enter, '\r')));

        var reader = new InteractiveReplReader(
            ui,
            new ScriptedReplKeySource(events),
            new ReplHistory(),
            (initial, _) =>
            {
                receivedByEditor = initial;
                return Task.FromResult(new ExternalEditorLauncher.EditResult(true, "rewritten 1\nrewritten 2\nrewritten 3"));
            });

        ui.WriteReplPrompt();
        Flush();
        var result = await reader.ReadAsync(cancellationToken: TestContext.Current.CancellationToken);
        ui.EndReplInput(result.Line is not null, result.DisplayText, result.EndedWithNewline, result.RenderedRows);
        Flush();

        // Editor received the fully expanded text (not the compact placeholder label).
        Assert.Equal("seed a\nb", receivedByEditor);
        // Submitting after review sends the editor text plus what the user appended.
        Assert.Equal("rewritten 1\nrewritten 2\nrewritten 3 -- thanks", result.Line);
        Assert.Equal("[Edited text +2 lines] -- thanks", result.DisplayText);
        Assert.Equal("❯ [Edited text +2 lines] -- thanks", vt.RowText(1).TrimEnd());
        Assert.Equal(string.Empty, vt.RowText(0).TrimEnd());
    }

    [Fact]
    public async Task InteractiveReplReader_ShiftEnterMultiline_BlanksAbovePromptStatusBarAtExactRowCount()
    {
        var console = InteractiveConsole(width: 80, height: 24);
        var ui = Ui(console);
        var vt = new InlineStatusBarPromptTests.MiniVtScreen(cols: 80, rows: 24);
        var consumed = 0;
        void Flush()
        {
            vt.Feed(console.Output[consumed..]);
            consumed = console.Output.Length;
        }

        var events = new List<ReplKeyEvent>();
        events.AddRange(TextEvents("row one"));
        events.Add(ReplKeyEvent.FromKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, shift: true, alt: false, control: false)));
        events.AddRange(TextEvents("row two"));
        events.Add(ReplKeyEvent.FromKey(Key(ConsoleKey.Enter, '\r')));

        var reader = new InteractiveReplReader(
            ui,
            new ScriptedReplKeySource(events),
            new ReplHistory(),
            (_, _) => Task.FromResult(new ExternalEditorLauncher.EditResult(true, string.Empty)));

        vt.Feed("earlier output\r\n");
        ui.WriteReplPrompt();
        Flush();
        var result = await reader.ReadAsync(cancellationToken: TestContext.Current.CancellationToken);
        ui.EndReplInput(result.Line is not null, result.DisplayText, result.EndedWithNewline, result.RenderedRows);
        Flush();

        Assert.Equal("row one\nrow two", result.Line);
        Assert.Equal(2, result.RenderedRows);
        Assert.Equal("earlier output", vt.RowText(0).TrimEnd());
        Assert.Equal(string.Empty, vt.RowText(1).TrimEnd()); // status bar cleanly erased
        Assert.Equal("❯ row one", vt.RowText(2).TrimEnd());
        Assert.Equal("  row two", vt.RowText(3).TrimEnd());
    }

    [Fact]
    public async Task InteractiveReplReader_CtrlJAndCtrlEnter_InsertNewlineAcrossTerminalEncodings()
    {
        var console = InteractiveConsole(width: 80, height: 24);
        var ui = Ui(console);

        var events = new List<ReplKeyEvent>();
        events.AddRange(TextEvents("one"));
        events.Add(ReplKeyEvent.FromKey(new ConsoleKeyInfo('\n', ConsoleKey.J, shift: false, alt: false, control: true)));
        events.AddRange(TextEvents("two"));
        events.Add(ReplKeyEvent.FromKey(new ConsoleKeyInfo('\n', ConsoleKey.Enter, shift: false, alt: false, control: true)));
        events.AddRange(TextEvents("three"));
        events.Add(ReplKeyEvent.FromKey(new ConsoleKeyInfo('\n', ConsoleKey.Enter, shift: false, alt: false, control: false)));
        events.AddRange(TextEvents("four"));
        events.Add(ReplKeyEvent.FromKey(Key(ConsoleKey.Enter, '\r')));

        var reader = new InteractiveReplReader(
            ui,
            new ScriptedReplKeySource(events),
            new ReplHistory(),
            (_, _) => Task.FromResult(new ExternalEditorLauncher.EditResult(true, string.Empty)));

        ui.WriteReplPrompt();
        var result = await reader.ReadAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("one\ntwo\nthree\nfour", result.Line);
        Assert.Equal(4, result.RenderedRows);
    }

    [Fact]
    public async Task InteractiveReplReader_CtrlCClearsDraftThenExitsWhenEmpty()
    {
        var console = InteractiveConsole(width: 80, height: 24);
        var ui = Ui(console);

        var events = new List<ReplKeyEvent>();
        events.AddRange(TextEvents("discard me"));
        events.Add(ReplKeyEvent.FromKey(new ConsoleKeyInfo('\x03', ConsoleKey.C, false, false, control: true)));
        // Second Ctrl+C on the now-empty prompt returns EOF (null).
        events.Add(ReplKeyEvent.FromKey(new ConsoleKeyInfo('\x03', ConsoleKey.C, false, false, control: true)));

        var reader = new InteractiveReplReader(
            ui,
            new ScriptedReplKeySource(events),
            new ReplHistory(),
            (_, _) => Task.FromResult(new ExternalEditorLauncher.EditResult(true, string.Empty)));

        ui.WriteReplPrompt();
        var result = await reader.ReadAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(result.Line);
        Assert.False(result.EndedWithNewline);
    }

    // ── CLI / Config --editor ────────────────────────────────────────────

    [Fact]
    public void EditorOption_ParsesFromCliAndYamlConfig()
    {
        var parsed = CliOptions.Parse(["--editor", "code --wait", "chat"], ollamaApiKey: null)!;
        Assert.Equal("code --wait", parsed.Editor);

        var file = ConfigFile.Deserialize("editor: nvim\n")!;
        Assert.Equal("nvim", file.Editor);
        Assert.Equal(["--editor", "nvim"], file.ToCliArgs());
        Assert.Contains("editor", file.GetSpecifiedKeys());
    }

    // ── Real Linux PTY End-to-End Test ───────────────────────────────────

    [Fact]
    public async Task LinuxPty_BracketedMultilinePasteAndCtrlE_WorkEndToEnd()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var cliDll = typeof(Program).Assembly.Location;
        Assert.True(File.Exists(cliDll), $"CLI assembly not found: {cliDll}");

        var tempHome = Path.Combine(Path.GetTempPath(), "sharpcoder-repl-pty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempHome);
        var editorScript = Path.Combine(tempHome, "fake-editor.sh");
        var capturedFile = Path.Combine(tempHome, "editor-received.txt");
        await File.WriteAllTextAsync(
            editorScript,
            $"#!/bin/sh\ncp \"$1\" '{capturedFile}'\nprintf '/statusbar off\\n' > \"$1\"\n",
            TestContext.Current.CancellationToken);
        File.SetUnixFileMode(editorScript,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        try
        {
            static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";
            var command =
                $"stty rows 24 cols 80 && exec dotnet {ShellQuote(cliDll)} " +
                $"--home {ShellQuote(tempHome)} --no-session-history --no-env-context chat";

            var psi = new ProcessStartInfo("script")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            var scrubbed = new HashSet<string>(
            [
                "CI", "GITHUB_ACTIONS", "TF_BUILD", "SYSTEM_TEAMFOUNDATIONCOLLECTIONURI",
                "APPVEYOR", "bamboo_buildNumber", "BITBUCKET_REPO_OWNER", "BITBUCKET_REPO_SLUG",
                "BITBUCKET_COMMIT", "BITRISE_IO", "BUILDKITE", "CIRCLECI", "CONTINUA_VERSION",
                "ContinuaCI.Version", "GITLAB_CI", "GO_PIPELINE_NAME", "JENKINS_URL",
                "BuildRunner", "TEAMCITY_VERSION", "TRAVIS", "NO_COLOR", "CLICOLOR", "LLM_MODEL",
            ], StringComparer.OrdinalIgnoreCase);
            foreach (var key in psi.Environment.Keys.Where(scrubbed.Contains).ToArray())
                psi.Environment.Remove(key);

            psi.Environment["TERM"] = "xterm-256color";
            psi.Environment["COLORTERM"] = "truecolor";
            psi.Environment["LLM_PROVIDER"] = "ollama-local";
            psi.Environment["OLLAMA_MODEL"] = "pty-editor-model";
            psi.Environment["SHARPCODER_EDITOR"] = editorScript;
            psi.ArgumentList.Add("-q");
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
            psi.ArgumentList.Add("/dev/null");

            using var proc = Process.Start(psi)!;
            try
            {
                var ct = TestContext.Current.CancellationToken;
                var stderrTask = proc.StandardError.ReadToEndAsync(ct);
                var outputLock = new object();
                var output = new StringBuilder();
                using var signal = new SemaphoreSlim(0);

                var stdoutTask = Task.Run(async () =>
                {
                    var buffer = new char[1024];
                    while (true)
                    {
                        var read = await proc.StandardOutput.ReadAsync(buffer.AsMemory(), ct);
                        if (read == 0)
                            break;
                        lock (outputLock)
                            output.Append(buffer, 0, read);
                        signal.Release();
                    }
                }, ct);

                async Task<string> WaitForAsync(Func<string, bool> predicate, string desc)
                {
                    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                    while (true)
                    {
                        string snap;
                        lock (outputLock)
                            snap = output.ToString();
                        if (predicate(snap))
                            return snap;
                        if (stdoutTask.IsCompleted)
                            Assert.Fail($"PTY stdout closed before {desc}. Captured:\n{snap}");
                        var rem = deadline - DateTime.UtcNow;
                        if (rem <= TimeSpan.Zero)
                            Assert.Fail($"Timed out waiting for {desc}. Captured:\n{snap}");
                        await signal.WaitAsync(rem, ct);
                    }
                }

                // 1. Wait for initial prompt and bracketed-paste activation.
                await WaitForAsync(s => s.Contains("\u001b[?2004h", StringComparison.Ordinal), "bracketed paste enable");

                // 2. Send a 3-line bracketed paste — must collapse into [Pasted text #1 +2 lines]
                //    and NOT submit prematurely!
                await proc.StandardInput.WriteAsync("\u001b[200~line alpha\nline beta\nline gamma\u001b[201~");
                await proc.StandardInput.FlushAsync(ct);

                var afterPaste = await WaitForAsync(
                    s => s.Contains("[Pasted text #1 +2 lines]", StringComparison.Ordinal),
                    "compact paste placeholder");
                Assert.DoesNotContain("unknown command", afterPaste, StringComparison.OrdinalIgnoreCase);

                // 3. Press Ctrl+E -> editor receives expanded 3-line paste and writes "/statusbar off".
                //    CLI must load "/statusbar off" back into the prompt for review (NOT auto-submit).
                await proc.StandardInput.WriteAsync("\x05");
                await proc.StandardInput.FlushAsync(ct);

                var afterEditor = await WaitForAsync(
                    s => s.IndexOf("/statusbar off", afterPaste.Length, StringComparison.Ordinal) >= 0,
                    "editor result loaded for review");
                Assert.DoesNotContain("status bar: off", afterEditor, StringComparison.Ordinal);

                // 4. Press Enter to confirm & submit "/statusbar off", then Ctrl+D on empty prompt to exit.
                await proc.StandardInput.WriteAsync("\r");
                await proc.StandardInput.FlushAsync(ct);

                await WaitForAsync(
                    s => s.Contains("status bar: off", StringComparison.Ordinal) &&
                         s.IndexOf("❯ ", s.IndexOf("status bar: off", StringComparison.Ordinal), StringComparison.Ordinal) >= 0,
                    "'status bar: off' confirmation and next prompt");

                await proc.StandardInput.WriteAsync("\x04");
                await proc.StandardInput.FlushAsync(ct);
                proc.StandardInput.Close();

                using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                exitCts.CancelAfter(TimeSpan.FromSeconds(15));
                await proc.WaitForExitAsync(exitCts.Token);
                await stdoutTask;
                var stderr = await stderrTask;
                string text;
                lock (outputLock)
                    text = output.ToString();

                Assert.True(proc.ExitCode == 0, $"PTY CLI failed ({proc.ExitCode}): {stderr}\n{text}");
                Assert.True(File.Exists(capturedFile), "Expected external editor script to receive temp file.");
                Assert.Equal(
                    "line alpha\nline beta\nline gamma",
                    await File.ReadAllTextAsync(capturedFile, ct));
            }
            finally
            {
                if (!proc.HasExited)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempHome))
                Directory.Delete(tempHome, recursive: true);
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static TestConsole InteractiveConsole(int width, int height)
    {
        var console = new TestConsole();
        console.Profile.Width = width;
        console.Profile.Height = height;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Capabilities.ColorSystem = ColorSystem.TrueColor;
        return console;
    }

    private static ConsoleUi Ui(TestConsole console)
    {
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            StatusBarEnabled = true,
            StatusInteractiveOverride = true,
            StatusBarSnapshotProvider = () => new StatusBarSnapshot(
                Model: "copilot/gpt-5",
                Reasoning: null,
                SessionName: "demo",
                ContextTokens: 12_000,
                MaxContextTokens: 100_000,
                CompactionThreshold: 0.8,
                Activity: "idle"),
        };
        return ui;
    }

    private static ConsoleKeyInfo Key(ConsoleKey key, char ch) =>
        new(ch, key, shift: false, alt: false, control: false);

    private static IEnumerable<ConsoleKeyInfo> TextKeys(string text)
    {
        foreach (var ch in text)
        {
            if (ch == '\r')
                yield return new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
            else if (ch == '\n')
                yield return new ConsoleKeyInfo('\n', ConsoleKey.Enter, false, false, false);
            else
                yield return new ConsoleKeyInfo(ch, ConsoleKey.NoName, false, false, false);
        }
    }

    private static IEnumerable<ReplKeyEvent> TextEvents(string text) =>
        TextKeys(text).Select(ReplKeyEvent.FromKey);

    private sealed class ScriptedRawKeyReader(IEnumerable<ConsoleKeyInfo> keys) : IRawConsoleKeyReader
    {
        private readonly Queue<ConsoleKeyInfo> _queue = new(keys);
        public bool KeyAvailable => _queue.Count > 0;
        public bool TryReadKey(out ConsoleKeyInfo key)
        {
            if (_queue.Count == 0)
            {
                key = default;
                return false;
            }
            key = _queue.Dequeue();
            return true;
        }
        public bool WaitForKey(TimeSpan timeout) => _queue.Count > 0;
    }

    private sealed class ScriptedReplKeySource(IEnumerable<ReplKeyEvent> events) : IReplKeySource
    {
        private readonly Queue<ReplKeyEvent> _queue = new(events);
        public ReplKeyEvent ReadNext() =>
            _queue.Count > 0 ? _queue.Dequeue() : ReplKeyEvent.Eof;
    }
}
