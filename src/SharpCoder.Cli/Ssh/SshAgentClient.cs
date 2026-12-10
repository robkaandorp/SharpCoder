using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace SharpCoder.Cli;

/// <summary>One identity listed by an OpenSSH agent.</summary>
internal sealed record SshAgentIdentity(
    string KeyType,
    byte[] PublicKeyBlob,
    string Comment);

/// <summary>Result of querying an OpenSSH agent for available signing identities.</summary>
internal sealed record SshAgentQueryResult(
    IReadOnlyList<SshAgentIdentity> Identities,
    bool AgentReachable,
    bool HasUnsupportedHardwareKeys,
    string? Diagnostic = null);

/// <summary>Client seam for querying and signing with an OpenSSH authentication agent.</summary>
internal interface ISshAgentClient
{
    Task<SshAgentQueryResult> QueryIdentitiesAsync(CancellationToken ct = default);

    IPrivateKeySource? BuildKeySource(
        IReadOnlyList<SshAgentIdentity> identities,
        bool identitiesOnly,
        IReadOnlyList<string> configuredIdentityFiles,
        CancellationToken operationToken = default);
}

/// <summary>
/// Pure managed OpenSSH agent client (<c>draft-miller-ssh-agent</c>) supporting rooted Unix domain
/// sockets (<c>SSH_AUTH_SOCK</c> captured before dotenv loading) and the Windows OpenSSH Agent
/// named pipe (<c>\\.\pipe\openssh-ssh-agent</c>) with explicit <see cref="TokenImpersonationLevel.Identification"/>.
/// </summary>
internal sealed class OpenSshAgentClient : ISshAgentClient
{
    public const int MaxFrameBytes = 1_048_576;
    public const int MaxExchangeBytes = 1_048_576;
    public const int MaxIdentities = 64;
    public const int MaxPublicKeyFileBytes = 64 * 1024;
    private const int MaxUnixSocketPathUtf8Bytes = 107;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SignTimeout = TimeSpan.FromSeconds(5);

    private const byte SshAgentFailure = 5;
    private const byte SshAgentcRequestIdentities = 11;
    private const byte SshAgentIdentitiesAnswer = 12;
    private const byte SshAgentcSignRequest = 13;
    private const byte SshAgentSignResponse = 14;

    private const uint FlagRsaSha2_256 = 0x02;
    private const uint FlagRsaSha2_512 = 0x04;

    private readonly string? _trustedAuthSockPath;
    private readonly Func<CancellationToken, Task<Stream>>? _customConnector;

    public OpenSshAgentClient(
        string? trustedAuthSockPath = null,
        Func<CancellationToken, Task<Stream>>? customConnector = null)
    {
        _trustedAuthSockPath = ValidateAuthSockPath(trustedAuthSockPath);
        _customConnector = customConnector;
    }

    public async Task<SshAgentQueryResult> QueryIdentitiesAsync(CancellationToken ct = default)
    {
        if (!HasConfiguredEndpoint)
            return new SshAgentQueryResult(Array.Empty<SshAgentIdentity>(), AgentReachable: false, HasUnsupportedHardwareKeys: false);

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(ConnectTimeout);

        Stream? stream = null;
        try
        {
            stream = await ConnectAsync(connectCts.Token).ConfigureAwait(false);
            if (stream is null)
                return new SshAgentQueryResult(Array.Empty<SshAgentIdentity>(), AgentReachable: false, HasUnsupportedHardwareKeys: false);

            var budget = new ExchangeBudget(MaxExchangeBytes);
            await WriteFrameAsync(stream, [SshAgentcRequestIdentities], budget, connectCts.Token).ConfigureAwait(false);
            var response = await ReadFrameAsync(stream, budget, connectCts.Token).ConfigureAwait(false);

            if (response.Length == 1 && response[0] == SshAgentFailure)
            {
                return new SshAgentQueryResult(
                    Array.Empty<SshAgentIdentity>(),
                    AgentReachable: true,
                    HasUnsupportedHardwareKeys: false,
                    Diagnostic: "SSH agent refused identity listing.");
            }

            if (response.Length < 5 || response[0] != SshAgentIdentitiesAnswer)
                throw new InvalidDataException("Malformed SSH agent identities response.");

            var count = BinaryPrimitives.ReadUInt32BigEndian(response.AsSpan(1, 4));
            if (count > MaxIdentities)
                throw new InvalidDataException($"SSH agent returned {count} identities, exceeding limit of {MaxIdentities}.");

            var offset = 5;
            var identities = new List<SshAgentIdentity>((int)count);
            var hasSkKeys = false;

            for (uint i = 0; i < count; i++)
            {
                var keyBlob = ReadSshBytes(response, ref offset);
                var commentBytes = ReadSshBytes(response, ref offset);
                var comment = TerminalSanitizer.SanitizeSingleLine(Encoding.UTF8.GetString(commentBytes), 128);

                if (!AppOwnedKnownHostsStore.TryExtractKeyType(keyBlob, out var keyType))
                    continue;

                if (keyType.StartsWith("sk-", StringComparison.Ordinal))
                {
                    hasSkKeys = true;
                    continue;
                }

                if (IsSupportedAgentKeyType(keyType))
                    identities.Add(new SshAgentIdentity(keyType, keyBlob, comment));
            }

            if (offset != response.Length)
                throw new InvalidDataException("SSH agent identities response contained trailing bytes.");

            return new SshAgentQueryResult(identities, AgentReachable: true, HasUnsupportedHardwareKeys: hasSkKeys);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            return new SshAgentQueryResult(
                Array.Empty<SshAgentIdentity>(),
                AgentReachable: true,
                HasUnsupportedHardwareKeys: false,
                Diagnostic: TerminalSanitizer.SanitizeSingleLine(ex.Message, 160));
        }
        catch (Exception ex) when (ex is SocketException or IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException or ArgumentException)
        {
            return new SshAgentQueryResult(Array.Empty<SshAgentIdentity>(), AgentReachable: false, HasUnsupportedHardwareKeys: false);
        }
        finally
        {
            if (stream is not null)
                await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    public IPrivateKeySource? BuildKeySource(
        IReadOnlyList<SshAgentIdentity> identities,
        bool identitiesOnly,
        IReadOnlyList<string> configuredIdentityFiles,
        CancellationToken operationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identities);
        ArgumentNullException.ThrowIfNull(configuredIdentityFiles);

        if (identities.Count == 0)
            return null;

        IEnumerable<SshAgentIdentity> selected = identities;
        if (identitiesOnly)
        {
            var allowedBlobs = LoadAllowedPublicKeyBlobs(configuredIdentityFiles);
            if (allowedBlobs.Count == 0)
            {
                // Fail closed under IdentitiesOnly yes: never offer unfiltered agent keys.
                return null;
            }

            selected = identities.Where(id =>
                allowedBlobs.Any(allowed =>
                    allowed.Length == id.PublicKeyBlob.Length &&
                    CryptographicOperations.FixedTimeEquals(allowed, id.PublicKeyBlob)));
        }

        var algorithms = new List<HostAlgorithm>();
        foreach (var id in selected)
        {
            switch (id.KeyType)
            {
                case "ssh-ed25519":
                case "ecdsa-sha2-nistp256":
                case "ecdsa-sha2-nistp384":
                case "ecdsa-sha2-nistp521":
                    algorithms.Add(new SshAgentHostAlgorithm(
                        id.KeyType, id.PublicKeyBlob, flags: 0,
                        (alg, kb, d, fl) => SignViaAgent(alg, kb, d, fl, operationToken)));
                    break;
                case "ssh-rsa":
                    // Modern SHA-2 RSA signatures only; never enable legacy SHA-1 ssh-rsa fallback by default.
                    algorithms.Add(new SshAgentHostAlgorithm(
                        "rsa-sha2-512", id.PublicKeyBlob, FlagRsaSha2_512,
                        (alg, kb, d, fl) => SignViaAgent(alg, kb, d, fl, operationToken)));
                    algorithms.Add(new SshAgentHostAlgorithm(
                        "rsa-sha2-256", id.PublicKeyBlob, FlagRsaSha2_256,
                        (alg, kb, d, fl) => SignViaAgent(alg, kb, d, fl, operationToken)));
                    break;
            }
        }

        return algorithms.Count == 0 ? null : new SshAgentKeySource(algorithms);
    }

    private byte[] SignViaAgent(string algorithmName, byte[] keyBlob, byte[] data, uint flags, CancellationToken callerCt)
    {
        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
        totalCts.CancelAfter(SignTimeout);
        return SignViaAgentAsync(algorithmName, keyBlob, data, flags, totalCts.Token).GetAwaiter().GetResult();
    }

    private async Task<byte[]> SignViaAgentAsync(
        string algorithmName,
        byte[] keyBlob,
        byte[] data,
        uint flags,
        CancellationToken totalCt)
    {
        // Preflight exact request frame size BEFORE allocating or connecting.
        var payloadLen = 1L + 4L + keyBlob.Length + 4L + data.Length + 4L;
        if (payloadLen > MaxFrameBytes || payloadLen + 4L > MaxExchangeBytes)
            throw new SshAuthenticationException("SSH agent sign request exceeds maximum frame/exchange budget.");

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(totalCt);
        connectCts.CancelAfter(ConnectTimeout);

        await using var stream = await ConnectAsync(connectCts.Token).ConfigureAwait(false)
            ?? throw new SshAuthenticationException("SSH agent became unavailable during signing.");

        using var req = new MemoryStream((int)payloadLen);
        req.WriteByte(SshAgentcSignRequest);
        WriteSshBytes(req, keyBlob);
        WriteSshBytes(req, data);
        WriteUInt32(req, flags);

        var budget = new ExchangeBudget(MaxExchangeBytes);
        await WriteFrameAsync(stream, req.ToArray(), budget, totalCt).ConfigureAwait(false);
        var resp = await ReadFrameAsync(stream, budget, totalCt).ConfigureAwait(false);
        if (resp.Length == 0 || resp[0] == SshAgentFailure)
            throw new SshAuthenticationException($"SSH agent refused signing request for '{algorithmName}'.");

        if (resp[0] != SshAgentSignResponse)
            throw new SshAuthenticationException($"Unexpected SSH agent response type {resp[0]}.");

        var offset = 1;
        var signatureBlob = ReadSshBytes(resp, ref offset);
        if (offset != resp.Length)
            throw new SshAuthenticationException("Malformed SSH agent sign response.");

        var innerOffset = 0;
        var sigAlgoBytes = ReadSshBytes(signatureBlob, ref innerOffset);
        var sigAlgo = Encoding.ASCII.GetString(sigAlgoBytes);
        var rawSig = ReadSshBytes(signatureBlob, ref innerOffset);
        if (innerOffset != signatureBlob.Length ||
            !string.Equals(sigAlgo, algorithmName, StringComparison.Ordinal) ||
            rawSig.Length == 0)
        {
            throw new SshAuthenticationException(
                $"SSH agent returned signature algorithm '{TerminalSanitizer.SanitizeSingleLine(sigAlgo, 32)}' when '{algorithmName}' was requested.");
        }

        return signatureBlob;
    }

    private bool HasConfiguredEndpoint =>
        _customConnector is not null ||
        !string.IsNullOrWhiteSpace(_trustedAuthSockPath) ||
        OperatingSystem.IsWindows();

    private async Task<Stream?> ConnectAsync(CancellationToken ct)
    {
        if (_customConnector is not null)
            return await _customConnector(ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(_trustedAuthSockPath))
        {
            var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await sock.ConnectAsync(new UnixDomainSocketEndPoint(_trustedAuthSockPath), ct).ConfigureAwait(false);
                return new NetworkStream(sock, ownsSocket: true);
            }
            catch
            {
                sock.Dispose();
                throw;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            // Explicitly constrain Windows SQOS to TokenImpersonationLevel.Identification
            // (never permitting server impersonation or delegation).
            var pipe = new NamedPipeClientStream(
                serverName: ".",
                pipeName: "openssh-ssh-agent",
                direction: PipeDirection.InOut,
                options: PipeOptions.Asynchronous,
                impersonationLevel: TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(ct).ConfigureAwait(false);
                return pipe;
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        return null;
    }

    /// <summary>
    /// Strictly loads OpenSSH public key blobs from configured <c>IdentityFile</c> <c>.pub</c>
    /// companions for <c>IdentitiesOnly yes</c>. Enforces a 64 KiB file cap, verifies declared vs
    /// embedded key type consistency, and rejects malformed <c>.pub</c> files atomically.
    /// </summary>
    internal static List<byte[]> LoadAllowedPublicKeyBlobs(IReadOnlyList<string> identityFiles)
    {
        var blobs = new List<byte[]>();
        foreach (var rawPath in identityFiles)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;
            var pubPath = rawPath.EndsWith(".pub", StringComparison.OrdinalIgnoreCase)
                ? rawPath
                : rawPath + ".pub";

            if (TryParseSinglePublicKeyFile(pubPath, out var blob) && blob is not null)
                blobs.Add(blob);
        }
        return blobs;
    }

    private static bool TryParseSinglePublicKeyFile(string pubPath, out byte[]? keyBlob)
    {
        keyBlob = null;
        try
        {
            using var fs = new FileStream(pubPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.SafeFileHandle.Type != FileHandleType.RegularFile)
                return false;

            using var ms = new MemoryStream();
            var buf = new byte[4096];
            var total = 0;
            int n;
            while ((n = fs.Read(buf, 0, Math.Min(buf.Length, (MaxPublicKeyFileBytes - total) + 1))) > 0)
            {
                total += n;
                if (total > MaxPublicKeyFileBytes)
                    return false;
                ms.Write(buf, 0, n);
            }

            var content = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(ms.ToArray());
            byte[]? found = null;
            foreach (var rawLine in content.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r').Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                    continue;

                // Each .pub file must contain exactly one valid public-key record.
                if (found is not null)
                    return false;

                var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2)
                    return false;

                var declaredType = parts[0];
                if (!IsSupportedAgentKeyType(declaredType))
                    return false;

                var blob = Convert.FromBase64String(parts[1]);
                if (!AppOwnedKnownHostsStore.TryExtractKeyType(blob, out var embeddedType) ||
                    !string.Equals(declaredType, embeddedType, StringComparison.Ordinal))
                {
                    return false;
                }

                found = blob;
            }

            keyBlob = found;
            return found is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or DecoderFallbackException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? ValidateAuthSockPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        if (TerminalSanitizer.ContainsControlOrBidi(path))
            return null;
        var trimmed = path.Trim();
        if (!Path.IsPathRooted(trimmed))
            return null;
        if (!OperatingSystem.IsWindows() && Encoding.UTF8.GetByteCount(trimmed) > MaxUnixSocketPathUtf8Bytes)
            return null;
        return trimmed;
    }

    private static bool IsSupportedAgentKeyType(string keyType) =>
        keyType is "ssh-ed25519" or "ecdsa-sha2-nistp256" or "ecdsa-sha2-nistp384" or "ecdsa-sha2-nistp521" or "ssh-rsa";

    private sealed class ExchangeBudget(int remaining)
    {
        public int Remaining { get; private set; } = remaining;

        public void Consume(int bytes, string errorMessage)
        {
            if (bytes < 0 || bytes > Remaining)
                throw new InvalidDataException(errorMessage);
            Remaining -= bytes;
        }
    }

    private static async Task WriteFrameAsync(Stream stream, byte[] payload, ExchangeBudget budget, CancellationToken ct)
    {
        var frameSize = 4 + payload.Length;
        if (payload.Length > MaxFrameBytes)
            throw new InvalidDataException("SSH agent request frame exceeds maximum size.");
        budget.Consume(frameSize, "SSH agent request frame exceeds exchange byte budget.");

        var frame = new byte[frameSize];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)payload.Length);
        payload.CopyTo(frame.AsSpan(4));
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadFrameAsync(Stream stream, ExchangeBudget budget, CancellationToken ct)
    {
        budget.Consume(4, "SSH agent exchange byte budget exhausted.");
        var header = new byte[4];
        await ReadExactAsync(stream, header, ct).ConfigureAwait(false);

        var len = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (len == 0 || len > MaxFrameBytes)
            throw new InvalidDataException($"SSH agent frame length {len} is invalid or exceeds limit.");
        budget.Consume((int)len, $"SSH agent frame length {len} exceeds exchange byte budget.");

        var payload = new byte[len];
        await ReadExactAsync(stream, payload, ct).ConfigureAwait(false);
        return payload;
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), ct).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("Unexpected EOF from SSH agent.");
            offset += read;
        }
    }

    private static byte[] ReadSshBytes(byte[] buffer, ref int offset)
    {
        if (offset + 4 > buffer.Length)
            throw new InvalidDataException("Truncated SSH string length.");
        var len = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(offset, 4));
        offset += 4;
        if (len > (uint)(buffer.Length - offset))
            throw new InvalidDataException("Truncated SSH string payload.");
        var result = buffer.AsSpan(offset, (int)len).ToArray();
        offset += (int)len;
        return result;
    }

    private static void WriteUInt32(Stream s, uint value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, value);
        s.Write(b);
    }

    private static void WriteSshBytes(Stream s, byte[] bytes)
    {
        WriteUInt32(s, (uint)bytes.Length);
        s.Write(bytes);
    }
}

/// <summary>SSH.NET <see cref="IPrivateKeySource"/> backed by OpenSSH agent keys.</summary>
internal sealed class SshAgentKeySource(IReadOnlyList<HostAlgorithm> algorithms) : IPrivateKeySource
{
    public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; } = algorithms.ToArray();
}

/// <summary>SSH.NET <see cref="HostAlgorithm"/> delegating signing to <see cref="OpenSshAgentClient"/>.</summary>
internal sealed class SshAgentHostAlgorithm(
    string name,
    byte[] publicKeyBlob,
    uint flags,
    Func<string, byte[], byte[], uint, byte[]> signDelegate)
    : HostAlgorithm(name)
{
    public override byte[] Data { get; } = (byte[])publicKeyBlob.Clone();

    public override byte[] Sign(byte[] data) => signDelegate(Name, Data, data, flags);

    public override bool VerifySignature(byte[] data, byte[] signature) => false;
}
