using System.Diagnostics;
using System.Text;
using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Deterministic raw-frame regressions for the idle status bar above the REPL prompt, including
/// single-line and wrapped-input cleanup on Enter, EOF cleanup, abnormal-exit preservation of
/// partial input, and capability/opt-out gating.
/// </summary>
public class InlineStatusBarPromptTests
{
    private const string Reset = "\u001b[0m";
    private const string EraseEntireLine = "\u001b[2K";
    private const string EraseToEndOfLine = "\u001b[0K";
    private const string MoveUpOneRow = "\u001b[1A";
    private const string MoveDownOneRow = "\u001b[1B";
    private const string BarBackground = "\u001b[48;2;24;34;48m";
    private const string TrueColorDarkNavy = "\x1b[48;2;10;31;58m";
    private const string BrightWhiteText = "\x1b[97m";
    private static readonly string BlankLine = Environment.NewLine;

    [Fact]
    public void WriteReplPrompt_PaintsIdleBarAbovePromptAndSubmittedLineBlanksIt()
    {
        var console = InteractiveConsole(width: 100);
        var ui = Ui(console);

        ui.WriteReplPrompt();
        var output = console.Output;

        var barIndex = output.IndexOf("\r" + EraseEntireLine + Reset + BarBackground, StringComparison.Ordinal);
        var promptIndex = output.IndexOf(TrueColorDarkNavy, StringComparison.Ordinal);
        Assert.True(barIndex >= 0, "expected idle status bar frame");
        Assert.True(promptIndex > barIndex, "expected idle status bar above the prompt row");
        Assert.Contains("ctx 12k/100k", output, StringComparison.Ordinal);
        // Spectre writes the raw "\n" as Environment.NewLine (CRLF on Windows); normalize it.
        Assert.Contains("\u001b[0m\n\r", output.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.EndsWith(Reset + TrueColorDarkNavy + BrightWhiteText, output, StringComparison.Ordinal);

        var beforeEnd = console.Output.Length;
        ui.EndReplInput(lineSubmitted: true, submittedLine: "hello");
        var separator = console.Output[beforeEnd..];
        Assert.Equal(
            Reset + EraseToEndOfLine +
            "\u001b[2A\r" + EraseEntireLine + "\u001b[2B" +
            BlankLine,
            separator);
        Assert.DoesNotContain(BarBackground, separator, StringComparison.Ordinal);
        Assert.EndsWith(BlankLine, separator, StringComparison.Ordinal);
    }

    [Fact]
    public void EndReplInput_WrappedInput_BlanksStatusBarAtWrappedRowOffset()
    {
        var console = InteractiveConsole(width: 80);
        var ui = Ui(console);

        ui.WriteReplPrompt();
        var beforeEnd = console.Output.Length;
        // "❯ " (2 cells) + 90 chars = 92 cells on an 80-col terminal -> 2 input rows -> bar is 3 rows up.
        ui.EndReplInput(lineSubmitted: true, submittedLine: new string('a', 90));
        var cleanup = console.Output[beforeEnd..];

        Assert.Equal(
            Reset + EraseToEndOfLine +
            "\u001b[3A\r" + EraseEntireLine + "\u001b[3B" +
            BlankLine,
            cleanup);
    }

    [Fact]
    public void EndReplInput_InputTallerThanViewport_SkipsMovingUpSoPastedInputIsPreserved()
    {
        var console = InteractiveConsole(width: 80);
        console.Profile.Height = 6;
        var ui = Ui(console);

        ui.WriteReplPrompt();
        var beforeEnd = console.Output.Length;
        // 500 chars wraps across 7 rows -> rowsAbove = 8 >= viewportHeight (6): bar scrolled off.
        ui.EndReplInput(lineSubmitted: true, submittedLine: new string('x', 500));
        var cleanup = console.Output[beforeEnd..];

        Assert.Equal(Reset + EraseToEndOfLine + BlankLine, cleanup);
        Assert.DoesNotContain("\u001b[", cleanup.Replace(Reset, string.Empty).Replace(EraseToEndOfLine, string.Empty),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", 80, 1)]
    [InlineData("hello", 80, 1)]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 80, 1)] // 2 + 78 = 80 (exact full row, pending wrap)
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 80, 2)] // 2 + 79 = 81 (wraps 1 char)
    [InlineData("a\tb", 10, 1)] // col 2 -> 'a' (3) -> tab (8) -> 'b' (9)
    [InlineData("a\tbc", 10, 1)] // col 2 -> 'a' (3) -> tab (8) -> 'b' (9) -> 'c' (10, pending wrap)
    public void MeasureReplInputRows_ComputesWrappedRowCountAccurately(string line, int width, int expected)
    {
        Assert.Equal(expected, ConsoleUi.MeasureReplInputRows(line, width));
    }

    [Fact]
    public void MeasureReplInputRows_HandlesWideCharactersAndTabsWrappingAtRightEdge()
    {
        // Width 10: "❯ " (2) + 7 ASCII (9) + wide CJK char (2 cells, doesn't fit at col 9) -> wraps to row 2.
        Assert.Equal(2, ConsoleUi.MeasureReplInputRows("1234567中", 10));
        // Width 10: "❯ " (2) + 'a' (3) + '\t' (8) + "bcd" (col 9, 10, then 'd' wraps to row 2).
        Assert.Equal(2, ConsoleUi.MeasureReplInputRows("a\tbcd", 10));
    }

    [Fact]
    public void EndReplInput_EndOfInput_MovesUpAndBlanksIdleBarWithoutBlankLine()
    {
        var console = InteractiveConsole();
        var ui = Ui(console);

        ui.WriteReplPrompt();
        var beforeEnd = console.Output.Length;
        ui.EndReplInput(lineSubmitted: false);

        var cleanup = console.Output[beforeEnd..];
        Assert.Equal(
            Reset + EraseToEndOfLine +
            MoveUpOneRow + "\r" + EraseEntireLine + MoveDownOneRow + "\r",
            cleanup);
        Assert.DoesNotContain(BarBackground, cleanup, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', cleanup);
    }

    [Fact]
    public void RestoreCursor_AbnormalExit_ResetsStyleWithoutErasingPartiallyTypedInput()
    {
        var console = InteractiveConsole();
        var ui = Ui(console);

        ui.WriteReplPrompt();
        var beforeRestore = console.Output.Length;
        ui.RestoreCursor();

        var cleanup = console.Output[beforeRestore..];
        Assert.Equal(Reset, cleanup);
        Assert.DoesNotContain(EraseEntireLine, cleanup, StringComparison.Ordinal);
        Assert.DoesNotContain(MoveUpOneRow, cleanup, StringComparison.Ordinal);
    }

    [Fact]
    public void WriteReplPrompt_DisabledByToggle_UsesLegacyPromptOnly()
    {
        var console = InteractiveConsole();
        var ui = Ui(console);
        ui.StatusBarEnabled = false;

        ui.WriteReplPrompt();

        var output = console.Output;
        Assert.Contains(TrueColorDarkNavy, output, StringComparison.Ordinal);
        Assert.DoesNotContain(BarBackground, output, StringComparison.Ordinal);
        Assert.DoesNotContain("ctx", output, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', output);
    }

    [Fact]
    public void WriteReplPrompt_RawMode_LeavesStdoutBytePure()
    {
        var console = InteractiveConsole();
        var ui = Ui(console, MarkdownMode.Raw);

        ui.WriteReplPrompt();
        ui.EndReplInput(lineSubmitted: true);

        Assert.Equal("❯ ", console.Output);
        Assert.DoesNotContain('\u001b', console.Output);
        Assert.DoesNotContain('\n', console.Output);
    }

    [Fact]
    public void WriteReplPrompt_NonInteractiveNoAnsiNoColorOrNarrow_OmitsBar()
    {
        var consoles = new List<(TestConsole Console, ConsoleUi Ui)>();

        var nonInteractive = TestConsoleFactory.Create(width: 100);
        nonInteractive.EmitAnsiSequences = true;
        nonInteractive.Profile.Capabilities.Interactive = false;
        nonInteractive.Profile.Capabilities.Ansi = true;
        nonInteractive.Colors(ColorSystem.TrueColor);
        consoles.Add((nonInteractive, Ui(nonInteractive)));

        var noAnsi = InteractiveConsole();
        noAnsi.Profile.Capabilities.Ansi = false;
        consoles.Add((noAnsi, Ui(noAnsi)));

        var noColors = InteractiveConsole();
        noColors.Colors(ColorSystem.NoColors);
        consoles.Add((noColors, Ui(noColors)));

        var narrow = InteractiveConsole(width: InlineStatusBarFormatter.MinimumWidth - 1);
        consoles.Add((narrow, Ui(narrow)));

        foreach (var (console, ui) in consoles)
        {
            ui.WriteReplPrompt();
            var output = console.Output;
            Assert.DoesNotContain("ctx", output, StringComparison.Ordinal);
            Assert.DoesNotContain(BarBackground, output, StringComparison.Ordinal);
            Assert.DoesNotContain("\n\r" + EraseEntireLine, output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void VirtualTerminal_WrappedAndFullWidthSubmittedInput_LeavesZeroStatusBarRemnants()
    {
        var console = InteractiveConsole(width: 80);
        console.Profile.Height = 24;
        var ui = Ui(console);
        var vt = new MiniVtScreen(cols: 80, rows: 24);
        var consumed = 0;

        void FlushToVt()
        {
            var chunk = console.Output[consumed..];
            consumed = console.Output.Length;
            vt.Feed(chunk);
        }

        // 1. Prompt #1 + 90-char wrapped input (wraps across 2 rows on an 80-col screen).
        ui.WriteReplPrompt();
        FlushToVt();
        var wrapped = new string('A', 78) + new string('Z', 12); // 90 chars -> 92 cells
        vt.Feed(wrapped);
        // While typing wrapped input, the bar on row 0 is completely untouched!
        Assert.Contains("ctx 12k/100k", vt.RowText(0), StringComparison.Ordinal);
        Assert.True(vt.RowHasBackground(0, "48;2;24;34;48"));
        Assert.Equal("❯ " + new string('A', 78), vt.RowText(1));
        Assert.StartsWith(new string('Z', 12), vt.RowText(2), StringComparison.Ordinal);
        Assert.False(vt.RowHasBackground(2, "48;2;24;34;48"));

        // User presses Enter (terminal echoes CR+LF) -> EndReplInput blanks row 0!
        vt.Feed("\r\n");
        ui.EndReplInput(lineSubmitted: true, submittedLine: wrapped);
        FlushToVt();

        Assert.Equal(string.Empty, vt.RowText(0).Trim());
        Assert.False(vt.RowHasBackground(0, "48;2;24;34;48"));
        Assert.Equal("❯ " + new string('A', 78), vt.RowText(1));
        Assert.StartsWith(new string('Z', 12), vt.RowText(2), StringComparison.Ordinal);

        // 2. Prompt #2 + exact 78-char full-row input (2 + 78 = 80 cols, VT100 pending wrap).
        ui.WriteReplPrompt();
        FlushToVt();
        var exact = new string('B', 78);
        vt.Feed(exact + "\r\n");
        ui.EndReplInput(lineSubmitted: true, submittedLine: exact);
        FlushToVt();

        // 3. Prompt #3 + EOF (Ctrl+D) -> final bar also blanked.
        ui.WriteReplPrompt();
        FlushToVt();
        ui.EndReplInput(lineSubmitted: false);
        FlushToVt();

        // Entire screen must have ZERO status bar text and ZERO slate background cells!
        for (var r = 0; r < 24; r++)
        {
            Assert.DoesNotContain("ctx 12k/100k", vt.RowText(r), StringComparison.Ordinal);
            Assert.False(vt.RowHasBackground(r, "48;2;24;34;48"), $"Row {r} retained bar background");
        }
        Assert.Contains("❯ " + exact, vt.AllText(), StringComparison.Ordinal);
    }

    [Fact]
    public void ReadReplLine_DistinguishesNewlineTerminatedFromEofPendingAndEmpty()
    {
        using (var lf = new StringReader("hello\n"))
            Assert.Equal(("hello", true), Program.ReadReplLine(lf));

        using (var crlf = new StringReader("hello\r\n"))
            Assert.Equal(("hello", true), Program.ReadReplLine(crlf));

        using (var blankEnter = new StringReader("\n"))
            Assert.Equal((string.Empty, true), Program.ReadReplLine(blankEnter));

        using (var pendingEof = new StringReader("/exit"))
            Assert.Equal(("/exit", false), Program.ReadReplLine(pendingEof));

        using (var emptyEof = new StringReader(string.Empty))
            Assert.Equal((null, false), Program.ReadReplLine(emptyEof));

        using (var mixed = new StringReader("first\r\nsecond"))
        {
            Assert.Equal(("first", true), Program.ReadReplLine(mixed));
            Assert.Equal(("second", false), Program.ReadReplLine(mixed));
            Assert.Equal((null, false), Program.ReadReplLine(mixed));
        }
    }

    [Fact]
    public void VirtualTerminal_CtrlDWithPendingInput_PreservesPrecedingOutputRow()
    {
        var console = InteractiveConsole(width: 80);
        console.Profile.Height = 24;
        var ui = Ui(console);
        var vt = new MiniVtScreen(cols: 80, rows: 24);
        var consumed = 0;

        void FlushToVt()
        {
            var chunk = console.Output[consumed..];
            consumed = console.Output.Length;
            vt.Feed(chunk);
        }

        // Row 0: preceding confirmation output.
        vt.Feed("status bar: on (interactive ANSI terminals only)\r\n");

        // Row 1: idle status bar; Row 2: dark-navy prompt row.
        ui.WriteReplPrompt();
        FlushToVt();
        vt.Feed("/exit"); // Pending input flushed by Ctrl+D — NO newline echoed.

        var beforeEnd = console.Output.Length;
        ui.EndReplInput(lineSubmitted: true, submittedLine: "/exit", endedWithNewline: false);
        var cleanup = console.Output[beforeEnd..];
        FlushToVt();

        // Must NOT move up over the preceding confirmation row.
        Assert.DoesNotContain("A", cleanup, StringComparison.Ordinal);
        Assert.Contains("status bar: on (interactive ANSI terminals only)", vt.RowText(0), StringComparison.Ordinal);
        Assert.Contains("ctx 12k/100k", vt.RowText(1), StringComparison.Ordinal);
        Assert.StartsWith("❯ /exit", vt.RowText(2), StringComparison.Ordinal);
        Assert.Equal(3, vt.CursorRow);
    }

    [Fact]
    public async Task LinuxPty_CtrlDWithPendingInput_PreservesPrecedingOutputAndDisplaysEnvModel()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var cliDll = typeof(Program).Assembly.Location;
        Assert.True(File.Exists(cliDll), $"CLI assembly not found: {cliDll}");

        var tempHome = Path.Combine(
            Path.GetTempPath(),
            "sharpcoder-pty-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempHome);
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
            // Spectre.Console's built-in CI profile enrichers (GitHubEnricher, AzureEnricher, etc.)
            // force Capabilities.Interactive = false even inside a real PTY when CI variables are
            // inherited from the test runner. Scrub them so the child process sees a normal
            // interactive terminal.
            var scrubbedVariables = new HashSet<string>(
            [
                "CI",
                "GITHUB_ACTIONS",
                "TF_BUILD",
                "SYSTEM_TEAMFOUNDATIONCOLLECTIONURI",
                "APPVEYOR",
                "bamboo_buildNumber",
                "BITBUCKET_REPO_OWNER",
                "BITBUCKET_REPO_SLUG",
                "BITBUCKET_COMMIT",
                "BITRISE_IO",
                "BUILDKITE",
                "CIRCLECI",
                "CONTINUA_VERSION",
                "ContinuaCI.Version",
                "GITLAB_CI",
                "GO_PIPELINE_NAME",
                "JENKINS_URL",
                "BuildRunner",
                "TEAMCITY_VERSION",
                "TRAVIS",
                "NO_COLOR",
                "CLICOLOR",
                "LLM_MODEL",
            ], StringComparer.OrdinalIgnoreCase);
            foreach (var key in psi.Environment.Keys.Where(scrubbedVariables.Contains).ToArray())
                psi.Environment.Remove(key);

            psi.Environment["TERM"] = "xterm-256color";
            psi.Environment["COLORTERM"] = "truecolor";
            psi.Environment["LLM_PROVIDER"] = "ollama-local";
            psi.Environment["OLLAMA_MODEL"] = "pty-review-model";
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
                using var outputSignal = new SemaphoreSlim(0);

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
                        outputSignal.Release();
                    }
                }, ct);

                async Task<string> WaitForOutputAsync(
                    Func<string, bool> predicate,
                    TimeSpan timeout,
                    string description)
                {
                    var deadline = DateTime.UtcNow + timeout;
                    while (true)
                    {
                        string snapshot;
                        lock (outputLock)
                            snapshot = output.ToString();
                        if (predicate(snapshot))
                            return snapshot;
                        if (stdoutTask.IsCompleted)
                            Assert.Fail($"PTY stdout closed before {description}. Captured:\n{snapshot}");
                        var remaining = deadline - DateTime.UtcNow;
                        if (remaining <= TimeSpan.Zero)
                            Assert.Fail($"Timed out waiting for {description}. Captured:\n{snapshot}");
                        await outputSignal.WaitAsync(remaining, ct);
                    }
                }

                // Wait for the initial prompt so /statusbar on and /exit cannot race ahead of
                // startup output or echo before /statusbar on's Enter cleanup completes.
                await WaitForOutputAsync(
                    s => s.Contains("❯ ", StringComparison.Ordinal),
                    TimeSpan.FromSeconds(10),
                    "initial REPL prompt");

                await proc.StandardInput.WriteAsync("/statusbar on\r");
                await proc.StandardInput.FlushAsync(ct);

                // Verify the status bar displayed the environment-selected OLLAMA_MODEL right below
                // the confirmation output before we exit.
                var beforeExitSnapshot = await WaitForOutputAsync(
                    s =>
                    {
                        var confirmIdx = s.IndexOf("status bar: on", StringComparison.Ordinal);
                        return confirmIdx >= 0 &&
                               s.IndexOf("ollama-local/pty-review-model", confirmIdx, StringComparison.Ordinal) > confirmIdx &&
                               s.IndexOf("❯ ", confirmIdx, StringComparison.Ordinal) > confirmIdx;
                    },
                    TimeSpan.FromSeconds(10),
                    "'status bar: on', env-selected model status bar, and subsequent prompt");

                var vtBeforeExit = new MiniVtScreen(cols: 80, rows: 24);
                vtBeforeExit.Feed(beforeExitSnapshot);
                var confirmBeforeExit = Enumerable.Range(0, 24)
                    .FirstOrDefault(r => vtBeforeExit.RowText(r).Contains("status bar: on", StringComparison.Ordinal), -1);
                var barBeforeExit = Enumerable.Range(0, 24)
                    .LastOrDefault(r => vtBeforeExit.RowText(r).Contains("ollama-local/pty-review-model", StringComparison.Ordinal), -1);
                Assert.True(confirmBeforeExit >= 0, $"Expected 'status bar: on' before exit:\n{vtBeforeExit.AllText()}");
                Assert.True(barBeforeExit > confirmBeforeExit,
                    $"Expected status bar row below confirmation (confirm={confirmBeforeExit}, bar={barBeforeExit}):\n{vtBeforeExit.AllText()}");

                // Type pending text, press Ctrl+D (must NOT submit or erase preceding output),
                // press Ctrl+C to clear the draft, then press Ctrl+D on the empty prompt to exit.
                await proc.StandardInput.WriteAsync("draft");
                await proc.StandardInput.FlushAsync(ct);
                await WaitForOutputAsync(
                    s => s.LastIndexOf("draft", StringComparison.Ordinal) > beforeExitSnapshot.Length - 1,
                    TimeSpan.FromSeconds(5),
                    "typed draft echoed by interactive editor");

                await proc.StandardInput.WriteAsync("\x04\x03\x04");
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

                var vt = new MiniVtScreen(cols: 80, rows: 24);
                vt.Feed(text);

                var confirmationRow = Enumerable.Range(0, 24)
                    .FirstOrDefault(r => vt.RowText(r).Contains("status bar: on", StringComparison.Ordinal), -1);

                // 1. Preceding confirmation must remain visible on screen (not erased by Ctrl+D).
                Assert.True(confirmationRow >= 0, $"Expected 'status bar: on' to survive Ctrl+D:\n{vt.AllText()}");
                // 2. Environment-selected OLLAMA_MODEL was displayed, never the placeholder default.
                Assert.DoesNotContain("ollama-local/default", text, StringComparison.Ordinal);
                // 3. Bracketed paste mode was enabled at the prompt and cleanly disabled before exit.
                var lastEnable = text.LastIndexOf("\u001b[?2004h", StringComparison.Ordinal);
                var lastDisable = text.LastIndexOf("\u001b[?2004l", StringComparison.Ordinal);
                Assert.True(lastEnable >= 0 && lastDisable > lastEnable,
                    $"Expected bracketed paste to be cleanly disabled before exit (enable={lastEnable}, disable={lastDisable}).");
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

    internal sealed class MiniVtScreen
    {
        private int _cols;
        private readonly int _rows;
        private char[,] _chars;
        private string?[,] _bgs;
        private int _r;
        private int _c;
        private bool _pendingWrap;
        private string? _bg;

        public MiniVtScreen(int cols, int rows)
        {
            _cols = cols;
            _rows = rows;
            _chars = new char[rows, cols];
            _bgs = new string?[rows, cols];
            for (var r = 0; r < rows; r++)
                for (var c = 0; c < cols; c++)
                    _chars[r, c] = ' ';
        }

        public int CursorRow => _r;
        public int CursorCol => _c;

        public void Resize(int newCols)
        {
            var nextChars = new char[_rows, newCols];
            var nextBgs = new string?[_rows, newCols];
            var copyCols = Math.Min(_cols, newCols);
            for (var r = 0; r < _rows; r++)
            {
                for (var c = 0; c < newCols; c++)
                    nextChars[r, c] = ' ';
                for (var c = 0; c < copyCols; c++)
                {
                    nextChars[r, c] = _chars[r, c];
                    nextBgs[r, c] = _bgs[r, c];
                }
            }
            _cols = newCols;
            _chars = nextChars;
            _bgs = nextBgs;
            _c = Math.Min(_c, Math.Max(0, _cols - 1));
            _pendingWrap = false;
        }

        public void Feed(string text)
        {
            var i = 0;
            while (i < text.Length)
            {
                var ch = text[i];
                if (ch == '\u001b' && i + 1 < text.Length && text[i + 1] == '[')
                {
                    var end = i + 2;
                    while (end < text.Length && !(text[end] >= '@' && text[end] <= '~'))
                        end++;
                    if (end < text.Length)
                    {
                        HandleCsi(text[(i + 2)..end], text[end]);
                        i = end + 1;
                        continue;
                    }
                }

                if (ch == '\r')
                {
                    _pendingWrap = false;
                    _c = 0;
                }
                else if (ch == '\n')
                {
                    NewLine();
                }
                else if (!char.IsControl(ch))
                {
                    if (_pendingWrap)
                    {
                        NewLine();
                        _c = 0;
                    }
                    _chars[_r, _c] = ch;
                    _bgs[_r, _c] = _bg;
                    if (_c == _cols - 1)
                        _pendingWrap = true;
                    else
                        _c++;
                }
                i++;
            }
        }

        private void NewLine()
        {
            _pendingWrap = false;
            if (_r < _rows - 1)
            {
                _r++;
                return;
            }

            // Scroll viewport up by 1 row when advancing from the bottom row.
            for (var r = 1; r < _rows; r++)
            {
                for (var c = 0; c < _cols; c++)
                {
                    _chars[r - 1, c] = _chars[r, c];
                    _bgs[r - 1, c] = _bgs[r, c];
                }
            }
            ClearRange(_rows - 1, 0, _cols);
        }

        private void HandleCsi(string param, char cmd)
        {
            var parts = param.Length == 0 ? ["0"] : param.Split(';');
            var first = int.TryParse(parts[0], out var n) ? n : 0;
            switch (cmd)
            {
                case 'A':
                    _pendingWrap = false;
                    _r = Math.Max(0, _r - Math.Max(1, first));
                    break;
                case 'B':
                    _pendingWrap = false;
                    _r = Math.Min(_rows - 1, _r + Math.Max(1, first));
                    break;
                case 'K':
                    if (first == 0)
                        ClearRange(_r, _c, _cols);
                    else if (first == 2)
                        ClearRange(_r, 0, _cols);
                    break;
                case 'm':
                    if (param is "" or "0")
                        _bg = null;
                    else if (param.StartsWith("48;", StringComparison.Ordinal))
                        _bg = param;
                    break;
            }
        }

        private void ClearRange(int row, int startCol, int endCol)
        {
            for (var c = startCol; c < endCol; c++)
            {
                _chars[row, c] = ' ';
                _bgs[row, c] = _bg;
            }
        }

        public string RowText(int row)
        {
            var buf = new char[_cols];
            for (var c = 0; c < _cols; c++)
                buf[c] = _chars[row, c];
            return new string(buf);
        }

        public bool RowHasBackground(int row, string bgCode)
        {
            for (var c = 0; c < _cols; c++)
                if (string.Equals(_bgs[row, c], bgCode, StringComparison.Ordinal))
                    return true;
            return false;
        }

        public string AllText() => string.Join('\n', Enumerable.Range(0, _rows).Select(RowText));
    }

    private static TestConsole InteractiveConsole(int width = 100)
    {
        var console = TestConsoleFactory.Create(width);
        console.EmitAnsiSequences = true;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.Ansi = true;
        console.Colors(ColorSystem.TrueColor);
        return console;
    }

    private static ConsoleUi Ui(TestConsole console, MarkdownMode mode = MarkdownMode.Live) => new()
    {
        MarkdownMode = mode,
        RenderConsole = console,
        EnableCursorVisibility = false,
        StatusBarEnabled = true,
        StatusBarSnapshotProvider = Snapshot,
    };

    private static StatusBarSnapshot Snapshot() => new(
        "copilot/test",
        "high",
        "review-1",
        12_000,
        100_000,
        0.8);
}
