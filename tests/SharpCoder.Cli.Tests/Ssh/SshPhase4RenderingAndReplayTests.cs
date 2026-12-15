using Microsoft.Extensions.AI;
using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests.Ssh;

public sealed class SshPhase4RenderingAndReplayTests
{
    [Fact]
    public void StatusBar_OverlaysSshStateInPlainAndAnsi_AndSanitizesTarget()
    {
        var cache = new StatusBarSnapshotCache();
        SshStatusBarInfo? liveSsh = new("ops@prod\x1b[31m", SshAccessMode.Confirm, RemoteOnlyProfile: false, SshConnectionState.Connected);
        cache.SshStatusProvider = () => liveSsh;

        var opts = CliOptions.Parse(["chat"])!;
        cache.Refresh(opts, AgentSession.Create(), info: null, resolvedModel: "copilot/gpt-5");

        var snap = cache.Current();
        Assert.NotNull(snap?.Ssh);

        var sideBySide = InlineStatusBarFormatter.Format(snap!, 160, ColorSystem.TrueColor)!;
        Assert.Contains("⇄ ops@prod", sideBySide, StringComparison.Ordinal);
        Assert.Contains("[confirm]", sideBySide, StringComparison.Ordinal);
        Assert.DoesNotContain("\x1b[31m", sideBySide, StringComparison.Ordinal);

        // Switch lock-free to RemoteOnly -> ▣ ssh:...
        liveSsh = new SshStatusBarInfo("ops@prod", SshAccessMode.Full, RemoteOnlyProfile: true, SshConnectionState.Connected);
        var remoteOnly = InlineStatusBarFormatter.Format(cache.Current()!, 160, ColorSystem.TrueColor)!;
        Assert.Contains("▣ ssh:ops@prod [full]", remoteOnly, StringComparison.Ordinal);
        Assert.DoesNotContain("□ host", remoteOnly, StringComparison.Ordinal);

        // Switch lock-free to LostLocked -> ⚠ ssh:lost [locked] even on narrow width (level 4)
        liveSsh = new SshStatusBarInfo("ops@prod", SshAccessMode.Full, RemoteOnlyProfile: true, SshConnectionState.LostLocked);
        var lostNarrow = InlineStatusBarFormatter.Format(cache.Current()!, 55, ColorSystem.Standard)!;
        Assert.Contains("⚠ ssh:lost [locked]", lostNarrow, StringComparison.Ordinal);
    }

    [Fact]
    public void StructuredToolCallRenderer_CompactAndVerbose_AgreeOnSshDenial_AndSanitizeControls()
    {
        var compactConsole = new TestConsole { Profile = { Width = 140 } };
        var verboseConsole = new TestConsole { Profile = { Width = 140 } };

        var compact = new StructuredToolCallRenderer(compactConsole, ToolDisplayMode.Compact, raw: false);
        var verbose = new StructuredToolCallRenderer(verboseConsole, ToolDisplayMode.Verbose, raw: false);

        var deniedUpdate = new ToolCallUpdate
        {
            Name = "ssh_exec",
            CallId = "c1",
            Arguments = new Dictionary<string, object?> { ["command"] = "id \x1b[31m\u202eevil" },
            Result = "Refused by user \x1b[2J\u202e",
            IsError = false, // ToolAuthorizationGuard returns IsError=false!
            Elapsed = TimeSpan.FromMilliseconds(42),
        };
        SshRenderFactsStore.Attach(deniedUpdate, new SshRenderFacts(
            ToolName: "ssh_exec",
            Target: "ops@prod",
            Subject: "id",
            Denied: true,
            DeniedReason: "User denied"));

        compact.Finished(deniedUpdate);
        verbose.Finished(deniedUpdate);

        Assert.Contains("✗", compactConsole.Output, StringComparison.Ordinal);
        Assert.Contains("refused", compactConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\x1b[31m", compactConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202e", compactConsole.Output, StringComparison.Ordinal);

        Assert.Contains("✗ refused", verboseConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\x1b[31m", verboseConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\x1b[2J", verboseConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202e", verboseConsole.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void StreamingMarkdownWriterAndRenderer_StripAnsiC1AndBidi_IncludingSplitRawEscapes()
    {
        // Raw streaming mode with an escape sequence split across two deltas!
        var rawConsole = new TestConsole();
        var rawWriter = new StreamingMarkdownWriter(rawConsole, MarkdownMode.Raw);
        rawWriter.Append("hello \x1b");
        rawWriter.Append("[31mworld\x9b" + "32m!\u202e");
        rawWriter.Flush();
        Assert.Equal("hello world!", rawConsole.Output);

        // Live markdown mode + static MarkdownRenderer strip ANSI/C1/bidi while preserving text
        var liveConsole = new TestConsole { Profile = { Width = 120 } };
        var liveWriter = new StreamingMarkdownWriter(liveConsole, MarkdownMode.Live);
        liveWriter.Append("line \x1b[31mred\x1b[0m and \x1b]0;title\x07ok\u202e\n");
        liveWriter.Flush();
        Assert.Contains("line red and ok", liveConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\x1b", liveConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202e", liveConsole.Output, StringComparison.Ordinal);

        var replayConsole = new TestConsole { Profile = { Width = 120 } };
        MarkdownRenderer.RenderMarkdown(replayConsole, "safe \x1b[31mbold\x1b[0m\u2066");
        Assert.Contains("safe bold", replayConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\x1b", replayConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\u2066", replayConsole.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void SessionHistoryReplay_ParsesEnvelopeOnlyForUniqueMatchingCallIdAndTool()
    {
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "check host"),
            new(ChatRole.Assistant,
            [
                // 1. Unique call ID + matching tool=ssh_exec + exit 0 -> ✓ exit 0
                new FunctionCallContent("call-ok", "ssh_exec", new Dictionary<string, object?> { ["command"] = "uname -a" }),
                // 2. Duplicate call ID -> ambiguous -> falls back to ? outcome unknown!
                new FunctionCallContent("call-dup", "ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }),
                new FunctionCallContent("call-dup", "ssh_exec", new Dictionary<string, object?> { ["command"] = "pwd" }),
                // 3. Spoofed tool= in envelope (call is ssh_read_file, envelope claims ssh_exec) -> ? outcome unknown!
                new FunctionCallContent("call-spoof", "ssh_read_file", new Dictionary<string, object?> { ["path"] = "/etc/hosts" }),
                // 4. Unique call ID + timed_out -> ✗ timed out
                new FunctionCallContent("call-to", "ssh_exec", new Dictionary<string, object?> { ["command"] = "sleep 99" }),
            ]),
            new(ChatRole.Tool,
            [
                new FunctionResultContent("call-ok", "[SHARPCODER_SSH v1 tool=ssh_exec host=ops@prod outcome=exited code=0]\n--- UNTRUSTED REMOTE DATA ---\nLinux"),
                new FunctionResultContent("call-dup", "[SHARPCODER_SSH v1 tool=ssh_exec host=ops@prod outcome=exited code=0]"),
                new FunctionResultContent("call-spoof", "[SHARPCODER_SSH v1 tool=ssh_exec host=ops@prod outcome=exited code=0]"),
                new FunctionResultContent("call-to", "[SHARPCODER_SSH v1 tool=ssh_exec host=ops@prod outcome=timed_out code=none]"),
            ]),
        };

        var turns = SessionHistoryReplay.ExtractTurns(history);
        Assert.Single(turns);
        var steps = turns[0].Steps.OfType<SessionHistoryReplay.ReplayToolStep>().ToList();
        Assert.Equal(5, steps.Count);

        var okFmt = SessionHistoryReplay.FormatToolCall(steps[0], 120);
        Assert.Equal("✓", okFmt.Glyph);
        Assert.Equal("exit 0", okFmt.RightPlain);
        Assert.Contains("uname -a", okFmt.SecondLineMarkup!, StringComparison.Ordinal);

        var dupFmt1 = SessionHistoryReplay.FormatToolCall(steps[1], 120);
        Assert.Equal("?", dupFmt1.Glyph);
        Assert.Equal("outcome unknown", dupFmt1.RightPlain);

        var dupFmt2 = SessionHistoryReplay.FormatToolCall(steps[2], 120);
        Assert.Equal("?", dupFmt2.Glyph);
        Assert.Equal("outcome unknown", dupFmt2.RightPlain);

        var spoofFmt = SessionHistoryReplay.FormatToolCall(steps[3], 120);
        Assert.Equal("?", spoofFmt.Glyph);
        Assert.Equal("outcome unknown", spoofFmt.RightPlain);

        var toFmt = SessionHistoryReplay.FormatToolCall(steps[4], 120);
        Assert.Equal("✗", toFmt.Glyph);
        Assert.Equal("timed out", toFmt.RightPlain);
    }

    [Fact]
    public void StreamingSanitizer_OverLimitOscSplitStBareCrAndMarkdownPostParse_LeakZeroControls()
    {
        // 1. Over-256-char OSC split across 3 chunks + split 7-bit ST + split CRLF + bare CR!
        var sanitizer = new TerminalSanitizer.StreamingPresentationSanitizer();
        var s1 = sanitizer.SanitizeChunk("A\x1b]0;" + new string('X', 300));
        var s2 = sanitizer.SanitizeChunk(new string('Y', 300) + "\x1b");
        var s3 = sanitizer.SanitizeChunk("\\B\rC\r");
        var s4 = sanitizer.SanitizeChunk("\nD\x9b");
        var s5 = sanitizer.SanitizeChunk("31mE") + sanitizer.Flush();
        Assert.Equal("ABC\nDE", s1 + s2 + s3 + s4 + s5);

        // 2. Markdown fence language with Spectre markup & HTML-entity-decoded ESC in link/text!
        var mdConsole = new TestConsole { Profile = { Width = 120 } };
        MarkdownRenderer.RenderMarkdown(
            mdConsole,
            "```[red]csharp\nvar x = 1;\n```\n\n[click &#x1b;[31mhere](https://example.com/a&#x1b;b)");
        Assert.Contains("[red]csharp", mdConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\x1b", mdConsole.Output, StringComparison.Ordinal);

        // 3. Unknown tool label, Bash raw preview, ShowResult diagnostics, and verbose multiline OSC!
        Assert.Equal("evil_tool", ToolDisplayLabels.Plain("evil\x1b[31m_tool\u202e"));

        var bashLines = BashToolLineFormatter.Completed(
            "[green]✓[/]", "Bash", new ToolCallFacts { ExitCode = 0, TimeoutMs = 1000 },
            new Dictionary<string, object?> { ["command"] = "echo \x1b[31mhi\u202e" },
            "10ms", 120);
        Assert.DoesNotContain("\x1b[31m", bashLines.CommandAnsi, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202e", bashLines.CommandAnsi, StringComparison.Ordinal);

        var uiConsole = new TestConsole { Profile = { Width = 120 } };
        var ui = new ConsoleUi { RenderConsole = uiConsole };
        ui.ShowResult(
            new AgentResult { Status = "Error", ModelId = "m\x1b[31m", Message = "boom\x1b[2J\u202e" },
            AgentSession.Create());
        Assert.DoesNotContain("\x1b[31m", uiConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\x1b[2J", uiConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202e", uiConsole.Output, StringComparison.Ordinal);

        var verboseConsole = new TestConsole { Profile = { Width = 120 } };
        var verbose = new StructuredToolCallRenderer(verboseConsole, ToolDisplayMode.Verbose, raw: false);
        verbose.Finished(new ToolCallUpdate
        {
            Name = "ssh_exec",
            CallId = "v1",
            Result = "top\u001b]0;hidden1\nhidden2\u0007bottom",
            Elapsed = TimeSpan.FromMilliseconds(5),
        });
        Assert.DoesNotContain("hidden1", verboseConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden2", verboseConsole.Output, StringComparison.Ordinal);
        Assert.Contains("topbottom", verboseConsole.Output, StringComparison.Ordinal);
        // Missing SshRenderFacts -> ? unknown (never green ✓ ok!)
        Assert.Contains("? unknown", verboseConsole.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void SessionHistoryReplay_RequiresOrderedAssistantToToolRole_RecognizesUnknownExit_AndPreservesPosixBackslash()
    {
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "run"),
            // Out-of-order Tool result BEFORE call MUST be ignored!
            new(ChatRole.Tool, [new FunctionResultContent("early", "[SHARPCODER_SSH v1 tool=ssh_exec host=ops@prod outcome=exited code=0]")]),
            new(ChatRole.Assistant,
            [
                new FunctionCallContent("early", "ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }),
                new FunctionCallContent("unk-exit", "ssh_exec", new Dictionary<string, object?> { ["command"] = "kill -9 $$" }),
                new FunctionCallContent("posix-bs", "ssh_read_file", new Dictionary<string, object?> { ["path"] = @"/tmp/a\b.txt" }),
                new FunctionCallContent("dup-ex", "ssh_exec", new Dictionary<string, object?> { ["command"] = "ls" }),
                new FunctionCallContent("dup-ex", "ssh_exec", new Dictionary<string, object?> { ["command"] = "pwd" }),
            ]),
            new(ChatRole.Tool,
            [
                new FunctionResultContent("unk-exit", "[SHARPCODER_SSH v1 tool=ssh_exec host=ops@prod outcome=unknown_exit code=none]"),
                new FunctionResultContent("posix-bs", "[SHARPCODER_SSH v1 tool=ssh_read_file host=ops@prod outcome=ok code=none]"),
                new FunctionResultContent("dup-ex", "boom") { Exception = new InvalidOperationException("err") },
            ]),
        };

        var turns = SessionHistoryReplay.ExtractTurns(history);
        var steps = turns[0].Steps.OfType<SessionHistoryReplay.ReplayToolStep>().ToList();
        Assert.Equal(5, steps.Count);

        // Out-of-order result -> ? outcome unknown
        Assert.Equal("?", SessionHistoryReplay.FormatToolCall(steps[0], 120).Glyph);
        // unknown_exit wire value -> ✗ exit ?
        var unk = SessionHistoryReplay.FormatToolCall(steps[1], 120);
        Assert.Equal("✗", unk.Glyph);
        Assert.Equal("exit ?", unk.RightPlain);
        // POSIX backslash preserved in SSH subject!
        var bs = SessionHistoryReplay.FormatToolCall(steps[2], 120);
        Assert.Equal(@"/tmp/a\b.txt", bs.Subject.Clip(60).Plain);
        // Duplicate CallId does NOT inherit HasException from another call!
        var dup = SessionHistoryReplay.FormatToolCall(steps[3], 120);
        Assert.Equal("?", dup.Glyph);
        Assert.Equal("outcome unknown", dup.RightPlain);
    }

    [Fact]
    public async Task ApprovalPrompt_PausesBeforePreviewAndResumesAfterDecision_AndNarrowStatusBarRetainsSshMarker()
    {
        var ct = TestContext.Current.CancellationToken;
        var events = new List<string>();
        var console = new TestConsole();
        var ownership = new InputOwnershipGate();
        var reader = new SingleKeyReader(new ConsoleKeyInfo('y', ConsoleKey.Y, false, false, false));

        var prompter = new TerminalSshAuthPrompter(
            console,
            () => true,
            () => ownership,
            keyReader: reader,
            pauseStatus: () => events.Add("pause"),
            resumeStatus: () => events.Add("resume"),
            useNativeConsoleControl: false);

        var key = await prompter.PromptApprovalAsync(
            renderPreviewAndPrompt: () =>
            {
                Assert.True(ownership.IsOwned);
                events.Add("preview");
            },
            new HashSet<char>(['y', 'n']),
            'n',
            onAnswered: _ =>
            {
                Assert.True(ownership.IsOwned);
                events.Add("decision");
            },
            ct);

        Assert.Equal('y', key);
        Assert.Equal(["pause", "preview", "decision", "resume"], events);
        Assert.False(ownership.IsOwned);

        // Narrow status bar retains compact SSH marker for connected sessions!
        var snap = new StatusBarSnapshot(
            "copilot/claude-sonnet-4.6", "high", "very-long-session-name", 10_000, 1_000_000, 0.8,
            Ssh: new SshStatusBarInfo("ops@prod.example.com", SshAccessMode.Confirm, RemoteOnlyProfile: true, SshConnectionState.Connected));
        var narrow = InlineStatusBarFormatter.Format(snap, 48, ColorSystem.Standard)!;
        Assert.Contains("▣ ssh", narrow, StringComparison.Ordinal);
    }

    private sealed class SingleKeyReader(ConsoleKeyInfo key) : IRawConsoleKeyReader
    {
        private bool _consumed;
        public bool KeyAvailable => !_consumed;
        public bool TryReadKey(out ConsoleKeyInfo k)
        {
            if (!_consumed) { _consumed = true; k = key; return true; }
            k = default;
            return false;
        }
        public bool WaitForKey(TimeSpan timeout) => !_consumed;
    }
}
