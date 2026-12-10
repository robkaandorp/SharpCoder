using System.Collections.Immutable;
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

        // Global --read-only rejects confirm mode connect
        var denied = await mgr.ConnectAsync(new SshConnectSpec("rob@prod", RequestedMode: SshAccessMode.Confirm), ct);
        Assert.False(denied.Succeeded);

        var ok = await mgr.ConnectAsync(new SshConnectSpec("rob@prod", RequestedMode: SshAccessMode.ReadOnly), ct);
        Assert.True(ok.Succeeded, ok.ErrorMessage);
        Assert.Equal(SshConnectionState.Connected, mgr.Snapshot.State);
        Assert.Equal(SshAccessMode.ReadOnly, mgr.Snapshot.EffectiveMode);

        // Cannot switch mode to Confirm/Full under global --read-only
        Assert.False((await mgr.SetModeAsync(SshAccessMode.Full, ct)).Succeeded);

        // Already connected refuses second connect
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
        Assert.True(ok.Succeeded);
        var gen1 = mgr.Snapshot.Generation!;
        var session1 = (FakeSession)gen1.Session;

        // Fire TransportLost twice (idempotency check!) -> latches LostLocked once!
        session1.SimulateDrop("network reset");
        session1.SimulateDrop("duplicate");

        Assert.Equal(SshConnectionState.LostLocked, mgr.Snapshot.State);
        Assert.True(mgr.Snapshot.RemoteOnlyProfile);
        Assert.True(mgr.CurrentStatusBarInfo?.State == SshConnectionState.LostLocked);
        Assert.False(mgr.IsGenerationLive(gen1.GenerationId));
        var drops = mgr.DrainPendingDropNotices();
        Assert.Single(drops);
        Assert.True(drops[0].LockedOutLocalTools);

        // Failed reconnect MUST keep LostLocked latch active!
        transport.FailNextConnect = true;
        var retryFail = await mgr.ConnectAsync(new SshConnectSpec("rob@prod"), ct);
        Assert.False(retryFail.Succeeded);
        Assert.Equal(SshConnectionState.LostLocked, mgr.Snapshot.State);
        Assert.True(mgr.Snapshot.RemoteOnlyProfile);

        // Explicit /ssh sandbox off clears latch cleanly!
        var cleared = await mgr.SetRemoteOnlyProfileAsync(false, ct);
        Assert.True(cleared.Succeeded);
        Assert.Equal(SshConnectionState.Disconnected, mgr.Snapshot.State);
        Assert.False(mgr.Snapshot.RemoteOnlyProfile);
    }

    [Fact]
    public async Task ObsoleteSessionDrop_DoesNotAffectNewGeneration()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new FakeTransport();
        await using var mgr = CreateManager(transport);

        await mgr.ConnectAsync(new SshConnectSpec("rob@one"), ct);
        var session1 = (FakeSession)mgr.Snapshot.Generation!.Session;
        await mgr.DisconnectAsync("user", ct);

        await mgr.ConnectAsync(new SshConnectSpec("rob@two"), ct);
        var gen2 = mgr.Snapshot.Generation!;

        // Delayed callback from session1 must be ignored completely!
        session1.SimulateDrop("late drop from session1");
        Assert.Equal(SshConnectionState.Connected, mgr.Snapshot.State);
        Assert.True(mgr.IsGenerationLive(gen2.GenerationId));
        Assert.Empty(mgr.DrainPendingDropNotices());
    }

    private sealed class FakeTransport : ISshTransport
    {
        public bool FailNextConnect { get; set; }

        public Task<SshConnectOutcome> ConnectAsync(SshConnectRequest request, long generationId, CancellationToken ct)
        {
            if (FailNextConnect)
            {
                FailNextConnect = false;
                return Task.FromResult<SshConnectOutcome>(new SshConnectOutcome.Failed("Simulated connect failure"));
            }

            var session = new FakeSession(generationId, request.ResolvedConfig);
            return Task.FromResult<SshConnectOutcome>(new SshConnectOutcome.Succeeded(
                session, SshAuthMethodKind.SshAgent, SftpAvailable: true, SftpNotice: null, Warnings: []));
        }
    }

    private sealed class FakeSession(long generationId, SshResolvedConfig config) : ISshSession
    {
        public long GenerationId => generationId;
        public SshPinnedHostKey PinnedHostKey { get; } =
            SshPinnedHostKey.Create(config.HostName, config.Port, "ssh-ed25519", [1, 2, 3, 4, 5, 6]);
        public SshResolvedConfig Config => config;
        public SshAuthMethodKind AuthMethod => SshAuthMethodKind.SshAgent;
        public bool IsConnected { get; private set; } = true;
        public bool SftpAvailable => IsConnected;
        public bool SftpSupportsPosixRename => true;

        public event Action<long, string>? TransportLost;

        public void SimulateDrop(string reason)
        {
            IsConnected = false;
            TransportLost?.Invoke(generationId, reason);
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
            Task.FromResult(new SshDirectoryEntry(remotePath, IsDirectory: true, false, 0, "rwxr-xr-x", DateTime.UtcNow));
        public Task<(IReadOnlyList<SshDirectoryEntry> Entries, bool Truncated)> SftpListDirectoryAsync(string remotePath, int maxRawEntries, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task SftpCreateNewAndRenameAsync(string tempPath, string finalPath, byte[] bytes, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task SftpOverwriteViaPosixRenameAsync(string tempPath, string finalPath, byte[] bytes, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task TrySftpDeleteTempAsync(string tempPath, TimeSpan timeout) => Task.CompletedTask;
        public void RevokeAndAbort() => IsConnected = false;
        public ValueTask DisposeAsync() { IsConnected = false; return ValueTask.CompletedTask; }
    }
}
