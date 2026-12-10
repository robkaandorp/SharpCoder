using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SharpCoder.Cli.Tests.Ssh;

/// <summary>
/// Pure-.NET BCL loopback SSH + SFTP v3 server (<c>ecdh-sha2-nistp256</c>, <c>ecdsa-sha2-nistp256</c>,
/// <c>aes128-ctr</c>, <c>hmac-sha2-256</c>) for deterministic Phase 2–5 wire tests against
/// real <c>SSH.NET 2026.0.1</c> without any external <c>sshd</c> process.
/// </summary>
internal sealed class LoopbackSshServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly ECDsa _hostKey;
    private readonly ECDsa _altHostKey;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentBag<Task> _clients = [];
    private readonly ConcurrentDictionary<TcpClient, byte> _activeSockets = new();
    private readonly Task _acceptTask;
    private readonly object _disposeLock = new();
    private Task? _disposeTask;

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public byte[] HostKeyBlob { get; }
    public byte[] AltHostKeyBlob { get; }
    public string HostKeyType => "ecdsa-sha2-nistp256";

    public bool RequireMfa { get; set; }
    public bool AcceptAnyPublicKey { get; set; }
    public string? ExpectedPassword { get; set; }
    public string? ExpectedOtp { get; set; } = "123456";
    public bool UseAltKeyOnNextConnection { get; set; }
    public HashSet<int> UseAltKeyOnConnectionNumbers { get; } = [];
    public bool TriggerRekeyAfterAuth { get; set; }
    public bool UseAltKeyOnRekey { get; set; }
    public bool AllowSftpSubsystem { get; set; } = true;
    public bool AdvertisePosixRename { get; set; } = true;
    public Func<string, (int ExitCode, string Stdout, string Stderr, bool SendExitStatus, bool HangBeforeClose)>? OnExec { get; set; }
    public Dictionary<string, byte[]> SftpFiles { get; } = new(StringComparer.Ordinal);
    public HashSet<string> SftpDirectories { get; } = new(StringComparer.Ordinal) { "/", "/srv", "/home/test" };

    public int ConnectionsAccepted { get; private set; }
    public int UserAuthAttemptsObserved { get; private set; }
    public bool PosixRenameObserved { get; private set; }
    public List<(string OldPath, string NewPath)> PosixRenamesObserved { get; } = [];
    public uint LastSetStatModeObserved { get; private set; }
    public bool SetStatBeforeWriteObserved { get; private set; }
    public int ReadDirRequestsObserved { get; private set; }
    private bool _seenWriteInSession;

    public LoopbackSshServer()
    {
        _hostKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _altHostKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        HostKeyBlob = BuildEcdsaNistP256KeyBlob(_hostKey);
        AltHostKeyBlob = BuildEcdsaNistP256KeyBlob(_altHostKey);

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _acceptTask = AcceptLoopAsync(_cts.Token);
    }

    public static byte[] BuildEcdsaNistP256KeyBlob(ECDsa key)
    {
        var p = key.ExportParameters(false);
        var q = new byte[1 + 32 + 32];
        q[0] = 0x04;
        p.Q.X!.CopyTo(q, 1);
        p.Q.Y!.CopyTo(q, 33);

        using var ms = new MemoryStream();
        WriteSshString(ms, "ecdsa-sha2-nistp256");
        WriteSshString(ms, "nistp256");
        WriteSshBytes(ms, q);
        return ms.ToArray();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var tcp = await _listener.AcceptTcpClientAsync(ct);
                _activeSockets.TryAdd(tcp, 0);
                var connNum = ++ConnectionsAccepted;
                // Pass CancellationToken.None to Task.Run so the accepted socket ALWAYS enters HandleClientAsync's using scope.
                _clients.Add(Task.Run(() => HandleClientAsync(tcp, connNum, ct), CancellationToken.None));
            }
        }
        catch { }
    }

    private async Task HandleClientAsync(TcpClient tcp, int connectionNumber, CancellationToken ct)
    {
        try
        {
            using var tcpScope = tcp;
            using var stream = tcp.GetStream();
            await HandleClientCoreAsync(stream, connectionNumber, ct);
        }
        finally
        {
            _activeSockets.TryRemove(tcp, out _);
            try { tcp.Dispose(); } catch { }
        }
    }

    private async Task HandleClientCoreAsync(NetworkStream stream, int connectionNumber, CancellationToken ct)
    {
        try
        {
            const string serverVersion = "SSH-2.0-LoopbackTest_1.0";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(serverVersion + "\r\n"), ct);
            var clientVersion = await ReadVersionLineAsync(stream, ct);

            var serverKexInit = BuildKexInit();
            var conn = new Transport(stream, clientVersion, serverVersion);
            await conn.WritePacketAsync(serverKexInit, ct);

            var clientKexInit = await conn.ReadPacketAsync(ct);
            if (clientKexInit[0] != 20)
                return;

            var useAltInitial = UseAltKeyOnNextConnection || UseAltKeyOnConnectionNumbers.Contains(connectionNumber);
            byte[]? sessionId = null;
            sessionId = await PerformNistP256KexAsync(conn, clientKexInit, serverKexInit, sessionId, useAltInitial, ct);

            var pubKeyDone = false;
            var authenticated = false;
            while (!authenticated)
            {
                var pkt = await conn.ReadPacketAsync(ct);
                switch (pkt[0])
                {
                    case 5:
                    {
                        var r = new Reader(pkt, 1);
                        var svc = r.ReadString();
                        using var ms = new MemoryStream();
                        ms.WriteByte(6);
                        WriteSshString(ms, svc);
                        await conn.WritePacketAsync(ms.ToArray(), ct);
                        break;
                    }
                    case 50:
                    {
                        UserAuthAttemptsObserved++;
                        var r = new Reader(pkt, 1);
                        _ = r.ReadString(); // user
                        _ = r.ReadString(); // service
                        var method = r.ReadString();

                        if (method == "none")
                        {
                            await SendAuthFailureAsync(conn, "publickey,keyboard-interactive,password", false, ct);
                        }
                        else if (method == "publickey")
                        {
                            var hasSig = r.ReadBool();
                            var algo = r.ReadString();
                            var kb = r.ReadBytes();
                            if (!hasSig)
                            {
                                using var ms = new MemoryStream();
                                ms.WriteByte(60);
                                WriteSshString(ms, algo);
                                WriteSshBytes(ms, kb);
                                await conn.WritePacketAsync(ms.ToArray(), ct);
                            }
                            else if (AcceptAnyPublicKey)
                            {
                                if (RequireMfa)
                                {
                                    pubKeyDone = true;
                                    await SendAuthFailureAsync(conn, "keyboard-interactive", partialSuccess: true, ct);
                                }
                                else
                                {
                                    authenticated = true;
                                    await conn.WritePacketAsync([52], ct);
                                }
                            }
                            else
                            {
                                await SendAuthFailureAsync(conn, "keyboard-interactive,password", false, ct);
                            }
                        }
                        else if (method == "password")
                        {
                            _ = r.ReadBool();
                            var pw = r.ReadString();
                            if (ExpectedPassword is not null && pw == ExpectedPassword)
                            {
                                if (RequireMfa)
                                {
                                    pubKeyDone = true;
                                    await SendAuthFailureAsync(conn, "keyboard-interactive", partialSuccess: true, ct);
                                }
                                else
                                {
                                    authenticated = true;
                                    await conn.WritePacketAsync([52], ct);
                                }
                            }
                            else
                            {
                                await SendAuthFailureAsync(conn, "password,keyboard-interactive", false, ct);
                            }
                        }
                        else if (method == "keyboard-interactive")
                        {
                            using var req = new MemoryStream();
                            req.WriteByte(60);
                            WriteSshString(req, "Server Auth");
                            WriteSshString(req, "Enter code");
                            WriteSshString(req, "");
                            WriteUInt32(req, 1);
                            WriteSshString(req, "Code: ");
                            req.WriteByte(0);
                            await conn.WritePacketAsync(req.ToArray(), ct);

                            var resp = await conn.ReadPacketAsync(ct);
                            if (resp[0] != 61) return;
                            var rr = new Reader(resp, 1);
                            var n = rr.ReadUInt32();
                            var code = n > 0 ? rr.ReadString() : string.Empty;
                            if ((!RequireMfa || pubKeyDone) && ExpectedOtp is not null && code == ExpectedOtp)
                            {
                                authenticated = true;
                                await conn.WritePacketAsync([52], ct);
                            }
                            else
                            {
                                await SendAuthFailureAsync(conn, "keyboard-interactive", false, ct);
                            }
                        }
                        else
                        {
                            await SendAuthFailureAsync(conn, "publickey,password,keyboard-interactive", false, ct);
                        }
                        break;
                    }
                    case 1:
                        return;
                }
            }

            if (TriggerRekeyAfterAuth)
            {
                var rkServer = BuildKexInit();
                await conn.WritePacketAsync(rkServer, ct);
                var rkClient = await conn.ReadPacketAsync(ct);
                if (rkClient[0] == 20)
                    await PerformNistP256KexAsync(conn, rkClient, rkServer, sessionId, UseAltKeyOnRekey, ct);
            }

            uint nextLocalChan = 0;
            uint remoteChan = 0;
            var isSftp = false;
            var sftpBuf = new MemoryStream();
            while (!ct.IsCancellationRequested)
            {
                byte[] pkt;
                try { pkt = await conn.ReadPacketAsync(ct); }
                catch { break; }

                switch (pkt[0])
                {
                    case 1:
                        return;
                    case 90:
                    {
                        var r = new Reader(pkt, 1);
                        _ = r.ReadString();
                        remoteChan = r.ReadUInt32();
                        _ = r.ReadUInt32();
                        _ = r.ReadUInt32();
                        using var ms = new MemoryStream();
                        ms.WriteByte(91);
                        WriteUInt32(ms, remoteChan);
                        WriteUInt32(ms, nextLocalChan++);
                        WriteUInt32(ms, 2 * 1024 * 1024);
                        WriteUInt32(ms, 32768);
                        await conn.WritePacketAsync(ms.ToArray(), ct);
                        break;
                    }
                    case 98:
                    {
                        var r = new Reader(pkt, 1);
                        _ = r.ReadUInt32();
                        var reqType = r.ReadString();
                        var wantReply = r.ReadBool();
                        if (reqType == "exec")
                        {
                            var cmd = r.ReadString();
                            if (wantReply) await conn.WritePacketAsync(BuildChannelPacket(99, remoteChan), ct);
                            var res = OnExec?.Invoke(cmd) ?? (0, "ok\n", "", true, false);
                            if (res.Stdout.Length > 0) await SendChannelDataInChunksAsync(conn, remoteChan, 0, Encoding.UTF8.GetBytes(res.Stdout), ct);
                            if (res.Stderr.Length > 0) await SendChannelDataInChunksAsync(conn, remoteChan, 1, Encoding.UTF8.GetBytes(res.Stderr), ct);
                            if (!res.HangBeforeClose)
                            {
                                if (res.SendExitStatus) await SendExitStatusAsync(conn, remoteChan, res.ExitCode, ct);
                                await conn.WritePacketAsync(BuildChannelPacket(96, remoteChan), ct);
                                await conn.WritePacketAsync(BuildChannelPacket(97, remoteChan), ct);
                            }
                        }
                        else if (reqType == "subsystem")
                        {
                            var sub = r.ReadString();
                            isSftp = sub == "sftp" && AllowSftpSubsystem;
                            if (wantReply)
                            {
                                await conn.WritePacketAsync(BuildChannelPacket(isSftp ? (byte)99 : (byte)100, remoteChan), ct);
                            }
                        }
                        else if (reqType == "signal")
                        {
                            _ = r.ReadString();
                            await conn.WritePacketAsync(BuildChannelPacket(96, remoteChan), ct);
                            await conn.WritePacketAsync(BuildChannelPacket(97, remoteChan), ct);
                        }
                        else if (wantReply)
                        {
                            await conn.WritePacketAsync(BuildChannelPacket(99, remoteChan), ct);
                        }
                        break;
                    }
                    case 94:
                    {
                        var r = new Reader(pkt, 1);
                        _ = r.ReadUInt32();
                        var data = r.ReadBytes();
                        if (isSftp)
                        {
                            sftpBuf.Write(data, 0, data.Length);
                            await ProcessSftpAsync(conn, remoteChan, sftpBuf, ct);
                        }
                        break;
                    }
                }
            }
        }
        catch { }
    }

    private readonly Dictionary<string, (string Path, MemoryStream Data, bool CreateNew)> _openHandles = new(StringComparer.Ordinal);
    private int _nextHandleId;
    private int _dirPage;

    private async Task ProcessSftpAsync(Transport conn, uint chan, MemoryStream buf, CancellationToken ct)
    {
        while (true)
        {
            var raw = buf.ToArray();
            if (raw.Length < 4) return;
            var len = BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(0, 4));
            if (raw.Length < 4 + len) return;
            var frame = raw.AsSpan(4, (int)len).ToArray();
            var rem = raw.AsSpan(4 + (int)len).ToArray();
            buf.SetLength(0);
            buf.Write(rem);

            var type = frame[0];
            var r = new Reader(frame, 1);
            switch (type)
            {
                case 1: // INIT
                {
                    using var ms = new MemoryStream();
                    ms.WriteByte(2);
                    WriteUInt32(ms, 3);
                    if (AdvertisePosixRename)
                    {
                        WriteSshString(ms, "posix-rename@openssh.com");
                        WriteSshString(ms, "1");
                    }
                    await SendSftpFrameAsync(conn, chan, ms.ToArray(), ct);
                    break;
                }
                case 16: // REALPATH
                {
                    var id = r.ReadUInt32();
                    var p = r.ReadString();
                    var resolved = p == "." ? "/home/test" : (p.StartsWith('/') ? p : $"/home/test/{p}");
                    await SendSftpNameAsync(conn, chan, id, [(resolved, resolved, true, 0)], ct);
                    break;
                }
                case 7: // LSTAT
                case 17: // STAT
                {
                    var id = r.ReadUInt32();
                    var p = r.ReadString();
                    if (SftpDirectories.Contains(p))
                        await SendSftpAttrsAsync(conn, chan, id, true, false, 0, ct);
                    else if (SftpFiles.TryGetValue(p, out var fbytes))
                        await SendSftpAttrsAsync(conn, chan, id, false, false, fbytes.Length, ct);
                    else
                        await SendSftpStatusAsync(conn, chan, id, 2 /* NO_SUCH_FILE */, "Not found", ct);
                    break;
                }
                case 8: // FSTAT
                {
                    var id = r.ReadUInt32();
                    var h = Encoding.UTF8.GetString(r.ReadBytes());
                    var sz = _openHandles.TryGetValue(h, out var info) && SftpFiles.TryGetValue(info.Path, out var d) ? d.Length : 0;
                    await SendSftpAttrsAsync(conn, chan, id, false, false, sz, ct);
                    break;
                }
                case 3: // OPEN
                {
                    var id = r.ReadUInt32();
                    var p = r.ReadString();
                    var flags = r.ReadUInt32();
                    var isWrite = (flags & 0x02) != 0;
                    var isExcl = (flags & 0x20) != 0;
                    if (!isWrite)
                    {
                        if (!SftpFiles.ContainsKey(p))
                        {
                            await SendSftpStatusAsync(conn, chan, id, 2, "Not found", ct);
                            break;
                        }
                        var hid = $"h{++_nextHandleId}";
                        _openHandles[hid] = (p, new MemoryStream(SftpFiles[p]), false);
                        await SendSftpHandleAsync(conn, chan, id, Encoding.UTF8.GetBytes(hid), ct);
                    }
                    else
                    {
                        if (isExcl && SftpFiles.ContainsKey(p))
                        {
                            await SendSftpStatusAsync(conn, chan, id, 11 /* FILE_ALREADY_EXISTS */, "Exists", ct);
                            break;
                        }
                        var hid = $"h{++_nextHandleId}";
                        SftpFiles[p] = Array.Empty<byte>();
                        _openHandles[hid] = (p, new MemoryStream(), true);
                        await SendSftpHandleAsync(conn, chan, id, Encoding.UTF8.GetBytes(hid), ct);
                    }
                    break;
                }
                case 5: // READ
                {
                    var id = r.ReadUInt32();
                    var hid = Encoding.UTF8.GetString(r.ReadBytes());
                    var offset = r.ReadUInt64();
                    var rlen = r.ReadUInt32();
                    if (!_openHandles.TryGetValue(hid, out var info))
                    {
                        await SendSftpStatusAsync(conn, chan, id, 4, "Bad handle", ct);
                        break;
                    }
                    var data = info.Data.ToArray();
                    if ((long)offset >= data.Length)
                    {
                        await SendSftpStatusAsync(conn, chan, id, 1 /* EOF */, "EOF", ct);
                        break;
                    }
                    var take = (int)Math.Min(rlen, (ulong)(data.Length - (long)offset));
                    using var ms = new MemoryStream();
                    ms.WriteByte(103); // SSH_FXP_DATA
                    WriteUInt32(ms, id);
                    WriteSshBytes(ms, data.AsSpan((int)offset, take).ToArray());
                    await SendSftpFrameAsync(conn, chan, ms.ToArray(), ct);
                    break;
                }
                case 6: // WRITE
                {
                    var id = r.ReadUInt32();
                    var hid = Encoding.UTF8.GetString(r.ReadBytes());
                    var offset = r.ReadUInt64();
                    var data = r.ReadBytes();
                    _seenWriteInSession = true;
                    if (_openHandles.TryGetValue(hid, out var info))
                    {
                        info.Data.Position = (long)offset;
                        info.Data.Write(data);
                    }
                    await SendSftpStatusAsync(conn, chan, id, 0, "OK", ct);
                    break;
                }
                case 9: // SETSTAT
                {
                    var id = r.ReadUInt32();
                    _ = r.ReadString(); // path
                    var attrFlags = r.ReadUInt32();
                    if ((attrFlags & 0x01) != 0) _ = r.ReadUInt64(); // size
                    if ((attrFlags & 0x02) != 0) { _ = r.ReadUInt32(); _ = r.ReadUInt32(); } // uid/gid
                    if ((attrFlags & 0x04) != 0)
                    {
                        LastSetStatModeObserved = r.ReadUInt32() & 0x1FFu;
                        if (!_seenWriteInSession)
                            SetStatBeforeWriteObserved = true;
                    }
                    await SendSftpStatusAsync(conn, chan, id, 0, "OK", ct);
                    break;
                }
                case 4: // CLOSE
                {
                    var id = r.ReadUInt32();
                    var hid = Encoding.UTF8.GetString(r.ReadBytes());
                    if (_openHandles.Remove(hid, out var info) && info.CreateNew)
                        SftpFiles[info.Path] = info.Data.ToArray();
                    await SendSftpStatusAsync(conn, chan, id, 0, "OK", ct);
                    break;
                }
                case 11: // OPENDIR
                {
                    var id = r.ReadUInt32();
                    _ = r.ReadString();
                    _dirPage = 0;
                    await SendSftpHandleAsync(conn, chan, id, "dir"u8.ToArray(), ct);
                    break;
                }
                case 12: // READDIR
                {
                    var id = r.ReadUInt32();
                    _ = r.ReadBytes();
                    ReadDirRequestsObserved++;
                    if (++_dirPage <= 4)
                    {
                        var items = Enumerable.Range(0, 50)
                            .Select(i => ($"item_{_dirPage}_{i}.txt", $"item_{_dirPage}_{i}.txt", false, 10L))
                            .ToArray();
                        await SendSftpNameAsync(conn, chan, id, items, ct);
                    }
                    else
                    {
                        await SendSftpStatusAsync(conn, chan, id, 1, "EOF", ct);
                    }
                    break;
                }
                case 13: // REMOVE
                {
                    var id = r.ReadUInt32();
                    var p = r.ReadString();
                    SftpFiles.Remove(p);
                    await SendSftpStatusAsync(conn, chan, id, 0, "OK", ct);
                    break;
                }
                case 18: // RENAME
                {
                    var id = r.ReadUInt32();
                    var oldP = r.ReadString();
                    var newP = r.ReadString();
                    if (!SftpFiles.TryGetValue(oldP, out var bytes))
                        await SendSftpStatusAsync(conn, chan, id, 2, "Not found", ct);
                    else if (SftpFiles.ContainsKey(newP))
                        await SendSftpStatusAsync(conn, chan, id, 11, "Already exists", ct);
                    else
                    {
                        SftpFiles.Remove(oldP);
                        SftpFiles[newP] = bytes;
                        await SendSftpStatusAsync(conn, chan, id, 0, "OK", ct);
                    }
                    break;
                }
                case 200: // EXTENDED
                {
                    var id = r.ReadUInt32();
                    var ext = r.ReadString();
                    if (ext == "posix-rename@openssh.com")
                    {
                        PosixRenameObserved = true;
                        var oldP = r.ReadString();
                        var newP = r.ReadString();
                        PosixRenamesObserved.Add((oldP, newP));
                        if (!SftpFiles.TryGetValue(oldP, out var bytes))
                            await SendSftpStatusAsync(conn, chan, id, 2, "Not found", ct);
                        else
                        {
                            SftpFiles.Remove(oldP);
                            SftpFiles[newP] = bytes;
                            await SendSftpStatusAsync(conn, chan, id, 0, "OK", ct);
                        }
                    }
                    else
                    {
                        await SendSftpStatusAsync(conn, chan, id, 8, "Unsupported", ct);
                    }
                    break;
                }
                default:
                {
                    var id = frame.Length >= 5 ? BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(1, 4)) : 0;
                    await SendSftpStatusAsync(conn, chan, id, 0, "OK", ct);
                    break;
                }
            }
        }
    }

    private async Task<byte[]> PerformNistP256KexAsync(
        Transport conn, byte[] clientKexInit, byte[] serverKexInit, byte[]? sessionId, bool useAltKey, CancellationToken ct)
    {
        var ecdhInit = await conn.ReadPacketAsync(ct);
        if (ecdhInit[0] != 30) throw new InvalidOperationException();
        var r = new Reader(ecdhInit, 1);
        var clientQ = r.ReadBytes();

        using var serverEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var serverPubParams = serverEcdh.ExportParameters(false);
        var serverQ = new byte[1 + 32 + 32];
        serverQ[0] = 0x04;
        serverPubParams.Q.X!.CopyTo(serverQ, 1);
        serverPubParams.Q.Y!.CopyTo(serverQ, 33);

        var clientParams = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = clientQ[1..33], Y = clientQ[33..65] }
        };
        using var clientPub = ECDiffieHellman.Create(clientParams);
        var rawSecret = serverEcdh.DeriveRawSecretAgreement(clientPub.PublicKey);
        var sharedK = EncodeMpInt(rawSecret);

        var signingKey = useAltKey ? _altHostKey : _hostKey;
        var hostKeyBlob = useAltKey ? AltHostKeyBlob : HostKeyBlob;

        using var hMs = new MemoryStream();
        WriteSshString(hMs, conn.ClientVersion);
        WriteSshString(hMs, conn.ServerVersion);
        WriteSshBytes(hMs, clientKexInit);
        WriteSshBytes(hMs, serverKexInit);
        WriteSshBytes(hMs, hostKeyBlob);
        WriteSshBytes(hMs, clientQ);
        WriteSshBytes(hMs, serverQ);
        hMs.Write(sharedK);
        var h = SHA256.HashData(hMs.ToArray());
        sessionId ??= h;

        var ieeeSig = signingKey.SignData(h, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        using var sigInner = new MemoryStream();
        sigInner.Write(EncodeMpInt(ieeeSig[..32]));
        sigInner.Write(EncodeMpInt(ieeeSig[32..]));
        using var sigBlob = new MemoryStream();
        WriteSshString(sigBlob, "ecdsa-sha2-nistp256");
        WriteSshBytes(sigBlob, sigInner.ToArray());

        using var reply = new MemoryStream();
        reply.WriteByte(31);
        WriteSshBytes(reply, hostKeyBlob);
        WriteSshBytes(reply, serverQ);
        WriteSshBytes(reply, sigBlob.ToArray());
        await conn.WritePacketAsync(reply.ToArray(), ct);

        await conn.WritePacketAsync([21], ct);
        var clientNk = await conn.ReadPacketAsync(ct);
        if (clientNk[0] != 21) throw new InvalidOperationException();
        conn.ActivateKeys(sharedK, h, sessionId);
        return sessionId;
    }

    private static byte[] EncodeMpInt(byte[] unsignedBigEndian)
    {
        var start = 0;
        while (start < unsignedBigEndian.Length && unsignedBigEndian[start] == 0) start++;
        if (start == unsignedBigEndian.Length) return [0, 0, 0, 0];
        var pad = (unsignedBigEndian[start] & 0x80) != 0;
        var len = unsignedBigEndian.Length - start + (pad ? 1 : 0);
        var res = new byte[4 + len];
        BinaryPrimitives.WriteUInt32BigEndian(res.AsSpan(0, 4), (uint)len);
        unsignedBigEndian.AsSpan(start).CopyTo(res.AsSpan(4 + (pad ? 1 : 0)));
        return res;
    }

    private static byte[] BuildKexInit()
    {
        using var ms = new MemoryStream();
        ms.WriteByte(20);
        var cookie = new byte[16];
        RandomNumberGenerator.Fill(cookie);
        ms.Write(cookie);
        WriteSshString(ms, "ecdh-sha2-nistp256");
        WriteSshString(ms, "ecdsa-sha2-nistp256");
        WriteSshString(ms, "aes128-ctr");
        WriteSshString(ms, "aes128-ctr");
        WriteSshString(ms, "hmac-sha2-256");
        WriteSshString(ms, "hmac-sha2-256");
        WriteSshString(ms, "none");
        WriteSshString(ms, "none");
        WriteSshString(ms, "");
        WriteSshString(ms, "");
        ms.WriteByte(0);
        WriteUInt32(ms, 0);
        return ms.ToArray();
    }

    private static async Task SendChannelDataInChunksAsync(Transport conn, uint chan, uint extType, byte[] data, CancellationToken ct)
    {
        for (var off = 0; off < data.Length; off += 16_384)
        {
            var count = Math.Min(16_384, data.Length - off);
            using var ms = new MemoryStream();
            ms.WriteByte(extType == 0 ? (byte)94 : (byte)95);
            WriteUInt32(ms, chan);
            if (extType != 0) WriteUInt32(ms, extType);
            WriteUInt32(ms, (uint)count);
            ms.Write(data, off, count);
            await conn.WritePacketAsync(ms.ToArray(), ct);
        }
    }

    private static Task SendAuthFailureAsync(Transport conn, string methods, bool partialSuccess, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(51);
        WriteSshString(ms, methods);
        ms.WriteByte(partialSuccess ? (byte)1 : (byte)0);
        return conn.WritePacketAsync(ms.ToArray(), ct);
    }

    private static Task SendExitStatusAsync(Transport conn, uint chan, int code, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(98);
        WriteUInt32(ms, chan);
        WriteSshString(ms, "exit-status");
        ms.WriteByte(0);
        WriteUInt32(ms, (uint)code);
        return conn.WritePacketAsync(ms.ToArray(), ct);
    }

    private static byte[] BuildChannelPacket(byte msgType, uint chan)
    {
        var b = new byte[5];
        b[0] = msgType;
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(1, 4), chan);
        return b;
    }

    private static Task SendSftpFrameAsync(Transport conn, uint chan, byte[] payload, CancellationToken ct)
    {
        var framed = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(framed.AsSpan(0, 4), (uint)payload.Length);
        payload.CopyTo(framed.AsSpan(4));
        return SendChannelDataInChunksAsync(conn, chan, 0, framed, ct);
    }

    private static Task SendSftpHandleAsync(Transport conn, uint chan, uint id, byte[] h, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(102);
        WriteUInt32(ms, id);
        WriteSshBytes(ms, h);
        return SendSftpFrameAsync(conn, chan, ms.ToArray(), ct);
    }

    private static Task SendSftpStatusAsync(Transport conn, uint chan, uint id, uint code, string msg, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(101);
        WriteUInt32(ms, id);
        WriteUInt32(ms, code);
        WriteSshString(ms, msg);
        WriteSshString(ms, "en");
        return SendSftpFrameAsync(conn, chan, ms.ToArray(), ct);
    }

    private static Task SendSftpAttrsAsync(Transport conn, uint chan, uint id, bool isDir, bool isLink, long size, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(105);
        WriteUInt32(ms, id);
        WriteAttrs(ms, isDir, isLink, size);
        return SendSftpFrameAsync(conn, chan, ms.ToArray(), ct);
    }

    private static Task SendSftpNameAsync(Transport conn, uint chan, uint id, (string Name, string LongName, bool isDir, long size)[] items, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(104);
        WriteUInt32(ms, id);
        WriteUInt32(ms, (uint)items.Length);
        foreach (var it in items)
        {
            WriteSshString(ms, it.Name);
            WriteSshString(ms, it.LongName);
            WriteAttrs(ms, it.isDir, false, it.size);
        }
        return SendSftpFrameAsync(conn, chan, ms.ToArray(), ct);
    }

    private static void WriteAttrs(Stream ms, bool isDir, bool isLink, long size)
    {
        WriteUInt32(ms, 0x01 | 0x04);
        var sz = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(sz, (ulong)size);
        ms.Write(sz);
        var perms = isLink ? 0xA000u | 0x1FFu : isDir ? 0x4000u | 0x1EDu : 0x8000u | 0x1A4u;
        WriteUInt32(ms, perms);
    }

    private static async Task<string> ReadVersionLineAsync(Stream s, CancellationToken ct)
    {
        var bytes = new List<byte>();
        var b = new byte[1];
        while (true)
        {
            var n = await s.ReadAsync(b, ct);
            if (n == 0) throw new EndOfStreamException();
            if (b[0] == '\n') break;
            if (b[0] != '\r') bytes.Add(b[0]);
        }
        return Encoding.ASCII.GetString(bytes.ToArray());
    }

    private static void WriteUInt32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b);
    }
    private static void WriteSshString(Stream s, string v) => WriteSshBytes(s, Encoding.UTF8.GetBytes(v));
    private static void WriteSshBytes(Stream s, byte[] v) { WriteUInt32(s, (uint)v.Length); s.Write(v); }

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock)
        {
            _disposeTask ??= DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        foreach (var sock in _activeSockets.Keys)
        {
            try { sock.Close(); } catch { }
            try { sock.Dispose(); } catch { }
        }
        try { await _acceptTask; } catch { }
        try { await Task.WhenAll(_clients); } catch { }
        _hostKey.Dispose();
        _altHostKey.Dispose();
        _cts.Dispose();
    }

    private sealed class Transport(Stream stream, string clientVersion, string serverVersion)
    {
        public string ClientVersion { get; } = clientVersion;
        public string ServerVersion { get; } = serverVersion;
        private uint _outSeq;
        private bool _enc;
        private CtrCipher? _inCipher;
        private CtrCipher? _outCipher;
        private byte[]? _outMacKey;

        public void ActivateKeys(byte[] sharedK, byte[] h, byte[] sessionId)
        {
            byte[] Derive(char id, int len)
            {
                using var ms = new MemoryStream();
                ms.Write(sharedK);
                ms.Write(h);
                ms.WriteByte((byte)id);
                ms.Write(sessionId);
                var k1 = SHA256.HashData(ms.ToArray());
                if (len <= k1.Length) return k1[..len];
                using var ext = new MemoryStream();
                ext.Write(k1);
                while (ext.Length < len)
                {
                    using var m2 = new MemoryStream();
                    m2.Write(sharedK);
                    m2.Write(h);
                    m2.Write(ext.ToArray());
                    ext.Write(SHA256.HashData(m2.ToArray()));
                }
                return ext.ToArray()[..len];
            }

            _inCipher = new CtrCipher(Derive('C', 16), Derive('A', 16));
            _outCipher = new CtrCipher(Derive('D', 16), Derive('B', 16));
            _outMacKey = Derive('F', 32);
            _enc = true;
        }

        public async Task<byte[]> ReadPacketAsync(CancellationToken ct)
        {
            var first = new byte[16];
            if (!_enc)
            {
                await ReadExactAsync(stream, first.AsMemory(0, 4), ct);
                var pktLen = BinaryPrimitives.ReadUInt32BigEndian(first.AsSpan(0, 4));
                var rest = new byte[pktLen];
                await ReadExactAsync(stream, rest, ct);
                return rest.AsSpan(1, (int)pktLen - 1 - rest[0]).ToArray();
            }

            await ReadExactAsync(stream, first, ct);
            _inCipher!.Transform(first);
            var len = BinaryPrimitives.ReadUInt32BigEndian(first.AsSpan(0, 4));
            var body = new byte[4 + len - 16];
            await ReadExactAsync(stream, body, ct);
            _inCipher.Transform(body);
            await ReadExactAsync(stream, new byte[32], ct);

            var full = new byte[4 + len];
            first.CopyTo(full, 0);
            body.CopyTo(full, 16);
            return full.AsSpan(5, (int)len - 1 - full[4]).ToArray();
        }

        public async Task WritePacketAsync(byte[] payload, CancellationToken ct)
        {
            var blockSize = _enc ? 16 : 8;
            var unpadded = 1 + payload.Length;
            var padLen = blockSize - ((4 + unpadded) % blockSize);
            if (padLen < 4) padLen += blockSize;
            var pktLen = 1 + payload.Length + padLen;
            var pkt = new byte[4 + pktLen];
            BinaryPrimitives.WriteUInt32BigEndian(pkt.AsSpan(0, 4), (uint)pktLen);
            pkt[4] = (byte)padLen;
            payload.CopyTo(pkt.AsSpan(5));
            RandomNumberGenerator.Fill(pkt.AsSpan(5 + payload.Length, padLen));

            if (!_enc)
            {
                _outSeq++;
                await stream.WriteAsync(pkt, ct);
            }
            else
            {
                var seqBytes = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(seqBytes, _outSeq++);
                using var hmac = new HMACSHA256(_outMacKey!);
                hmac.TransformBlock(seqBytes, 0, 4, null, 0);
                hmac.TransformFinalBlock(pkt, 0, pkt.Length);
                var mac = hmac.Hash!;
                _outCipher!.Transform(pkt);
                var outBuf = new byte[pkt.Length + mac.Length];
                pkt.CopyTo(outBuf, 0);
                mac.CopyTo(outBuf, pkt.Length);
                await stream.WriteAsync(outBuf, ct);
            }
        }

        private static async Task ReadExactAsync(Stream s, Memory<byte> dst, CancellationToken ct)
        {
            var off = 0;
            while (off < dst.Length)
            {
                var n = await s.ReadAsync(dst[off..], ct);
                if (n == 0) throw new EndOfStreamException();
                off += n;
            }
        }

        private sealed class CtrCipher
        {
            private readonly Aes _aes;
            private readonly byte[] _counter;
            private readonly byte[] _ks = new byte[16];
            private int _ksPos = 16;
            private readonly ICryptoTransform _enc;

            public CtrCipher(byte[] key, byte[] iv)
            {
                _aes = Aes.Create();
                _aes.Mode = CipherMode.ECB;
                _aes.Padding = PaddingMode.None;
                _aes.Key = key;
                _enc = _aes.CreateEncryptor();
                _counter = (byte[])iv.Clone();
            }

            public void Transform(byte[] data)
            {
                for (var i = 0; i < data.Length; i++)
                {
                    if (_ksPos == 16)
                    {
                        _enc.TransformBlock(_counter, 0, 16, _ks, 0);
                        for (var c = 15; c >= 0; c--)
                            if (++_counter[c] != 0) break;
                        _ksPos = 0;
                    }
                    data[i] ^= _ks[_ksPos++];
                }
            }
        }
    }

    private sealed class Reader(byte[] buf, int off)
    {
        private int _off = off;
        public bool ReadBool() => buf[_off++] != 0;
        public uint ReadUInt32() { var v = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(_off, 4)); _off += 4; return v; }
        public ulong ReadUInt64() { var v = BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(_off, 8)); _off += 8; return v; }
        public byte[] ReadBytes() { var l = (int)ReadUInt32(); var b = buf.AsSpan(_off, l).ToArray(); _off += l; return b; }
        public string ReadString() => Encoding.UTF8.GetString(ReadBytes());
    }
}
