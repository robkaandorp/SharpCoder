using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.AI;
using SharpCoder;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests.Ssh;

public sealed class SshTransferToolsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _workDir;
    private readonly string _homeDir;
    private readonly string _sshDir;

    public SshTransferToolsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sc-xfer-{Guid.NewGuid():N}");
        _workDir = Path.Combine(_tempDir, "work");
        _homeDir = Path.Combine(_tempDir, "home");
        _sshDir = Path.Combine(_tempDir, "ssh");
        Directory.CreateDirectory(_workDir);
        Directory.CreateDirectory(_homeDir);
        Directory.CreateDirectory(_sshDir);
        SessionPermissions.CreateDirectory(_homeDir, _homeDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void LocalTransferPolicy_RejectsTraversalSensitivePathsAdsReservedNamesAndSymlinks()
    {
        var trustedHome = Path.Combine(_workDir, ".sc-home");
        var effectiveHome = Path.Combine(_workDir, ".sc-home-eff");
        var cfgPath = Path.Combine(_workDir, "config.yaml");
        var dotenvPath = Path.Combine(_workDir, ".env.prod");
        var keyPath = Path.Combine(_workDir, "keys", "deploy_key");
        var ctx = new SshSensitivePathsContext(
            TrustedSshHomePath: trustedHome,
            EffectiveSharpCoderHomePath: effectiveHome,
            ActiveConfigPath: cfgPath,
            ActiveDotenvPath: dotenvPath,
            ExplicitIdentityFiles: [keyPath]);

        string[] badPaths =
        [
            "",
            "../outside.txt",
            "sub/../escape.txt",
            @"\\?\C:\Windows\win.ini",
            @"\\server\share\file.txt",
            "//server/share/file.txt",
            "file.txt:stream",
            "CON.txt",
            "NUL",
            "trailing-dot.",
            "trailing-space ",
            ".git/config",
            "nested/.git/hooks/pre-commit",
            ".gitmodules",
            ".ssh/id_ed25519",
            ".env",
            ".env.local",
            ".sc-home/ssh_known_hosts",
            ".sc-home-eff/sessions/s1/latest.json",
            "config.yaml",
            ".env.prod",
            "keys/deploy_key",
            "bad\0name.txt",
            "bad\u202ename.txt",
        ];

        foreach (var bad in badPaths)
        {
            Assert.False(
                SshLocalTransferPolicy.TryValidateLocalPath(_workDir, bad, ctx, out _, out _, out _),
                $"Expected refusal for '{bad}'");
        }

        // Safe dotenv templates and ordinary files pass cleanly.
        Assert.True(SshLocalTransferPolicy.TryValidateLocalPath(_workDir, ".env.example", ctx, out _, out var rel1, out var err1), err1);
        Assert.Equal(".env.example", rel1);
        Assert.True(SshLocalTransferPolicy.TryValidateLocalPath(_workDir, "src/app.cs", ctx, out _, out var rel2, out var err2), err2);
        Assert.Equal("src/app.cs", rel2);
        Assert.True(SshLocalTransferPolicy.IsWorkspaceInstructionPath("AGENTS.md"));
        Assert.True(SshLocalTransferPolicy.IsWorkspaceInstructionPath(".github/copilot-instructions.md"));
        Assert.True(SshLocalTransferPolicy.IsGitPolicyPath(".gitignore"));
        Assert.True(SshLocalTransferPolicy.IsGitPolicyPath(".gitattributes"));

        // Static in-root symlink is rejected too.
        var targetFile = Path.Combine(_workDir, "real.txt");
        File.WriteAllText(targetFile, "ok");
        var linkPath = Path.Combine(_workDir, "link.txt");
        try
        {
            File.CreateSymbolicLink(linkPath, targetFile);
            Assert.False(SshLocalTransferPolicy.TryValidateLocalPath(_workDir, "link.txt", ctx, out _, out _, out _));

            // Static alias of a configured protected path (symlinked config pointing to an in-workdir referent)
            // must ALSO block transferring the referent directly!
            var referent = Path.Combine(_workDir, "hidden_secret.txt");
            File.WriteAllText(referent, "secret");
            var outsideAlias = Path.Combine(_tempDir, "alias-config.yaml");
            File.CreateSymbolicLink(outsideAlias, referent);
            var aliasCtx = new SshSensitivePathsContext(ActiveConfigPath: outsideAlias);
            Assert.False(SshLocalTransferPolicy.TryValidateLocalPath(_workDir, "hidden_secret.txt", aliasCtx, out _, out _, out _));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            // Skip symlink creation on restricted Windows accounts without Developer Mode.
        }
    }

    [Fact]
    public void LocalTransferPolicy_UnixFifoAndAtomicNoReplaceAndVerifiedReplace()
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            var fifo = Path.Combine(_workDir, "pipe.fifo");
            var mkfifo = Process.Start(new ProcessStartInfo("mkfifo", fifo)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            mkfifo?.WaitForExit(5000);
            if (mkfifo?.ExitCode == 0)
            {
                var ok = SessionFileBoundary.TryOpenRegularFileNoFollow(fifo, out var stream, out var isMissing, out var refusal);
                Assert.False(ok);
                Assert.Null(stream);
                Assert.False(isMissing);
                Assert.Contains("non-regular", refusal, StringComparison.OrdinalIgnoreCase);
            }
        }

        var tmp1 = Path.Combine(_workDir, ".stage-1");
        var dest = Path.Combine(_workDir, "target.txt");
        using (var s = SshLocalTransferPolicy.CreatePrivateNewFileStream(tmp1))
            s.Write("first"u8);

        Assert.True(SshLocalTransferPolicy.PublishNoReplace(tmp1, dest, out var pubErr, out _), pubErr);
        Assert.Equal("first", File.ReadAllText(dest));

        // Second PublishNoReplace must refuse without touching 'dest'.
        var tmp2 = Path.Combine(_workDir, ".stage-2");
        using (var s = SshLocalTransferPolicy.CreatePrivateNewFileStream(tmp2))
            s.Write("second"u8);
        Assert.False(SshLocalTransferPolicy.PublishNoReplace(tmp2, dest, out var collideErr, out _));
        Assert.Contains("already exists", collideErr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("first", File.ReadAllText(dest));
        File.Delete(tmp2);
    }

    [Fact]
    public async Task LocalTransferPolicy_VerifiedReplace_RefusesSameSizeSameMtimeByteChange()
    {
        var ct = TestContext.Current.CancellationToken;
        var dest = Path.Combine(_workDir, "data.txt");
        File.WriteAllText(dest, "AAAA");
        var origTime = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(dest, origTime);

        var (digest, _, err) = await SshLocalTransferPolicy.InspectRegularFileAsync(dest, 1024, ct);
        Assert.NotNull(digest);
        Assert.Null(err);

        // Mutate bytes with identical length and identical mtime!
        File.WriteAllText(dest, "BBBB");
        File.SetLastWriteTimeUtc(dest, origTime);

        var stage = Path.Combine(_workDir, ".stage-replace");
        using (var s = SshLocalTransferPolicy.CreatePrivateNewFileStream(stage))
            s.Write("CCCC"u8);

        var (ok, replaceErr) = await SshLocalTransferPolicy.PublishReplaceVerifiedAsync(
            _workDir, "data.txt", stage, dest, null, digest!.Sha256Hex, 1024, ct);
        Assert.False(ok);
        Assert.Contains("changed after approval", replaceErr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("BBBB", File.ReadAllText(dest));
        File.Delete(stage);
    }

    [Fact]
    public async Task LiveLoopback_UploadAndDownload_VerifyCreateOverwritePoliciesReplayAndRenderer()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackSshServer
        {
            ExpectedPassword = "pw",
            AllowSftpSubsystem = true,
            AdvertisePosixRename = true,
        };
        server.SftpFiles["/srv/remote.txt"] = Encoding.UTF8.GetBytes("remote-payload\n");
        server.SftpFiles["/srv/replace.txt"] = Encoding.UTF8.GetBytes("old-remote\n");

        File.WriteAllText(Path.Combine(_workDir, "upload.txt"), "local-payload\n");
        File.WriteAllText(Path.Combine(_workDir, "existing.txt"), "keep-or-replace\n");

        var cfg = new SshConfigParser(Path.Combine(_sshDir, "config"), _sshDir, _tempDir);
        var kh = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var agent = new OpenSshAgentClient(null);
        // TOFU 'y', password 'pw', then 'y' (upload create), 'y' (upload overwrite), 'y' (download create), 'y' (download overwrite)
        var prompter = new ScriptedPrompter(canPrompt: true, "pw", 'y', 'y', 'y', 'y', 'y');
        var mgr = new SshConnectionManager(new SshNetTransport(), cfg, kh, agent, prompter);
        await using var _ = mgr;

        var conn = await mgr.ConnectAsync(
            new SshConnectSpec($"rob@127.0.0.1:{server.Port}", RequestedMode: SshAccessMode.Full, InitialWorkDirectory: "/srv"),
            ct);
        Assert.True(conn.Succeeded, conn.ErrorMessage);

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Always);
        // allowUnattendedSsh = true to prove overwrite=true STILL prompts on TTY!
        var gate = new SshAuthorizationGate(
            localPolicy,
            mgr,
            new TestConsole(),
            prompter,
            allowUnattendedSsh: true,
            workDirectory: _workDir);
        var sshTools = new SshTools(mgr, gate, workDirectory: _workDir);

        var chatClient = new ScriptedChatClient(
        [
            new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("c-up1", "ssh_upload", new Dictionary<string, object?> { ["localPath"] = "upload.txt", ["remotePath"] = "new_remote.txt" }),
                new FunctionCallContent("c-up2", "ssh_upload", new Dictionary<string, object?> { ["localPath"] = "upload.txt", ["remotePath"] = "replace.txt" }),
                new FunctionCallContent("c-dl-fail", "ssh_download", new Dictionary<string, object?> { ["remotePath"] = "remote.txt", ["localPath"] = "existing.txt" }),
                new FunctionCallContent("c-dl1", "ssh_download", new Dictionary<string, object?> { ["remotePath"] = "remote.txt", ["localPath"] = "downloaded.txt" }),
                new FunctionCallContent("c-dl2", "ssh_download", new Dictionary<string, object?> { ["remotePath"] = "remote.txt", ["localPath"] = "existing.txt", ["overwrite"] = true }),
            ]),
            new ChatMessage(ChatRole.Assistant, "done"),
        ]);

        var opts = new AgentOptions
        {
            WorkDirectory = _workDir,
            AuthorizeTool = gate.AuthorizeAsync,
            ToolAuthorizationCorrelationId = "SharpCoder.Cli",
            ShowToolCallsInStream = true,
            EmitStructuredToolUpdates = true,
        };
        foreach (var t in sshTools.GetPermittedTools(mgr.Snapshot))
            opts.CustomTools.Add(t);

        var agentInstance = new CodingAgent(chatClient, opts);
        var session = new AgentSession();
        var channel = new SshTurnChannel(sessionId: session.SessionId);
        var stream = SshTurnStream.Wrap(agentInstance.ExecuteStreamingAsync(session, "transfer", ct), channel, ct);

        var updates = new List<ToolCallUpdate>();
        await foreach (var u in stream.WithCancellation(ct))
        {
            if (u.Kind == StreamingUpdateKind.ToolCallCompleted && u.ToolCall is { } tc)
                updates.Add(tc);
        }

        Assert.Equal("local-payload\n", Encoding.UTF8.GetString(server.SftpFiles["/srv/new_remote.txt"]));
        Assert.Equal("local-payload\n", Encoding.UTF8.GetString(server.SftpFiles["/srv/replace.txt"]));
        Assert.True(server.PosixRenameObserved);
        Assert.Equal("remote-payload\n", File.ReadAllText(Path.Combine(_workDir, "downloaded.txt")));
        Assert.Equal("remote-payload\n", File.ReadAllText(Path.Combine(_workDir, "existing.txt")));

        Assert.Contains("outcome=uploaded", chatClient.ResultsByCallId["c-up1"], StringComparison.Ordinal);
        Assert.Contains("outcome=uploaded", chatClient.ResultsByCallId["c-up2"], StringComparison.Ordinal);
        Assert.Contains("overwrite=true", chatClient.ResultsByCallId["c-dl-fail"], StringComparison.Ordinal);
        Assert.Contains("outcome=downloaded", chatClient.ResultsByCallId["c-dl1"], StringComparison.Ordinal);
        Assert.Contains("outcome=downloaded", chatClient.ResultsByCallId["c-dl2"], StringComparison.Ordinal);
        // Verify overwrite=true prompted even though allowUnattendedSsh=true (c-up1/c-up2/c-dl1 skipped prompt, ONLY c-dl2 prompted = 1)!
        Assert.Equal(1, prompter.ApprovalPrompts);

        // Verify SessionHistoryReplay round-trip for uploaded & downloaded outcomes!
        var turns = SessionHistoryReplay.ExtractTurns(session.MessageHistory);
        Assert.Single(turns);
        var steps = turns[0].Steps.OfType<SessionHistoryReplay.ReplayToolStep>().ToList();
        Assert.Equal(5, steps.Count);
        Assert.Equal("uploaded", SessionHistoryReplay.FormatToolCall(steps[0], 120).RightPlain);
        Assert.Equal("uploaded", SessionHistoryReplay.FormatToolCall(steps[1], 120).RightPlain);
        Assert.Equal("outcome unknown", SessionHistoryReplay.FormatToolCall(steps[2], 120).RightPlain);
        Assert.Equal("downloaded", SessionHistoryReplay.FormatToolCall(steps[3], 120).RightPlain);
        Assert.Equal("downloaded", SessionHistoryReplay.FormatToolCall(steps[4], 120).RightPlain);

        // Verify StructuredToolCallRenderer renders all transfer rows without error.
        var rc = new TestConsole { Profile = { Width = 120 } };
        var renderer = new StructuredToolCallRenderer(rc, ToolDisplayMode.Compact, raw: false);
        foreach (var tc in updates)
            renderer.Finished(tc);
        Assert.Contains("SSH Upload", rc.Output, StringComparison.Ordinal);
        Assert.Contains("SSH Download", rc.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DownloadOverwrite_NonInteractiveWithExplicitCliYes_StillFailsClosed()
    {
        var ct = TestContext.Current.CancellationToken;
        File.WriteAllText(Path.Combine(_workDir, "existing.txt"), "important");
        var cfg = new SshConfigParser(Path.Combine(_sshDir, "config"), _sshDir, _tempDir);
        var kh = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var agent = new OpenSshAgentClient(null);
        var prompter = new ScriptedPrompter(canPrompt: false, null);
        var fakeTransport = new FakeDownloadTransport();
        var mgr = new SshConnectionManager(fakeTransport, cfg, kh, agent, prompter);
        await using var _ = mgr;

        await mgr.ConnectAsync(new SshConnectSpec("rob@prod", RequestedMode: SshAccessMode.Full), ct);
        fakeTransport.LastSession!.Files["/srv/r.txt"] = "new"u8.ToArray();

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Never);
        var gate = new SshAuthorizationGate(
            localPolicy, mgr, new TestConsole(), prompter, allowUnattendedSsh: true, workDirectory: _workDir);

        var channel = new SshTurnChannel(sessionId: "s1");
        var detail = new ToolCallUpdate { CallId = "c1", Name = "ssh_download", Arguments = new Dictionary<string, object?>() };
        channel.BeginToolCall(detail);
        using var scope = SshTurnContext.EnterTurnScope(channel);

        var decision = await gate.AuthorizeSshAsync(
            "ssh_download",
            new Dictionary<string, object?> { ["remotePath"] = "/srv/r.txt", ["localPath"] = "existing.txt", ["overwrite"] = true },
            subAgentId: null,
            ct);
        channel.CompleteToolCall(detail);

        Assert.False(decision.IsAllowed);
        Assert.Contains("never bypassed by -y", decision.Reason, StringComparison.OrdinalIgnoreCase);

        // Workspace instruction file (AGENTS.md) on CreateNew also refuses non-interactive even with -y!
        var detail2 = new ToolCallUpdate { CallId = "c2", Name = "ssh_download", Arguments = new Dictionary<string, object?>() };
        channel.BeginToolCall(detail2);
        var decision2 = await gate.AuthorizeSshAsync(
            "ssh_download",
            new Dictionary<string, object?> { ["remotePath"] = "/srv/r.txt", ["localPath"] = "AGENTS.md" },
            subAgentId: null,
            ct);
        channel.CompleteToolCall(detail2);

        Assert.False(decision2.IsAllowed);
        Assert.Contains("workspace instruction", decision2.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TransferBudgetAndUnknownCommitOutcome_EnforcedAndRenderedAccurately()
    {
        var ct = TestContext.Current.CancellationToken;
        File.WriteAllText(Path.Combine(_workDir, "big.bin"), new string('A', 2048));
        var cfg = new SshConfigParser(Path.Combine(_sshDir, "config"), _sshDir, _tempDir);
        var kh = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var agent = new OpenSshAgentClient(null);
        var prompter = new ScriptedPrompter(canPrompt: true, null, 'y', 'y');
        var fakeTransport = new FakeDownloadTransport();
        var mgr = new SshConnectionManager(fakeTransport, cfg, kh, agent, prompter);
        await using var _ = mgr;

        await mgr.ConnectAsync(new SshConnectSpec("rob@prod", RequestedMode: SshAccessMode.Full), ct);

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Never);
        var gate = new SshAuthorizationGate(
            localPolicy, mgr, new TestConsole(), prompter, allowUnattendedSsh: true, workDirectory: _workDir);
        var tools = new SshTools(mgr, gate, workDirectory: _workDir);

        // Budget smaller than 2048 -> refuses upload before commit!
        var channel = new SshTurnChannel(sessionId: "s1", maxTurnTransferBytes: 1024);
        using var scope = SshTurnContext.EnterTurnScope(channel);
        var d1 = new ToolCallUpdate { CallId = "u1", Name = "ssh_upload", Arguments = new Dictionary<string, object?>() };
        channel.BeginToolCall(d1);
        var dec1 = await gate.AuthorizeSshAsync(
            "ssh_upload",
            new Dictionary<string, object?> { ["localPath"] = "big.bin", ["remotePath"] = "/srv/big.bin" },
            subAgentId: null,
            ct);
        Assert.True(dec1.IsAllowed);
        var res1 = await tools.ssh_upload("big.bin", "/srv/big.bin", ct);
        channel.CompleteToolCall(d1);
        Assert.Contains("budget exhausted", res1, StringComparison.OrdinalIgnoreCase);
        Assert.False(fakeTransport.LastSession!.Files.ContainsKey("/srv/big.bin"));

        // Unknown rename outcome renders as unknown in live StructuredToolCallRenderer and SessionHistoryReplay!
        // Also verify beforeRenameCheck refuses if remote target appears during streaming.
        var channelCheck = new SshTurnChannel(sessionId: "s1");
        using (SshTurnContext.EnterTurnScope(channelCheck))
        {
            var checkArgs = new Dictionary<string, object?> { ["localPath"] = "big.bin", ["remotePath"] = "/srv/raced.bin" };
            var dCheck = new ToolCallUpdate { CallId = "u-race", Name = "ssh_upload", Arguments = checkArgs };
            channelCheck.BeginToolCall(dCheck);
            Assert.True((await gate.AuthorizeSshAsync("ssh_upload", checkArgs, null, ct)).IsAllowed);
            fakeTransport.LastSession.OnBeforeUploadRename = () => fakeTransport.LastSession.Files["/srv/raced.bin"] = "appeared"u8.ToArray();
            var raceRes = await tools.ssh_upload("big.bin", "/srv/raced.bin", ct);
            channelCheck.CompleteToolCall(dCheck);
            Assert.Contains("appeared after approval", raceRes, StringComparison.OrdinalIgnoreCase);
            fakeTransport.LastSession.OnBeforeUploadRename = null;
        }

        fakeTransport.LastSession.ForceUnknownRenameOutcome = true;
        var channel2 = new SshTurnChannel(sessionId: "s1");
        using var scope2 = SshTurnContext.EnterTurnScope(channel2);
        var uploadArgs = new Dictionary<string, object?>
        {
            ["localPath"] = "big.bin",
            ["remotePath"] = "/srv/unknown.bin",
        };
        var d2 = new ToolCallUpdate { CallId = "u2", Name = "ssh_upload", Arguments = uploadArgs };
        channel2.BeginToolCall(d2);
        var dec2 = await gate.AuthorizeSshAsync("ssh_upload", uploadArgs, subAgentId: null, ct);
        Assert.True(dec2.IsAllowed);
        var res2 = await tools.ssh_upload("big.bin", "/srv/unknown.bin", ct);
        var completed = new ToolCallUpdate { CallId = "u2", Name = "ssh_upload", Arguments = uploadArgs, Result = res2 };
        channel2.CompleteToolCall(completed);

        Assert.Contains("outcome=unknown", res2, StringComparison.Ordinal);
        Assert.True(SshRenderFactsStore.TryGet(completed, out var facts));
        Assert.True(facts!.CommitOutcomeUnknown);

        var rc = new TestConsole { Profile = { Width = 120 } };
        new StructuredToolCallRenderer(rc, ToolDisplayMode.Compact, raw: false).Finished(completed);
        Assert.Contains("?", rc.Output, StringComparison.Ordinal);
        Assert.Contains("outcome unknown", rc.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TransferAuthorization_BlanketGrantDoesNotCoverDownload_And_SubAgentIdRefusedWithoutPoisoningParentSlot()
    {
        var ct = TestContext.Current.CancellationToken;
        File.WriteAllText(Path.Combine(_workDir, "up.txt"), "hello");
        var cfg = new SshConfigParser(Path.Combine(_sshDir, "config"), _sshDir, _tempDir);
        var kh = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var agent = new OpenSshAgentClient(null);
        // 'a' grants SSH Full blanket for remote exec/upload, then 'n' declines ssh_download!
        var prompter = new ScriptedPrompter(canPrompt: true, null, 'a', 'n');
        var fakeTransport = new FakeDownloadTransport();
        var mgr = new SshConnectionManager(fakeTransport, cfg, kh, agent, prompter);
        await using var _ = mgr;

        await mgr.ConnectAsync(new SshConnectSpec("rob@prod", RequestedMode: SshAccessMode.Full), ct);
        fakeTransport.LastSession!.Files["/srv/r.txt"] = "remote"u8.ToArray();

        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Auto);
        var gate = new SshAuthorizationGate(
            localPolicy, mgr, new TestConsole(), prompter, allowUnattendedSsh: false, workDirectory: _workDir);
        var tools = new SshTools(mgr, gate, workDirectory: _workDir);

        var ch = new SshTurnChannel(sessionId: "s1");
        using var scope = SshTurnContext.EnterTurnScope(ch);

        // 1. Grant remote blanket via ssh_exec ('a')
        var dExec = new ToolCallUpdate { CallId = "e1", Name = "ssh_exec", Arguments = new Dictionary<string, object?>() };
        ch.BeginToolCall(dExec);
        Assert.True((await gate.AuthorizeSshAsync("ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, null, ct)).IsAllowed);
        ch.CompleteToolCall(dExec);

        // 2. Sub-agent trying ssh_upload is denied without poisoning parent slot!
        var dUp = new ToolCallUpdate { CallId = "u1", Name = "ssh_upload", Arguments = new Dictionary<string, object?>() };
        ch.BeginToolCall(dUp);
        var subDenial = await gate.AuthorizeSshAsync(
            "ssh_upload",
            new Dictionary<string, object?> { ["localPath"] = "up.txt", ["remotePath"] = "/srv/up.txt" },
            subAgentId: "sub-1",
            ct);
        Assert.False(subDenial.IsAllowed);
        // Parent ssh_upload still works in the same slot (covered by 'a' remote grant)!
        var parentAllow = await gate.AuthorizeSshAsync(
            "ssh_upload",
            new Dictionary<string, object?> { ["localPath"] = "up.txt", ["remotePath"] = "/srv/up.txt" },
            subAgentId: null,
            ct);
        Assert.True(parentAllow.IsAllowed);
        var upRes = await tools.ssh_upload("up.txt", "/srv/up.txt", ct);
        Assert.Contains("outcome=uploaded", upRes, StringComparison.Ordinal);
        ch.CompleteToolCall(dUp);

        // 3. ssh_download still prompts ('n' declines) — remote blanket grant did NOT authorize local download!
        var promptsBefore = prompter.ApprovalPrompts;
        var dDl = new ToolCallUpdate { CallId = "d1", Name = "ssh_download", Arguments = new Dictionary<string, object?>() };
        ch.BeginToolCall(dDl);
        var dlDec = await gate.AuthorizeSshAsync(
            "ssh_download",
            new Dictionary<string, object?> { ["remotePath"] = "/srv/r.txt", ["localPath"] = "dl.txt" },
            subAgentId: null,
            ct);
        ch.CompleteToolCall(dDl);
        Assert.False(dlDec.IsAllowed);
        Assert.Equal(promptsBefore + 1, prompter.ApprovalPrompts);
    }

    private sealed class FakeDownloadTransport : ISshTransport
    {
        public FakeTransferSession? LastSession { get; private set; }
        public Task<SshConnectOutcome> ConnectAsync(SshConnectRequest request, long generationId, CancellationToken ct)
        {
            LastSession = new FakeTransferSession(generationId, request.ResolvedConfig);
            return Task.FromResult<SshConnectOutcome>(new SshConnectOutcome.Succeeded(
                LastSession, SshAuthMethodKind.SshAgent, SftpAvailable: true, null, []));
        }
    }

    private sealed class FakeTransferSession(long genId, SshResolvedConfig cfg) : ISshSession
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
        public bool ForceUnknownRenameOutcome { get; set; }
        public Action? OnBeforeUploadRename { get; set; }
        public long GenerationId => genId;
        public SshPinnedHostKey PinnedHostKey { get; } = SshPinnedHostKey.Create(cfg.HostName, cfg.Port, "ssh-ed25519", [1, 2, 3, 4]);
        public SshResolvedConfig Config => cfg;
        public SshAuthMethodKind AuthMethod => SshAuthMethodKind.SshAgent;
        public bool IsConnected { get; private set; } = true;
        public bool SftpAvailable => IsConnected;
        public bool SftpSupportsPosixRename => true;
        public event Action<long, string>? TransportLost { add { } remove { } }
        public Task<SshExecResult> ExecuteAsync(string command, TimeSpan timeout, int maxCharsPerStream, int maxRawBytesPerStream, CancellationToken ct) => throw new NotImplementedException();
        public Task<byte[]> SftpReadBytesAsync(string remotePath, int maxBytes, TimeSpan timeout, CancellationToken ct) => throw new NotImplementedException();
        public Task<SshDirectoryEntry> SftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            Files.TryGetValue(remotePath, out var b)
                ? Task.FromResult(new SshDirectoryEntry(remotePath, false, false, b.Length, "rw-r--r--", DateTime.UtcNow, 644, true))
                : throw new SshOperationException("Not found");
        public Task<SshDirectoryEntry?> TrySftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult<SshDirectoryEntry?>(Files.TryGetValue(remotePath, out var b)
                ? new SshDirectoryEntry(remotePath, false, false, b.Length, "rw-r--r--", DateTime.UtcNow, 644, true)
                : null);
        public Task<SshDirectoryEntry> SftpStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(new SshDirectoryEntry(remotePath, true, false, 0, "rwxr-xr-x", DateTime.UtcNow, 755, false));
        public Task<(IReadOnlyList<SshDirectoryEntry> Entries, bool Truncated)> SftpListDirectoryAsync(string remotePath, int maxRawEntries, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task SftpCreateNewAndRenameAsync(string tempPath, string finalPath, byte[] bytes, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task SftpOverwriteViaPosixRenameAsync(string tempPath, string finalPath, byte[] bytes, short? preserveUnixMode, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<SshStreamTransferResult> SftpUploadFileToTempAsync(string localSourcePath, string remoteTempPath, long maxBytes, Func<long, bool>? reserveBytesBeforeChunk, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public async Task<SshStreamTransferResult> SftpUploadFileToTempAndRenameAsync(string localSourcePath, string remoteTempPath, string remoteFinalPath, long maxBytes, bool overwriteExisting, short? preserveUnixMode, Func<long, bool>? reserveBytesBeforeChunk, Func<SshDirectoryEntry?, CancellationToken, Task<string?>>? beforeRenameCheck, TimeSpan timeout, CancellationToken ct)
        {
            var data = await File.ReadAllBytesAsync(localSourcePath, ct);
            if (reserveBytesBeforeChunk is not null && !reserveBytesBeforeChunk(data.Length))
                return new SshStreamTransferResult(SshStreamTransferOutcome.PreCommitFailed, 0, "Budget exhausted.");
            OnBeforeUploadRename?.Invoke();
            if (beforeRenameCheck is not null)
            {
                var stat = Files.TryGetValue(remoteFinalPath, out var existing)
                    ? new SshDirectoryEntry(remoteFinalPath, false, false, existing.Length, "rw-r--r--", DateTime.UtcNow, 644, true)
                    : null;
                var refusal = await beforeRenameCheck(stat, ct);
                if (!string.IsNullOrEmpty(refusal))
                    return new SshStreamTransferResult(SshStreamTransferOutcome.PreCommitFailed, data.Length, refusal);
            }
            if (ForceUnknownRenameOutcome)
                return new SshStreamTransferResult(SshStreamTransferOutcome.CommitOutcomeUnknown, data.Length, "Rename outcome is unknown.", IsTransportLost: true);
            Files[remoteFinalPath] = data;
            return new SshStreamTransferResult(SshStreamTransferOutcome.Succeeded, data.Length);
        }
        public Task<SshStreamTransferResult> SftpDownloadToPrivateTempFileAsync(string remotePath, string localTempPath, long maxBytes, Func<long, bool>? reserveBytesBeforeChunk, TimeSpan timeout, CancellationToken ct, Action<long>? refundUnusedBytes = null) =>
            throw new NotImplementedException();
        public Task SftpDeleteFileBestEffortAsync(string remotePath, TimeSpan timeout, CancellationToken ct) => Task.CompletedTask;
        public void RevokeAndAbort() => IsConnected = false;
        public ValueTask DisposeAsync() { IsConnected = false; return ValueTask.CompletedTask; }
    }

    private sealed class DummyLocalPrompter : IToolConfirmationPrompter
    {
        public Task<ToolConfirmationAnswer> AskAsync(ToolAuthorizationContext context, CancellationToken ct) =>
            Task.FromResult(ToolConfirmationAnswer.Yes);
    }

    private sealed class ScriptedPrompter(bool canPrompt, string? secret, params char[] keys) : ISshAuthPrompter
    {
        private readonly Queue<char> _keys = new(keys);
        public int ApprovalPrompts { get; private set; }
        public bool CanPrompt => canPrompt;
        public Task<SshHostKeyDecision> ConfirmUnknownHostKeyAsync(SshHostKeyInfo info, bool canSavePin, SshStrictHostKeyChecking strictPolicy, CancellationToken ct) =>
            Task.FromResult(canPrompt ? SshHostKeyDecision.TrustAndSave : SshHostKeyDecision.Deny);
        public Task ShowHostKeyConflictAsync(SshHostKeyInfo info, bool isRevoked, CancellationToken ct) => Task.CompletedTask;
        public Task<char[]?> PromptSecretAsync(string promptLabel, CancellationToken ct) =>
            Task.FromResult(secret?.ToCharArray());
        public Task<char[][]?> PromptKeyboardInteractiveAsync(SshKeyboardInteractivePrompt prompt, CancellationToken ct) =>
            Task.FromResult<char[][]?>(null);
        public Task<char?> PromptSingleKeyAsync(IReadOnlySet<char> allowedLowerChars, char defaultLowerChar, CancellationToken ct) =>
            Task.FromResult<char?>(_keys.Count > 0 ? _keys.Dequeue() : defaultLowerChar);
        public Task<char?> PromptApprovalAsync(
            Action renderPreviewAndPrompt,
            IReadOnlySet<char> allowedLowerChars,
            char defaultLowerChar,
            Action<char?>? onAnswered,
            CancellationToken ct)
        {
            ApprovalPrompts++;
            renderPreviewAndPrompt();
            var k = _keys.Count > 0 ? _keys.Dequeue() : defaultLowerChar;
            onAnswered?.Invoke(k);
            return Task.FromResult<char?>(k);
        }
    }

    private sealed class ScriptedChatClient(IReadOnlyList<ChatMessage> scriptedResponses) : IChatClient
    {
        private int _index;
        public Dictionary<string, string> ResultsByCallId { get; } = new(StringComparer.Ordinal);
        public ChatClientMetadata Metadata => new("fake", null, "fake-model");
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var msg in messages.Where(m => m.Role == ChatRole.Tool))
            {
                foreach (var frc in msg.Contents.OfType<FunctionResultContent>())
                    ResultsByCallId[frc.CallId] = frc.Result?.ToString() ?? string.Empty;
            }
            var reply = _index < scriptedResponses.Count
                ? scriptedResponses[_index++]
                : new ChatMessage(ChatRole.Assistant, "done");
            foreach (var content in reply.Contents)
                yield return new ChatResponseUpdate(ChatRole.Assistant, [content]);
            await Task.CompletedTask;
        }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
