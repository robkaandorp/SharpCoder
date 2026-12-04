using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder;
using SharpCoder.SubAgents;
using SharpCoder.Tools;

namespace SharpCoder.Tests;

public sealed class SandboxFoundationTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _workDir;
    private readonly string _outsideDir;

    public SandboxFoundationTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), $"sharpcoder-sandbox-tests-{Guid.NewGuid():N}");
        _workDir = Path.Combine(_rootDir, "work");
        _outsideDir = Path.Combine(_rootDir, "outside");
        Directory.CreateDirectory(_workDir);
        Directory.CreateDirectory(_outsideDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir))
                Directory.Delete(_rootDir, recursive: true);
        }
        catch (Exception)
        {
            // Best-effort temp cleanup.
        }
    }

    // ------------------------------------------------------------------
    // PathSafety: virtual workdir translation
    // ------------------------------------------------------------------

    [Fact]
    public void PathSafety_VirtualWorkDirectory_MapsContainerPathIntoHostWorkDir()
    {
        var resolved = PathSafety.ResolveWithinRoot(_workDir, "/workspace/src/Program.cs", "/workspace");

        Assert.Equal(Path.GetFullPath(Path.Combine(_workDir, "src", "Program.cs")), resolved);
    }

    [Fact]
    public void PathSafety_VirtualWorkDirectory_MapsRootExactPath()
    {
        var resolved = PathSafety.ResolveWithinRoot(_workDir, "/workspace", "/workspace");

        Assert.Equal(Path.GetFullPath(_workDir), resolved);
    }

    [Fact]
    public void PathSafety_VirtualWorkDirectory_RejectsTraversalOutOfVirtualRoot()
    {
        var resolved = PathSafety.ResolveWithinRoot(_workDir, "/workspace/../etc/passwd", "/workspace");

        Assert.Null(resolved);
    }

    [Fact]
    public void PathSafety_VirtualWorkDirectory_RejectsOtherAbsolutePosixPath()
    {
        var resolved = PathSafety.ResolveWithinRoot(_workDir, "/etc/passwd", "/workspace");

        Assert.Null(resolved);
    }

    [Fact]
    public void PathSafety_VirtualWorkDirectory_RejectsPrefixSiblingPath()
    {
        var resolved = PathSafety.ResolveWithinRoot(_workDir, "/workspace-evil/secret.txt", "/workspace");

        Assert.Null(resolved);
    }

    [Fact]
    public async Task FileTools_WithVirtualWorkDirectory_ReadsAndGlobsContainerPaths()
    {
        var ct = TestContext.Current.CancellationToken;
        var subDir = Path.Combine(_workDir, "src");
        Directory.CreateDirectory(subDir);
        var filePath = Path.Combine(subDir, "hello.txt");
        await File.WriteAllTextAsync(filePath, "hello sandbox\n", ct);

        var tools = new FileTools(_workDir, "/workspace");

        var read = await tools.read_file("/workspace/src/hello.txt", ct: ct);
        Assert.Contains("hello sandbox", read);

        var globResult = tools.glob("/workspace/src/*.txt");
        Assert.Contains("hello.txt", globResult);

        var escaped = await tools.read_file("/etc/passwd", ct: ct);
        Assert.Contains("escapes the work directory", escaped);
    }

    // ------------------------------------------------------------------
    // PathSafety & FileTools: symlink / reparse point containment
    // ------------------------------------------------------------------

    [Fact]
    public async Task FileTools_EscapingDirectorySymlink_IsRejectedForReadWriteGlobAndGrep()
    {
        var ct = TestContext.Current.CancellationToken;
        var secretFile = Path.Combine(_outsideDir, "secret.txt");
        await File.WriteAllTextAsync(secretFile, "TOP_SECRET_MARKER\n", ct);

        var linkDir = Path.Combine(_workDir, "escape-link");
        if (!TryCreateDirectoryLink(linkDir, _outsideDir))
        {
            // Some Windows environments without Developer Mode or elevation cannot create symlinks;
            // skip cleanly rather than failing spuriously when OS policy refuses link creation.
            return;
        }

        Assert.Null(PathSafety.ResolveWithinRoot(_workDir, Path.Combine("escape-link", "secret.txt")));

        var tools = new FileTools(_workDir);

        var readResult = await tools.read_file("escape-link/secret.txt", ct: ct);
        Assert.Contains("escapes the work directory", readResult);

        var writeResult = await tools.write_file("escape-link/pwned.txt", "bad", ct);
        Assert.Contains("escapes the work directory", writeResult);
        Assert.False(File.Exists(Path.Combine(_outsideDir, "pwned.txt")));

        var globResult = tools.glob("**/*.txt");
        Assert.DoesNotContain("secret.txt", globResult);

        var grepResult = await tools.grep("TOP_SECRET_MARKER", ct: ct);
        Assert.DoesNotContain("TOP_SECRET_MARKER", grepResult);
    }

    [Fact]
    public async Task FileTools_InternalSymlinkWithinWorkDir_IsStillAllowed()
    {
        var ct = TestContext.Current.CancellationToken;
        var realDir = Path.Combine(_workDir, "real");
        Directory.CreateDirectory(realDir);
        var targetFile = Path.Combine(realDir, "inside.txt");
        await File.WriteAllTextAsync(targetFile, "inside content\n", ct);

        var linkDir = Path.Combine(_workDir, "alias");
        if (!TryCreateDirectoryLink(linkDir, realDir))
            return;

        var resolved = PathSafety.ResolveWithinRoot(_workDir, Path.Combine("alias", "inside.txt"));
        Assert.NotNull(resolved);

        var tools = new FileTools(_workDir);
        var readResult = await tools.read_file("alias/inside.txt", ct: ct);
        Assert.Contains("inside content", readResult);
    }

    // ------------------------------------------------------------------
    // BashTools + ICommandExecutor
    // ------------------------------------------------------------------

    [Fact]
    public async Task BashTools_WithCommandExecutor_DelegatesExecutionAndPublishesMetrics()
    {
        var fake = new FakeCommandExecutor(
            "/bin/bash (docker: test-image)",
            (req, _) => Task.FromResult(new CommandExecutionResult
            {
                ExitCode = 0,
                StandardOutput = $"ran: {req.Command} (timeout={req.TimeoutMs})",
                StandardError = string.Empty,
            }));

        var bash = new BashTools(
            _workDir,
            timeoutMs: 30_000,
            logger: null,
            shellPathOverride: null,
            shellArgsFormat: null,
            shell: ShellPreference.Auto,
            protectHomeDirectory: true,
            commandExecutor: fake);

        Assert.Equal("/bin/bash (docker: test-image)", bash.ResolvedShellDescription);

        var transcript = await bash.execute_bash_command("echo hi", CancellationToken.None, 45_000);

        Assert.Single(fake.Requests);
        Assert.Equal("echo hi", fake.Requests[0].Command);
        Assert.Equal(45_000, fake.Requests[0].TimeoutMs);
        Assert.Contains("ran: echo hi (timeout=45000)", transcript);
        Assert.Contains("--- EXIT CODE: 0 ---", transcript);
    }

    [Fact]
    public async Task BashTools_WithCommandExecutor_StillEnforcesHomeGuardAndStreamCap()
    {
        var oversized = new string('A', BashTools.MaxStreamOutputChars + 5_000);
        var fake = new FakeCommandExecutor(
            "/bin/bash (docker: test-image)",
            (_, _) => Task.FromResult(new CommandExecutionResult
            {
                ExitCode = 0,
                StandardOutput = oversized,
            }));

        var bash = new BashTools(
            _workDir,
            timeoutMs: 30_000,
            logger: null,
            shellPathOverride: null,
            shellArgsFormat: null,
            shell: ShellPreference.Auto,
            protectHomeDirectory: true,
            commandExecutor: fake);

        var refused = await bash.execute_bash_command("rm -rf ~", CancellationToken.None);
        Assert.Contains("Refused", refused, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fake.Requests);

        var capped = await bash.execute_bash_command("echo big", CancellationToken.None);
        Assert.Contains("--- OUTPUT CAPPED: HEAD ---", capped);
        Assert.Contains("--- OUTPUT CAPPED: TAIL ---", capped);
    }

    [Fact]
    public async Task BashTools_WithCommandExecutor_FormatsTimeoutAndPropagatesCancellation()
    {
        var fake = new FakeCommandExecutor(
            "/bin/bash (docker: test-image)",
            (req, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(new CommandExecutionResult
                {
                    TimedOut = true,
                    StandardOutput = "partial",
                    DiagnosticNote = "In-container process group terminated.",
                });
            });

        var bash = new BashTools(
            _workDir,
            timeoutMs: 5_000,
            logger: null,
            shellPathOverride: null,
            shellArgsFormat: null,
            shell: ShellPreference.Auto,
            protectHomeDirectory: true,
            commandExecutor: fake);

        var timedOut = await bash.execute_bash_command("sleep 60", CancellationToken.None, 2_000);
        Assert.Contains("Command timed out after 2000ms.", timedOut);
        Assert.Contains("partial", timedOut);
        Assert.Contains("In-container process group terminated.", timedOut);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => bash.execute_bash_command("echo never", cts.Token));
    }

    // ------------------------------------------------------------------
    // SubAgentManager inheritance
    // ------------------------------------------------------------------

    [Fact]
    public async Task SubAgentManager_InheritsSandboxExecutorAndVirtualWorkDirectoryImmutably()
    {
        var executor = new FakeCommandExecutor(
            "/bin/bash (docker: alpine)",
            (_, _) => Task.FromResult(new CommandExecutionResult { ExitCode = 0, StandardOutput = "ok" }));

        var parentOptions = new AgentOptions
        {
            WorkDirectory = _workDir,
            VirtualWorkDirectory = "/workspace",
            EnableBash = true,
            BashCommandExecutor = executor,
            SubAgents = new SubAgentOptions
            {
                DefaultEnableBash = true,
            },
        };

        var client = new SimpleTextChatClient("done");
        await using var manager = new SubAgentManager(parentOptions.SubAgents, client, parentOptions);

        // Mutate parent options after construction to verify creation-time snapshot immutability.
        parentOptions.BashCommandExecutor = null;
        parentOptions.VirtualWorkDirectory = null;

        AgentOptions? capturedChildOptions = null;
        manager.OnSubAgentOptionsCreated = opts => capturedChildOptions = opts;

        var ct = TestContext.Current.CancellationToken;
        var started = await manager.StartAsync(new SubAgentRequest { Task = "check", EnableBash = true }, ct);
        await manager.AwaitAsync([started.Id], ct);

        Assert.NotNull(capturedChildOptions);
        Assert.Same(executor, capturedChildOptions!.BashCommandExecutor);
        Assert.Equal("/workspace", capturedChildOptions.VirtualWorkDirectory);
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception)
        {
            // Fallback to a Windows NTFS junction via cmd mklink /J (works without admin rights).
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    });
                    p?.WaitForExit(5000);
                    return p is not null && p.ExitCode == 0 && Directory.Exists(linkPath);
                }
                catch (Exception)
                {
                    return false;
                }
            }
            return false;
        }
    }

    private sealed class FakeCommandExecutor(
        string shellDescription,
        Func<CommandExecutionRequest, CancellationToken, Task<CommandExecutionResult>> handler) : ICommandExecutor
    {
        public List<CommandExecutionRequest> Requests { get; } = [];

        public string ShellDescription => shellDescription;

        public Task<CommandExecutionResult> ExecuteAsync(CommandExecutionRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return handler(request, ct);
        }
    }

    private sealed class SimpleTextChatClient(string reply) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, reply);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
