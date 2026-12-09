using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Real Linux PTY end-to-end regression for Finding #5: under <c>TERM=dumb</c> (plain REPL input,
/// no interactive ANSI editor), pressing Ctrl+C at the prompt must wake the blocked read, run
/// orderly shutdown (quiesce sub-agents, save <c>latest.json</c>), release the managed session's
/// <c>.lock</c> file, and exit cleanly rather than leaving the process and lock alive.
/// </summary>
public class PlainPtyShutdownTests
{
    private const string TagsJson =
        """{"models":[{"name":"alpha:latest","capabilities":["completion","tools"]}]}""";

    private const string ShowJson =
        """{"capabilities":["completion","tools"],"model_info":{"x.context_length":8192}}""";

    [Fact]
    public async Task LinuxPty_TermDumb_CtrlC_WithOwnedSessionLock_ExitsCleanlyAndReleasesLock()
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
        var serving = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch { return; }

                var body = context.Request.Url!.AbsolutePath == "/api/tags" ? TagsJson : ShowJson;
                var bytes = Encoding.UTF8.GetBytes(body);
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        }, ct);

        var tempRoot = Path.Combine(Path.GetTempPath(), "sharpcoder-dumb-pty-" + Guid.NewGuid().ToString("N"));
        var tempHome = Path.Combine(tempRoot, "home");
        var tempWork = Path.Combine(tempRoot, "work");
        Directory.CreateDirectory(tempHome);
        Directory.CreateDirectory(tempWork);
        try
        {
            static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";
            // Non-interactive test runners can inherit SIGINT=SIG_IGN; reset SIGINT to SIG_DFL
            // inside the PTY child so Ctrl+C behaves identically to an interactive user terminal.
            var command =
                $"stty rows 24 cols 80 && exec env --default-signal=INT dotnet {ShellQuote(cliDll)} " +
                $"--home {ShellQuote(tempHome)} --workdir {ShellQuote(tempWork)} " +
                $"--no-env-context --no-web-tools --sub-agents --new dumb-pty-session chat";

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
                         "LLM_MODEL", "GH_TOKEN", "GITHUB_TOKEN", "OLLAMA_API_KEY", "SHARPCODER_HOME",
                     })
            {
                psi.Environment.Remove(key);
            }

            psi.Environment["TERM"] = "dumb";
            psi.Environment["LLM_PROVIDER"] = "ollama-local";
            psi.Environment["OLLAMA_URL"] = $"http://127.0.0.1:{port}";
            psi.Environment["OLLAMA_MODEL"] = "alpha:latest";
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

                string Snapshot()
                {
                    lock (outputLock)
                        return output.ToString();
                }

                async Task WaitForAsync(string marker, TimeSpan timeout)
                {
                    var deadline = DateTimeOffset.UtcNow + timeout;
                    while (!Snapshot().Contains(marker, StringComparison.Ordinal))
                    {
                        var remaining = deadline - DateTimeOffset.UtcNow;
                        if (remaining <= TimeSpan.Zero)
                            Assert.Fail($"Timed out waiting for '{marker}'. Output:\n{Snapshot()}");
                        await signal.WaitAsync(remaining, ct);
                    }
                }

                // Wait until the plain REPL prompt is live and the managed session owns its .lock.
                await WaitForAsync("Interactive session", TimeSpan.FromSeconds(20));
                var sessionDir = Path.Combine(tempHome, "sessions", "dumb-pty-session");
                var lockPath = Path.Combine(sessionDir, ".lock");
                var latestPath = Path.Combine(sessionDir, "latest.json");
                Assert.True(File.Exists(lockPath), $"Expected live session lock at '{lockPath}'.");
                Assert.True(File.Exists(latestPath), $"Expected latest.json at '{latestPath}'.");

                // Send real Ctrl+C (ETX = 0x03) over the PTY while blocked in plain-input ReadReplLineAsync.
                await proc.StandardInput.BaseStream.WriteAsync(new byte[] { 0x03 }, ct);
                await proc.StandardInput.BaseStream.FlushAsync(ct);

                // Must exit cleanly without hanging!
                await proc.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
                await stdoutTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
                var stderr = await stderrTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

                var captured = Snapshot();
                Assert.Equal(0, proc.ExitCode);
                Assert.Contains("shutting down", captured, StringComparison.OrdinalIgnoreCase);
                Assert.False(File.Exists(lockPath), $"Session lock '{lockPath}' was left behind after Ctrl+C. stderr={stderr}");
                Assert.True(File.Exists(latestPath), "latest.json should remain persisted on disk.");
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
            try { await serving.WaitAsync(TimeSpan.FromSeconds(2), ct); } catch { }
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LinuxPty_TermDumb_CtrlC_WithLiveBackgroundSubAgent_QuiescesChildSavesAndReleasesLock()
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
        var childRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenChatBodies = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var stopServerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var serving = Task.Run(async () =>
        {
            while (listener.IsListening && !stopServerCts.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch { return; }

                // Handle each HTTP request concurrently so the child sub-agent's slow stream
                // does not block the parent's follow-up turn.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var path = context.Request.Url!.AbsolutePath;
                        if (path == "/api/tags")
                        {
                            await WriteResponseAsync(context, TagsJson, stopServerCts.Token);
                            return;
                        }
                        if (path == "/api/show")
                        {
                            await WriteResponseAsync(context, ShowJson, stopServerCts.Token);
                            return;
                        }

                        string requestBody;
                        using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                            requestBody = await reader.ReadToEndAsync(stopServerCts.Token);
                        seenChatBodies.Enqueue(requestBody.Length > 600 ? requestBody[..600] : requestBody);

                        if (requestBody.Contains("slow-background-child-task", StringComparison.Ordinal) &&
                            !requestBody.Contains("start_sub_agent", StringComparison.Ordinal))
                        {
                            // This is the background sub-agent's own request: hold it open until
                            // shutdown cancels it!
                            childRequestStarted.TrySetResult();
                            try
                            {
                                await Task.Delay(TimeSpan.FromSeconds(30), stopServerCts.Token);
                            }
                            catch (OperationCanceledException) { }
                            try { context.Response.Abort(); } catch { }
                            return;
                        }

                        if (!requestBody.Contains("\"role\":\"tool\"", StringComparison.Ordinal))
                        {
                            // Parent round 0: start the background sub-agent.
                            var toolCall =
                                """{"model":"alpha:latest","created_at":"2026-01-01T00:00:00Z","message":{"role":"assistant","content":"","tool_calls":[{"function":{"name":"start_sub_agent","arguments":{"task":"slow-background-child-task"}}}]},"done":false}""" + "\n" +
                                """{"model":"alpha:latest","created_at":"2026-01-01T00:00:00Z","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","prompt_eval_count":10,"eval_count":5}""" + "\n";
                            await WriteResponseAsync(context, toolCall, stopServerCts.Token, "application/x-ndjson");
                        }
                        else
                        {
                            // Parent round 1: return immediately to the REPL prompt while the child runs.
                            var reply =
                                """{"model":"alpha:latest","created_at":"2026-01-01T00:00:00Z","message":{"role":"assistant","content":"CHILD_LAUNCHED_READY"},"done":false}""" + "\n" +
                                """{"model":"alpha:latest","created_at":"2026-01-01T00:00:00Z","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","prompt_eval_count":12,"eval_count":4}""" + "\n";
                            await WriteResponseAsync(context, reply, stopServerCts.Token, "application/x-ndjson");
                        }
                    }
                    catch
                    {
                        try { context.Response.Abort(); } catch { }
                    }
                }, stopServerCts.Token);
            }
        }, ct);

        var tempRoot = Path.Combine(Path.GetTempPath(), "sharpcoder-dumb-child-pty-" + Guid.NewGuid().ToString("N"));
        var tempHome = Path.Combine(tempRoot, "home");
        var tempWork = Path.Combine(tempRoot, "work");
        Directory.CreateDirectory(tempHome);
        Directory.CreateDirectory(tempWork);
        try
        {
            static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";
            var command =
                $"stty rows 24 cols 80 && exec env --default-signal=INT dotnet {ShellQuote(cliDll)} " +
                $"--home {ShellQuote(tempHome)} --workdir {ShellQuote(tempWork)} " +
                $"--no-env-context --no-web-tools --sub-agents --confirm-tools never --new dumb-child-session chat";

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
                         "LLM_MODEL", "GH_TOKEN", "GITHUB_TOKEN", "OLLAMA_API_KEY", "SHARPCODER_HOME",
                     })
            {
                psi.Environment.Remove(key);
            }

            psi.Environment["TERM"] = "dumb";
            psi.Environment["LLM_PROVIDER"] = "ollama-local";
            psi.Environment["OLLAMA_URL"] = $"http://127.0.0.1:{port}";
            psi.Environment["OLLAMA_MODEL"] = "alpha:latest";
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

                string Snapshot()
                {
                    lock (outputLock)
                        return output.ToString();
                }

                async Task WaitForAsync(string marker, TimeSpan timeout)
                {
                    var deadline = DateTimeOffset.UtcNow + timeout;
                    while (!Snapshot().Contains(marker, StringComparison.Ordinal))
                    {
                        var remaining = deadline - DateTimeOffset.UtcNow;
                        if (remaining <= TimeSpan.Zero)
                            Assert.Fail($"Timed out waiting for '{marker}'. Output:\n{Snapshot()}");
                        await signal.WaitAsync(remaining, ct);
                    }
                }

                await WaitForAsync("Interactive session", TimeSpan.FromSeconds(20));

                // Launch a turn that starts a background sub-agent and returns to the prompt.
                var launchBytes = Encoding.UTF8.GetBytes("launch child\n");
                await proc.StandardInput.BaseStream.WriteAsync(launchBytes, ct);
                await proc.StandardInput.BaseStream.FlushAsync(ct);

                await WaitForAsync("CHILD_LAUNCHED_READY", TimeSpan.FromSeconds(20));
                try
                {
                    await childRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                }
                catch (TimeoutException)
                {
                    Assert.Fail("Child request never started. Output:\n" + Snapshot() +
                                "\nSeen bodies:\n" + string.Join("\n---\n", seenChatBodies));
                }

                // Wait until the parent turn completes and returns to the plain REPL prompt.
                await WaitForAsync("✓ Success", TimeSpan.FromSeconds(20));
                await childRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                // Give the REPL loop a brief moment to paint the next prompt (❯ ).
                await Task.Delay(150, ct);

                var sessionDir = Path.Combine(tempHome, "sessions", "dumb-child-session");
                var lockPath = Path.Combine(sessionDir, ".lock");
                var eventsPath = Path.Combine(sessionDir, "events.jsonl");
                Assert.True(File.Exists(lockPath), "Expected live session lock before Ctrl+C.");

                // Now send Ctrl+C at the plain prompt while the child sub-agent is STILL RUNNING!
                await proc.StandardInput.BaseStream.WriteAsync(new byte[] { 0x03 }, ct);
                await proc.StandardInput.BaseStream.FlushAsync(ct);

                try
                {
                    await proc.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(15), ct);
                }
                catch (TimeoutException)
                {
                    Assert.Fail("CLI did not exit after Ctrl+C with live child. Output:\n" + Snapshot());
                }
                await stdoutTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
                var stderr = await stderrTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

                var captured = Snapshot();
                Assert.Equal(0, proc.ExitCode);
                Assert.Contains("shutting down", captured, StringComparison.OrdinalIgnoreCase);
                Assert.False(File.Exists(lockPath), $"Session lock was left behind after Ctrl+C with live child. stderr={stderr}");
                var eventsText = await File.ReadAllTextAsync(eventsPath, ct);
                Assert.Contains("sub_agent_started", eventsText, StringComparison.Ordinal);
                Assert.Contains("sub_agent_completed", eventsText, StringComparison.Ordinal);
                Assert.True(File.Exists(Path.Combine(sessionDir, "latest.json")), "latest.json should be persisted on disk.");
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
            stopServerCts.Cancel();
            listener.Stop();
            try { await serving.WaitAsync(TimeSpan.FromSeconds(2), ct); } catch { }
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task WriteResponseAsync(
        HttpListenerContext context,
        string body,
        CancellationToken ct,
        string contentType = "application/json")
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Response.ContentType = contentType;
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes, ct);
        context.Response.Close();
    }

    private static int FreePort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }
}
