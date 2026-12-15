using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests.Ssh;

public sealed class SshConnectionManagerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _homeDir;
    private readonly string _sshDir;

    public SshConnectionManagerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sc-mgr-{Guid.NewGuid():N}");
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

    private SshConnectionManager CreateManager(FakeTransport transport, bool globalReadOnly = false)
    {
        var cfg = new SshConfigParser(Path.Combine(_sshDir, "config"), _sshDir, _tempDir);
        var kh = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var agent = new OpenSshAgentClient(null);
        var prompter = new TerminalSshAuthPrompter(new TestConsole(), () => false, useNativeConsoleControl: false);
        return new SshConnectionManager(transport, cfg, kh, agent, prompter, globalReadOnly);
    }

    [Fact]
    public async Task ConnectDisconnectAndGlobalReadOnlyCeiling()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new FakeTransport();
        await using var mgr = CreateManager(transport, globalReadOnly: true);

        var denied = await mgr.ConnectAsync(new SshConnectSpec("rob@prod", RequestedMode: SshAccessMode.Confirm), ct);
        Assert.False(denied.Succeeded);

        var ok = await mgr.ConnectAsync(new SshConnectSpec("rob@prod", RequestedMode: SshAccessMode.ReadOnly), ct);
        Assert.True(ok.Succeeded, ok.ErrorMessage);
        Assert.Equal(SshConnectionState.Connected, mgr.Snapshot.State);
        Assert.Equal(SshAccessMode.ReadOnly, mgr.Snapshot.EffectiveMode);

        Assert.False((await mgr.SetModeAsync(SshAccessMode.Full, ct)).Succeeded);
        Assert.False((await mgr.ConnectAsync(new SshConnectSpec("rob@other", RequestedMode: SshAccessMode.ReadOnly), ct)).Succeeded);

        Assert.True((await mgr.DisconnectAsync("user", ct)).Succeeded);
        Assert.Equal(SshConnectionState.Disconnected, mgr.Snapshot.State);
        Assert.Null(mgr.CurrentStatusBarInfo);
    }

    [Fact]
    public async Task UnexpectedDropInRemoteOnlyMode_LatchesLostLockedEvenAcrossFailedReconnectUntilExplicitHumanExit()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new FakeTransport();
        await using var mgr = CreateManager(transport);

        var ok = await mgr.ConnectAsync(new SshConnectSpec("rob@prod", RemoteOnlyProfile: true), ct);
        Assert.True(ok.Succeeded, ok.ErrorMessage);
        var gen1 = mgr.Snapshot.Generation!;
        var session1 = (FakeSession)gen1.Session;

        session1.SimulateDrop("network reset");
        session1.SimulateDrop("duplicate");

        Assert.Equal(SshConnectionState.LostLocked, mgr.Snapshot.State);
        Assert.True(mgr.Snapshot.RemoteOnlyProfile);
        Assert.Equal(SshConnectionState.LostLocked, mgr.CurrentStatusBarInfo?.State);
        Assert.False(mgr.IsGenerationLive(gen1.GenerationId));
        var drops = mgr.DrainPendingDropNotices();
        Assert.Single(drops);
        Assert.True(drops[0].LockedOutLocalTools);

        transport.FailNextConnect = true;
        var retryFail = await mgr.ConnectAsync(new SshConnectSpec("rob@prod"), ct);
        Assert.False(retryFail.Succeeded);
        Assert.Equal(SshConnectionState.LostLocked, mgr.Snapshot.State);
        Assert.True(mgr.Snapshot.RemoteOnlyProfile);

        var cleared = await mgr.SetRemoteOnlyProfileAsync(false, ct);
        Assert.True(cleared.Succeeded);
        Assert.Equal(SshConnectionState.Disconnected, mgr.Snapshot.State);
        Assert.False(mgr.Snapshot.RemoteOnlyProfile);
    }

    [Fact]
    public async Task CapturedObsoleteCallback_DoesNotAffectNewGeneration()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new FakeTransport();
        await using var mgr = CreateManager(transport);

        await mgr.ConnectAsync(new SshConnectSpec("rob@one"), ct);
        var session1 = (FakeSession)mgr.Snapshot.Generation!.Session;
        var capturedHandler = session1.CapturedLastHandler!;
        await mgr.DisconnectAsync("user", ct);

        await mgr.ConnectAsync(new SshConnectSpec("rob@two"), ct);
        var gen2 = mgr.Snapshot.Generation!;

        // Invoke the ALREADY-CAPTURED old delegate directly to simulate an in-flight callback race!
        capturedHandler(session1.GenerationId, "late race drop");
        Assert.Equal(SshConnectionState.Connected, mgr.Snapshot.State);
        Assert.True(mgr.IsGenerationLive(gen2.GenerationId));
        Assert.Empty(mgr.DrainPendingDropNotices());
    }

    [Fact]
    public async Task DropBeforePublishDuringWorkdirVerify_RefusesToPublishAndDisposesSession()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new FakeTransport
        {
            OnStat = session =>
            {
                session.SimulateDrop("dropped during workdir check");
                return Task.FromResult(new SshDirectoryEntry("/srv", true, false, 0, "rwxr-xr-x", DateTime.UtcNow));
            }
        };
        await using var mgr = CreateManager(transport);

        var res = await mgr.ConnectAsync(new SshConnectSpec("rob@prod", InitialWorkDirectory: "/srv"), ct);
        Assert.False(res.Succeeded);
        Assert.Equal(SshConnectionState.Disconnected, mgr.Snapshot.State);
        Assert.True(transport.LastCreatedSession!.Disposed);
    }

    [Fact]
    public async Task CancellationDuringWorkdirVerify_DisposesUnpublishedSessionWithoutLeaking()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cancelCts = new CancellationTokenSource();
        var transport = new FakeTransport
        {
            OnStat = _ =>
            {
                cancelCts.Cancel();
                throw new OperationCanceledException(cancelCts.Token);
            }
        };
        await using var mgr = CreateManager(transport);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            mgr.ConnectAsync(new SshConnectSpec("rob@prod", InitialWorkDirectory: "/srv"), cancelCts.Token));
        Assert.Equal(SshConnectionState.Disconnected, mgr.Snapshot.State);
        Assert.True(transport.LastCreatedSession!.Disposed);
    }

    [Fact]
    public async Task ThrowingAndReentrantStateChangedSubscriber_DoesNotDeadlockOrMaskSuccess()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new FakeTransport();
        await using var mgr = CreateManager(transport);

        var reentrantResult = false;
        mgr.StateChanged += snap =>
        {
            if (snap.State == SshConnectionState.Connected && snap.EffectiveMode == SshAccessMode.Confirm)
            {
                // Synchronous reentrant call into a transition method MUST NOT deadlock _transitionGate!
                reentrantResult = mgr.SetModeAsync(SshAccessMode.ReadOnly, ct).GetAwaiter().GetResult().Succeeded;
                throw new InvalidOperationException("Subscriber boom!");
            }
        };

        var ok = await mgr.ConnectAsync(new SshConnectSpec("rob@prod", RequestedMode: SshAccessMode.Confirm), ct);
        Assert.True(ok.Succeeded);
        Assert.True(reentrantResult);
        Assert.Equal(SshAccessMode.ReadOnly, mgr.Snapshot.EffectiveMode);
    }

    private sealed class FakeTransport : ISshTransport
    {
        public bool FailNextConnect { get; set; }
        public Func<FakeSession, Task<SshDirectoryEntry>>? OnStat { get; set; }
        public FakeSession? LastCreatedSession { get; private set; }

        public Task<SshConnectOutcome> ConnectAsync(SshConnectRequest request, long generationId, CancellationToken ct)
        {
            if (FailNextConnect)
            {
                FailNextConnect = false;
                return Task.FromResult<SshConnectOutcome>(new SshConnectOutcome.Failed("Simulated connect failure"));
            }

            var session = new FakeSession(generationId, request.ResolvedConfig, OnStat);
            LastCreatedSession = session;
            return Task.FromResult<SshConnectOutcome>(new SshConnectOutcome.Succeeded(
                session, SshAuthMethodKind.SshAgent, SftpAvailable: true, SftpNotice: null, Warnings: []));
        }
    }

    private sealed class FakeSession(
        long generationId,
        SshResolvedConfig config,
        Func<FakeSession, Task<SshDirectoryEntry>>? onStat) : ISshSession
    {
        public long GenerationId => generationId;
        public SshPinnedHostKey PinnedHostKey { get; } =
            SshPinnedHostKey.Create(config.HostName, config.Port, "ssh-ed25519", [1, 2, 3, 4, 5, 6]);
        public SshResolvedConfig Config => config;
        public SshAuthMethodKind AuthMethod => SshAuthMethodKind.SshAgent;
        public bool IsConnected { get; private set; } = true;
        public bool SftpAvailable => IsConnected;
        public bool SftpSupportsPosixRename => true;
        public bool Disposed { get; private set; }
        public Action<long, string>? CapturedLastHandler { get; private set; }

        private event Action<long, string>? _transportLost;
        public event Action<long, string>? TransportLost
        {
            add { CapturedLastHandler = value; _transportLost += value; }
            remove { _transportLost -= value; }
        }

        public void SimulateDrop(string reason)
        {
            IsConnected = false;
            _transportLost?.Invoke(generationId, reason);
        }

        public Task<SshExecResult> ExecuteAsync(string command, TimeSpan timeout, int maxCharsPerStream, int maxRawBytesPerStream, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<byte[]> SftpReadBytesAsync(string remotePath, int maxBytes, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<SshDirectoryEntry> SftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<SshDirectoryEntry?> TrySftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<SshDirectoryEntry> SftpStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            onStat is not null
                ? onStat(this)
                : Task.FromResult(new SshDirectoryEntry(remotePath, IsDirectory: true, false, 0, "rwxr-xr-x", DateTime.UtcNow));
        public Task<(IReadOnlyList<SshDirectoryEntry> Entries, bool Truncated)> SftpListDirectoryAsync(string remotePath, int maxRawEntries, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task SftpCreateNewAndRenameAsync(string tempPath, string finalPath, byte[] bytes, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task SftpOverwriteViaPosixRenameAsync(string tempPath, string finalPath, byte[] bytes, short? preserveUnixMode, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<SshStreamTransferResult> SftpUploadFileToTempAsync(string localSourcePath, string remoteTempPath, long maxBytes, Func<long, bool>? reserveBytesBeforeChunk, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<SshStreamTransferResult> SftpUploadFileToTempAndRenameAsync(string localSourcePath, string remoteTempPath, string remoteFinalPath, long maxBytes, bool overwriteExisting, short? preserveUnixMode, Func<long, bool>? reserveBytesBeforeChunk, Func<SshDirectoryEntry?, CancellationToken, Task<string?>>? beforeRenameCheck, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<SshStreamTransferResult> SftpDownloadToPrivateTempFileAsync(string remotePath, string localTempPath, long maxBytes, Func<long, bool>? reserveBytesBeforeChunk, TimeSpan timeout, CancellationToken ct, Action<long>? refundUnusedBytes = null) =>
            throw new NotImplementedException();
        public Task SftpDeleteFileBestEffortAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            Task.CompletedTask;
        public void RevokeAndAbort() { IsConnected = false; Disposed = true; }
        public ValueTask DisposeAsync() { IsConnected = false; Disposed = true; return ValueTask.CompletedTask; }
    }
}
