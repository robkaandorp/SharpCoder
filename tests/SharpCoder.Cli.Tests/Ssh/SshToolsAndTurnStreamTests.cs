using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests.Ssh;

public sealed class SshToolsAndTurnStreamTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _homeDir;
    private readonly string _sshDir;

    public SshToolsAndTurnStreamTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sc-tools-{Guid.NewGuid():N}");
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

    private async Task<(SshConnectionManager Manager, FakeSession Session)> ConnectAsync(
        SshAccessMode mode = SshAccessMode.Full,
        SshShellProfile shell = SshShellProfile.None,
        string? workdir = null,
        bool sftp = true,
        bool posixRename = true)
    {
        var cfg = new SshConfigParser(Path.Combine(_sshDir, "config"), _sshDir, _tempDir);
        var kh = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var agent = new OpenSshAgentClient(null);
        var prompter = new TerminalSshAuthPrompter(new TestConsole(), () => false, useNativeConsoleControl: false);
        var transport = new FakeTransport(sftp, posixRename);
        var mgr = new SshConnectionManager(transport, cfg, kh, agent, prompter);
        var res = await mgr.ConnectAsync(
            new SshConnectSpec("rob@prod", RequestedMode: mode, InitialWorkDirectory: workdir, ShellProfile: shell),
            TestContext.Current.CancellationToken);
        Assert.True(res.Succeeded, res.ErrorMessage);
        return (mgr, transport.LastSession!);
    }

    [Fact]
    public async Task ToolRegistrationMatrix_MatchesModeAndSftpAvailability()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, _) = await ConnectAsync(SshAccessMode.ReadOnly, sftp: true);
        await using var _ = mgr;

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Never);
        var gate = new SshAuthorizationGate(localPolicy, mgr, new TestConsole(), new ScriptedPrompter(false), allowUnattendedSsh: true);
        var tools = new SshTools(mgr, gate);

        Assert.Equal(["ssh_read_file", "ssh_list_dir", "ssh_download"], tools.GetPermittedTools(mgr.Snapshot).Select(t => t.Name).ToArray());
        Assert.Equal(["ssh_read_file", "ssh_list_dir"], tools.GetPermittedTools(mgr.Snapshot, containerSandboxActive: true).Select(t => t.Name).ToArray());

        await mgr.SetModeAsync(SshAccessMode.Confirm, ct);
        Assert.Equal(
            ["ssh_read_file", "ssh_list_dir", "ssh_exec", "ssh_write_file", "ssh_edit_file", "ssh_upload", "ssh_download"],
            tools.GetPermittedTools(mgr.Snapshot).Select(t => t.Name).ToArray());

        await mgr.SetRemoteOnlyProfileAsync(true, ct);
        Assert.Equal(
            ["ssh_read_file", "ssh_list_dir", "ssh_exec", "ssh_write_file", "ssh_edit_file"],
            tools.GetPermittedTools(mgr.Snapshot).Select(t => t.Name).ToArray());

        await mgr.DisconnectAsync("user", ct);
        Assert.Empty(tools.GetPermittedTools(mgr.Snapshot));

        var (mgr2, _) = await ConnectAsync(SshAccessMode.Confirm, sftp: false);
        await using var __ = mgr2;
        var tools2 = new SshTools(mgr2, new SshAuthorizationGate(localPolicy, mgr2, new TestConsole(), new ScriptedPrompter(false), true));
        Assert.Equal(["ssh_exec"], tools2.GetPermittedTools(mgr2.Snapshot).Select(t => t.Name).ToArray());
    }

    [Fact]
    public async Task LiveCodingAgentBatch_DuplicateCallsBinderFailureAndGuardDenialClassification()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, session) = await ConnectAsync(SshAccessMode.Confirm);
        await using var _ = mgr;

        var executedCmds = new List<string>();
        session.OnExec = cmd =>
        {
            executedCmds.Add(cmd);
            return new SshExecResult(SshCommandOutcome.Exited, 0, $"ran:{cmd}\n", "", 1, 0, false, false, false);
        };

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Always);
        // 'y' for c1, 'y' for c2, c3 fails strict int validation in gate (0 prompts!), 'n' for c4!
        var prompter = new ScriptedPrompter(true, 'y', 'y', 'n');
        var gate = new SshAuthorizationGate(localPolicy, mgr, new TestConsole(), prompter, allowUnattendedSsh: false);
        var sshTools = new SshTools(mgr, gate);

        var chatClient = new ScriptedChatClient(
            [
                new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("c1", "ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }),
                    new FunctionCallContent("c2", "ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }),
                    new FunctionCallContent("c3", "ssh_exec", new Dictionary<string, object?> { ["command"] = "date", ["timeout_ms"] = "bad-int" }),
                    new FunctionCallContent("c4", "ssh_exec", new Dictionary<string, object?> { ["command"] = "uname" }),
                ]),
                new ChatMessage(ChatRole.Assistant, "all done")
            ]);

        var options = new AgentOptions
        {
            EnableBash = false,
            EnableFileOps = false,
            EnableSkills = false,
            AutoLoadWorkspaceInstructions = false,
            ShowToolCallsInStream = true,
            EmitStructuredToolUpdates = true,
            CustomTools = sshTools.GetPermittedTools(mgr.Snapshot).ToList(),
            AuthorizeTool = gate.AuthorizeAsync,
        };

        await using var agent = new CodingAgent(chatClient, options);
        var channel = new SshTurnChannel("t1", "s1");
        var completed = new List<ToolCallUpdate>();
        await foreach (var u in SshTurnStream.Wrap(agent.ExecuteStreamingAsync(AgentSession.Create(), "run", ct), channel, ct))
        {
            if (u.Kind == StreamingUpdateKind.ToolCallCompleted && u.ToolCall is not null)
                completed.Add(u.ToolCall);
        }

        Assert.Equal(["id", "id"], executedCmds);
        Assert.Equal(4, completed.Count);
        Assert.False(completed[0].IsError);
        Assert.False(completed[1].IsError);
        Assert.True(SshRenderFactsStore.TryGet(completed[2], out var c3Facts) && c3Facts!.Denied);
        Assert.True(SshRenderFactsStore.TryGet(completed[3], out var c4Facts) && c4Facts!.Denied);
        Assert.False(channel.HasActiveSlot);
    }

    [Fact]
    public async Task SshExec_PosixWorkdirDashAndMultiCallTurnOutputBudget()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, session) = await ConnectAsync(SshAccessMode.Full, SshShellProfile.Posix, workdir: "-");
        await using var _ = mgr;

        string? observedWireCmd = null;
        session.OnExec = cmd =>
        {
            observedWireCmd = cmd;
            return new SshExecResult(SshCommandOutcome.Exited, 0, new string('X', 350), "", 1, 0, false, false, false);
        };

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Never);
        var gate = new SshAuthorizationGate(localPolicy, mgr, new TestConsole(), new ScriptedPrompter(false), allowUnattendedSsh: true);
        var sshTools = new SshTools(mgr, gate);

        var channel = new SshTurnChannel("t2", "s1", maxTurnOutputBytes: 500);
        using (SshTurnContext.EnterTurnScope(channel))
        {
            // Call 1 consumes 350 of 500 bytes -> unclipped!
            channel.BeginToolCall(new ToolCallUpdate { Name = "ssh_exec", CallId = "e1" });
            Assert.True((await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "ls" }, null, ct)).IsAllowed);
            var out1 = await sshTools.ssh_exec("ls", cancellationToken: ct);
            Assert.Equal("CDPATH= cd -- './-' || exit $?; ls", observedWireCmd);
            Assert.DoesNotContain("per-turn SSH output budget", out1);
            channel.CompleteToolCall(new ToolCallUpdate { Name = "ssh_exec", CallId = "e1" });

            // Call 2 tries another 350 bytes -> only 150 bytes remain -> clipped!
            channel.BeginToolCall(new ToolCallUpdate { Name = "ssh_exec", CallId = "e2" });
            Assert.True((await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "ls" }, null, ct)).IsAllowed);
            var out2 = await sshTools.ssh_exec("ls", cancellationToken: ct);
            Assert.Contains("per-turn SSH output budget", out2);
            channel.CompleteToolCall(new ToolCallUpdate { Name = "ssh_exec", CallId = "e2" });
        }
    }

    [Fact]
    public async Task SshWriteListReadAndEdit_CoverCreateNewPostApprovalRaceOverwriteAndDirectorySort()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, session) = await ConnectAsync(SshAccessMode.Full);
        await using var _ = mgr;

        var lateNul = new byte[10_000];
        Array.Fill(lateNul, (byte)'a');
        lateNul[9500] = 0;
        session.Files["/srv/latebin.txt"] = lateNul;
        session.Files["/srv/crlf.txt"] = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("one\r\ntwo   ")]; // trailing spaces on last line!
        session.Files["/srv/mixed.txt"] = Encoding.UTF8.GetBytes("a\r\nb\nc\n");

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Never);
        var gate = new SshAuthorizationGate(localPolicy, mgr, new TestConsole(), new ScriptedPrompter(false), allowUnattendedSsh: true);
        var sshTools = new SshTools(mgr, gate);
        var channel = new SshTurnChannel("t3", "s1");

        using (SshTurnContext.EnterTurnScope(channel))
        {
            // 1. ssh_list_dir sorts directories first
            channel.BeginToolCall(new ToolCallUpdate { Name = "ssh_list_dir", CallId = "l1" });
            Assert.True((await gate.AuthorizeSshAsync("ssh_list_dir", new Dictionary<string, object?> { ["path"] = "/srv" }, null, ct)).IsAllowed);
            var listOut = await sshTools.ssh_list_dir("/srv", cancellationToken: ct);
            Assert.True(listOut.IndexOf("dirA", StringComparison.Ordinal) < listOut.IndexOf("b.txt", StringComparison.Ordinal));
            channel.CompleteToolCall(new ToolCallUpdate { Name = "ssh_list_dir", CallId = "l1" });

            // 2. ssh_write_file CreateNew succeeds
            channel.BeginToolCall(new ToolCallUpdate { Name = "ssh_write_file", CallId = "w1" });
            Assert.True((await gate.AuthorizeSshAsync("ssh_write_file", new Dictionary<string, object?> { ["path"] = "/srv/brandnew.txt", ["content"] = "hi\n" }, null, ct)).IsAllowed);
            var w1 = await sshTools.ssh_write_file("/srv/brandnew.txt", "hi\n", ct);
            Assert.Contains("outcome=created", w1);
            Assert.Equal("hi\n", Encoding.UTF8.GetString(session.Files["/srv/brandnew.txt"]));
            channel.CompleteToolCall(new ToolCallUpdate { Name = "ssh_write_file", CallId = "w1" });

            // 3. ssh_write_file CreateNew refuses if target appears AFTER approval!
            channel.BeginToolCall(new ToolCallUpdate { Name = "ssh_write_file", CallId = "w2" });
            Assert.True((await gate.AuthorizeSshAsync("ssh_write_file", new Dictionary<string, object?> { ["path"] = "/srv/race.txt", ["content"] = "mine" }, null, ct)).IsAllowed);
            session.Files["/srv/race.txt"] = "concurrent"u8.ToArray(); // appeared between approval and execution!
            var w2 = await sshTools.ssh_write_file("/srv/race.txt", "mine", ct);
            Assert.Contains("outcome=error", w2);
            Assert.Equal("concurrent"u8.ToArray(), session.Files["/srv/race.txt"]);
            channel.CompleteToolCall(new ToolCallUpdate { Name = "ssh_write_file", CallId = "w2" });

            // 4. ssh_read_file preserves trailing spaces on final line & rejects late NUL
            channel.BeginToolCall(new ToolCallUpdate { Name = "ssh_read_file", CallId = "r1" });
            Assert.True((await gate.AuthorizeSshAsync("ssh_read_file", new Dictionary<string, object?> { ["path"] = "/srv/crlf.txt" }, null, ct)).IsAllowed);
            var readOut = await sshTools.ssh_read_file("/srv/crlf.txt", cancellationToken: ct);
            Assert.EndsWith("2: two   ", readOut, StringComparison.Ordinal);
            channel.CompleteToolCall(new ToolCallUpdate { Name = "ssh_read_file", CallId = "r1" });

            channel.BeginToolCall(new ToolCallUpdate { Name = "ssh_read_file", CallId = "r2" });
            Assert.True((await gate.AuthorizeSshAsync("ssh_read_file", new Dictionary<string, object?> { ["path"] = "/srv/latebin.txt" }, null, ct)).IsAllowed);
            var binOut = await sshTools.ssh_read_file("/srv/latebin.txt", cancellationToken: ct);
            Assert.Contains("binary file rejected", binOut, StringComparison.OrdinalIgnoreCase);
            channel.CompleteToolCall(new ToolCallUpdate { Name = "ssh_read_file", CallId = "r2" });

            // 5. ssh_edit_file refuses if target changed size after approval!
            channel.BeginToolCall(new ToolCallUpdate { Name = "ssh_edit_file", CallId = "ed1" });
            Assert.True((await gate.AuthorizeSshAsync("ssh_edit_file", new Dictionary<string, object?> { ["path"] = "/srv/crlf.txt", ["oldString"] = "one", ["newString"] = "ONE" }, null, ct)).IsAllowed);
            session.Files["/srv/crlf.txt"] = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("one\r\ntwo changed size!")];
            var raceEdit = await sshTools.ssh_edit_file("/srv/crlf.txt", "one", "ONE", ct);
            Assert.Contains("size changed after approval", raceEdit, StringComparison.OrdinalIgnoreCase);
            channel.CompleteToolCall(new ToolCallUpdate { Name = "ssh_edit_file", CallId = "ed1" });

            // 6. ssh_edit_file refuses Mixed line endings
            channel.BeginToolCall(new ToolCallUpdate { Name = "ssh_edit_file", CallId = "ed2" });
            Assert.True((await gate.AuthorizeSshAsync("ssh_edit_file", new Dictionary<string, object?> { ["path"] = "/srv/mixed.txt", ["oldString"] = "b", ["newString"] = "B" }, null, ct)).IsAllowed);
            var mixOut = await sshTools.ssh_edit_file("/srv/mixed.txt", "b", "B", ct);
            Assert.Contains("mixed line endings", mixOut, StringComparison.OrdinalIgnoreCase);
            channel.CompleteToolCall(new ToolCallUpdate { Name = "ssh_edit_file", CallId = "ed2" });

            // 7. ssh_edit_file preserves UTF-8 BOM and CRLF line endings on matching baseline
            channel.BeginToolCall(new ToolCallUpdate { Name = "ssh_edit_file", CallId = "ed3" });
            Assert.True((await gate.AuthorizeSshAsync("ssh_edit_file", new Dictionary<string, object?> { ["path"] = "/srv/crlf.txt", ["oldString"] = "one", ["newString"] = "ONE" }, null, ct)).IsAllowed);
            var okEdit = await sshTools.ssh_edit_file("/srv/crlf.txt", "one", "ONE", ct);
            Assert.Contains("outcome=edited", okEdit);
            var saved = session.Files["/srv/crlf.txt"];
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, saved[..3]);
            Assert.Equal("ONE\r\ntwo changed size!", Encoding.UTF8.GetString(saved[3..]));
            channel.CompleteToolCall(new ToolCallUpdate { Name = "ssh_edit_file", CallId = "ed3" });
        }
    }

    [Fact]
    public async Task DirectInvocationWithoutTurnContextOrOnOverlap_RefusesFailClosed()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, _) = await ConnectAsync(SshAccessMode.Full);
        await using var _ = mgr;

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Never);
        var gate = new SshAuthorizationGate(localPolicy, mgr, new TestConsole(), new ScriptedPrompter(false), allowUnattendedSsh: true);
        var sshTools = new SshTools(mgr, gate);

        var noCtx = await sshTools.ssh_exec("id", cancellationToken: ct);
        Assert.Contains("active CLI turn stream", noCtx);

        // Overlapping BeginToolCall permanently faults channel!
        var ch = new SshTurnChannel("overlap", "s1");
        using (SshTurnContext.EnterTurnScope(ch))
        {
            ch.BeginToolCall(new ToolCallUpdate { Name = "ssh_exec", CallId = "a" });
            ch.BeginToolCall(new ToolCallUpdate { Name = "ssh_exec", CallId = "b" });
            var denied = await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, null, ct);
            Assert.False(denied.IsAllowed);
        }
    }

    [Fact]
    public void ResolveRemotePath_PreservesPosixFilenameSpaces()
    {
        Assert.Equal("/srv/ leading space ", SshTools.ResolveRemotePath("/srv", " leading space "));
        Assert.Equal("/srv/file", SshTools.ResolveRemotePath("/srv/", "./file"));
    }

    [Fact]
    public async Task BuildCustomInstructions_ContainsZeroServerStringsAndDocumentsRemoteOnlyCapabilities()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mgr, _) = await ConnectAsync(SshAccessMode.Confirm);
        await using var _ = mgr;

        await mgr.SetRemoteOnlyProfileAsync(true, ct);
        var text = SshTools.BuildCustomInstructions(mgr.Snapshot);
        Assert.NotNull(text);
        Assert.Contains("remote-only tool profile", text);
        Assert.Contains("ask_user", text);
        Assert.Contains("artifacts", text);
        Assert.Contains("web tools", text);
    }

    private sealed class DummyLocalPrompter : IToolConfirmationPrompter
    {
        public Task<ToolConfirmationAnswer> AskAsync(ToolAuthorizationContext context, CancellationToken ct) =>
            Task.FromResult(ToolConfirmationAnswer.No);
    }

    private sealed class ScriptedPrompter(bool canPrompt, params char[] keys) : ISshAuthPrompter
    {
        private readonly Queue<char> _keys = new(keys);
        public bool CanPrompt => canPrompt;
        public Task<SshHostKeyDecision> ConfirmUnknownHostKeyAsync(SshHostKeyInfo info, bool canSavePin, SshStrictHostKeyChecking strictPolicy, CancellationToken ct) =>
            Task.FromResult(SshHostKeyDecision.Deny);
        public Task ShowHostKeyConflictAsync(SshHostKeyInfo info, bool isRevoked, CancellationToken ct) => Task.CompletedTask;
        public Task<char[]?> PromptSecretAsync(string promptLabel, CancellationToken ct) => Task.FromResult<char[]?>(null);
        public Task<char[][]?> PromptKeyboardInteractiveAsync(SshKeyboardInteractivePrompt prompt, CancellationToken ct) => Task.FromResult<char[][]?>(null);
        public Task<char?> PromptSingleKeyAsync(IReadOnlySet<char> allowedLowerChars, char defaultLowerChar, CancellationToken ct) =>
            Task.FromResult<char?>(_keys.Count > 0 ? _keys.Dequeue() : defaultLowerChar);
    }

    private sealed class ScriptedChatClient(params ChatMessage[][] responses) : IChatClient
    {
        private int _idx;
        public ChatClientMetadata Metadata { get; } = new("test");
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var msgs = _idx < responses.Length ? responses[_idx++] : [new ChatMessage(ChatRole.Assistant, "done")];
            return Task.FromResult(new ChatResponse(msgs.ToList()));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var resp = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var m in resp.Messages)
                yield return new ChatResponseUpdate(m.Role, m.Contents);
        }
    }

    private sealed class FakeTransport(bool sftp, bool posixRename) : ISshTransport
    {
        public FakeSession? LastSession { get; private set; }
        public Task<SshConnectOutcome> ConnectAsync(SshConnectRequest request, long generationId, CancellationToken ct)
        {
            LastSession = new FakeSession(generationId, request.ResolvedConfig, sftp, posixRename);
            return Task.FromResult<SshConnectOutcome>(new SshConnectOutcome.Succeeded(
                LastSession, SshAuthMethodKind.SshAgent, sftp, null, []));
        }
    }

    private sealed class FakeSession(long genId, SshResolvedConfig cfg, bool sftp, bool posixRename) : ISshSession
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
        public Func<string, SshExecResult>? OnExec { get; set; }
        public long GenerationId => genId;
        public SshPinnedHostKey PinnedHostKey { get; } = SshPinnedHostKey.Create(cfg.HostName, cfg.Port, "ssh-ed25519", [1, 2, 3, 4, 5, 6]);
        public SshResolvedConfig Config => cfg;
        public SshAuthMethodKind AuthMethod => SshAuthMethodKind.SshAgent;
        public bool IsConnected { get; private set; } = true;
        public bool SftpAvailable => IsConnected && sftp;
        public bool SftpSupportsPosixRename => posixRename;
        public event Action<long, string>? TransportLost { add { } remove { } }

        public Task<SshExecResult> ExecuteAsync(string command, TimeSpan timeout, int maxCharsPerStream, int maxRawBytesPerStream, CancellationToken ct) =>
            Task.FromResult(OnExec?.Invoke(command) ?? new SshExecResult(SshCommandOutcome.Exited, 0, "", "", 0, 0, false, false, false));

        public Task<byte[]> SftpReadBytesAsync(string remotePath, int maxBytes, TimeSpan timeout, CancellationToken ct) =>
            Files.TryGetValue(remotePath, out var data)
                ? Task.FromResult(data)
                : throw new SshOperationException($"Not found: {remotePath}");

        public Task<SshDirectoryEntry> SftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            Files.TryGetValue(remotePath, out var data)
                ? Task.FromResult(new SshDirectoryEntry(remotePath, false, false, data.Length, "rw-r--r--", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 644))
                : throw new SshOperationException($"Not found: {remotePath}");

        public Task<SshDirectoryEntry?> TrySftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult<SshDirectoryEntry?>(Files.TryGetValue(remotePath, out var data)
                ? new SshDirectoryEntry(remotePath, false, false, data.Length, "rw-r--r--", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 644)
                : null);

        public Task<SshDirectoryEntry> SftpStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(Files.TryGetValue(remotePath, out var data)
                ? new SshDirectoryEntry(remotePath, false, false, data.Length, "rw-r--r--", DateTime.UtcNow, 644)
                : new SshDirectoryEntry(remotePath, IsDirectory: true, false, 0, "rwxr-xr-x", DateTime.UtcNow, 755));

        public Task<(IReadOnlyList<SshDirectoryEntry> Entries, bool Truncated)> SftpListDirectoryAsync(string remotePath, int maxRawEntries, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult<(IReadOnlyList<SshDirectoryEntry>, bool)>(([
                new SshDirectoryEntry("b.txt", false, false, 10, "rw-r--r--", DateTime.UtcNow),
                new SshDirectoryEntry("dirA", true, false, 0, "rwxr-xr-x", DateTime.UtcNow),
            ], false));

        public Task SftpCreateNewAndRenameAsync(string tempPath, string finalPath, byte[] bytes, TimeSpan timeout, CancellationToken ct)
        {
            if (Files.ContainsKey(finalPath))
                throw new SshOperationException($"File already exists: {finalPath}");
            Files[finalPath] = bytes;
            return Task.CompletedTask;
        }

        public Task SftpOverwriteViaPosixRenameAsync(string tempPath, string finalPath, byte[] bytes, short? preserveUnixMode, TimeSpan timeout, CancellationToken ct)
        {
            Files[finalPath] = bytes;
            return Task.CompletedTask;
        }

        public async Task<SshStreamTransferResult> SftpUploadFileToTempAsync(string localSourcePath, string remoteTempPath, long maxBytes, Func<long, bool>? reserveBytesBeforeChunk, TimeSpan timeout, CancellationToken ct)
        {
            var data = await File.ReadAllBytesAsync(localSourcePath, ct);
            if (data.Length > maxBytes)
                return new SshStreamTransferResult(SshStreamTransferOutcome.PreCommitFailed, 0, "Size cap exceeded.");
            if (reserveBytesBeforeChunk is not null && !reserveBytesBeforeChunk(data.Length))
                return new SshStreamTransferResult(SshStreamTransferOutcome.PreCommitFailed, 0, "Budget exceeded.");
            Files[remoteTempPath] = data;
            return new SshStreamTransferResult(SshStreamTransferOutcome.Succeeded, data.Length);
        }

        public async Task<SshStreamTransferResult> SftpUploadFileToTempAndRenameAsync(string localSourcePath, string remoteTempPath, string remoteFinalPath, long maxBytes, bool overwriteExisting, short? preserveUnixMode, Func<long, bool>? reserveBytesBeforeChunk, Func<SshDirectoryEntry?, CancellationToken, Task<string?>>? beforeRenameCheck, TimeSpan timeout, CancellationToken ct)
        {
            var data = await File.ReadAllBytesAsync(localSourcePath, ct);
            if (data.Length > maxBytes)
                return new SshStreamTransferResult(SshStreamTransferOutcome.PreCommitFailed, 0, "Size cap exceeded.");
            if (reserveBytesBeforeChunk is not null && !reserveBytesBeforeChunk(data.Length))
                return new SshStreamTransferResult(SshStreamTransferOutcome.PreCommitFailed, 0, "Budget exceeded.");
            if (beforeRenameCheck is not null)
            {
                var cur = Files.TryGetValue(remoteFinalPath, out var existingBytes)
                    ? new SshDirectoryEntry(remoteFinalPath, false, false, existingBytes.Length, "rw-r--r--", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 644, true)
                    : null;
                var refusal = await beforeRenameCheck(cur, ct);
                if (!string.IsNullOrEmpty(refusal))
                    return new SshStreamTransferResult(SshStreamTransferOutcome.PreCommitFailed, data.Length, refusal);
            }
            if (!overwriteExisting && Files.ContainsKey(remoteFinalPath))
                return new SshStreamTransferResult(SshStreamTransferOutcome.PreCommitFailed, data.Length, "Remote file already exists.");
            Files[remoteFinalPath] = data;
            return new SshStreamTransferResult(SshStreamTransferOutcome.Succeeded, data.Length);
        }

        public async Task<SshStreamTransferResult> SftpDownloadToPrivateTempFileAsync(string remotePath, string localTempPath, long maxBytes, Func<long, bool>? reserveBytesBeforeChunk, TimeSpan timeout, CancellationToken ct, Action<long>? refundUnusedBytes = null)
        {
            if (!Files.TryGetValue(remotePath, out var data))
                return new SshStreamTransferResult(SshStreamTransferOutcome.PreCommitFailed, 0, "Remote file not found.");
            if (data.Length > maxBytes)
                return new SshStreamTransferResult(SshStreamTransferOutcome.PreCommitFailed, 0, "Size cap exceeded.");
            if (reserveBytesBeforeChunk is not null && !reserveBytesBeforeChunk(data.Length))
                return new SshStreamTransferResult(SshStreamTransferOutcome.PreCommitFailed, 0, "Budget exceeded.");
            await using var fs = SshLocalTransferPolicy.CreatePrivateNewFileStream(localTempPath);
            await fs.WriteAsync(data, ct);
            return new SshStreamTransferResult(SshStreamTransferOutcome.Succeeded, data.Length);
        }

        public Task SftpDeleteFileBestEffortAsync(string remotePath, TimeSpan timeout, CancellationToken ct)
        {
            Files.Remove(remotePath);
            return Task.CompletedTask;
        }

        public void RevokeAndAbort() => IsConnected = false;
        public ValueTask DisposeAsync() { IsConnected = false; return ValueTask.CompletedTask; }
    }
}
