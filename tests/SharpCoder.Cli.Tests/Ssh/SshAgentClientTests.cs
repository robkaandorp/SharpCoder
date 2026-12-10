using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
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

    [Fact]
    public async Task QueryAndSign_SupportsEd25519EcdsaRsaSha2OnlyAndSkipsHardwareKeys()
    {
        if (OperatingSystem.IsWindows())
            return; // Unix domain socket test runs on Unix; Windows named pipe is covered separately.

        var edBlob = MakeSshKeyBlob("ssh-ed25519");
        var ecdsa521Blob = MakeSshKeyBlob("ecdsa-sha2-nistp521");
        var rsaBlob = MakeSshKeyBlob("ssh-rsa");
        var skBlob = MakeSshKeyBlob("sk-ssh-ed25519@openssh.com");
        uint observedRsaFlags = 0;

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(_sockPath));
        listener.Listen(4);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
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
                    observedRsaFlags = BinaryPrimitives.ReadUInt32BigEndian(req.AsSpan(off, 4));

                    using var sigBlob = new MemoryStream();
                    WriteBytes(sigBlob, Encoding.ASCII.GetBytes("rsa-sha2-512"));
                    WriteBytes(sigBlob, [9, 8, 7]);
                    resp.WriteByte(14);
                    WriteBytes(resp, sigBlob.ToArray());
                }

                var payload = resp.ToArray();
                var frame = new byte[4 + payload.Length];
                BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)payload.Length);
                payload.CopyTo(frame.AsSpan(4));
                await stream.WriteAsync(frame, cts.Token);
            }
        }, cts.Token);

        var client = new OpenSshAgentClient(_sockPath);
        var query = await client.QueryIdentitiesAsync(cts.Token);

        Assert.True(query.AgentReachable);
        Assert.True(query.HasUnsupportedHardwareKeys);
        Assert.Equal(3, query.Identities.Count);

        var source = client.BuildKeySource(query.Identities, identitiesOnly: false, []);
        Assert.NotNull(source);
        var algos = source!.HostKeyAlgorithms.Select(a => a.Name).ToArray();
        Assert.Equal(["ssh-ed25519", "ecdsa-sha2-nistp521", "rsa-sha2-512", "rsa-sha2-256"], algos);
        Assert.DoesNotContain("ssh-rsa", algos); // No SHA-1 ssh-rsa fallback!

        var rsa512 = source.HostKeyAlgorithms.First(a => a.Name == "rsa-sha2-512");
        var sig = rsa512.Sign([1, 2, 3]);
        Assert.NotEmpty(sig);
        Assert.Equal(0x04u, observedRsaFlags);

        await serverTask;
    }

    [Fact]
    public void BuildKeySource_IdentitiesOnlyYes_FailsClosedWhenPubMissingOrUnmatched()
    {
        var edBlob = MakeSshKeyBlob("ssh-ed25519", [1, 1, 1, 1]);
        var otherBlob = MakeSshKeyBlob("ssh-ed25519", [2, 2, 2, 2]);
        var identities = new[] { new SshAgentIdentity("ssh-ed25519", edBlob, "agent-key") };
        var client = new OpenSshAgentClient(null);

        // No .pub file -> fail closed (null, never falls back to all agent keys)
        Assert.Null(client.BuildKeySource(identities, identitiesOnly: true, [Path.Combine(_tempDir, "missing_key")]));

        // Mismatched .pub file -> fail closed
        var otherPub = Path.Combine(_tempDir, "other.pub");
        File.WriteAllText(otherPub, $"ssh-ed25519 {Convert.ToBase64String(otherBlob)} other\n");
        Assert.Null(client.BuildKeySource(identities, identitiesOnly: true, [Path.Combine(_tempDir, "other")]));

        // Matching .pub file -> returns only that identity
        var matchPub = Path.Combine(_tempDir, "match.pub");
        File.WriteAllText(matchPub, $"ssh-ed25519 {Convert.ToBase64String(edBlob)} match\n");
        var source = client.BuildKeySource(identities, identitiesOnly: true, [Path.Combine(_tempDir, "match")]);
        Assert.NotNull(source);
        Assert.Single(source!.HostKeyAlgorithms);
    }

    [Fact]
    public void Sign_RejectsMismatchedSignatureAlgorithmFromAgent()
    {
        var client = new OpenSshAgentClient("unused", _ =>
        {
            using var sigBlob = new MemoryStream();
            WriteBytes(sigBlob, Encoding.ASCII.GetBytes("ssh-rsa")); // weak/wrong algo returned
            WriteBytes(sigBlob, [1, 2, 3]);
            using var resp = new MemoryStream();
            resp.WriteByte(14);
            WriteBytes(resp, sigBlob.ToArray());
            var payload = resp.ToArray();
            var frame = new byte[4 + payload.Length];
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)payload.Length);
            payload.CopyTo(frame.AsSpan(4));
            return Task.FromResult<Stream>(new ReadResponseWriteSinkStream(frame));
        });

        var rsaBlob = MakeSshKeyBlob("ssh-rsa");
        var source = client.BuildKeySource([new SshAgentIdentity("ssh-rsa", rsaBlob, "k")], false, []);
        var rsa512 = source!.HostKeyAlgorithms.First(a => a.Name == "rsa-sha2-512");
        Assert.Throws<Renci.SshNet.Common.SshAuthenticationException>(() => rsa512.Sign([1, 2, 3]));
    }

    private sealed class ReadResponseWriteSinkStream(byte[] readPayload) : Stream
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
            var n = Math.Min(count, readPayload.Length - _pos);
            if (n <= 0) return 0;
            Array.Copy(readPayload, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = Math.Min(buffer.Length, readPayload.Length - _pos);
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

    [Fact]
    public async Task QueryIdentities_UnreachableOrMissingSocket_ReturnsGracefully()
    {
        var client = new OpenSshAgentClient(Path.Combine(_tempDir, "does-not-exist.sock"));
        var res = await client.QueryIdentitiesAsync(TestContext.Current.CancellationToken);
        Assert.False(res.AgentReachable);
        Assert.Empty(res.Identities);
    }
}
