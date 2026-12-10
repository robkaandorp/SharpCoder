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
    public async Task TofuSaveAndKeyChangeMismatch_AbortsBeforeAuthSendsZeroStartupRenamesAndPersistsAtomically()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackSshServer { ExpectedPassword = "pw" };
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var prompter = new ScriptedPrompter(SshHostKeyDecision.TrustAndSave, password: "pw");
        var transport = new SshNetTransport();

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
            // Zero mutating rename probes sent during connect!
            Assert.False(server.PosixRenameObserved);
        }

        // Second connect: already trusted -> zero TOFU prompts!
        var outcome2 = await transport.ConnectAsync(req, generationId: 2, ct);
        var ok2 = Assert.IsType<SshConnectOutcome.Succeeded>(outcome2);
        await ok2.Session.DisposeAsync();
        Assert.Equal(1, prompter.TofuPrompts);

        // Third connect with rotated/MITM server key -> hard security refusal BEFORE any USERAUTH!
        var authBefore = server.UserAuthAttemptsObserved;
        server.UseAltKeyOnNextConnection = true;
        var outcome3 = await transport.ConnectAsync(req, generationId: 3, ct);
        var fail3 = Assert.IsType<SshConnectOutcome.Failed>(outcome3);
        Assert.True(fail3.IsSecurityFailure);
        Assert.Equal(1, prompter.ConflictAlerts);
        Assert.Equal(authBefore, server.UserAuthAttemptsObserved); // zero auth packets sent!
    }

    [Fact]
    public async Task NonInteractiveUnknownHost_RefusesEvenIfPrompterClaimsCanPrompt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackSshServer { ExpectedPassword = "pw" };
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var prompter = new ScriptedPrompter(SshHostKeyDecision.TrustAndSave, password: "pw");
        var transport = new SshNetTransport();

        var req = new SshConnectRequest(
            MakeConfig(server.Port), [], new OpenSshAgentClient(null), prompter, store,
            DisableAgent: true, IsInteractive: false, DefaultIdentityPathsOverride: []);

        var outcome = await transport.ConnectAsync(req, generationId: 1, ct);
        var failed = Assert.IsType<SshConnectOutcome.Failed>(outcome);
        Assert.Equal(0, prompter.TofuPrompts);
        Assert.Equal(0, server.UserAuthAttemptsObserved);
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
            Assert.Equal(1, server.ConnectionsAccepted);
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
    public async Task RekeyWithChangedKey_MustFailSecurityCheckOrFireTransportLost()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackSshServer
        {
            ExpectedPassword = "pw",
            AllowSftpSubsystem = false,
            TriggerRekeyAfterAuth = true,
            UseAltKeyOnRekey = true,
        };
        // Trust BOTH keys in known_hosts under exact [127.0.0.1]:port so ONLY the lifetime generation pin catches the rekey key swap!
        File.WriteAllText(
            Path.Combine(_sshDir, "known_hosts"),
            $"[127.0.0.1]:{server.Port} {server.HostKeyType} {Convert.ToBase64String(server.HostKeyBlob)}\n" +
            $"[127.0.0.1]:{server.Port} {server.HostKeyType} {Convert.ToBase64String(server.AltHostKeyBlob)}\n");

        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var cfg = MakeConfig(server.Port);
        var prompter = new ScriptedPrompter(SshHostKeyDecision.Deny, password: "pw");
        var transport = new SshNetTransport();
        var req = new SshConnectRequest(
            cfg, [], new OpenSshAgentClient(null), prompter, store, DisableAgent: true, IsInteractive: true, DefaultIdentityPathsOverride: []);

        var outcome = await transport.ConnectAsync(req, generationId: 7, ct);
        if (outcome is SshConnectOutcome.Failed fail)
        {
            // Early rekey caught before session publication -> MUST be typed security failure!
            Assert.True(fail.IsSecurityFailure);
            Assert.NotNull(fail.SecurityFailureInfo);
        }
        else
        {
            var ok = Assert.IsType<SshConnectOutcome.Succeeded>(outcome);
            var lostTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            ok.Session.TransportLost += (gen, _) => lostTcs.TrySetResult(gen);
            if (!ok.Session.IsConnected)
                lostTcs.TrySetResult(7);
            var lostGen = await lostTcs.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
            Assert.Equal(7, lostGen);
            Assert.False(ok.Session.IsConnected);
            await ok.Session.DisposeAsync();
        }
    }

    [Fact]
    public async Task CompanionHostKeyMismatch_DeterministicConn2AltKey_HardAbortsEntireConnection()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackSshServer { ExpectedPassword = "pw" };
        // Connection 1 (primary SshClient) gets HostKeyBlob; Connection 2 (companion SftpClient) gets AltHostKeyBlob!
        server.UseAltKeyOnConnectionNumbers.Add(2);

        // Trust BOTH keys in known_hosts under exact [127.0.0.1]:port so ONLY the generation pin catches companion mismatch!
        File.WriteAllText(
            Path.Combine(_sshDir, "known_hosts"),
            $"[127.0.0.1]:{server.Port} {server.HostKeyType} {Convert.ToBase64String(server.HostKeyBlob)}\n" +
            $"[127.0.0.1]:{server.Port} {server.HostKeyType} {Convert.ToBase64String(server.AltHostKeyBlob)}\n");

        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var cfg = MakeConfig(server.Port);
        var prompter = new ScriptedPrompter(SshHostKeyDecision.Deny, password: "pw");
        var transport = new SshNetTransport();
        var req = new SshConnectRequest(
            cfg, [], new OpenSshAgentClient(null), prompter, store, DisableAgent: true, IsInteractive: true, DefaultIdentityPathsOverride: []);

        var outcome = await transport.ConnectAsync(req, generationId: 9, ct);
        var failed = Assert.IsType<SshConnectOutcome.Failed>(outcome);
        Assert.True(failed.IsSecurityFailure);
        Assert.Equal(2, server.ConnectionsAccepted); // Primary succeeded on #1, companion aborted on #2!
        Assert.Equal(1, prompter.ConflictAlerts);
    }

    [Fact]
    public async Task SessionExecAndSftpOps_EnforceLimitsPrivateStagingModeLazyListAndPosixRename()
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
        Assert.False(execRes.StdoutCapped);

        // 2. Missing exit-status -> UnknownExitStatus
        server.OnExec = _ => (0, "partial\n", "", SendExitStatus: false, HangBeforeClose: false);
        var unkRes = await session.ExecuteAsync("unk", TimeSpan.FromSeconds(5), 50_000, 1024 * 1024, ct);
        Assert.Equal(SshCommandOutcome.UnknownExitStatus, unkRes.Outcome);
        Assert.Null(unkRes.ExitCode);

        // 3. Raw flood cap -> cancels and keeps draining cleanly
        server.OnExec = _ => (0, new string('A', 200_000), "", SendExitStatus: true, HangBeforeClose: false);
        var capRes = await session.ExecuteAsync("flood", TimeSpan.FromSeconds(5), 1_000, 50_000, ct);
        Assert.True(capRes.RawCapTriggered);
        Assert.Equal(SshCommandOutcome.TimedOut, capRes.Outcome);

        // 4. Lazy directory listing stops early
        var (entries, truncated) = await session.SftpListDirectoryAsync("/srv", maxRawEntries: 75, TimeSpan.FromSeconds(5), ct);
        Assert.True(truncated);
        Assert.Equal(75, entries.Count);
        Assert.Equal(2, server.ReadDirRequestsObserved);

        // 5. Create-new sets 0600 mode BEFORE writing payload bytes!
        await session.SftpCreateNewAndRenameAsync("/srv/.tmp1", "/srv/new.txt", "hello"u8.ToArray(), TimeSpan.FromSeconds(5), ct);
        Assert.True(server.SetStatBeforeWriteObserved);
        Assert.Equal(0x180u /* 0600 */, server.LastSetStatModeObserved);
        Assert.Equal("hello", Encoding.UTF8.GetString(await session.SftpReadBytesAsync("/srv/new.txt", 1024, TimeSpan.FromSeconds(5), ct)));

        // 6. Posix-rename overwrite targets the exact overwrite path (not a startup probe!)
        await session.SftpOverwriteViaPosixRenameAsync("/srv/.tmp2", "/srv/existing.txt", "updated"u8.ToArray(), preserveUnixMode: null, TimeSpan.FromSeconds(5), ct);
        Assert.Contains(("/srv/.tmp2", "/srv/existing.txt"), server.PosixRenamesObserved);
        Assert.Equal("updated", Encoding.UTF8.GetString(await session.SftpReadBytesAsync("/srv/existing.txt", 1024, TimeSpan.FromSeconds(5), ct)));
    }

    [Fact]
    public async Task SftpOverwrite_WhenPosixRenameUnsupported_RefusesWithoutTruncatingAndUpdatesFlag()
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

        var ex = await Assert.ThrowsAsync<SshOperationException>(() =>
            session.SftpOverwriteViaPosixRenameAsync("/srv/.tmp", "/srv/existing.txt", "overwrite"u8.ToArray(), null, TimeSpan.FromSeconds(5), ct));
        Assert.True(ex.IsUnsupportedOperation);
        Assert.False(session.SftpSupportsPosixRename);
        Assert.Equal("preserve-me\n"u8.ToArray(), server.SftpFiles["/srv/existing.txt"]);
    }

    [Fact]
    public void BoundedStreamCollector_MarksCappedOnlyWhenCharsExceedMaxAndRetainsCrossingPrefix()
    {
        // Exactly at maxChars (10): NOT capped!
        var c1 = new BoundedStreamCollector(maxChars: 10, maxRawBytes: 100);
        Assert.True(c1.AddBytes("0123456789"u8));
        var (text1, _, capped1) = c1.FinalizeText();
        Assert.False(capped1);
        Assert.Equal("0123456789", text1);

        // Crossing maxRawBytes (8) with a 12-byte chunk retains the allowed 8-byte prefix!
        var c2 = new BoundedStreamCollector(maxChars: 100, maxRawBytes: 8);
        Assert.False(c2.AddBytes("abcdefghijkl"u8));
        var (text2, _, capped2) = c2.FinalizeText();
        Assert.False(capped2);
        Assert.Equal("abcdefgh", text2);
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
