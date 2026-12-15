using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace SharpCoder.Cli.Tests.Ssh;

public sealed class SshAgentClientTests : IAsyncDisposable
{
    private readonly string _tempDir;
    private readonly string _sockPath;

    public SshAgentClientTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sc-agent-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _sockPath = Path.Combine(_tempDir, "agent.sock");
    }

    public ValueTask DisposeAsync()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
        return ValueTask.CompletedTask;
    }

    private static byte[] MakeSshKeyBlob(string keyType, byte[]? extra = null)
    {
        using var ms = new MemoryStream();
        WriteBytes(ms, Encoding.ASCII.GetBytes(keyType));
        WriteBytes(ms, extra ?? [1, 2, 3, 4]);
        return ms.ToArray();
    }

    private static void WriteUInt32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteBytes(Stream s, byte[] data)
    {
        WriteUInt32(s, (uint)data.Length);
        s.Write(data);
    }

    private static byte[] FramePayload(byte[] payload)
    {
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)payload.Length);
        payload.CopyTo(frame.AsSpan(4));
        return frame;
    }

    [Fact]
    public async Task QueryAndSign_SupportsEd25519EcdsaAndBothRsaSha2FlagsWithoutSha1Fallback()
    {
        if (OperatingSystem.IsWindows())
            return;

        var edBlob = MakeSshKeyBlob("ssh-ed25519");
        var ecdsa521Blob = MakeSshKeyBlob("ecdsa-sha2-nistp521");
        var rsaBlob = MakeSshKeyBlob("ssh-rsa");
        var skBlob = MakeSshKeyBlob("sk-ssh-ed25519@openssh.com");
        var observedFlags = new List<uint>();

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(_sockPath));
        listener.Listen(4);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = Task.Run(async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                using var conn = await listener.AcceptAsync(cts.Token);
                using var stream = new NetworkStream(conn, ownsSocket: false);
                var hdr = new byte[4];
                await stream.ReadExactlyAsync(hdr, cts.Token);
                var len = BinaryPrimitives.ReadUInt32BigEndian(hdr);
                var req = new byte[len];
                await stream.ReadExactlyAsync(req, cts.Token);

                using var resp = new MemoryStream();
                if (req[0] == 11)
                {
                    resp.WriteByte(12);
                    WriteUInt32(resp, 4);
                    WriteBytes(resp, edBlob);
                    WriteBytes(resp, "ed"u8.ToArray());
                    WriteBytes(resp, ecdsa521Blob);
                    WriteBytes(resp, "ec"u8.ToArray());
                    WriteBytes(resp, rsaBlob);
                    WriteBytes(resp, "rsa"u8.ToArray());
                    WriteBytes(resp, skBlob);
                    WriteBytes(resp, "hw"u8.ToArray());
                }
                else if (req[0] == 13)
                {
                    var off = 1;
                    var kl = (int)BinaryPrimitives.ReadUInt32BigEndian(req.AsSpan(off, 4));
                    off += 4 + kl;
                    var dl = (int)BinaryPrimitives.ReadUInt32BigEndian(req.AsSpan(off, 4));
                    off += 4 + dl;
                    var flags = BinaryPrimitives.ReadUInt32BigEndian(req.AsSpan(off, 4));
                    observedFlags.Add(flags);
                    var algoName = flags == 0x04u ? "rsa-sha2-512" : "rsa-sha2-256";

                    using var sigBlob = new MemoryStream();
                    WriteBytes(sigBlob, Encoding.ASCII.GetBytes(algoName));
                    WriteBytes(sigBlob, [9, 8, 7]);
                    resp.WriteByte(14);
                    WriteBytes(resp, sigBlob.ToArray());
                }

                await stream.WriteAsync(FramePayload(resp.ToArray()), cts.Token);
            }
        }, cts.Token);

        var client = new OpenSshAgentClient(_sockPath);
        var query = await client.QueryIdentitiesAsync(cts.Token);

        Assert.True(query.AgentReachable);
        Assert.True(query.HasUnsupportedHardwareKeys);
        Assert.Equal(3, query.Identities.Count);

        var source = client.BuildKeySource(query.Identities, identitiesOnly: false, [], cts.Token);
        Assert.NotNull(source);
        var algos = source!.HostKeyAlgorithms.Select(a => a.Name).ToArray();
        Assert.Equal(["ssh-ed25519", "ecdsa-sha2-nistp521", "rsa-sha2-512", "rsa-sha2-256"], algos);
        Assert.DoesNotContain("ssh-rsa", algos);

        Assert.NotEmpty(source.HostKeyAlgorithms.First(a => a.Name == "rsa-sha2-512").Sign([1, 2, 3]));
        Assert.NotEmpty(source.HostKeyAlgorithms.First(a => a.Name == "rsa-sha2-256").Sign([1, 2, 3]));
        Assert.Equal([0x04u, 0x02u], observedFlags);

        await serverTask;
    }

    [Fact]
    public void BuildKeySource_IdentitiesOnlyYes_StrictlyValidatesPubFileAndFailsClosed()
    {
        var edBlob = MakeSshKeyBlob("ssh-ed25519", [1, 1, 1, 1]);
        var otherBlob = MakeSshKeyBlob("ssh-ed25519", [2, 2, 2, 2]);
        var identities = new[] { new SshAgentIdentity("ssh-ed25519", edBlob, "agent-key") };
        var client = new OpenSshAgentClient(null);

        // Missing .pub -> fail closed
        var ct = TestContext.Current.CancellationToken;
        Assert.Null(client.BuildKeySource(identities, identitiesOnly: true, [Path.Combine(_tempDir, "missing")], ct));

        // Declared type mismatch (ssh-rsa header with ssh-ed25519 blob) -> fail closed
        var badTypePub = Path.Combine(_tempDir, "badtype.pub");
        File.WriteAllText(badTypePub, $"ssh-rsa {Convert.ToBase64String(edBlob)} bad\n");
        Assert.Null(client.BuildKeySource(identities, identitiesOnly: true, [Path.Combine(_tempDir, "badtype")], ct));

        // Multi-key corrupt .pub -> fail closed (no partial acceptance!)
        var multiPub = Path.Combine(_tempDir, "multi.pub");
        File.WriteAllText(multiPub,
            $"ssh-ed25519 {Convert.ToBase64String(edBlob)} one\n" +
            $"ssh-ed25519 {Convert.ToBase64String(otherBlob)} two\n");
        Assert.Null(client.BuildKeySource(identities, identitiesOnly: true, [Path.Combine(_tempDir, "multi")], ct));

        // Valid single matching .pub -> allowed
        var matchPub = Path.Combine(_tempDir, "match.pub");
        File.WriteAllText(matchPub, $"ssh-ed25519 {Convert.ToBase64String(edBlob)} match\n");
        var source = client.BuildKeySource(identities, identitiesOnly: true, [Path.Combine(_tempDir, "match")], ct);
        Assert.NotNull(source);
        Assert.Single(source!.HostKeyAlgorithms);
    }

    [Fact]
    public async Task QueryIdentities_HandlesAgentFailureFragmentedRepliesAndRelativeSocketPath()
    {
        // Relative socket path must be rejected (not connected)
        var relClient = new OpenSshAgentClient("relative/agent.sock");
        var relRes = await relClient.QueryIdentitiesAsync(TestContext.Current.CancellationToken);
        Assert.False(relRes.AgentReachable);

        // SSH_AGENT_FAILURE (5) -> AgentReachable=true, empty identities, diagnostic set
        var failClient = new OpenSshAgentClient(null, _ => Task.FromResult<Stream>(
            new FragmentedResponseStream(FramePayload([5]), maxChunk: 1)));
        var failRes = await failClient.QueryIdentitiesAsync(TestContext.Current.CancellationToken);
        Assert.True(failRes.AgentReachable);
        Assert.Empty(failRes.Identities);
        Assert.NotNull(failRes.Diagnostic);

        // Fragmented valid reply (1 byte per ReadAsync) succeeds cleanly
        var edBlob = MakeSshKeyBlob("ssh-ed25519", [7, 7, 7, 7]);
        using var resp = new MemoryStream();
        resp.WriteByte(12);
        WriteUInt32(resp, 1);
        WriteBytes(resp, edBlob);
        WriteBytes(resp, "frag"u8.ToArray());
        var fragClient = new OpenSshAgentClient(null, _ => Task.FromResult<Stream>(
            new FragmentedResponseStream(FramePayload(resp.ToArray()), maxChunk: 1)));
        var fragRes = await fragClient.QueryIdentitiesAsync(TestContext.Current.CancellationToken);
        Assert.True(fragRes.AgentReachable);
        Assert.Single(fragRes.Identities);
    }

    [Fact]
    public void Sign_RejectsMismatchedAlgorithmOversizedPayloadAndHonorsCallerCancellation()
    {
        // Mismatched algorithm returned by agent
        var badAlgoClient = new OpenSshAgentClient(null, _ =>
        {
            using var sigBlob = new MemoryStream();
            WriteBytes(sigBlob, Encoding.ASCII.GetBytes("ssh-rsa"));
            WriteBytes(sigBlob, [1, 2, 3]);
            using var resp = new MemoryStream();
            resp.WriteByte(14);
            WriteBytes(resp, sigBlob.ToArray());
            return Task.FromResult<Stream>(new FragmentedResponseStream(FramePayload(resp.ToArray()), maxChunk: 64));
        });

        var ct = TestContext.Current.CancellationToken;
        var rsaBlob = MakeSshKeyBlob("ssh-rsa");
        var source = badAlgoClient.BuildKeySource([new SshAgentIdentity("ssh-rsa", rsaBlob, "k")], false, [], ct);
        var rsa512 = source!.HostKeyAlgorithms.First(a => a.Name == "rsa-sha2-512");
        Assert.Throws<Renci.SshNet.Common.SshAuthenticationException>(() => rsa512.Sign([1, 2, 3]));

        // Oversized sign request rejected BEFORE calling connector
        var connectorCalled = false;
        var budgetClient = new OpenSshAgentClient(null, _ =>
        {
            connectorCalled = true;
            throw new InvalidOperationException("Should not connect");
        });
        var budgetSource = budgetClient.BuildKeySource([new SshAgentIdentity("ssh-rsa", rsaBlob, "k")], false, [], ct);
        Assert.Throws<Renci.SshNet.Common.SshAuthenticationException>(() =>
            budgetSource!.HostKeyAlgorithms.First().Sign(new byte[OpenSshAgentClient.MaxExchangeBytes]));
        Assert.False(connectorCalled);

        // Pre-cancelled caller token cancels signing cleanly
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelClient = new OpenSshAgentClient(null, ct =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<Stream>(Stream.Null);
        });
        var cancelSource = cancelClient.BuildKeySource([new SshAgentIdentity("ssh-rsa", rsaBlob, "k")], false, [], cts.Token);
        Assert.ThrowsAny<OperationCanceledException>(() => cancelSource!.HostKeyAlgorithms.First().Sign([1, 2, 3]));
    }

    private sealed class FragmentedResponseStream(byte[] readPayload, int maxChunk) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => readPayload.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(count, maxChunk), readPayload.Length - _pos);
            if (n <= 0) return 0;
            Array.Copy(readPayload, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = Math.Min(Math.Min(buffer.Length, maxChunk), readPayload.Length - _pos);
            if (n <= 0) return ValueTask.FromResult(0);
            readPayload.AsSpan(_pos, n).CopyTo(buffer.Span);
            _pos += n;
            return ValueTask.FromResult(n);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
