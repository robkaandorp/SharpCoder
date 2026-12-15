using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace SharpCoder.Cli.Tests.Ssh;

public sealed class KnownHostsStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _homeDir;
    private readonly string _sshDir;

    public KnownHostsStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sc-kh-{Guid.NewGuid():N}");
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

    private SshResolvedConfig MakeConfig(string host = "prod.example", int port = 22) =>
        new(
            HostName: host,
            User: "rob",
            Port: port,
            IdentityFiles: Array.Empty<string>(),
            IdentitiesOnly: false,
            ServerAliveIntervalSeconds: 30,
            ConnectTimeoutSeconds: 15,
            KnownHostsPaths: [Path.Combine(_sshDir, "known_hosts")],
            KnownHostsDisabled: false,
            GlobalKnownHostsDisabled: true,
            StrictHostKeyChecking: SshStrictHostKeyChecking.Ask,
            Warnings: Array.Empty<string>());

    private static byte[] MakeKeyBlob(string keyType, byte seed)
    {
        using var ms = new MemoryStream();
        var tb = Encoding.ASCII.GetBytes(keyType);
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)tb.Length);
        ms.Write(len);
        ms.Write(tb);
        var body = new byte[32];
        Array.Fill(body, seed);
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)body.Length);
        ms.Write(len);
        ms.Write(body);
        return ms.ToArray();
    }

    private static string MakeHashedHost(string canonicalHost)
    {
        var salt = new byte[20];
        RandomNumberGenerator.Fill(salt);
        var hash = HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes(canonicalHost));
        return $"|1|{Convert.ToBase64String(salt)}|{Convert.ToBase64String(hash)}";
    }

    [Fact]
    public void DefaultKnownHostsOutcome_IsNonTrustingUnknown()
    {
        KnownHostsOutcome defaultOutcome = default;
        Assert.Equal(KnownHostsOutcome.Unknown, defaultOutcome);
        Assert.NotEqual(KnownHostsOutcome.Trusted, defaultOutcome);
    }

    [Fact]
    public async Task TrustAndSaveAsync_WritesAppStoreLeavingOpenSshReadOnly_AndNoHistoryCreatesNothingOnRead()
    {
        var openSshKh = Path.Combine(_sshDir, "known_hosts");
        var blob = MakeKeyBlob("ssh-ed25519", 0x11);
        var cfg = MakeConfig("Prod.Example", 2222);

        // Missing home directory under --no-session-history: read MUST NOT create home or lock files!
        var nonexistentHome = Path.Combine(_tempDir, "never-created-home");
        var ephemeralStore = new AppOwnedKnownHostsStore(nonexistentHome, canSave: false, systemKnownHostsPaths: []);
        Assert.Equal(KnownHostsOutcome.Unknown, ephemeralStore.Check(cfg, "ssh-ed25519", blob).Outcome);
        Assert.False(Directory.Exists(nonexistentHome));

        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        Assert.Equal(KnownHostsOutcome.Unknown, store.Check(cfg, "ssh-ed25519", blob).Outcome);

        var saved = await store.TrustAndSaveAsync(cfg, "ssh-ed25519", blob, TestContext.Current.CancellationToken);
        Assert.Equal(KnownHostsOutcome.Trusted, saved.Outcome);
        Assert.False(File.Exists(openSshKh)); // OpenSSH files are strictly read-only
        Assert.True(File.Exists(store.StoreFilePath));
        Assert.Contains("[prod.example]:2222 ssh-ed25519 ", File.ReadAllText(store.StoreFilePath));

        // Even under --no-session-history (canSave: false), existing pins are STILL enforced!
        var noHistoryStore = new AppOwnedKnownHostsStore(_homeDir, canSave: false, systemKnownHostsPaths: []);
        Assert.Equal(KnownHostsOutcome.Trusted, noHistoryStore.Check(cfg, "ssh-ed25519", blob).Outcome);

        var otherBlob = MakeKeyBlob("ssh-ed25519", 0x22);
        Assert.Equal(KnownHostsOutcome.Mismatch, noHistoryStore.Check(cfg, "ssh-ed25519", otherBlob).Outcome);

        var saveAttempt = await noHistoryStore.TrustAndSaveAsync(
            MakeConfig("other.example"), "ssh-ed25519", otherBlob, TestContext.Current.CancellationToken);
        Assert.Equal(KnownHostsOutcome.StoreFailure, saveAttempt.Outcome);
    }

    [Fact]
    public void Check_MatchesRsaKeyBlobRegardlessOfNegotiatedSha2SignatureName()
    {
        var rsaBlob = MakeKeyBlob("ssh-rsa", 0x33);
        File.WriteAllText(
            Path.Combine(_sshDir, "known_hosts"),
            $"prod.example ssh-rsa {Convert.ToBase64String(rsaBlob)}\n");

        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var result = store.Check(MakeConfig(), "rsa-sha2-512", rsaBlob);
        Assert.Equal(KnownHostsOutcome.Trusted, result.Outcome);
    }

    [Fact]
    public void Check_DifferentKeyTypeForAlreadyPinnedHost_ReturnsMismatchNeverUnknown()
    {
        var rsaBlob = MakeKeyBlob("ssh-rsa", 0x44);
        var edBlob = MakeKeyBlob("ssh-ed25519", 0x55);
        File.WriteAllText(
            Path.Combine(_sshDir, "known_hosts"),
            $"prod.example ssh-rsa {Convert.ToBase64String(rsaBlob)}\n");

        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var result = store.Check(MakeConfig(), "ssh-ed25519", edBlob);
        Assert.Equal(KnownHostsOutcome.Mismatch, result.Outcome);
    }

    [Fact]
    public void Check_RequiredGenerationPin_RejectsDifferentStoreTrustedKey()
    {
        var keyA = MakeKeyBlob("ssh-ed25519", 0x11);
        var keyB = MakeKeyBlob("ssh-ed25519", 0x22);
        // Both keyA and keyB are trusted in known_hosts for prod.example
        File.WriteAllText(
            Path.Combine(_sshDir, "known_hosts"),
            $"prod.example ssh-ed25519 {Convert.ToBase64String(keyA)}\n" +
            $"prod.example ssh-ed25519 {Convert.ToBase64String(keyB)}\n");

        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var genPinA = SshPinnedHostKey.Create("prod.example", 22, "ssh-ed25519", keyA);

        // Mutating caller's original byte[] cannot mutate the immutable pin!
        keyA[10] ^= 0xFF;
        Assert.Equal(KnownHostsOutcome.Mismatch, store.Check(MakeConfig(), "ssh-ed25519", keyB, requiredGenerationPin: genPinA).Outcome);
        Assert.Equal(KnownHostsOutcome.Trusted, store.Check(MakeConfig(), "ssh-ed25519", MakeKeyBlob("ssh-ed25519", 0x11), requiredGenerationPin: genPinA).Outcome);
    }

    [Fact]
    public void Check_RevocationOverridesPositivePinAcrossSources_AndHashedMatchesCaseInsensitiveAndNonDefaultPort()
    {
        var blob = MakeKeyBlob("ssh-ed25519", 0x66);
        // Positive pin in app store, @revoked in OpenSSH file -> Revoked MUST win!
        File.WriteAllText(
            Path.Combine(_homeDir, AppOwnedKnownHostsStore.StoreFileName),
            $"prod.example ssh-ed25519 {Convert.ToBase64String(blob)}\n");
        SessionPermissions.SetUserOnlyFile(Path.Combine(_homeDir, AppOwnedKnownHostsStore.StoreFileName));

        var hashedHost22 = MakeHashedHost("hashed.example");
        var hashedHost2222 = MakeHashedHost("[hashed.example]:2222");
        File.WriteAllText(
            Path.Combine(_sshDir, "known_hosts"),
            $"@revoked prod.example ssh-ed25519 {Convert.ToBase64String(blob)}\n" +
            $"{hashedHost22} ssh-ed25519 {Convert.ToBase64String(blob)}\n" +
            $"{hashedHost2222} ssh-ed25519 {Convert.ToBase64String(blob)}\n");

        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        Assert.Equal(KnownHostsOutcome.Revoked, store.Check(MakeConfig("PROD.EXAMPLE"), "ssh-ed25519", blob).Outcome);
        Assert.Equal(KnownHostsOutcome.Trusted, store.Check(MakeConfig("HASHED.EXAMPLE", 22), "ssh-ed25519", blob).Outcome);
        Assert.Equal(KnownHostsOutcome.Trusted, store.Check(MakeConfig("HASHED.EXAMPLE", 2222), "ssh-ed25519", blob).Outcome);

        var certBlob = MakeKeyBlob("ssh-ed25519-cert-v01@openssh.com", 0x77);
        Assert.Equal(KnownHostsOutcome.Unsupported, store.Check(MakeConfig("cert.example"), "ssh-ed25519-cert-v01@openssh.com", certBlob).Outcome);
    }

    [Fact]
    public void Check_NegatedWildcardAtPort22_IsNotBypassedByBracketedCandidate()
    {
        var blob = MakeKeyBlob("ssh-ed25519", 0x77);
        File.WriteAllText(
            Path.Combine(_sshDir, "known_hosts"),
            $"*,!excluded.example ssh-ed25519 {Convert.ToBase64String(blob)}\n");

        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        Assert.Equal(KnownHostsOutcome.Unknown, store.Check(MakeConfig("excluded.example", 22), "ssh-ed25519", blob).Outcome);
        Assert.Equal(KnownHostsOutcome.Trusted, store.Check(MakeConfig("included.example", 22), "ssh-ed25519", blob).Outcome);
    }

    [Fact]
    public void RevalidateOnceApproval_DetectsConcurrentPinConflictBeforeRetry()
    {
        var blobA = MakeKeyBlob("ssh-ed25519", 0x11);
        var blobB = MakeKeyBlob("ssh-ed25519", 0x22);
        var cfg = MakeConfig("race.example");
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);

        var pin = SshPinnedHostKey.Create("race.example", 22, "ssh-ed25519", blobA);
        Assert.Equal(KnownHostsOutcome.Trusted, store.RevalidateOnceApproval(cfg, pin).Outcome);

        File.WriteAllText(
            Path.Combine(_sshDir, "known_hosts"),
            $"race.example ssh-ed25519 {Convert.ToBase64String(blobB)}\n");

        Assert.Equal(KnownHostsOutcome.Mismatch, store.RevalidateOnceApproval(cfg, pin).Outcome);
    }

    [Fact]
    public async Task TrustAndSaveAsync_RealLockContention_WaitsAndDetectsConcurrentWriterConflict()
    {
        var blobA = MakeKeyBlob("ssh-ed25519", 0x11);
        var blobB = MakeKeyBlob("ssh-ed25519", 0x22);
        var cfg = MakeConfig("race.example");
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);

        Assert.True(SessionFileBoundary.OwnedDirectoryHandle.TryOpen(_homeDir, null, out var holderDir));
        Assert.NotNull(holderDir);
        using (holderDir)
        {
            Assert.True(holderDir.TryAcquireExclusiveLock(AppOwnedKnownHostsStore.LockFileName, out var heldLock, out _));
            Assert.NotNull(heldLock);

            // Start TrustAndSaveAsync while lock is held — it MUST wait rather than racing!
            var saveTask = store.TrustAndSaveAsync(cfg, "ssh-ed25519", blobA, TestContext.Current.CancellationToken);
            await Task.Delay(120, TestContext.Current.CancellationToken);
            Assert.False(saveTask.IsCompleted);

            // Holder writes a conflicting pin while holding the lock, then releases!
            await holderDir.WriteFileAtomicallyAsync(
                AppOwnedKnownHostsStore.StoreFileName,
                $"race.example ssh-ed25519 {Convert.ToBase64String(blobB)}\n",
                TestContext.Current.CancellationToken);
            heldLock.Dispose();

            var result = await saveTask;
            Assert.Equal(KnownHostsOutcome.Mismatch, result.Outcome);
            Assert.DoesNotContain(Convert.ToBase64String(blobA), File.ReadAllText(store.StoreFilePath));
        }
    }

    [Fact]
    public async Task TrustAndSaveAsync_CancelledWhileWaitingForLock_ThrowsOperationCanceled()
    {
        var blobA = MakeKeyBlob("ssh-ed25519", 0x11);
        var cfg = MakeConfig("cancel.example");
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);

        Assert.True(SessionFileBoundary.OwnedDirectoryHandle.TryOpen(_homeDir, null, out var holderDir));
        Assert.NotNull(holderDir);
        using (holderDir)
        {
            Assert.True(holderDir.TryAcquireExclusiveLock(AppOwnedKnownHostsStore.LockFileName, out var heldLock, out _));
            Assert.NotNull(heldLock);
            using (heldLock)
            {
                using var cts = new CancellationTokenSource(100);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    store.TrustAndSaveAsync(cfg, "ssh-ed25519", blobA, cts.Token));
            }
        }
    }

    [Fact]
    public void Check_UnsafeUnixDirectoryOrFileMode_ReturnsStoreFailure()
    {
        if (OperatingSystem.IsWindows())
            return;

        var blob = MakeKeyBlob("ssh-ed25519", 0x99);
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);

        // Group-writable home directory must fail closed on read!
        File.SetUnixFileMode(_homeDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupWrite);
        Assert.Equal(KnownHostsOutcome.StoreFailure, store.Check(MakeConfig(), "ssh-ed25519", blob).Outcome);
    }

    [Theory]
    [InlineData("not-a-valid-line\n")]
    [InlineData("@revoked |1|badhash ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAA\n")]
    [InlineData("prod.example ssh-rsa AAAAC3NzaC1lZDI1NTE5AAAA\n")] // declared ssh-rsa vs embedded ssh-ed25519
    public void Check_MalformedOrTypeMismatchedLine_FailsClosedAsStoreFailure(string line)
    {
        File.WriteAllText(Path.Combine(_sshDir, "known_hosts"), line);
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var result = store.Check(MakeConfig(), "ssh-ed25519", MakeKeyBlob("ssh-ed25519", 0x01));
        Assert.Equal(KnownHostsOutcome.StoreFailure, result.Outcome);
    }
}
