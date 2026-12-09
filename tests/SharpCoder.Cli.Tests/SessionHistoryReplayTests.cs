using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

public class SessionHistoryReplayTests
{
    [Fact]
    public void ExtractTurns_PairsToolCallsWithResults_IgnoresSystemAndExtractsCompactionMarker()
    {
        var history = new List<ChatMessage>
        {
            new(ChatRole.System, "You are a coding agent."),
            new(ChatRole.Assistant, "[CONTEXT SUMMARY — 8 messages compacted]\nEarlier work summarized."),
            new(ChatRole.User, [new TextContent("Inspect README"), new DataContent(new byte[] { 1, 2, 3 }, "image/png")]),
            new(ChatRole.Assistant,
            [
                new TextContent("Let me read that."),
                new FunctionCallContent("c1", "read_file", new Dictionary<string, object?>
                {
                    ["filePath"] = "README.md",
                    ["offset"] = 1,
                    ["limit"] = 50,
                }),
            ]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "1: # SharpCoder")]),
            new(ChatRole.Assistant, "All done!"),
        };

        var turns = SessionHistoryReplay.ExtractTurns(history);

        Assert.Equal(2, turns.Count);

        Assert.True(turns[0].IsCompactionSummary);
        Assert.Equal("8 messages compacted", turns[0].CompactionLabel);

        var conversationTurn = turns[1];
        Assert.False(conversationTurn.IsCompactionSummary);
        Assert.Equal("Inspect README", conversationTurn.UserText);
        Assert.Equal(1, conversationTurn.ImageCount);
        Assert.Equal(3, conversationTurn.Steps.Count);

        var narration = Assert.IsType<SessionHistoryReplay.ReplayTextStep>(conversationTurn.Steps[0]);
        Assert.Equal("Let me read that.", narration.Markdown);

        var tool = Assert.IsType<SessionHistoryReplay.ReplayToolStep>(conversationTurn.Steps[1]);
        Assert.Equal("read_file", tool.Name);
        Assert.Equal("1: # SharpCoder", tool.ResultText);
        Assert.False(tool.HasException);

        var reply = Assert.IsType<SessionHistoryReplay.ReplayTextStep>(conversationTurn.Steps[2]);
        Assert.Equal("All done!", reply.Markdown);
    }

    [Theory]
    [InlineData(0, 36)]
    [InlineData(10, 24)]
    [InlineData(24, 36)]
    [InlineData(40, 60)]
    [InlineData(100, 120)]
    public void ComputeTargetRows_ScalesViewportAndClamps(int viewportHeight, int expected)
    {
        Assert.Equal(expected, SessionHistoryReplay.ComputeTargetRows(viewportHeight));
    }

    [Fact]
    public void SelectTurns_AlwaysIncludesAtLeastLastTurnEvenWhenLargerThanBudget()
    {
        var hugeReply = string.Join("\n", Enumerable.Range(1, 80).Select(i => $"Line {i} of a very long reply."));
        var turns = new List<SessionHistoryReplay.ReplayTurn>
        {
            new("First question", 0, [new SessionHistoryReplay.ReplayTextStep("First reply")]),
            new("Second question", 0, [new SessionHistoryReplay.ReplayTextStep(hugeReply)]),
        };

        var plan = SessionHistoryReplay.SelectTurns(turns, width: 80, targetRows: 24);

        Assert.Single(plan.SelectedTurns);
        Assert.Equal("Second question", plan.SelectedTurns[0].UserText);
        Assert.Equal(1, plan.ShownConversationTurns);
        Assert.Equal(2, plan.TotalConversationTurns);
        Assert.Equal("resumed · last 1 of 2 turns", SessionHistoryReplay.BuildHeaderTitle(plan));
    }

    [Fact]
    public void SelectTurns_FitsMultipleTrailingTurnsWithinViewportBudget()
    {
        var turns = Enumerable.Range(1, 10)
            .Select(i => new SessionHistoryReplay.ReplayTurn(
                $"Prompt {i}",
                0,
                [new SessionHistoryReplay.ReplayTextStep($"Reply {i}\nDetail line {i}")]))
            .ToList();

        // Each turn is ~5 rows (prompt + blank + 2 reply lines + trailing blank).
        // With targetRows = 24 (minus 2 for header = 22), 4 turns = 20 rows fit, 5 turns = 25 > 22.
        var plan = SessionHistoryReplay.SelectTurns(turns, width: 80, targetRows: 24);

        Assert.Equal(4, plan.SelectedTurns.Count);
        Assert.Equal("Prompt 7", plan.SelectedTurns[0].UserText);
        Assert.Equal("Prompt 10", plan.SelectedTurns[^1].UserText);
        Assert.Equal(4, plan.ShownConversationTurns);
        Assert.Equal(10, plan.TotalConversationTurns);
    }

    [Fact]
    public void LayoutUserPromptLines_StripsAnsiControlsWrapsAndCapsLongPrompts()
    {
        var lines = Enumerable.Range(1, 16)
            .Select(i => i == 1 ? "\x1b[31mInjected\x1b[0m line 1" : $"Prompt line {i}");
        var text = string.Join("\n", lines);

        var laidOut = SessionHistoryReplay.LayoutUserPromptLines(text, imageCount: 2, width: 60);

        Assert.Equal(SessionHistoryReplay.TruncatedUserPromptHeadLines + 1, laidOut.Count);
        Assert.Equal("Injected line 1", laidOut[0].Text);
        Assert.DoesNotContain("\x1b", laidOut[0].Text, StringComparison.Ordinal);
        Assert.True(laidOut[^1].IsDimNote);
        Assert.Contains("+6 more lines", laidOut[^1].Text, StringComparison.Ordinal);
        Assert.Contains("+2 images", laidOut[^1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatToolCall_ParsesBashOutcomesAndAskUserAnswers()
    {
        var bashOk = SessionHistoryReplay.FormatToolCall(
            new SessionHistoryReplay.ReplayToolStep(
                "execute_bash_command",
                new Dictionary<string, object?> { ["command"] = "dotnet test", ["timeout_ms"] = 60000 },
                "--- STDOUT ---\nPassed\n--- EXIT CODE: 0 ---",
                HasException: false),
            width: 100);
        Assert.Equal("✓", bashOk.Glyph);
        Assert.Equal("exit 0", bashOk.RightPlain);
        Assert.NotNull(bashOk.SecondLineMarkup);
        Assert.Contains("dotnet test", bashOk.SecondLineMarkup, StringComparison.Ordinal);

        var bashFail = SessionHistoryReplay.FormatToolCall(
            new SessionHistoryReplay.ReplayToolStep(
                "execute_bash_command",
                new Dictionary<string, object?> { ["command"] = "exit 2" },
                "--- EXIT CODE: 2 ---",
                HasException: false),
            width: 100);
        Assert.Equal("✗", bashFail.Glyph);
        Assert.Equal("exit 2", bashFail.RightPlain);

        var bashRefused = SessionHistoryReplay.FormatToolCall(
            new SessionHistoryReplay.ReplayToolStep(
                "execute_bash_command",
                new Dictionary<string, object?> { ["command"] = "rm -rf ~" },
                "--- COMMAND REFUSED BEFORE EXECUTION (home-directory guard) ---\n--- EXIT CODE: not observed ---",
                HasException: false),
            width: 100);
        Assert.Equal("✗", bashRefused.Glyph);
        Assert.Equal("refused", bashRefused.RightPlain);

        var askAnswered = SessionHistoryReplay.FormatToolCall(
            new SessionHistoryReplay.ReplayToolStep(
                UserQuestionTools.AskUserToolName,
                new Dictionary<string, object?> { ["title"] = "Deploy Target", ["question"] = "Where?" },
                "{\"status\":\"answered\",\"type\":\"single_select\",\"value\":\"staging\",\"label\":\"Staging cluster\"}",
                HasException: false),
            width: 100);
        Assert.Equal("✓", askAnswered.Glyph);
        Assert.Equal("Question", askAnswered.Label);
        Assert.Equal("Deploy Target", askAnswered.Subject.Clip(80).Plain);
        Assert.Equal("Staging cluster", askAnswered.RightPlain);

        var askCancelled = SessionHistoryReplay.FormatToolCall(
            new SessionHistoryReplay.ReplayToolStep(
                UserQuestionTools.AskUserToolName,
                new Dictionary<string, object?> { ["question"] = "Continue?" },
                "{\"status\":\"cancelled\",\"type\":\"confirm\"}",
                HasException: false),
            width: 100);
        Assert.Equal("✗", askCancelled.Glyph);
        Assert.Equal("cancelled", askCancelled.RightPlain);
    }

    [Fact]
    public async Task ShowRecentHistory_JsonRoundTrippedSession_RendersPromptsToolsAndMarkdown()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"sharpcoder-replay-{Guid.NewGuid():N}.json");
        try
        {
            var original = AgentSession.Create("replay-roundtrip");
            original.MessageHistory.Add(new ChatMessage(ChatRole.User, "Update the version number to 0.27.0"));
            original.MessageHistory.Add(new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("call-1", "read_file", new Dictionary<string, object?>
                {
                    ["filePath"] = "Directory.Build.props",
                    ["offset"] = 1,
                    ["limit"] = 20,
                }),
                new FunctionCallContent("call-2", "execute_bash_command", new Dictionary<string, object?>
                {
                    ["command"] = "git status -s",
                }),
            ]));
            original.MessageHistory.Add(new ChatMessage(ChatRole.Tool,
            [
                new FunctionResultContent("call-1", "<VersionPrefix>0.26.0</VersionPrefix>"),
                new FunctionResultContent("call-2", "--- STDOUT ---\n M Directory.Build.props\n--- EXIT CODE: 0 ---"),
            ]));
            original.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "Updated **Directory.Build.props** to `0.27.0`."));

            await original.SaveAsync(tempFile, TestContext.Current.CancellationToken);
            var loaded = await AgentSession.LoadAsync(tempFile, TestContext.Current.CancellationToken);

            var console = new TestConsole();
            console.Profile.Width = 100;
            console.Profile.Height = 40;
            console.Profile.Capabilities.Interactive = true;
            console.Profile.Capabilities.Ansi = false;

            var ui = new ConsoleUi
            {
                RenderConsole = console,
                MarkdownMode = MarkdownMode.Live,
            };

            ui.ShowRecentHistory(loaded);

            var output = console.Output;
            Assert.Contains("resumed · 1 turn", output, StringComparison.Ordinal);
            Assert.Contains("❯ Update the version number to 0.27.0", output, StringComparison.Ordinal);
            Assert.Contains("Read", output, StringComparison.Ordinal);
            Assert.Contains("Directory.Build.props", output, StringComparison.Ordinal);
            Assert.Contains("1–20", output, StringComparison.Ordinal);
            Assert.Contains("Bash", output, StringComparison.Ordinal);
            Assert.Contains("exit 0", output, StringComparison.Ordinal);
            Assert.Contains("git status -s", output, StringComparison.Ordinal);
            Assert.Contains("Updated Directory.Build.props to 0.27.0.", output, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void ShowRecentHistory_InteractiveAnsiConsole_EmitsDarkNavyPromptBar()
    {
        var session = AgentSession.Create("ansi-replay");
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "Hello from last session"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "Welcome back!"));

        var ansiConsole = new TestConsole().EmitAnsiSequences();
        ansiConsole.Profile.Width = 80;
        ansiConsole.Profile.Height = 30;
        ansiConsole.Profile.Capabilities.Interactive = true;
        ansiConsole.Profile.Capabilities.Ansi = true;
        ansiConsole.Profile.Capabilities.ColorSystem = ColorSystem.TrueColor;

        var ansiUi = new ConsoleUi
        {
            RenderConsole = ansiConsole,
            MarkdownMode = MarkdownMode.Live,
        };
        ansiUi.ShowRecentHistory(session);

        Assert.Contains("\x1b[48;2;10;31;58m", ansiConsole.Output, StringComparison.Ordinal);
        Assert.Contains("\x1b[92m❯ ", ansiConsole.Output, StringComparison.Ordinal);
        Assert.Contains("Hello from last session", ansiConsole.Output, StringComparison.Ordinal);
        Assert.Contains("Welcome back!", ansiConsole.Output, StringComparison.Ordinal);

        var plain = SessionHistoryReplay.SanitizeMultiline(ansiConsole.Output);
        Assert.Contains("❯ Hello from last session", plain, StringComparison.Ordinal);
        Assert.Contains("Welcome back!", plain, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowRecentHistory_SuppressedInRawModeAndOnEmptyOrSystemOnlySessions()
    {
        var session = AgentSession.Create("raw-test");
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "Do something"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "Done"));

        var rawConsole = new TestConsole();
        rawConsole.Profile.Capabilities.Interactive = true;
        var rawUi = new ConsoleUi
        {
            RenderConsole = rawConsole,
            MarkdownMode = MarkdownMode.Raw,
        };
        rawUi.ShowRecentHistory(session);
        Assert.Equal(string.Empty, rawConsole.Output);

        var redirectedConsole = new TestConsole();
        redirectedConsole.Profile.Capabilities.Interactive = false;
        var autoUi = new ConsoleUi
        {
            RenderConsole = redirectedConsole,
            MarkdownMode = MarkdownMode.Auto,
        };
        autoUi.ShowRecentHistory(session);
        Assert.Equal(string.Empty, redirectedConsole.Output);

        var emptyConsole = new TestConsole();
        emptyConsole.Profile.Capabilities.Interactive = true;
        var liveUi = new ConsoleUi
        {
            RenderConsole = emptyConsole,
            MarkdownMode = MarkdownMode.Live,
        };
        liveUi.ShowRecentHistory(AgentSession.Create("empty"));
        var systemOnly = AgentSession.Create("sys");
        systemOnly.MessageHistory.Add(new ChatMessage(ChatRole.System, "system prompt"));
        liveUi.ShowRecentHistory(systemOnly);
        Assert.Equal(string.Empty, emptyConsole.Output);
    }

    [Fact]
    public void ShowRecentHistory_CollapsesHugeToolBurstKeepingTail()
    {
        var session = AgentSession.Create("tool-burst");
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "Search everything"));
        var calls = new List<AIContent>();
        var results = new List<AIContent>();
        for (var i = 1; i <= 20; i++)
        {
            calls.Add(new FunctionCallContent($"c{i}", "read_file", new Dictionary<string, object?>
            {
                ["filePath"] = $"src/File{i:D2}.cs",
            }));
            results.Add(new FunctionResultContent($"c{i}", "ok"));
        }

        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, calls));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Tool, results));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "Found it."));

        var console = new TestConsole();
        console.Profile.Width = 100;
        console.Profile.Height = 40;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.Ansi = false;

        var ui = new ConsoleUi { RenderConsole = console, MarkdownMode = MarkdownMode.Live };
        ui.ShowRecentHistory(session);

        Assert.Contains("… +8 earlier tool calls", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("src/File01.cs", console.Output, StringComparison.Ordinal);
        Assert.Contains("src/File09.cs", console.Output, StringComparison.Ordinal);
        Assert.Contains("src/File20.cs", console.Output, StringComparison.Ordinal);
        Assert.Contains("Found it.", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ReplHistory_SeedFromSession_PopulatesUserPromptsAndResetsOnSwitch()
    {
        var first = AgentSession.Create("s1");
        first.MessageHistory.Add(new ChatMessage(ChatRole.System, "sys"));
        first.MessageHistory.Add(new ChatMessage(ChatRole.User, "first prompt"));
        first.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "first reply"));
        first.MessageHistory.Add(new ChatMessage(ChatRole.User, "second prompt"));
        first.MessageHistory.Add(new ChatMessage(ChatRole.User, "second prompt")); // consecutive duplicate

        var history = new ReplHistory();
        history.SeedFromSession(first);

        Assert.Equal(2, history.Count);
        Assert.True(history.TryMovePrevious("", out var latest));
        Assert.Equal("second prompt", latest);
        Assert.True(history.TryMovePrevious("", out var earlier));
        Assert.Equal("first prompt", earlier);

        var second = AgentSession.Create("s2");
        second.MessageHistory.Add(new ChatMessage(ChatRole.User, "switched prompt"));
        history.SeedFromSession(second);

        Assert.Equal(1, history.Count);
        Assert.True(history.TryMovePrevious("", out var afterSwitch));
        Assert.Equal("switched prompt", afterSwitch);
    }

    [Fact]
    public async Task LinuxPty_ChatStartup_ReplaysExistingSessionHistoryBeforeReplPrompt()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var cliDll = typeof(Program).Assembly.Location;
        Assert.True(File.Exists(cliDll), $"CLI assembly not found: {cliDll}");

        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var ct = TestContext.Current.CancellationToken;

        const string TagsJson = """{"models":[{"name":"beta:latest","capabilities":["completion","tools"]}]}""";
        const string ShowJson = """{"capabilities":["completion","tools"],"model_info":{"x.context_length":8192}}""";

        var serving = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch { return; }

                var path = context.Request.Url!.AbsolutePath;
                var body = path switch
                {
                    "/api/tags" => TagsJson,
                    "/api/show" => ShowJson,
                    _ => "{}",
                };
                var bytes = Encoding.UTF8.GetBytes(body);
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes, ct);
                context.Response.Close();
            }
        }, ct);

        using var root = new SessionTestRoot();
        var seedOptions = root.Options(noEnvContext: true, noWebTools: true);
        using (var manager = new SessionManager(root.Home(), seedOptions, "test-version"))
        {
            var created = await manager.LoadOrCreateAsync(ct);
            created.Session.MessageHistory.Add(new ChatMessage(ChatRole.User, "Bump the version to 0.27.0"));
            created.Session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("c1", "edit_file", new Dictionary<string, object?> { ["filePath"] = "Directory.Build.props" }),
                new FunctionCallContent("c2", "execute_bash_command", new Dictionary<string, object?> { ["command"] = "git diff --stat" }),
            ]));
            created.Session.MessageHistory.Add(new ChatMessage(ChatRole.Tool,
            [
                new FunctionResultContent("c1", "Successfully replaced 1 occurrence."),
                new FunctionResultContent("c2", "--- STDOUT ---\n Directory.Build.props | 2 +-\n--- EXIT CODE: 0 ---"),
            ]));
            created.Session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "Updated **Directory.Build.props** to `0.27.0`."));
            await manager.SaveLatestAsync(created.Session, ct);
        }

        try
        {
            static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";
            var command =
                $"stty rows 30 cols 100 && cd {ShellQuote(root.WorkDirectory)} && exec dotnet {ShellQuote(cliDll)} " +
                $"--home {ShellQuote(root.HomePath)} --no-env-context --no-web-tools chat";

            var psi = new ProcessStartInfo("script")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var key in new[]
                     {
                         "CI", "GITHUB_ACTIONS", "TF_BUILD", "SYSTEM_TEAMFOUNDATIONCOLLECTIONURI", "APPVEYOR", "BUILDKITE",
                         "CIRCLECI", "GITLAB_CI", "JENKINS_URL", "TEAMCITY_VERSION", "TRAVIS", "NO_COLOR", "CLICOLOR",
                         "LLM_MODEL", "GH_TOKEN", "GITHUB_TOKEN", "OLLAMA_API_KEY",
                     })
            {
                psi.Environment.Remove(key);
            }

            psi.Environment["TERM"] = "xterm-256color";
            psi.Environment["COLORTERM"] = "truecolor";
            psi.Environment["LLM_PROVIDER"] = "ollama-local";
            psi.Environment["OLLAMA_URL"] = $"http://127.0.0.1:{port}";
            psi.Environment["OLLAMA_MODEL"] = "beta";
            psi.ArgumentList.Add("-q");
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
            psi.ArgumentList.Add("/dev/null");

            using var proc = Process.Start(psi)!;
            try
            {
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

                async Task<bool> WaitForRawAsync(Func<string, bool> predicate, int timeoutMs = 15_000)
                {
                    var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                    while (DateTime.UtcNow < deadline)
                    {
                        string snap;
                        lock (outputLock)
                            snap = output.ToString();
                        if (predicate(snap))
                            return true;
                        var remaining = (int)Math.Max(10, (deadline - DateTime.UtcNow).TotalMilliseconds);
                        await signal.WaitAsync(Math.Min(remaining, 250), ct);
                    }
                    return false;
                }

                // Wait until InteractiveReplReader has enabled bracketed paste and is reading keys.
                var ready = await WaitForRawAsync(s => s.Contains("\x1b[?2004h", StringComparison.Ordinal));
                Assert.True(ready, "Timed out waiting for interactive REPL prompt.");

                await proc.StandardInput.WriteAsync("/exit");
                await proc.StandardInput.FlushAsync(ct);
                await Task.Delay(50, ct);
                await proc.StandardInput.WriteAsync("\r");
                await proc.StandardInput.FlushAsync(ct);

                using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                exitCts.CancelAfter(10_000);
                await proc.WaitForExitAsync(exitCts.Token);
                await stdoutTask;
                _ = await stderrTask;

                string rawOutput;
                lock (outputLock)
                    rawOutput = output.ToString();

                var plain = SessionHistoryReplay.SanitizeMultiline(rawOutput);
                var resumedIdx = plain.IndexOf("resumed · 1 turn", StringComparison.Ordinal);
                var interactiveIdx = plain.IndexOf("Interactive session", StringComparison.Ordinal);

                Assert.Equal(0, proc.ExitCode);
                Assert.True(resumedIdx >= 0, $"Expected resumed header in PTY output:\n{plain}");
                Assert.True(interactiveIdx > resumedIdx, $"Expected replay before Interactive session hint:\n{plain}");
                Assert.Contains("\x1b[48;2;10;31;58m", rawOutput, StringComparison.Ordinal);
                Assert.Contains("❯ Bump the version to 0.27.0", plain, StringComparison.Ordinal);
                Assert.Contains("Directory.Build.props", plain, StringComparison.Ordinal);
                Assert.Contains("git diff --stat", plain, StringComparison.Ordinal);
                Assert.Contains("exit 0", plain, StringComparison.Ordinal);
                Assert.Contains("Updated Directory.Build.props to 0.27.0.", plain, StringComparison.Ordinal);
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
            listener.Stop();
            await serving;
        }
    }

    private static int FreePort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }
}
