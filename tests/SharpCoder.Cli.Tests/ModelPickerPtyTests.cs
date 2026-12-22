using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// A real Linux PTY end-to-end test of the model picker: the actual CLI process runs under <c>script</c>, talks
/// to an in-process fake Ollama server (so nothing touches the network), and is driven with real key bytes.
/// </summary>
public class ModelPickerPtyTests
{
    private const string TagsJson =
        """{"models":[{"name":"alpha:latest","capabilities":["completion","tools"]},{"name":"beta:latest","capabilities":["completion","tools","thinking"]},{"name":"gamma:latest","capabilities":["completion","tools","thinking"]}]}""";

    private const string ShowJson =
        """{"capabilities":["completion","tools","thinking"],"thinking":{"values":["low","medium","high"]},"model_info":{"x.context_length":8192}}""";

    [Fact]
    public async Task LinuxPty_BareModel_OpensTheTree_EscCancels_AndAPickedModelAndLevelAreApplied_LeavingNoPickerOnScreen()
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

        var tempHome = Path.Combine(Path.GetTempPath(), "sharpcoder-picker-pty-" + Guid.NewGuid().ToString("N"));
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
            foreach (var key in new[]
                     {
                         "CI", "GITHUB_ACTIONS", "TF_BUILD", "SYSTEM_TEAMFOUNDATIONCOLLECTIONURI", "APPVEYOR", "BUILDKITE",
                         "CIRCLECI", "GITLAB_CI", "JENKINS_URL", "TEAMCITY_VERSION", "TRAVIS", "NO_COLOR", "CLICOLOR",
                         "LLM_MODEL", "GH_TOKEN", "GITHUB_TOKEN", "OLLAMA_API_KEY", "MISTRAL_API_KEY", "MISTRAL_API_URL", "MISTRAL_MODEL",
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

                async Task<string> WaitForAsync(Func<string, bool> predicate, string desc, int from = 0)
                {
                    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
                    while (true)
                    {
                        string snap;
                        lock (outputLock)
                            snap = output.ToString();
                        if (predicate(StripAnsi(snap[Math.Min(from, snap.Length)..])))
                            return snap;
                        if (stdoutTask.IsCompleted)
                            Assert.Fail($"PTY stdout closed before {desc}. Captured:\n{snap}");
                        var remaining = deadline - DateTime.UtcNow;
                        if (remaining <= TimeSpan.Zero)
                            Assert.Fail($"Timed out waiting for {desc}. Captured:\n{snap}");
                        await signal.WaitAsync(remaining, ct);
                    }
                }

                async Task SendAsync(string keys)
                {
                    await proc.StandardInput.WriteAsync(keys);
                    await proc.StandardInput.FlushAsync(ct);
                }

                int Length()
                {
                    lock (outputLock)
                        return output.Length;
                }

                string ScreenText()
                {
                    string all;
                    lock (outputLock)
                        all = output.ToString();
                    var screen = new InlineStatusBarPromptTests.MiniVtScreen(80, 24);
                    screen.Feed(all);
                    return screen.AllText();
                }

                // 1. Wait for the first prompt (the startup check already listed the fake server).
                await WaitForAsync(s => s.Contains("❯ ", StringComparison.Ordinal), "first prompt");

                // 2. Bare /model opens the picker: header, tree and key hint appear.
                var mark = Length();
                await SendAsync("/model\r");
                var opened = await WaitForAsync(
                    s => s.Contains("filter: _", StringComparison.Ordinal) && s.Contains("Enter pick", StringComparison.Ordinal),
                    "picker region", mark);
                var openedPlain = StripAnsi(opened[mark..]);
                Assert.Contains("ollama-local — 3 models", openedPlain, StringComparison.Ordinal);
                Assert.Contains("beta:latest   active", openedPlain, StringComparison.Ordinal);
                Assert.Contains(ModelPickerView.TrueColorHeaderBg, opened[mark..], StringComparison.Ordinal);
                Assert.Contains(ModelPickerView.TrueColorSelectBg, opened[mark..], StringComparison.Ordinal);

                // 3. A real Esc press cancels (no filter yet): the old model stays and the region is erased.
                mark = Length();
                await SendAsync("\u001b");
                await WaitForAsync(s => s.Contains("model unchanged: ", StringComparison.Ordinal), "cancel message", mark);
                await WaitForAsync(s => s.Contains("❯ ", StringComparison.Ordinal), "prompt after cancel", mark);
                var afterCancel = ScreenText();
                Assert.DoesNotContain("filter: ", afterCancel, StringComparison.Ordinal);
                Assert.DoesNotContain("Enter pick", afterCancel, StringComparison.Ordinal);

                // 4. Open again, type a filter, pick gamma, move to 'low' in the reasoning step, apply.
                mark = Length();
                await SendAsync("/model\r");
                await WaitForAsync(s => s.Contains("filter: _", StringComparison.Ordinal), "picker reopened", mark);
                await SendAsync("gam");
                await WaitForAsync(s => s.Contains("filter: gam_", StringComparison.Ordinal), "typed filter", mark);
                await SendAsync("\r");
                await WaitForAsync(s => s.Contains("gamma:latest' — reasoning", StringComparison.Ordinal) ||
                                        s.Contains("ollama-local/gamma:latest — reasoning (current: provider default)", StringComparison.Ordinal),
                    "reasoning step", mark);
                await SendAsync("\u001b[B\u001b[B"); // two real Down arrows: default → none → low
                await SendAsync("\r");
                var applied = await WaitForAsync(
                    s => s.Contains("model: ollama-local/gamma:latest · reasoning: low", StringComparison.Ordinal),
                    "model and level applied", mark);
                await WaitForAsync(s => s.Contains("❯ ", StringComparison.Ordinal), "prompt after apply", mark);

                var finalScreen = ScreenText();
                Assert.DoesNotContain("filter: ", finalScreen, StringComparison.Ordinal);
                Assert.DoesNotContain("Enter apply", finalScreen, StringComparison.Ordinal);
                Assert.Contains("model: ollama-local/gamma:latest · reasoning: low", finalScreen, StringComparison.Ordinal);
                Assert.DoesNotContain("unknown command", applied, StringComparison.OrdinalIgnoreCase);

                // 5. Ctrl+D on the empty prompt exits cleanly: the picker never left Ctrl+C-as-input switched on.
                await SendAsync("\u0004");
                proc.StandardInput.Close();
                using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                exitCts.CancelAfter(TimeSpan.FromSeconds(20));
                await proc.WaitForExitAsync(exitCts.Token);
                await stdoutTask;
                var stderr = await stderrTask;
                Assert.True(proc.ExitCode == 0, $"PTY CLI failed ({proc.ExitCode}): {stderr}");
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
            if (Directory.Exists(tempHome))
                Directory.Delete(tempHome, recursive: true);
        }
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
