using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Real Linux PTY end-to-end test of mid-turn <c>ask_user</c> during <c>sharpcoder run</c>: the
/// compiled CLI runs under <c>script</c>, talks to an in-process fake Ollama server that issues an
/// <c>ask_user</c> <c>single_select</c> tool call, receives real arrow/Enter key bytes over the PTY,
/// sends the structured JSON answer back to the fake Ollama server, and exits cleanly.
/// </summary>
public class UserQuestionPtyTests
{
    private const string TagsJson =
        """{"models":[{"name":"beta:latest","capabilities":["completion","tools"]}]}""";

    private const string ShowJson =
        """{"capabilities":["completion","tools"],"model_info":{"x.context_length":8192}}""";

    [Fact]
    public async Task LinuxPty_RunCommand_AskUserSingleSelect_ArrowDownEnter_ReturnsJsonToModelAndCleansUp()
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

        var chatCalls = 0;
        var secondChatBody = string.Empty;
        var serving = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch { return; }

                var path = context.Request.Url!.AbsolutePath;
                string body;
                string contentType = "application/json";

                if (path == "/api/tags")
                {
                    body = TagsJson;
                }
                else if (path == "/api/show")
                {
                    body = ShowJson;
                }
                else if (path == "/api/chat")
                {
                    using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                    var reqBody = await reader.ReadToEndAsync();
                    var callNum = Interlocked.Increment(ref chatCalls);
                    contentType = "application/x-ndjson";
                    if (callNum == 1)
                    {
                        body =
                            """{"model":"beta","created_at":"2026-01-01T00:00:00Z","message":{"role":"assistant","content":"","tool_calls":[{"function":{"name":"ask_user","arguments":{"type":"single_select","title":"Storage backend","question":"Which **storage** backend should we use?","options":[{"id":"sqlite","label":"SQLite","description":"Embedded file store"},{"id":"redis","label":"Redis","description":"Network cache"}],"allowOther":false}}}]},"done":false}""" + "\n" +
                            """{"model":"beta","created_at":"2026-01-01T00:00:00Z","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop"}""" + "\n";
                    }
                    else
                    {
                        secondChatBody = reqBody;
                        body =
                            """{"model":"beta","created_at":"2026-01-01T00:00:00Z","message":{"role":"assistant","content":"Configured Redis as requested."},"done":true,"done_reason":"stop"}""" + "\n";
                    }
                }
                else
                {
                    body = "{}";
                }

                var bytes = Encoding.UTF8.GetBytes(body);
                context.Response.ContentType = contentType;
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        }, ct);

        var tempHome = Path.Combine(Path.GetTempPath(), "sharpcoder-ask-pty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempHome);
        try
        {
            static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";
            var command =
                $"stty rows 24 cols 80 && exec dotnet {ShellQuote(cliDll)} " +
                $"--home {ShellQuote(tempHome)} --no-session-history --no-env-context run \"configure cache\"";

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

                static string StripAnsi(string text)
                    => System.Text.RegularExpressions.Regex.Replace(text, "\u001b\\[[0-9;?]*[ -/]*[@-~]", string.Empty);

                async Task<bool> WaitForAsync(Func<string, bool> predicate, int timeoutMs = 15_000)
                {
                    var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                    while (DateTime.UtcNow < deadline)
                    {
                        string snap;
                        lock (outputLock)
                            snap = StripAnsi(output.ToString());
                        if (predicate(snap))
                            return true;
                        var remaining = deadline - DateTime.UtcNow;
                        if (remaining <= TimeSpan.Zero)
                            break;
                        await signal.WaitAsync(remaining, ct);
                    }
                    return false;
                }

                // Wait for the question panel and interactive selector to appear.
                var sawQuestion = await WaitForAsync(s =>
                    s.Contains("Storage backend", StringComparison.Ordinal) &&
                    s.Contains("SQLite", StringComparison.Ordinal) &&
                    s.Contains("Redis", StringComparison.Ordinal));
                Assert.True(sawQuestion, "Timed out waiting for ask_user question panel. Output:\n" + StripAnsi(output.ToString()));

                // Send Down Arrow (\x1b[B) then Enter (\r) to pick Redis.
                await proc.StandardInput.WriteAsync("\u001b[B");
                await proc.StandardInput.FlushAsync(ct);
                await Task.Delay(80, ct);
                await proc.StandardInput.WriteAsync("\r");
                await proc.StandardInput.FlushAsync(ct);

                var sawFinal = await WaitForAsync(s => s.Contains("Configured Redis as requested.", StringComparison.Ordinal));
                Assert.True(sawFinal, "Timed out waiting for final response after answering question. Output:\n" + StripAnsi(output.ToString()));

                await proc.WaitForExitAsync(ct);
                await stdoutTask;
                var stderr = await stderrTask;
                Assert.Equal(0, proc.ExitCode);

                var plain = StripAnsi(output.ToString());
                Assert.Contains("Question", plain);
                Assert.Contains("Storage backend", plain);
                Assert.Contains("Redis", plain);
                Assert.Contains("Configured Redis as requested.", plain);

                // Verify the second /api/chat request received the structured JSON tool result.
                Assert.Contains("redis", secondChatBody, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("answered", secondChatBody, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(2, chatCalls);
                _ = stderr;
            }
            finally
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
        }
        finally
        {
            listener.Stop();
            await serving;
            try { Directory.Delete(tempHome, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LinuxPty_RunCommand_AskUserMultilineText_CtrlJInsertsNewline_AndHardwareCursorStaysHidden()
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

        var chatCalls = 0;
        var secondChatBody = string.Empty;
        var serving = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch { return; }

                var path = context.Request.Url!.AbsolutePath;
                string body;
                string contentType = "application/json";

                if (path == "/api/tags")
                {
                    body = TagsJson;
                }
                else if (path == "/api/show")
                {
                    body = ShowJson;
                }
                else if (path == "/api/chat")
                {
                    using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                    var reqBody = await reader.ReadToEndAsync();
                    var callNum = Interlocked.Increment(ref chatCalls);
                    contentType = "application/x-ndjson";
                    if (callNum == 1)
                    {
                        body =
                            """{"model":"beta","created_at":"2026-01-01T00:00:00Z","message":{"role":"assistant","content":"","tool_calls":[{"function":{"name":"ask_user","arguments":{"type":"text","title":"Release notes","question":"Enter multiline notes","multiline":true}}}]},"done":false}""" + "\n" +
                            """{"model":"beta","created_at":"2026-01-01T00:00:00Z","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop"}""" + "\n";
                    }
                    else
                    {
                        secondChatBody = reqBody;
                        body =
                            """{"model":"beta","created_at":"2026-01-01T00:00:00Z","message":{"role":"assistant","content":"Saved your multiline notes."},"done":true,"done_reason":"stop"}""" + "\n";
                    }
                }
                else
                {
                    body = "{}";
                }

                var bytes = Encoding.UTF8.GetBytes(body);
                context.Response.ContentType = contentType;
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        }, ct);

        var tempHome = Path.Combine(Path.GetTempPath(), "sharpcoder-ask-pty-ml-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempHome);
        try
        {
            static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";
            var command =
                $"stty rows 24 cols 80 && exec dotnet {ShellQuote(cliDll)} " +
                $"--home {ShellQuote(tempHome)} --no-session-history --no-env-context run \"collect notes\"";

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

                static string StripAnsi(string text)
                    => System.Text.RegularExpressions.Regex.Replace(text, "\u001b\\[[0-9;?]*[ -/]*[@-~]", string.Empty);

                async Task<bool> WaitForAsync(Func<string, bool> predicate, int timeoutMs = 15_000)
                {
                    var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                    while (DateTime.UtcNow < deadline)
                    {
                        string snap;
                        lock (outputLock)
                            snap = StripAnsi(output.ToString());
                        if (predicate(snap))
                            return true;
                        var remaining = deadline - DateTime.UtcNow;
                        if (remaining <= TimeSpan.Zero)
                            break;
                        await signal.WaitAsync(remaining, ct);
                    }
                    return false;
                }

                var sawQuestion = await WaitForAsync(s =>
                    s.Contains("Release notes", StringComparison.Ordinal) &&
                    s.Contains("Shift+Enter/Ctrl+J newline", StringComparison.Ordinal));
                Assert.True(sawQuestion, "Timed out waiting for multiline ask_user prompt. Output:\n" + StripAnsi(output.ToString()));

                // Send "line1", Ctrl+J (0x0A = '\n'), "line2", Enter (0x0D = '\r') with brief pauses
                // so ConsoleReplKeySource treats them as live keystrokes rather than a burst paste.
                foreach (var chunk in new[] { "line1", "\n", "line2", "\r" })
                {
                    await proc.StandardInput.WriteAsync(chunk);
                    await proc.StandardInput.FlushAsync(ct);
                    await Task.Delay(80, ct);
                }

                var sawFinal = await WaitForAsync(s => s.Contains("Saved your multiline notes.", StringComparison.Ordinal));
                Assert.True(sawFinal, "Timed out waiting for final response after multiline answer. Output:\n" + StripAnsi(output.ToString()));

                await proc.WaitForExitAsync(ct);
                await stdoutTask;
                var stderr = await stderrTask;
                Assert.Equal(0, proc.ExitCode);

                // Verify the raw ANSI stream did NOT show the hardware cursor while the rich prompt was active.
                var raw = output.ToString();
                var panelIdx = raw.IndexOf("Release notes", StringComparison.Ordinal);
                var finalIdx = raw.IndexOf("Saved your multiline notes.", StringComparison.Ordinal);
                Assert.True(panelIdx >= 0 && finalIdx > panelIdx);
                var promptSegment = raw[panelIdx..finalIdx];
                Assert.DoesNotContain("\x1b[?25h", promptSegment, StringComparison.Ordinal);

                // Verify the second /api/chat request received both lines joined by '\n'.
                using var chatDoc = System.Text.Json.JsonDocument.Parse(secondChatBody);
                var toolContent = chatDoc.RootElement.GetProperty("messages").EnumerateArray()
                    .First(m => m.GetProperty("role").GetString() == "tool")
                    .GetProperty("content").GetString();
                Assert.NotNull(toolContent);
                using var outerDoc = System.Text.Json.JsonDocument.Parse(toolContent!);
                var answerWire = outerDoc.RootElement.ValueKind switch
                {
                    System.Text.Json.JsonValueKind.String => outerDoc.RootElement.GetString()!,
                    System.Text.Json.JsonValueKind.Object when outerDoc.RootElement.TryGetProperty("Result", out var res)
                        || outerDoc.RootElement.TryGetProperty("result", out res)
                        => res.ValueKind == System.Text.Json.JsonValueKind.String ? res.GetString()! : res.GetRawText(),
                    _ => toolContent!,
                };
                var footerIdx = answerWire.LastIndexOf("\n[took ", StringComparison.Ordinal);
                Assert.True(footerIdx > 0, $"Expected projected runtime footer in tool payload: {answerWire}");
                Assert.EndsWith("]", answerWire[(footerIdx + 1)..], StringComparison.Ordinal);
                var answerJson = answerWire[..footerIdx];
                using var answerDoc = System.Text.Json.JsonDocument.Parse(answerJson);
                Assert.True(answerDoc.RootElement.TryGetProperty("status", out var statusProp), $"Unexpected tool payload: {toolContent}");
                Assert.Equal("answered", statusProp.GetString());
                Assert.Equal("line1\nline2", answerDoc.RootElement.GetProperty("value").GetString());
                Assert.Equal(2, chatCalls);
                _ = stderr;
            }
            finally
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
        }
        finally
        {
            listener.Stop();
            await serving;
            try { Directory.Delete(tempHome, recursive: true); } catch { }
        }
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }
}
