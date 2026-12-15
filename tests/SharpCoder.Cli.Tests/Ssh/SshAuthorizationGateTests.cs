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

    private async Task<(SshConnectionManager Manager, FakeTransport Transport, FakeSession Session)> CreateConnectedManagerAsync(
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
        return (mgr, transport, transport.LastSession!);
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

    [Theory]
    [InlineData("sub-1")]
    [InlineData("")]
    public async Task AnyNonNullSubAgentId_IsDeniedWithoutPromptingOrMutatingParentSlot(string subId)
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, _, _) = await CreateConnectedManagerAsync(SshAccessMode.Full);
        await using var _ = mgr;

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Never);
        var sshPrompter = new ScriptedSshPrompter(canPrompt: true, 'y');
        var gate = new SshAuthorizationGate(localPolicy, mgr, new TestConsole(), sshPrompter, allowUnattendedSsh: true);

        var ch = new SshTurnChannel();
        using var __ = EnterActiveSlot(ch, "ssh_exec");

        var decision = await gate.AuthorizeSshAsync(
            "ssh_exec",
            new Dictionary<string, object?> { ["command"] = "id" },
            subAgentId: subId,
            ct);

        Assert.False(decision.IsAllowed);
        Assert.Equal(0, sshPrompter.SingleKeyCount);
        // Parent slot was NOT poisoned by sub-agent denial; real main-agent call still works!
        var mainDecision = await gate.AuthorizeSshAsync(
            "ssh_exec",
            new Dictionary<string, object?> { ["command"] = "id" },
            subAgentId: null,
            ct);
        Assert.True(mainDecision.IsAllowed);
    }

    [Fact]
    public async Task ConfirmMode_AlwaysPromptsEvenWithUnattendedTrue_OmitsAlways_AndFailsClosedNonInteractive()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, _, _) = await CreateConnectedManagerAsync(SshAccessMode.Confirm);
        await using var _ = mgr;

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Never);
        var nonInteractivePrompter = new ScriptedSshPrompter(canPrompt: false, 'y');
        var nonIntGate = new SshAuthorizationGate(localPolicy, mgr, new TestConsole(), nonInteractivePrompter, allowUnattendedSsh: true);

        var ch = new SshTurnChannel();
        using (EnterActiveSlot(ch, "ssh_exec"))
        {
            var denied = await nonIntGate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, null, ct);
            Assert.False(denied.IsAllowed);
        }

        // Exercise REAL TerminalSshAuthPrompter + InputOwnershipGate: 'a' ignored in ConfirmKeys, then 'y' accepted!
        var ownership = new InputOwnershipGate();
        var console = new TestConsole();
        var rawReader = new FakeRawKeyReader(Key('a'), Key('y'));
        var realPrompter = new TerminalSshAuthPrompter(
            console, () => true, () => ownership, keyReader: rawReader, useNativeConsoleControl: false);
        var intGate = new SshAuthorizationGate(localPolicy, mgr, console, realPrompter, allowUnattendedSsh: true);

        using (EnterActiveSlot(ch, "ssh_exec", "c2"))
        {
            var allowed = await intGate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, null, ct);
            Assert.True(allowed.IsAllowed);
        }
        Assert.False(ownership.IsOwned);
    }

    [Fact]
    public async Task FullMode_NonInteractiveUsesExplicitAllowUnattendedSsh_NotLocalPolicyEffectiveMode()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, _, _) = await CreateConnectedManagerAsync(SshAccessMode.Full);
        await using var _ = mgr;

        var ch = new SshTurnChannel();
        var nonIntPrompter = new ScriptedSshPrompter(canPrompt: false);

        // Even when local policy is Never (e.g. redirected Auto or YAML confirm-tools: never),
        // allowUnattendedSsh=false MUST fail closed!
        var localNever = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Never);
        var deniedGate = new SshAuthorizationGate(localNever, mgr, new TestConsole(), nonIntPrompter, allowUnattendedSsh: false);
        using (EnterActiveSlot(ch, "ssh_exec", "c1"))
            Assert.False((await deniedGate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, null, ct)).IsAllowed);

        // Explicit CLI -y -> allowUnattendedSsh=true -> allowed!
        var allowedGate = new SshAuthorizationGate(localNever, mgr, new TestConsole(), nonIntPrompter, allowUnattendedSsh: true);
        using (EnterActiveSlot(ch, "ssh_exec", "c2"))
            Assert.True((await allowedGate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, null, ct)).IsAllowed);
    }

    [Fact]
    public async Task FullMode_BlanketGrantScopedToGenerationAndSession_ExpiresOnReconnectAndStopAllWins()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, _, _) = await CreateConnectedManagerAsync(SshAccessMode.Full);
        await using var _ = mgr;

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Always);
        var prompter = new ScriptedSshPrompter(canPrompt: true, 'a', 'y', 'y', 's');
        var gate = new SshAuthorizationGate(localPolicy, mgr, new TestConsole(), prompter, allowUnattendedSsh: false);

        // 1. Grant 'a' on (gen1, sess-1)
        var ch1 = new SshTurnChannel("t1", "sess-1");
        using (EnterActiveSlot(ch1, "ssh_exec", "c1"))
            Assert.True((await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, null, ct)).IsAllowed);
        using (EnterActiveSlot(ch1, "ssh_exec", "c2"))
            Assert.True((await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "pwd" }, null, ct)).IsAllowed);
        Assert.Equal(1, prompter.SingleKeyCount);

        // 2. Different session (sess-2) MUST prompt!
        var ch2 = new SshTurnChannel("t2", "sess-2");
        using (EnterActiveSlot(ch2, "ssh_exec", "c3"))
            Assert.True((await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "ls" }, null, ct)).IsAllowed);
        Assert.Equal(2, prompter.SingleKeyCount);

        // 3. Reconnect (new generation gen2, same sess-1) -> previous gen1 grant MUST NOT carry over!
        await mgr.DisconnectAsync("user", ct);
        await mgr.ConnectAsync(new SshConnectSpec("rob@prod", RequestedMode: SshAccessMode.Full), ct);
        using (EnterActiveSlot(ch1, "ssh_exec", "c4"))
            Assert.True((await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "ls" }, null, ct)).IsAllowed);
        Assert.Equal(3, prompter.SingleKeyCount);

        // 4. 's' triggers global stop-all overriding both SSH and local tools!
        using (EnterActiveSlot(ch1, "ssh_exec", "c5"))
            Assert.False((await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "ls" }, null, ct)).IsAllowed);
        Assert.False((await localPolicy.AuthorizeWithAnswerAsync("write_file", ToolConfirmationAnswer.Yes, ct)).IsAllowed);
    }

    [Fact]
    public async Task ExecPreview_PreservesExactWhitespaceShowsEffectiveTimeoutAndRefusesOversized()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, _, _) = await CreateConnectedManagerAsync(SshAccessMode.Confirm);
        await using var _ = mgr;

        var console = new TestConsole();
        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Always);
        var prompter = new ScriptedSshPrompter(canPrompt: true, 'y', 'y');
        var gate = new SshAuthorizationGate(localPolicy, mgr, console, prompter, allowUnattendedSsh: false);

        var ch = new SshTurnChannel();

        // > 16 KiB command -> refused without prompting
        using (EnterActiveSlot(ch, "ssh_exec", "c1"))
        {
            var oversized = new string('x', SshAuthorizationGate.MaxExecPreviewChars + 1);
            var denied = await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = oversized }, null, ct);
            Assert.False(denied.IsAllowed);
            Assert.Equal(0, prompter.SingleKeyCount);
        }

        // Exact multi-space whitespace + effective clamped timeout (500 -> 1000 ms) preserved verbatim!
        using (EnterActiveSlot(ch, "ssh_exec", "c2"))
        {
            var wsCmd = "  echo   'a   b'  ";
            var ok = await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = wsCmd, ["timeout_ms"] = 500 }, null, ct);
            Assert.True(ok.IsAllowed);
            Assert.Contains("  echo   'a   b'  ", console.Output, StringComparison.Ordinal);
            Assert.Contains("1000 ms", console.Output, StringComparison.Ordinal);
        }

        // Control chars rendered visibly with escaped backslashes
        using (EnterActiveSlot(ch, "ssh_exec", "c3"))
        {
            var ctrlCmd = "echo \x1b[31mhi\u202e";
            var ok = await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = ctrlCmd }, null, ct);
            Assert.True(ok.IsAllowed);
            Assert.Contains("\\x1b", console.Output, StringComparison.Ordinal);
            Assert.Contains("\\u202e", console.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ModeChangedDuringApprovalPrompt_RefusesAndDoesNotCommitBlanketGrant()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, _, _) = await CreateConnectedManagerAsync(SshAccessMode.Full);
        await using var _ = mgr;

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Always);
        var prompter = new CallbackSshPrompter(async () =>
        {
            await mgr.SetModeAsync(SshAccessMode.ReadOnly, ct);
            return 'a'; // attempted blanket grant during stale transition!
        });
        var gate = new SshAuthorizationGate(localPolicy, mgr, new TestConsole(), prompter, allowUnattendedSsh: false);

        var ch = new SshTurnChannel("t1", "s1");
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
        var (mgr, _, session) = await CreateConnectedManagerAsync(SshAccessMode.Confirm, supportsPosixRename: false);
        await using var _ = mgr;
        session.ExistingFiles["/srv/app.txt"] = new SshDirectoryEntry("app.txt", false, false, 10, "rw-r--r--", DateTime.UtcNow, 644);

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Always);
        var prompter = new ScriptedSshPrompter(canPrompt: true, 'y');
        var gate = new SshAuthorizationGate(localPolicy, mgr, new TestConsole(), prompter, allowUnattendedSsh: false);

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

    private static ConsoleKeyInfo Key(char ch) =>
        new(ch, Enum.TryParse<ConsoleKey>(char.ToUpperInvariant(ch).ToString(), out var ck) ? ck : ConsoleKey.NoName, false, false, false);

    private sealed class ScopeExit(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    private sealed class FakeRawKeyReader(params ConsoleKeyInfo[] keys) : IRawConsoleKeyReader
    {
        private readonly Queue<ConsoleKeyInfo> _q = new(keys);
        public bool KeyAvailable => _q.Count > 0;
        public bool TryReadKey(out ConsoleKeyInfo key)
        {
            if (_q.Count > 0) { key = _q.Dequeue(); return true; }
            key = default;
            return false;
        }
        public bool WaitForKey(TimeSpan timeout) => _q.Count > 0;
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
        public Task<SshStreamTransferResult> SftpUploadFileToTempAsync(string localSourcePath, string remoteTempPath, long maxBytes, Func<long, bool>? reserveBytesBeforeChunk, TimeSpan timeout, CancellationToken ct) => throw new NotImplementedException();
        public Task<SshStreamTransferResult> SftpUploadFileToTempAndRenameAsync(string localSourcePath, string remoteTempPath, string remoteFinalPath, long maxBytes, bool overwriteExisting, short? preserveUnixMode, Func<long, bool>? reserveBytesBeforeChunk, Func<SshDirectoryEntry?, CancellationToken, Task<string?>>? beforeRenameCheck, TimeSpan timeout, CancellationToken ct) => throw new NotImplementedException();
        public Task<SshStreamTransferResult> SftpDownloadToPrivateTempFileAsync(string remotePath, string localTempPath, long maxBytes, Func<long, bool>? reserveBytesBeforeChunk, TimeSpan timeout, CancellationToken ct, Action<long>? refundUnusedBytes = null) => throw new NotImplementedException();
        public Task SftpDeleteFileBestEffortAsync(string remotePath, TimeSpan timeout, CancellationToken ct) => Task.CompletedTask;
        public void RevokeAndAbort() => IsConnected = false;
        public ValueTask DisposeAsync() { IsConnected = false; return ValueTask.CompletedTask; }
    }
}
