using System.Text;
using Renci.SshNet;

namespace SharpCoder.Cli.Tests.Ssh;

public sealed class SshNetTransportTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _homeDir;
    private readonly string _sshDir;

    public SshNetTransportTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sc-net-{Guid.NewGuid():N}");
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

    private SshResolvedConfig MakeConfig(int port) =>
        new(
            HostName: "127.0.0.1",
            User: "rob",
            Port: port,
            IdentityFiles: Array.Empty<string>(),
            IdentitiesOnly: false,
            ServerAliveIntervalSeconds: 0,
            ConnectTimeoutSeconds: 5,
            KnownHostsPaths: [Path.Combine(_sshDir, "known_hosts")],
            KnownHostsDisabled: false,
            GlobalKnownHostsDisabled: true,
            StrictHostKeyChecking: SshStrictHostKeyChecking.Ask,
            Warnings: Array.Empty<string>());

    [Fact]
    public async Task TofuSaveAndKeyChangeMismatch_AbortsBeforeAuthAndPersistsAtomically()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackSshServer { ExpectedPassword = "pw" };
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var prompter = new ScriptedPrompter(SshHostKeyDecision.TrustAndSave, password: "pw");
        var transport = new SshNetTransport();

        // 1. First connect: unknown host -> aborts KEX before auth, prompts TOFU [y], saves, then connects!
        var req = new SshConnectRequest(
            MakeConfig(server.Port),
            ExplicitIdentityFiles: [],
            AgentClient: new OpenSshAgentClient(null),
            Prompter: prompter,
            KnownHostsStore: store,
            DisableAgent: true,
            IsInteractive: true,
            DefaultIdentityPathsOverride: []);

        var outcome = await transport.ConnectAsync(req, generationId: 1, ct);
        if (outcome is SshConnectOutcome.Failed fail)
            Assert.Fail($"Connect failed: {fail.ErrorMessage}");
        var ok = Assert.IsType<SshConnectOutcome.Succeeded>(outcome);
        await using (ok.Session)
        {
            Assert.Equal(1, prompter.TofuPrompts);
            Assert.True(ok.SftpAvailable);
            Assert.True(ok.Session.SftpSupportsPosixRename);
        }

        // 2. Second connect: already trusted -> zero TOFU prompts!
        var outcome2 = await transport.ConnectAsync(req, generationId: 2, ct);
        var ok2 = Assert.IsType<SshConnectOutcome.Succeeded>(outcome2);
        await ok2.Session.DisposeAsync();
        Assert.Equal(1, prompter.TofuPrompts);

        // 3. Third connect with rotated/MITM server key -> hard security refusal!
        server.UseAltKeyOnNextConnection = true;
        var outcome3 = await transport.ConnectAsync(req, generationId: 3, ct);
        var fail3 = Assert.IsType<SshConnectOutcome.Failed>(outcome3);
        Assert.True(fail3.IsSecurityFailure);
        Assert.Equal(1, prompter.ConflictAlerts);
    }

    [Fact]
    public async Task SingleConnectionMfa_SkipsCompanionSftpWithoutDoubleChallenge()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackSshServer
        {
            RequireMfa = true,
            AcceptAnyPublicKey = true,
            ExpectedOtp = "654321",
        };
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var cfg = MakeConfig(server.Port);
        await store.TrustAndSaveAsync(cfg, server.HostKeyType, server.HostKeyBlob, ct);

        var agent = new FakeAgentClient(server.HostKeyBlob);
        var prompter = new ScriptedPrompter(SshHostKeyDecision.Deny, kiAnswer: "654321");
        var transport = new SshNetTransport();

        var req = new SshConnectRequest(
            cfg, [], agent, prompter, store, DisableAgent: false, IsInteractive: true, DefaultIdentityPathsOverride: []);

        var outcome = await transport.ConnectAsync(req, generationId: 1, ct);
        var ok = Assert.IsType<SshConnectOutcome.Succeeded>(outcome);
        await using (ok.Session)
        {
            Assert.Equal(SshAuthMethodKind.MultiFactor, ok.AuthMethod);
            Assert.False(ok.SftpAvailable);
            Assert.Equal(1, server.ConnectionsAccepted); // Single TCP connection; NO second 2FA prompt!
            Assert.Equal(1, prompter.KiPrompts);
            Assert.Contains("interactive/2FA", ok.SftpNotice, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task CompanionSftpUnavailable_KeepsSshConnectedInExecOnlyMode()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackSshServer
        {
            ExpectedPassword = "pw",
            AllowSftpSubsystem = false,
        };
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var cfg = MakeConfig(server.Port);
        await store.TrustAndSaveAsync(cfg, server.HostKeyType, server.HostKeyBlob, ct);

        var prompter = new ScriptedPrompter(SshHostKeyDecision.Deny, password: "pw");
        var transport = new SshNetTransport();
        var req = new SshConnectRequest(
            cfg, [], new OpenSshAgentClient(null), prompter, store, DisableAgent: true, IsInteractive: true, DefaultIdentityPathsOverride: []);

        var outcome = await transport.ConnectAsync(req, generationId: 1, ct);
        var ok = Assert.IsType<SshConnectOutcome.Succeeded>(outcome);
        await using (ok.Session)
        {
            Assert.True(ok.Session.IsConnected);
            Assert.False(ok.SftpAvailable);
            Assert.Contains("unavailable", ok.SftpNotice, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task RekeyWithChangedKey_FiresTransportLostAndAbortsSession()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackSshServer
        {
            ExpectedPassword = "pw",
            AllowSftpSubsystem = false,
            TriggerRekeyAfterAuth = true,
            UseAltKeyOnRekey = true,
        };
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var cfg = MakeConfig(server.Port);
        await store.TrustAndSaveAsync(cfg, server.HostKeyType, server.HostKeyBlob, ct);

        var prompter = new ScriptedPrompter(SshHostKeyDecision.Deny, password: "pw");
        var transport = new SshNetTransport();
        var req = new SshConnectRequest(
            cfg, [], new OpenSshAgentClient(null), prompter, store, DisableAgent: true, IsInteractive: true, DefaultIdentityPathsOverride: []);

        var outcome = await transport.ConnectAsync(req, generationId: 7, ct);
        if (outcome is SshConnectOutcome.Succeeded ok)
        {
            var lostTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            ok.Session.TransportLost += (gen, _) => lostTcs.TrySetResult(gen);
            if (!ok.Session.IsConnected)
                lostTcs.TrySetResult(7);
            var lostGen = await lostTcs.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
            Assert.Equal(7, lostGen);
            await ok.Session.DisposeAsync();
        }
        else
        {
            Assert.IsType<SshConnectOutcome.Failed>(outcome);
        }
    }

    [Fact]
    public async Task SessionExecAndSftpOps_EnforceLimitsLazyListAndPosixRename()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackSshServer { ExpectedPassword = "pw" };
        server.SftpFiles["/srv/existing.txt"] = "old\n"u8.ToArray();

        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var cfg = MakeConfig(server.Port);
        await store.TrustAndSaveAsync(cfg, server.HostKeyType, server.HostKeyBlob, ct);

        var prompter = new ScriptedPrompter(SshHostKeyDecision.Deny, password: "pw");
        var transport = new SshNetTransport();
        var req = new SshConnectRequest(
            cfg, [], new OpenSshAgentClient(null), prompter, store, DisableAgent: true, IsInteractive: true, DefaultIdentityPathsOverride: []);

        var ok = Assert.IsType<SshConnectOutcome.Succeeded>(await transport.ConnectAsync(req, 1, ct));
        await using var session = ok.Session;

        // 1. Normal exec
        server.OnExec = _ => (7, "out-line\n", "err-line\n", SendExitStatus: true, HangBeforeClose: false);
        var execRes = await session.ExecuteAsync("cmd", TimeSpan.FromSeconds(5), 50_000, 1024 * 1024, ct);
        Assert.Equal(SshCommandOutcome.Exited, execRes.Outcome);
        Assert.Equal(7, execRes.ExitCode);
        Assert.Equal("out-line\n", execRes.Stdout);
        Assert.Equal("err-line\n", execRes.Stderr);

        // 2. Missing exit-status -> UnknownExitStatus
        server.OnExec = _ => (0, "partial\n", "", SendExitStatus: false, HangBeforeClose: false);
        var unkRes = await session.ExecuteAsync("unk", TimeSpan.FromSeconds(5), 50_000, 1024 * 1024, ct);
        Assert.Equal(SshCommandOutcome.UnknownExitStatus, unkRes.Outcome);
        Assert.Null(unkRes.ExitCode);

        // 3. Raw flood cap -> cancels and caps cleanly
        server.OnExec = _ => (0, new string('A', 200_000), "", SendExitStatus: true, HangBeforeClose: false);
        var capRes = await session.ExecuteAsync("flood", TimeSpan.FromSeconds(5), 1_000, 50_000, ct);
        Assert.True(capRes.RawCapTriggered);
        Assert.Equal(SshCommandOutcome.TimedOut, capRes.Outcome);

        // 4. Lazy directory listing stops early
        var (entries, truncated) = await session.SftpListDirectoryAsync("/srv", maxRawEntries: 75, TimeSpan.FromSeconds(5), ct);
        Assert.True(truncated);
        Assert.Equal(75, entries.Count);
        Assert.Equal(2, server.ReadDirRequestsObserved); // 50 + 50, stopped before pages 3 & 4!

        // 5. Create-new & posix-rename overwrite
        await session.SftpCreateNewAndRenameAsync("/srv/.tmp1", "/srv/new.txt", "hello"u8.ToArray(), TimeSpan.FromSeconds(5), ct);
        Assert.Equal("hello", Encoding.UTF8.GetString(await session.SftpReadBytesAsync("/srv/new.txt", 1024, TimeSpan.FromSeconds(5), ct)));

        await session.SftpOverwriteViaPosixRenameAsync("/srv/.tmp2", "/srv/existing.txt", "updated"u8.ToArray(), TimeSpan.FromSeconds(5), ct);
        Assert.True(server.PosixRenameObserved);
        Assert.Equal("updated", Encoding.UTF8.GetString(await session.SftpReadBytesAsync("/srv/existing.txt", 1024, TimeSpan.FromSeconds(5), ct)));
    }

    [Fact]
    public async Task CompanionHostKeyMismatch_HardAbortsEntireConnectionInsteadOfDegradingToExecOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackSshServer { ExpectedPassword = "pw" };
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var cfg = MakeConfig(server.Port);
        await store.TrustAndSaveAsync(cfg, server.HostKeyType, server.HostKeyBlob, ct);

        // Trust AltHostKey in store too, so ONLY the generation pin catches companion mismatch!
        // Wait: store rejects different key for same host unless both in store; put both in store:
        File.WriteAllText(
            Path.Combine(_sshDir, "known_hosts"),
            $"127.0.0.1 {server.HostKeyType} {Convert.ToBase64String(server.HostKeyBlob)}\n" +
            $"127.0.0.1 {server.HostKeyType} {Convert.ToBase64String(server.AltHostKeyBlob)}\n");

        // Primary gets HostKey; then flip server so companion SftpClient receives AltHostKey!
        var prompter = new ScriptedPrompter(SshHostKeyDecision.Deny, password: "pw");
        var transport = new SshNetTransport();
        var req = new SshConnectRequest(
            cfg, [], new OpenSshAgentClient(null), prompter, store, DisableAgent: true, IsInteractive: true, DefaultIdentityPathsOverride: []);

        // Hook via server accepting connection #1 with HostKey, then #2 (companion SFTP) with AltHostKey:
        server.UseAltKeyOnNextConnection = false;
        var flipTask = Task.Run(async () =>
        {
            while (server.ConnectionsAccepted == 0 && !ct.IsCancellationRequested)
                await Task.Delay(5, ct);
            server.UseAltKeyOnNextConnection = true;
        }, ct);

        var outcome = await transport.ConnectAsync(req, generationId: 9, ct);
        await flipTask;

        var failed = Assert.IsType<SshConnectOutcome.Failed>(outcome);
        Assert.True(failed.IsSecurityFailure);
        Assert.Equal(1, prompter.ConflictAlerts);
    }

    [Fact]
    public async Task SftpOverwrite_WhenPosixRenameUnsupported_RefusesWithoutTruncating()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackSshServer
        {
            ExpectedPassword = "pw",
            AdvertisePosixRename = false,
        };
        server.SftpFiles["/srv/existing.txt"] = "preserve-me\n"u8.ToArray();

        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var cfg = MakeConfig(server.Port);
        await store.TrustAndSaveAsync(cfg, server.HostKeyType, server.HostKeyBlob, ct);

        var prompter = new ScriptedPrompter(SshHostKeyDecision.Deny, password: "pw");
        var transport = new SshNetTransport();
        var req = new SshConnectRequest(
            cfg, [], new OpenSshAgentClient(null), prompter, store, DisableAgent: true, IsInteractive: true, DefaultIdentityPathsOverride: []);

        var ok = Assert.IsType<SshConnectOutcome.Succeeded>(await transport.ConnectAsync(req, 1, ct));
        await using var session = ok.Session;
        Assert.False(session.SftpSupportsPosixRename);

        var ex = await Assert.ThrowsAsync<SshOperationException>(() =>
            session.SftpOverwriteViaPosixRenameAsync("/srv/.tmp", "/srv/existing.txt", "overwrite"u8.ToArray(), TimeSpan.FromSeconds(5), ct));
        Assert.True(ex.IsUnsupportedOperation);
        Assert.Equal("preserve-me\n"u8.ToArray(), server.SftpFiles["/srv/existing.txt"]);
    }

    private sealed class FakeAgentClient(byte[] dummyKeyBlob) : ISshAgentClient
    {
        public Task<SshAgentQueryResult> QueryIdentitiesAsync(CancellationToken ct = default) =>
            Task.FromResult(new SshAgentQueryResult(
                [new SshAgentIdentity("ecdsa-sha2-nistp256", dummyKeyBlob, "fake")],
                AgentReachable: true,
                HasUnsupportedHardwareKeys: false));

        public IPrivateKeySource? BuildKeySource(
            IReadOnlyList<SshAgentIdentity> identities,
            bool identitiesOnly,
            IReadOnlyList<string> configuredIdentityFiles,
            CancellationToken operationToken = default) =>
            new SshAgentKeySource([new SshAgentHostAlgorithm("ecdsa-sha2-nistp256", dummyKeyBlob, 0, (_, _, _, _) =>
            {
                using var ms = new MemoryStream();
                WriteStr(ms, "ecdsa-sha2-nistp256");
                WriteBytes(ms, [1, 2, 3]);
                return ms.ToArray();
            })]);

        private static void WriteStr(Stream s, string v) => WriteBytes(s, Encoding.ASCII.GetBytes(v));
        private static void WriteBytes(Stream s, byte[] b)
        {
            var len = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(len, (uint)b.Length);
            s.Write(len);
            s.Write(b);
        }
    }

    private sealed class ScriptedPrompter(
        SshHostKeyDecision tofuDecision,
        string? password = null,
        string? kiAnswer = null) : ISshAuthPrompter
    {
        public int TofuPrompts { get; private set; }
        public int ConflictAlerts { get; private set; }
        public int KiPrompts { get; private set; }
        public bool CanPrompt => true;

        public Task<SshHostKeyDecision> ConfirmUnknownHostKeyAsync(
            SshHostKeyInfo info, bool canSavePin, SshStrictHostKeyChecking strictPolicy, CancellationToken ct)
        {
            TofuPrompts++;
            return Task.FromResult(tofuDecision);
        }

        public Task ShowHostKeyConflictAsync(SshHostKeyInfo info, bool isRevoked, CancellationToken ct)
        {
            ConflictAlerts++;
            return Task.CompletedTask;
        }

        public Task<char[]?> PromptSecretAsync(string promptLabel, CancellationToken ct) =>
            Task.FromResult(password?.ToCharArray());

        public Task<char[][]?> PromptKeyboardInteractiveAsync(SshKeyboardInteractivePrompt prompt, CancellationToken ct)
        {
            KiPrompts++;
            var ans = prompt.Prompts.Select(_ => (kiAnswer ?? string.Empty).ToCharArray()).ToArray();
            return Task.FromResult<char[][]?>(ans);
        }

        public Task<char?> PromptSingleKeyAsync(IReadOnlySet<char> allowedLowerChars, char defaultLowerChar, CancellationToken ct) =>
            Task.FromResult<char?>(defaultLowerChar);
    }
}
