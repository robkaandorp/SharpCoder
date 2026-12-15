using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SharpCoder.Cli;

internal sealed record SshSyncPushEntry(
    string RelativePosixPath,
    string Mode, // "100644" or "100755"
    string? LocalFullPath,
    byte[]? InMemoryBytes = null);

internal sealed record SshFastImportBuildResult(
    int FileCount,
    long TotalSourceBytes,
    long FastImportBytes,
    string ExpectedTreeOid);

internal sealed record SshPullPackageMetadata(
    string OpId,
    string WorkspaceId,
    string AnchorSha,
    string CurrentBaseSha,
    string SnapTreeOid,
    int EntryCount,
    int CommitsAhead);

internal sealed record SshPullManifestEntry(
    char Status, // 'A', 'M', 'D'
    string OldMode,
    string NewMode,
    string OldOid,
    string NewOid,
    string RelativePosixPath,
    string LocalFullPath,
    long BlobOffset,
    int BlobLength);

internal sealed record SshPullPackage(
    string PackageFilePath,
    string PackageSha256Hex,
    SshPullPackageMetadata Metadata,
    IReadOnlyList<SshPullManifestEntry> Entries,
    long TotalPayloadBytes);

/// <summary>
/// Pure managed wire-format builder and validator for Git-native SSH sync:
/// <list type="bullet">
/// <item>Push: streams validated <c>(path, mode, bytes)</c> entries into a <c>git fast-import</c>
/// stream while computing the exact canonical Git SHA-1 tree OID.</item>
/// <item>Pull: parses and cryptographically verifies <c>SCPULL01</c> flat binary packages
/// (<c>meta.txt</c> + NUL-delimited <c>diff-tree --raw -z</c> manifest + <c>cat-file --batch</c> blobs).</item>
/// </list>
/// </summary>
internal static class SshSyncWireFormat
{
    public const int MaxPushFiles = 10_000;
    public const long MaxPushTotalUncompressedBytes = 200L * 1024 * 1024;
    public const long MaxPushFastImportBytes = 100L * 1024 * 1024;

    public const int MaxPullEntries = 2_000;
    public const int MaxPathDepth = 64;
    public const long MaxPullPayloadBytes = 50L * 1024 * 1024;
    public const long MaxPullPackageBytes = 52L * 1024 * 1024;
    private const int MaxMetaBytes = 16 * 1024;
    private const int MaxManifestBytes = 2 * 1024 * 1024;
    private const string ZeroOid = "0000000000000000000000000000000000000000";
    private static readonly byte[] PullMagic = "SCPULL01"u8.ToArray();
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static async Task<SshFastImportBuildResult> WriteFastImportAndComputeTreeOidAsync(
        IReadOnlyList<SshSyncPushEntry> entries,
        string fastImportTempPath,
        CancellationToken ct)
    {
        if (entries.Count > MaxPushFiles)
            throw new InvalidOperationException($"Push inventory ({entries.Count:n0} files) exceeds the {MaxPushFiles:n0} file limit.");

        long totalSourceBytes = 0;
        var treeBlobs = new List<(string PosixPath, string Mode, byte[] Sha1Raw)>(entries.Count);
        var buf = new byte[65_536];

        await using (var outStream = SshLocalTransferPolicy.CreatePrivateNewFileStream(fastImportTempPath))
        {
            const string commitMsg = "sharpcoder-sync-baseline";
            var header =
                $"commit refs/heads/sharpcoder-base\n" +
                $"author SharpCoder <sharpcoder@local> 0 +0000\n" +
                $"committer SharpCoder <sharpcoder@local> 0 +0000\n" +
                $"data {Encoding.UTF8.GetByteCount(commitMsg)}\n" +
                $"{commitMsg}\n" +
                $"deleteall\n";
            var headerBytes = Encoding.UTF8.GetBytes(header);
            await outStream.WriteAsync(headerBytes, ct).ConfigureAwait(false);

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Mode is not ("100644" or "100755"))
                    throw new InvalidOperationException($"Unsupported file mode '{entry.Mode}' for '{entry.RelativePosixPath}'.");

                var formattedPath = FormatFastImportPath(entry.RelativePosixPath);
                byte[] blobSha1;
                long entryLen;

                if (entry.InMemoryBytes is { } mem)
                {
                    entryLen = mem.LongLength;
                    if (entryLen > SshLocalTransferPolicy.MaxTransferBytes)
                        throw new InvalidOperationException($"File '{entry.RelativePosixPath}' exceeds {SshLocalTransferPolicy.MaxTransferBytes:n0} byte limit.");
                    totalSourceBytes += entryLen;
                    if (totalSourceBytes > MaxPushTotalUncompressedBytes)
                        throw new InvalidOperationException($"Total push size exceeds {MaxPushTotalUncompressedBytes:n0} bytes.");

                    var cmdHeader = Encoding.UTF8.GetBytes($"M {entry.Mode} inline {formattedPath}\ndata {entryLen.ToString(CultureInfo.InvariantCulture)}\n");
                    if (outStream.Position + cmdHeader.Length + entryLen + 1 > MaxPushFastImportBytes)
                        throw new InvalidOperationException($"Push stream exceeds {MaxPushFastImportBytes:n0} byte limit.");

                    await outStream.WriteAsync(cmdHeader, ct).ConfigureAwait(false);
                    await outStream.WriteAsync(mem, ct).ConfigureAwait(false);
                    await outStream.WriteAsync("\n"u8.ToArray(), ct).ConfigureAwait(false);

                    blobSha1 = ComputeGitBlobSha1Raw(mem);
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(entry.LocalFullPath))
                        throw new InvalidOperationException($"Missing local source path for '{entry.RelativePosixPath}'.");

                    if (!SessionFileBoundary.TryOpenRegularFileNoFollow(entry.LocalFullPath, out var fs, out _, out var err) || fs is null)
                        throw new IOException(err ?? $"Cannot open '{entry.RelativePosixPath}' safely.");

                    await using (fs)
                    {
                        entryLen = fs.Length;
                        if (entryLen > SshLocalTransferPolicy.MaxTransferBytes)
                            throw new InvalidOperationException($"File '{entry.RelativePosixPath}' exceeds {SshLocalTransferPolicy.MaxTransferBytes:n0} byte limit.");
                        totalSourceBytes += entryLen;
                        if (totalSourceBytes > MaxPushTotalUncompressedBytes)
                            throw new InvalidOperationException($"Total push size exceeds {MaxPushTotalUncompressedBytes:n0} bytes.");

                        var cmdHeader = Encoding.UTF8.GetBytes($"M {entry.Mode} inline {formattedPath}\ndata {entryLen.ToString(CultureInfo.InvariantCulture)}\n");
                        if (outStream.Position + cmdHeader.Length + entryLen + 1 > MaxPushFastImportBytes)
                            throw new InvalidOperationException($"Push stream exceeds {MaxPushFastImportBytes:n0} byte limit.");

                        await outStream.WriteAsync(cmdHeader, ct).ConfigureAwait(false);

                        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                        sha1.AppendData(Encoding.ASCII.GetBytes($"blob {entryLen.ToString(CultureInfo.InvariantCulture)}\0"));
                        long copied = 0;
                        while (true)
                        {
                            var n = await fs.ReadAsync(buf, ct).ConfigureAwait(false);
                            if (n == 0)
                                break;
                            copied += n;
                            if (copied > entryLen)
                                throw new IOException($"File '{entry.RelativePosixPath}' grew while reading.");
                            sha1.AppendData(buf.AsSpan(0, n));
                            await outStream.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                        }
                        if (copied != entryLen)
                            throw new IOException($"File '{entry.RelativePosixPath}' changed size while reading.");

                        await outStream.WriteAsync("\n"u8.ToArray(), ct).ConfigureAwait(false);
                        blobSha1 = sha1.GetHashAndReset();
                    }
                }

                treeBlobs.Add((entry.RelativePosixPath, entry.Mode, blobSha1));
            }

            await outStream.FlushAsync(ct).ConfigureAwait(false);
            var fiBytes = outStream.Length;
            var expectedTreeOid = ComputeGitTreeOidHex(treeBlobs);
            return new SshFastImportBuildResult(entries.Count, totalSourceBytes, fiBytes, expectedTreeOid);
        }
    }

    /// <summary>Computes the canonical Git SHA-1 tree OID from validated <c>(posixPath, mode, sha1)</c> entries.</summary>
    public static string ComputeGitTreeOidHex(IReadOnlyList<(string PosixPath, string Mode, byte[] Sha1Raw)> entries)
    {
        var root = new TreeDirNode();
        foreach (var (path, mode, sha1) in entries)
        {
            var segments = path.Split('/');
            var cur = root;
            for (var i = 0; i < segments.Length - 1; i++)
            {
                if (!cur.Dirs.TryGetValue(segments[i], out var sub))
                {
                    sub = new TreeDirNode();
                    cur.Dirs[segments[i]] = sub;
                }
                cur = sub;
            }
            cur.Files[segments[^1]] = (mode, sha1);
        }

        return Convert.ToHexStringLower(HashTreeNode(root));
    }

    public static async Task<(SshPullPackage? Package, string? Error)> ParseAndValidatePullPackageAsync(
        string packagePath,
        string expectedPkgSha256Hex,
        string workDirectory,
        SshSensitivePathsContext? sensitiveContext,
        CancellationToken ct)
    {
        if (!SessionFileBoundary.TryOpenRegularFileNoFollow(packagePath, out var hashFs, out _, out var openErr) || hashFs is null)
            return (null, openErr ?? "Unable to open downloaded sync package.");

        await using (hashFs)
        {
            if (hashFs.Length > MaxPullPackageBytes)
                return (null, $"Sync package size ({hashFs.Length:n0} bytes) exceeds {MaxPullPackageBytes:n0} byte cap.");

            // 1. Verify exact SHA-256 against authenticated remote exec response BEFORE parsing any lengths.
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buf = new byte[65_536];
            while (true)
            {
                var n = await hashFs.ReadAsync(buf, ct).ConfigureAwait(false);
                if (n == 0)
                    break;
                sha256.AppendData(buf.AsSpan(0, n));
            }
            var actualSha = Convert.ToHexStringLower(sha256.GetHashAndReset());
            if (!string.Equals(actualSha, expectedPkgSha256Hex, StringComparison.OrdinalIgnoreCase))
                return (null, "Downloaded sync package SHA-256 digest does not match the remote exec response.");
        }

        if (!SessionFileBoundary.TryOpenRegularFileNoFollow(packagePath, out var fs, out _, out openErr) || fs is null)
            return (null, openErr ?? "Unable to reopen verified sync package.");

        await using (fs)
        {
            if (fs.Length > MaxPullPackageBytes)
                return (null, $"Sync package size ({fs.Length:n0} bytes) exceeds {MaxPullPackageBytes:n0} byte cap.");

            // 2. Verify magic + lengths.
            var header = new byte[8 + 4];
            if (!await ReadExactAsync(fs, header, ct).ConfigureAwait(false))
                return (null, "Truncated sync package header.");
            if (!header.AsSpan(0, 8).SequenceEqual(PullMagic))
                return (null, "Invalid sync package magic header.");

            var metaLen = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4));
            if (metaLen == 0 || metaLen > MaxMetaBytes)
                return (null, "Invalid sync package metadata length.");

            var metaBytes = new byte[metaLen];
            if (!await ReadExactAsync(fs, metaBytes, ct).ConfigureAwait(false))
                return (null, "Truncated sync package metadata.");

            if (!TryParseMetadata(metaBytes, out var meta, out var metaErr) || meta is null)
                return (null, metaErr ?? "Invalid sync package metadata.");

            var manLenBuf = new byte[4];
            if (!await ReadExactAsync(fs, manLenBuf, ct).ConfigureAwait(false))
                return (null, "Truncated sync package manifest length.");
            var manLen = BinaryPrimitives.ReadUInt32BigEndian(manLenBuf);
            if (manLen > MaxManifestBytes)
                return (null, "Sync package manifest exceeds maximum allowed size.");

            var manifestBytes = new byte[manLen];
            if (!await ReadExactAsync(fs, manifestBytes, ct).ConfigureAwait(false))
                return (null, "Truncated sync package manifest.");

            var blobsLenBuf = new byte[8];
            if (!await ReadExactAsync(fs, blobsLenBuf, ct).ConfigureAwait(false))
                return (null, "Truncated sync package blobs length.");
            var blobsLen = BinaryPrimitives.ReadUInt64BigEndian(blobsLenBuf);
            var blobsStartOffset = fs.Position;
            if (blobsLen > (ulong)(fs.Length - blobsStartOffset) || (long)blobsLen != fs.Length - blobsStartOffset)
                return (null, "Sync package length does not match blobs section size.");

            // 3. Parse and validate manifest.raw records.
            if (!TryParseManifest(manifestBytes, meta.EntryCount, workDirectory, sensitiveContext, out var rawEntries, out var manErr))
                return (null, manErr ?? "Invalid sync manifest.");

            // 4. Parse blobs.batch in exact manifest order, verifying SHA-1 of every blob!
            var finalized = new List<SshPullManifestEntry>(rawEntries.Count);
            long totalPayloadBytes = 0;
            foreach (var raw in rawEntries)
            {
                ct.ThrowIfCancellationRequested();
                if (raw.Status == 'D')
                {
                    finalized.Add(raw);
                    continue;
                }

                if (!TryReadLineAscii(fs, 256, out var headerLine))
                    return (null, $"Unexpected EOF reading blob header for '{raw.RelativePosixPath}'.");

                var parts = headerLine.Split(' ');
                if (parts.Length != 3 ||
                    !string.Equals(parts[0], raw.NewOid, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(parts[1], "blob", StringComparison.Ordinal) ||
                    !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var blobLen) ||
                    blobLen < 0)
                {
                    return (null, $"Blob header mismatch for '{raw.RelativePosixPath}'.");
                }

                totalPayloadBytes += blobLen;
                if (totalPayloadBytes > MaxPullPayloadBytes)
                    return (null, $"Pull payload exceeds {MaxPullPayloadBytes:n0} byte limit.");

                var blobOffset = fs.Position;
                if (blobOffset + blobLen + 1 > fs.Length)
                    return (null, $"Truncated blob payload for '{raw.RelativePosixPath}'.");

                using (var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
                {
                    sha1.AppendData(Encoding.ASCII.GetBytes($"blob {blobLen.ToString(CultureInfo.InvariantCulture)}\0"));
                    var buf = new byte[Math.Min(65_536, Math.Max(1, blobLen))];
                    var remaining = blobLen;
                    while (remaining > 0)
                    {
                        var take = Math.Min(buf.Length, remaining);
                        if (!await ReadExactAsync(fs, buf.AsMemory(0, take), ct).ConfigureAwait(false))
                            return (null, $"Truncated blob bytes for '{raw.RelativePosixPath}'.");
                        sha1.AppendData(buf.AsSpan(0, take));
                        remaining -= take;
                    }
                    var actualOid = Convert.ToHexStringLower(sha1.GetHashAndReset());
                    if (!string.Equals(actualOid, raw.NewOid, StringComparison.OrdinalIgnoreCase))
                        return (null, $"Blob SHA-1 verification failed for '{raw.RelativePosixPath}'.");
                }

                var nl = fs.ReadByte();
                if (nl != '\n')
                    return (null, $"Missing trailing newline after blob '{raw.RelativePosixPath}'.");

                finalized.Add(raw with { BlobOffset = blobOffset, BlobLength = blobLen });
            }

            if (fs.Position != fs.Length)
                return (null, "Trailing unparsed bytes found at end of sync package.");

            return (new SshPullPackage(packagePath, expectedPkgSha256Hex, meta, finalized, totalPayloadBytes), null);
        }
    }

    private static bool TryParseMetadata(byte[] bytes, out SshPullPackageMetadata? meta, out string? error)
    {
        meta = null;
        error = null;
        string text;
        try { text = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { error = "Sync package metadata is not valid UTF-8."; return false; }

        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rawLine in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd('\r');
            var eq = line.IndexOf('=');
            if (eq <= 0) { error = "Malformed metadata line."; return false; }
            if (!dict.TryAdd(line[..eq], line[(eq + 1)..]))
            {
                error = $"Duplicate metadata field '{line[..eq]}'.";
                return false;
            }
        }

        if (!dict.TryGetValue("schema", out var schema) || schema != "1")
        {
            error = "Unsupported sync package schema.";
            return false;
        }
        if (!dict.TryGetValue("object_format", out var objFmt) || objFmt != "sha1")
        {
            error = "Unsupported Git object format in sync package.";
            return false;
        }
        if (!dict.TryGetValue("op_id", out var opId) || string.IsNullOrWhiteSpace(opId) ||
            !dict.TryGetValue("workspace_id", out var wsId) || string.IsNullOrWhiteSpace(wsId) ||
            !dict.TryGetValue("anchor_sha", out var anchorSha) || !IsSha1Hex(anchorSha) ||
            !dict.TryGetValue("current_base_sha", out var baseSha) || !IsSha1Hex(baseSha) ||
            !dict.TryGetValue("snap_tree", out var snapTree) || !IsSha1Hex(snapTree) ||
            !dict.TryGetValue("entry_count", out var countStr) ||
            !int.TryParse(countStr, NumberStyles.None, CultureInfo.InvariantCulture, out var entryCount) ||
            entryCount < 0 || entryCount > MaxPullEntries)
        {
            error = "Missing or invalid fields in sync package metadata.";
            return false;
        }

        var commitsAhead = 0;
        if (dict.TryGetValue("commits_ahead", out var aheadStr))
            _ = int.TryParse(aheadStr, NumberStyles.None, CultureInfo.InvariantCulture, out commitsAhead);

        meta = new SshPullPackageMetadata(opId, wsId, anchorSha, baseSha, snapTree, entryCount, commitsAhead);
        return true;
    }

    private static bool TryParseManifest(
        byte[] bytes,
        int expectedCount,
        string workDirectory,
        SshSensitivePathsContext? sensitiveContext,
        out List<SshPullManifestEntry> entries,
        out string? error)
    {
        entries = [];
        error = null;

        var rootTrie = new PathTrieNode();

        var pos = 0;
        while (pos < bytes.Length)
        {
            var nul1 = Array.IndexOf(bytes, (byte)0, pos);
            if (nul1 < 0)
            {
                error = "Unterminated manifest header record.";
                return false;
            }
            var header = Encoding.ASCII.GetString(bytes, pos, nul1 - pos);
            pos = nul1 + 1;

            var nul2 = Array.IndexOf(bytes, (byte)0, pos);
            if (nul2 < 0)
            {
                error = "Unterminated manifest path record.";
                return false;
            }
            string rawPath;
            try { rawPath = StrictUtf8.GetString(bytes, pos, nul2 - pos); }
            catch (DecoderFallbackException) { error = "Manifest path is not valid UTF-8."; return false; }
            pos = nul2 + 1;

            if (!header.StartsWith(':'))
            {
                error = "Malformed diff-tree manifest record.";
                return false;
            }
            var parts = header[1..].Split(' ');
            if (parts.Length != 5)
            {
                error = "Unexpected diff-tree field count.";
                return false;
            }

            var oldMode = parts[0];
            var newMode = parts[1];
            var oldOid = parts[2];
            var newOid = parts[3];
            var statusStr = parts[4];
            if (statusStr.Length != 1)
            {
                error = $"Unsupported diff status '{TerminalSanitizer.SanitizeSingleLine(statusStr, 16)}' (renames/copies must be disabled).";
                return false;
            }

            var status = statusStr[0];
            if (!IsSha1Hex(oldOid) || !IsSha1Hex(newOid))
            {
                error = "Invalid SHA-1 OID in manifest.";
                return false;
            }

            var validTuple = status switch
            {
                'A' => oldMode == "000000" && oldOid == ZeroOid && newMode is "100644" or "100755" && newOid != ZeroOid,
                'D' => newMode == "000000" && newOid == ZeroOid && oldMode is "100644" or "100755" && oldOid != ZeroOid,
                'M' => oldMode is "100644" or "100755" && newMode is "100644" or "100755" && oldOid != ZeroOid && newOid != ZeroOid,
                _ => false,
            };
            if (!validTuple)
            {
                error = $"Disallowed file mode or status tuple ({status} {oldMode}->{newMode}) for '{TerminalSanitizer.SanitizeSingleLine(rawPath, 80)}'.";
                return false;
            }

            if (!SshLocalTransferPolicy.TryValidateCanonicalRelativePosixPath(
                    workDirectory, rawPath, sensitiveContext, out var localFull, out var normalizedPosix, out var pathErr))
            {
                error = pathErr ?? $"Rejected path '{TerminalSanitizer.SanitizeSingleLine(rawPath, 80)}'.";
                return false;
            }

            var segs = normalizedPosix.Split('/');
            if (segs.Length > MaxPathDepth)
            {
                error = $"Path depth ({segs.Length}) exceeds maximum allowed depth ({MaxPathDepth}).";
                return false;
            }

            if (!rootTrie.TryInsertFile(segs, out var trieErr))
            {
                error = trieErr ?? $"Path collision in manifest at '{TerminalSanitizer.SanitizeSingleLine(normalizedPosix, 80)}'.";
                return false;
            }

            entries.Add(new SshPullManifestEntry(status, oldMode, newMode, oldOid, newOid, normalizedPosix, localFull, 0, 0));
            if (entries.Count > MaxPullEntries)
            {
                error = $"Pull manifest exceeds {MaxPullEntries:n0} file limit.";
                return false;
            }
        }

        if (entries.Count != expectedCount)
        {
            error = $"Manifest entry count ({entries.Count}) does not match metadata ({expectedCount}).";
            return false;
        }

        return true;
    }

    private sealed class PathTrieNode
    {
        private Dictionary<string, (string ExactSegment, bool IsFile, PathTrieNode? SubDir)>? _children;

        public bool TryInsertFile(string[] segments, out string? error)
        {
            error = null;
            var cur = this;
            for (var i = 0; i < segments.Length; i++)
            {
                var exact = segments[i];
                var folded = exact.Normalize(NormalizationForm.FormC);
                var isLeaf = i == segments.Length - 1;
                cur._children ??= new Dictionary<string, (string, bool, PathTrieNode?)>(StringComparer.OrdinalIgnoreCase);

                if (cur._children.TryGetValue(folded, out var existing))
                {
                    if (!string.Equals(existing.ExactSegment, exact, StringComparison.Ordinal))
                    {
                        error = $"Case or Unicode-normalized path component collision ('{existing.ExactSegment}' vs '{exact}').";
                        return false;
                    }
                    if (existing.IsFile || isLeaf)
                    {
                        error = existing.IsFile && isLeaf
                            ? $"Duplicate path in manifest ('{exact}')."
                            : $"File/directory path collision at segment '{exact}'.";
                        return false;
                    }
                    cur = existing.SubDir!;
                }
                else
                {
                    var sub = isLeaf ? null : new PathTrieNode();
                    cur._children[folded] = (exact, isLeaf, sub);
                    if (!isLeaf)
                        cur = sub!;
                }
            }
            return true;
        }
    }

    private static string FormatFastImportPath(string path)
    {
        var needsQuote = path.StartsWith('"') || path.IndexOfAny(['"', '\\', '\n', '\r', '\t']) >= 0;
        if (!needsQuote)
            return path;

        var sb = new StringBuilder(path.Length + 4);
        sb.Append('"');
        foreach (var c in path)
        {
            sb.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ => c.ToString(),
            });
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static byte[] ComputeGitBlobSha1Raw(byte[] bytes)
    {
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha1.AppendData(Encoding.ASCII.GetBytes($"blob {bytes.LongLength.ToString(CultureInfo.InvariantCulture)}\0"));
        sha1.AppendData(bytes);
        return sha1.GetHashAndReset();
    }

    private sealed class TreeDirNode
    {
        public Dictionary<string, TreeDirNode> Dirs { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, (string Mode, byte[] Sha1)> Files { get; } = new(StringComparer.Ordinal);
    }

    private static byte[] HashTreeNode(TreeDirNode node)
    {
        var rawEntries = new List<(byte[] SortKey, byte[] ModeAscii, byte[] NameUtf8, byte[] Sha1)>(
            node.Dirs.Count + node.Files.Count);

        foreach (var (dirName, sub) in node.Dirs)
        {
            var subSha = HashTreeNode(sub);
            var nameUtf8 = Encoding.UTF8.GetBytes(dirName);
            var sortKey = new byte[nameUtf8.Length + 1];
            nameUtf8.CopyTo(sortKey, 0);
            sortKey[^1] = (byte)'/';
            rawEntries.Add((sortKey, "40000"u8.ToArray(), nameUtf8, subSha));
        }

        foreach (var (fileName, (mode, sha)) in node.Files)
        {
            var nameUtf8 = Encoding.UTF8.GetBytes(fileName);
            rawEntries.Add((nameUtf8, Encoding.ASCII.GetBytes(mode), nameUtf8, sha));
        }

        rawEntries.Sort((a, b) => a.SortKey.AsSpan().SequenceCompareTo(b.SortKey.AsSpan()));

        using var body = new MemoryStream();
        foreach (var (_, modeAscii, nameUtf8, sha) in rawEntries)
        {
            body.Write(modeAscii);
            body.WriteByte((byte)' ');
            body.Write(nameUtf8);
            body.WriteByte(0);
            body.Write(sha);
        }

        var bodyBytes = body.ToArray();
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha1.AppendData(Encoding.ASCII.GetBytes($"tree {bodyBytes.Length.ToString(CultureInfo.InvariantCulture)}\0"));
        sha1.AppendData(bodyBytes);
        return sha1.GetHashAndReset();
    }

    private static async Task<bool> ReadExactAsync(Stream s, Memory<byte> dest, CancellationToken ct)
    {
        var offset = 0;
        while (offset < dest.Length)
        {
            var n = await s.ReadAsync(dest[offset..], ct).ConfigureAwait(false);
            if (n == 0)
                return false;
            offset += n;
        }
        return true;
    }

    private static bool TryReadLineAscii(Stream s, int maxLen, out string line)
    {
        var buf = new List<byte>(64);
        while (buf.Count <= maxLen)
        {
            var b = s.ReadByte();
            if (b < 0)
            {
                line = string.Empty;
                return false;
            }
            if (b == '\n')
            {
                line = Encoding.ASCII.GetString(buf.ToArray());
                return true;
            }
            buf.Add((byte)b);
        }
        line = string.Empty;
        return false;
    }

    private static bool IsSha1Hex(string value)
    {
        if (value.Length != 40)
            return false;
        foreach (var c in value)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }
}
