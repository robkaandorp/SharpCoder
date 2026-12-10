using System.Runtime.CompilerServices;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests.Ssh;

public sealed class SshAuthorizationGateTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _homeDir;
    private readonly string _sshDir;

    public SshAuthorizationGateTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sc-auth-{Guid.NewGuid():N}");
        _homeDir = Path.Combine(_tempDir, "home");
        _sshDir = Path.Combine(_tempDir, "ssh");
        Directory.CreateDirectory(_homeDir);
        Directory.CreateDirectory(_sshDir);
        SessionPermissions.CreateDirectory(_homeDir, _homeDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private async Task<(SshConnectionManager Manager, FakeSession Session)> CreateConnectedManagerAsync(
        SshAccessMode mode = SshAccessMode.Confirm,
        bool globalReadOnly = false,
        bool sftpAvailable = true,
        bool supportsPosixRename = true)
    {
        var cfg = new SshConfigParser(Path.Combine(_sshDir, "config"), _sshDir, _tempDir);
        var kh = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var agent = new OpenSshAgentClient(null);
        var prompter = new TerminalSshAuthPrompter(new TestConsole(), () => false, useNativeConsoleControl: false);
        var transport = new FakeTransport(sftpAvailable, supportsPosixRename);
        var mgr = new SshConnectionManager(transport, cfg, kh, agent, prompter, globalReadOnly);
        var res = await mgr.ConnectAsync(
            new SshConnectSpec("rob@prod", RequestedMode: mode),
            TestContext.Current.CancellationToken);
        Assert.True(res.Succeeded, res.ErrorMessage);
        return (mgr, transport.LastSession!);
    }

    private static IDisposable EnterActiveSlot(SshTurnChannel channel, string toolName, string callId = "c1")
    {
        channel.BeginToolCall(new ToolCallUpdate { Name = toolName, CallId = callId });
        var prev = SshTurnContext.EnterTurn(channel);
        return new ScopeExit(() =>
        {
            SshTurnContext.ExitTurn(prev);
            channel.CompleteToolCall(new ToolCallUpdate { Name = toolName, CallId = callId });
        });
    }

    [Fact]
    public async Task SubAgentCalls_AreUnconditionallyDeniedWithoutPrompting()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, _) = await CreateConnectedManagerAsync(SshAccessMode.Full);
        await using var _ = mgr;

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Never);
        var sshPrompter = new ScriptedSshPrompter(canPrompt: true, 'y');
        var gate = new SshAuthorizationGate(localPolicy, mgr, new TestConsole(), sshPrompter, confirmToolsFromExplicitCli: true);

        var ch = new SshTurnChannel();
        using var __ = EnterActiveSlot(ch, "ssh_exec");

        var decision = await gate.AuthorizeSshAsync(
            "ssh_exec",
            new Dictionary<string, object?> { ["command"] = "id" },
            subAgentId: "sub-1",
            ct);

        Assert.False(decision.IsAllowed);
        Assert.Equal(0, sshPrompter.SingleKeyCount);
    }

    [Fact]
    public async Task ConfirmMode_AlwaysPromptsEvenWithCliNever_OmitsAlways_AndFailsClosedNonInteractive()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, _) = await CreateConnectedManagerAsync(SshAccessMode.Confirm);
        await using var _ = mgr;

        // 1. Non-interactive fails closed even under ToolConfirmationMode.Never + explicitCli!
        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Never);
        var nonInteractivePrompter = new ScriptedSshPrompter(canPrompt: false, 'y');
        var nonIntGate = new SshAuthorizationGate(localPolicy, mgr, new TestConsole(), nonInteractivePrompter, confirmToolsFromExplicitCli: true);

        var ch = new SshTurnChannel();
        using (EnterActiveSlot(ch, "ssh_exec"))
        {
            var denied = await nonIntGate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, null, ct);
            Assert.False(denied.IsAllowed);
        }

        // 2. Interactive confirm prompts even under ToolConfirmationMode.Never, and pressing 'a' is rejected (default 'n')!
        var interactivePrompter = new ScriptedSshPrompter(canPrompt: true, 'a', 'y');
        var console = new TestConsole();
        var intGate = new SshAuthorizationGate(localPolicy, mgr, console, interactivePrompter, confirmToolsFromExplicitCli: true);

        using (EnterActiveSlot(ch, "ssh_exec", "c2"))
        {
            // 'a' is not in ConfirmKeys -> treated as 'n' (denied)!
            var d1 = await intGate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, null, ct);
            Assert.False(d1.IsAllowed);
        }
        using (EnterActiveSlot(ch, "ssh_exec", "c3"))
        {
            var d2 = await intGate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, null, ct);
            Assert.True(d2.IsAllowed);
        }
        Assert.Equal(2, interactivePrompter.SingleKeyCount);
    }

    [Fact]
    public async Task FullMode_NonInteractiveRequiresExplicitCliNever_NotYamlNeverOrAuto()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, _) = await CreateConnectedManagerAsync(SshAccessMode.Full);
        await using var _ = mgr;

        var ch = new SshTurnChannel();
        var nonIntPrompter = new ScriptedSshPrompter(canPrompt: false);

        // YAML confirm-tools: never -> ToolConfirmationMode.Never, confirmToolsFromExplicitCli: false -> MUST FAIL CLOSED!
        var yamlPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Never);
        var yamlGate = new SshAuthorizationGate(yamlPolicy, mgr, new TestConsole(), nonIntPrompter, confirmToolsFromExplicitCli: false);
        using (EnterActiveSlot(ch, "ssh_exec", "c1"))
        {
            Assert.False((await yamlGate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, null, ct)).IsAllowed);
        }

        // Redirected Auto -> fails closed!
        var autoPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Auto);
        var autoGate = new SshAuthorizationGate(autoPolicy, mgr, new TestConsole(), nonIntPrompter, confirmToolsFromExplicitCli: false);
        using (EnterActiveSlot(ch, "ssh_exec", "c2"))
        {
            Assert.False((await autoGate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, null, ct)).IsAllowed);
        }

        // Explicit CLI -y -> allowed!
        var cliGate = new SshAuthorizationGate(yamlPolicy, mgr, new TestConsole(), nonIntPrompter, confirmToolsFromExplicitCli: true);
        using (EnterActiveSlot(ch, "ssh_exec", "c3"))
        {
            Assert.True((await cliGate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, null, ct)).IsAllowed);
        }
    }

    [Fact]
    public async Task FullMode_BlanketGrantIsScopedToGenerationAndSession_AndStopAllTakesPrecedence()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, _) = await CreateConnectedManagerAsync(SshAccessMode.Full);
        await using var _ = mgr;

        var currentSessionId = "sess-1";
        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Always);
        var prompter = new ScriptedSshPrompter(canPrompt: true, 'a', 's');
        var gate = new SshAuthorizationGate(
            localPolicy, mgr, new TestConsole(), prompter,
            confirmToolsFromExplicitCli: false,
            activeSessionIdProvider: () => currentSessionId);

        var ch = new SshTurnChannel();

        // First call: 'a' grants blanket approval for (gen1, sess-1)
        using (EnterActiveSlot(ch, "ssh_exec", "c1"))
            Assert.True((await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, null, ct)).IsAllowed);

        // Second call in same generation + session: allowed without prompting!
        using (EnterActiveSlot(ch, "ssh_exec", "c2"))
            Assert.True((await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "pwd" }, null, ct)).IsAllowed);
        Assert.Equal(1, prompter.SingleKeyCount);

        // Switch session -> blanket grant MUST NOT carry over! Next call prompts, and 's' triggers global stop-all!
        currentSessionId = "sess-2";
        using (EnterActiveSlot(ch, "ssh_exec", "c3"))
            Assert.False((await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "ls" }, null, ct)).IsAllowed);
        Assert.Equal(2, prompter.SingleKeyCount);

        // Switch back to sess-1 AND test local write_file: stop-all MUST override both!
        currentSessionId = "sess-1";
        using (EnterActiveSlot(ch, "ssh_exec", "c4"))
            Assert.False((await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "ls" }, null, ct)).IsAllowed);
        Assert.False((await localPolicy.AuthorizeWithAnswerAsync("write_file", ToolConfirmationAnswer.Yes, ct)).IsAllowed);
    }

    [Fact]
    public async Task ExecCommandExceedingPreviewCap_IsRefusedWithoutSilentTruncation_AndControlsRenderVisibly()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, _) = await CreateConnectedManagerAsync(SshAccessMode.Confirm);
        await using var _ = mgr;

        var console = new TestConsole();
        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Always);
        var prompter = new ScriptedSshPrompter(canPrompt: true, 'y');
        var gate = new SshAuthorizationGate(localPolicy, mgr, console, prompter, confirmToolsFromExplicitCli: false);

        var ch = new SshTurnChannel();

        // > 16 KiB command -> refused without prompting!
        using (EnterActiveSlot(ch, "ssh_exec", "c1"))
        {
            var oversized = new string('x', SshAuthorizationGate.MaxExecPreviewChars + 1);
            var denied = await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = oversized }, null, ct);
            Assert.False(denied.IsAllowed);
            Assert.Equal(0, prompter.SingleKeyCount);
        }

        // Control chars in command -> rendered visibly in preview panel!
        using (EnterActiveSlot(ch, "ssh_exec", "c2"))
        {
            var ctrlCmd = "echo \x1b[31mhi\u202e";
            var ok = await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = ctrlCmd }, null, ct);
            Assert.True(ok.IsAllowed);
            Assert.Contains("\\x1b", console.Output, StringComparison.Ordinal);
            Assert.Contains("\\u202e", console.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ModeChangedDuringApprovalPrompt_RefusesAtPostPromptLivenessCheck()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, _) = await CreateConnectedManagerAsync(SshAccessMode.Confirm);
        await using var _ = mgr;

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Always);
        var prompter = new CallbackSshPrompter(async () =>
        {
            // Simulate human switching SSH mode to ReadOnly while prompt was waiting!
            await mgr.SetModeAsync(SshAccessMode.ReadOnly, ct);
            return 'y';
        });
        var gate = new SshAuthorizationGate(localPolicy, mgr, new TestConsole(), prompter, confirmToolsFromExplicitCli: false);

        var ch = new SshTurnChannel();
        using (EnterActiveSlot(ch, "ssh_exec", "c1"))
        {
            var res = await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "rm -rf /tmp/x" }, null, ct);
            Assert.False(res.IsAllowed);
            Assert.Contains("changed", res.Reason, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task WriteFileUnsupportedPosixRenameOnExistingTarget_RefusesBeforePrompting()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, session) = await CreateConnectedManagerAsync(SshAccessMode.Confirm, supportsPosixRename: false);
        await using var _ = mgr;
        session.ExistingFiles["/srv/app.txt"] = new SshDirectoryEntry("app.txt", false, false, 10, "rw-r--r--", DateTime.UtcNow, 644);

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Always);
        var prompter = new ScriptedSshPrompter(canPrompt: true, 'y');
        var gate = new SshAuthorizationGate(localPolicy, mgr, new TestConsole(), prompter, confirmToolsFromExplicitCli: false);

        var ch = new SshTurnChannel();
        using (EnterActiveSlot(ch, "ssh_write_file", "c1"))
        {
            var res = await gate.AuthorizeSshAsync(
                "ssh_write_file",
                new Dictionary<string, object?> { ["path"] = "/srv/app.txt", ["content"] = "new" },
                null,
                ct);
            Assert.False(res.IsAllowed);
            Assert.Contains("posix-rename", res.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, prompter.SingleKeyCount);
        }
    }

    private sealed class ScopeExit(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    private sealed class DummyLocalPrompter : IToolConfirmationPrompter
    {
        public Task<ToolConfirmationAnswer> AskAsync(ToolAuthorizationContext context, CancellationToken ct) =>
            Task.FromResult(ToolConfirmationAnswer.No);
    }

    private sealed class ScriptedSshPrompter(bool canPrompt, params char[] keys) : ISshAuthPrompter
    {
        private readonly Queue<char> _keys = new(keys);
        public int SingleKeyCount { get; private set; }
        public bool CanPrompt => canPrompt;
        public Task<SshHostKeyDecision> ConfirmUnknownHostKeyAsync(SshHostKeyInfo info, bool canSavePin, SshStrictHostKeyChecking strictPolicy, CancellationToken ct) =>
            Task.FromResult(SshHostKeyDecision.Deny);
        public Task ShowHostKeyConflictAsync(SshHostKeyInfo info, bool isRevoked, CancellationToken ct) => Task.CompletedTask;
        public Task<char[]?> PromptSecretAsync(string promptLabel, CancellationToken ct) => Task.FromResult<char[]?>(null);
        public Task<char[][]?> PromptKeyboardInteractiveAsync(SshKeyboardInteractivePrompt prompt, CancellationToken ct) => Task.FromResult<char[][]?>(null);
        public Task<char?> PromptSingleKeyAsync(IReadOnlySet<char> allowedLowerChars, char defaultLowerChar, CancellationToken ct)
        {
            SingleKeyCount++;
            return Task.FromResult<char?>(_keys.Count > 0 ? _keys.Dequeue() : defaultLowerChar);
        }
    }

    private sealed class CallbackSshPrompter(Func<Task<char?>> onKey) : ISshAuthPrompter
    {
        public bool CanPrompt => true;
        public Task<SshHostKeyDecision> ConfirmUnknownHostKeyAsync(SshHostKeyInfo info, bool canSavePin, SshStrictHostKeyChecking strictPolicy, CancellationToken ct) =>
            Task.FromResult(SshHostKeyDecision.Deny);
        public Task ShowHostKeyConflictAsync(SshHostKeyInfo info, bool isRevoked, CancellationToken ct) => Task.CompletedTask;
        public Task<char[]?> PromptSecretAsync(string promptLabel, CancellationToken ct) => Task.FromResult<char[]?>(null);
        public Task<char[][]?> PromptKeyboardInteractiveAsync(SshKeyboardInteractivePrompt prompt, CancellationToken ct) => Task.FromResult<char[][]?>(null);
        public Task<char?> PromptSingleKeyAsync(IReadOnlySet<char> allowedLowerChars, char defaultLowerChar, CancellationToken ct) => onKey();
    }

    private sealed class FakeTransport(bool sftpAvailable, bool supportsPosixRename) : ISshTransport
    {
        public FakeSession? LastSession { get; private set; }
        public Task<SshConnectOutcome> ConnectAsync(SshConnectRequest request, long generationId, CancellationToken ct)
        {
            LastSession = new FakeSession(generationId, request.ResolvedConfig, sftpAvailable, supportsPosixRename);
            return Task.FromResult<SshConnectOutcome>(new SshConnectOutcome.Succeeded(
                LastSession, SshAuthMethodKind.SshAgent, sftpAvailable, null, []));
        }
    }

    private sealed class FakeSession(long genId, SshResolvedConfig cfg, bool sftpAvailable, bool supportsPosixRename) : ISshSession
    {
        public Dictionary<string, SshDirectoryEntry> ExistingFiles { get; } = new(StringComparer.Ordinal);
        public long GenerationId => genId;
        public SshPinnedHostKey PinnedHostKey { get; } = SshPinnedHostKey.Create(cfg.HostName, cfg.Port, "ssh-ed25519", [1, 2, 3, 4, 5, 6]);
        public SshResolvedConfig Config => cfg;
        public SshAuthMethodKind AuthMethod => SshAuthMethodKind.SshAgent;
        public bool IsConnected { get; private set; } = true;
        public bool SftpAvailable => IsConnected && sftpAvailable;
        public bool SftpSupportsPosixRename => supportsPosixRename;
        public event Action<long, string>? TransportLost { add { } remove { } }
        public Task<SshExecResult> ExecuteAsync(string command, TimeSpan timeout, int maxCharsPerStream, int maxRawBytesPerStream, CancellationToken ct) => throw new NotImplementedException();
        public Task<byte[]> SftpReadBytesAsync(string remotePath, int maxBytes, TimeSpan timeout, CancellationToken ct) => throw new NotImplementedException();
        public Task<SshDirectoryEntry> SftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) => throw new NotImplementedException();
        public Task<SshDirectoryEntry?> TrySftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(ExistingFiles.TryGetValue(remotePath, out var entry) ? entry : null);
        public Task<SshDirectoryEntry> SftpStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) => throw new NotImplementedException();
        public Task<(IReadOnlyList<SshDirectoryEntry> Entries, bool Truncated)> SftpListDirectoryAsync(string remotePath, int maxRawEntries, TimeSpan timeout, CancellationToken ct) => throw new NotImplementedException();
        public Task SftpCreateNewAndRenameAsync(string tempPath, string finalPath, byte[] bytes, TimeSpan timeout, CancellationToken ct) => throw new NotImplementedException();
        public Task SftpOverwriteViaPosixRenameAsync(string tempPath, string finalPath, byte[] bytes, short? preserveUnixMode, TimeSpan timeout, CancellationToken ct) => throw new NotImplementedException();
        public void RevokeAndAbort() => IsConnected = false;
        public ValueTask DisposeAsync() { IsConnected = false; return ValueTask.CompletedTask; }
    }
}
