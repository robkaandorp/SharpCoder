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

    [Fact]
    public async Task TrustAndSaveAsync_WritesAppStoreLeavingOpenSshReadOnly_AndNoSessionHistoryStillReads()
    {
        var openSshKh = Path.Combine(_sshDir, "known_hosts");
        var blob = MakeKeyBlob("ssh-ed25519", 0x11);
        var cfg = MakeConfig("prod.example", 2222);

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
    public void Check_RevokedHashedAndCertificateKeys()
    {
        var revokedBlob = MakeKeyBlob("ssh-ed25519", 0x66);
        var salt = new byte[20];
        RandomNumberGenerator.Fill(salt);
        var hash = HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes("hashed.example"));
        var hashedHost = $"|1|{Convert.ToBase64String(salt)}|{Convert.ToBase64String(hash)}";

        File.WriteAllText(
            Path.Combine(_sshDir, "known_hosts"),
            $"@revoked prod.example ssh-ed25519 {Convert.ToBase64String(revokedBlob)}\n" +
            $"{hashedHost} ssh-ed25519 {Convert.ToBase64String(revokedBlob)}\n");

        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        Assert.Equal(KnownHostsOutcome.Revoked, store.Check(MakeConfig("prod.example"), "ssh-ed25519", revokedBlob).Outcome);
        Assert.Equal(KnownHostsOutcome.Trusted, store.Check(MakeConfig("hashed.example"), "ssh-ed25519", revokedBlob).Outcome);

        var certBlob = MakeKeyBlob("ssh-ed25519-cert-v01@openssh.com", 0x77);
        Assert.Equal(KnownHostsOutcome.Unsupported, store.Check(MakeConfig("cert.example"), "ssh-ed25519-cert-v01@openssh.com", certBlob).Outcome);
    }

    [Fact]
    public void RevalidateForConnection_DetectsConcurrentPinConflictBeforeOnceRetry()
    {
        var blobA = MakeKeyBlob("ssh-ed25519", 0x11);
        var blobB = MakeKeyBlob("ssh-ed25519", 0x22);
        var cfg = MakeConfig("race.example");
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);

        var pin = new SshPinnedHostKey("ssh-ed25519", blobA, AppOwnedKnownHostsStore.ComputeFingerprintSha256(blobA));
        Assert.Equal(KnownHostsOutcome.Trusted, store.RevalidateForConnection(cfg, pin).Outcome);

        // Concurrent writer pins blobB into OpenSSH file before [o]nce reconnects
        File.WriteAllText(
            Path.Combine(_sshDir, "known_hosts"),
            $"race.example ssh-ed25519 {Convert.ToBase64String(blobB)}\n");

        Assert.Equal(KnownHostsOutcome.Mismatch, store.RevalidateForConnection(cfg, pin).Outcome);
    }

    [Fact]
    public async Task TrustAndSaveAsync_DetectsConcurrentRereadConflictUnderLock()
    {
        var blobA = MakeKeyBlob("ssh-ed25519", 0x11);
        var blobB = MakeKeyBlob("ssh-ed25519", 0x22);
        var cfg = MakeConfig("race.example");
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);

        // Pre-seed app store with blobB as if another process saved it right before our lock
        File.WriteAllText(store.StoreFilePath, $"race.example ssh-ed25519 {Convert.ToBase64String(blobB)}\n");

        var result = await store.TrustAndSaveAsync(cfg, "ssh-ed25519", blobA, TestContext.Current.CancellationToken);
        Assert.Equal(KnownHostsOutcome.Mismatch, result.Outcome);
        Assert.DoesNotContain(Convert.ToBase64String(blobA), File.ReadAllText(store.StoreFilePath));
    }

    [Fact]
    public void Check_MalformedLine_FailsClosedAsStoreFailure()
    {
        File.WriteAllText(Path.Combine(_sshDir, "known_hosts"), "not-a-valid-line\n");
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var result = store.Check(MakeConfig(), "ssh-ed25519", MakeKeyBlob("ssh-ed25519", 0x01));
        Assert.Equal(KnownHostsOutcome.StoreFailure, result.Outcome);
    }
}
