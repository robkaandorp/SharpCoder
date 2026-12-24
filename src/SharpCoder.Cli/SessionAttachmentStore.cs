using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SharpCoder.Cli;

/// <summary>Result of persisting one attachment blob into <c>&lt;session&gt;/artifacts/attachments/</c>.</summary>
internal sealed record StoredAttachmentResult(
    string RelativePath,
    string FileName,
    bool Deduplicated,
    long Bytes);

/// <summary>Metadata-only row for an offloaded attachment under <c>artifacts/attachments/</c>.</summary>
internal sealed record SessionAttachmentEntry(
    string RelativePath,
    string FileName,
    long Bytes,
    DateTimeOffset UpdatedAtUtc,
    string MediaType);

/// <summary>Outcome category for a confined session attachment selector load.</summary>
internal enum SessionAttachmentLoadStatus
{
    Loaded,
    NotFound,
    UnsafeOrInvalid,
    IoError,
}

/// <summary>Typed result of loading one session attachment selector without relying on exception message matching.</summary>
internal sealed record SessionAttachmentLoadResult(
    SessionAttachmentLoadStatus Status,
    ImageAttachment? Attachment,
    string? Error);

/// <summary>
/// Manages binary image/PDF attachments offloaded under one managed session's
/// <c>artifacts/attachments/</c> directory through <see cref="SessionFileBoundary.OwnedDirectoryHandle"/>.
/// Keeps <see cref="SessionArtifactPaths"/> strictly limited to <c>.md</c>/<c>.txt</c>/<c>.json</c>
/// so text artifact tools cannot UTF-8 read or corrupt binary files. All directory walks, metadata
/// reads, SHA-256 dedup reads, no-replace binary writes, and sub-agent selector loads use pinned
/// no-follow directory and regular-file handles.
/// </summary>
internal static class SessionAttachmentStore
{
    public const string ArtifactsSegment = "artifacts";
    public const string SubdirectoryName = "attachments";
    public const string DisplayPrefix = "artifacts/attachments";
    public const int MaxListEntries = 200;
    public const int MaxScanEntries = 10_000;
    public const int MaxStemLength = 48;
    public const long MaxAttachmentBytes = ImageAttachmentValidation.MaxTotalBytes;

    // Serializes sequence allocation and SHA-256 deduplication per session identity so concurrent
    // compaction/downgrade offloads cannot create duplicate blobs or colliding NNNN prefixes.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SessionGates =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Ensures <c>&lt;session&gt;/artifacts/attachments/</c> exists via the pinned no-follow boundary
    /// without creating directories or modifying permissions on any symlink/reparse-point target.
    /// </summary>
    public static string EnsureDirectory(ManagedSession session, string homePath)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(session.Directory))
            throw new InvalidOperationException("The session has no managed directory.");

        if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpenNested(
                session.Directory,
                [ArtifactsSegment, SubdirectoryName],
                out var dir,
                createMissing: true,
                trustedHomePath: homePath))
        {
            throw new ArgumentException("The session attachments directory escapes the session folder or contains a symlink or reparse point.");
        }

        using (dir!)
        {
            return dir.FullPath;
        }
    }

    /// <summary>
    /// Persists <paramref name="data"/> into <c>&lt;session&gt;/artifacts/attachments/</c> using a
    /// pinned no-follow directory handle, store-owned SHA-256 deduplication (matching canonical
    /// extension only — never text artifacts or temp files), and atomic user-only no-replace writes.
    /// </summary>
    public static async Task<StoredAttachmentResult> SaveAsync(
        ManagedSession session,
        string homePath,
        byte[] data,
        string? mediaType,
        string? displayName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(data);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(session.Directory))
            throw new InvalidOperationException("The session has no managed directory.");
        if (data.Length == 0)
            throw new ArgumentException("Attachment data must not be empty.", nameof(data));
        if (data.Length > MaxAttachmentBytes)
            throw new ArgumentException(
                $"Attachment exceeds the maximum size of {MaxAttachmentBytes:n0} bytes.", nameof(data));

        var gate = SessionGates.GetOrAdd(session.Session.SessionId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpenNested(
                    session.Directory,
                    [ArtifactsSegment, SubdirectoryName],
                    out var dir,
                    createMissing: true,
                    trustedHomePath: homePath))
            {
                throw new ArgumentException(
                    "The session attachments directory escapes the session folder or contains a symlink or reparse point.");
            }

            using (dir!)
            {
                var extension = ResolveExtension(mediaType, displayName);
                var targetHash = SHA256.HashData(data);
                var highestSeq = 0;
                var scanned = 0;

                foreach (var entryPath in Directory.EnumerateFileSystemEntries(dir.FullPath))
                {
                    ct.ThrowIfCancellationRequested();
                    if (++scanned > MaxScanEntries)
                        break;

                    var fileName = Path.GetFileName(entryPath);
                    if (TryParseSequencePrefix(fileName, out var seq) && seq > highestSeq)
                        highestSeq = seq;

                    // Deduplicate strictly against verified store-owned blobs whose extension
                    // matches the target media type (never .txt/.md/.json or *.tmp files).
                    if (!IsStoreOwnedAttachmentFileName(fileName, extension))
                        continue;

                    if (!dir.TryOpenRegularFileForRead(fileName, out var stream, out _))
                        continue;

                    await using (stream!)
                    {
                        if (stream.Length != data.Length)
                            continue;

                        if (await StreamMatchesSha256BoundedAsync(stream, targetHash, data.Length, ct).ConfigureAwait(false))
                        {
                            return new StoredAttachmentResult(
                                $"{DisplayPrefix}/{fileName}",
                                fileName,
                                Deduplicated: true,
                                data.Length);
                        }
                    }
                }

                var stem = SanitizeStem(displayName);
                var nextSeq = highestSeq + 1;
                for (var attempts = 0; attempts < 10_000; attempts++, nextSeq++)
                {
                    ct.ThrowIfCancellationRequested();
                    var candidateName = $"{nextSeq:D4}-{stem}{extension}";
                    if (await dir.WriteBinaryNoReplaceAsync(candidateName, data, ct).ConfigureAwait(false))
                    {
                        return new StoredAttachmentResult(
                            $"{DisplayPrefix}/{candidateName}",
                            candidateName,
                            Deduplicated: false,
                            data.Length);
                    }
                }

                throw new IOException("Could not allocate a unique attachment filename.");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Lists bounded metadata for regular store-owned image/PDF files under
    /// <c>&lt;session&gt;/artifacts/attachments/</c> through the pinned no-follow boundary.
    /// Never creates the directory and never reads file contents.
    /// </summary>
    public static IReadOnlyList<SessionAttachmentEntry> List(
        ManagedSession session,
        string? homePath,
        out bool truncated,
        out string? warning)
    {
        truncated = false;
        warning = null;

        if (string.IsNullOrWhiteSpace(session.Directory) || string.IsNullOrWhiteSpace(session.ArtifactsDirectory))
            return Array.Empty<SessionAttachmentEntry>();

        var attachmentsPath = Path.Combine(Path.GetFullPath(session.ArtifactsDirectory), SubdirectoryName);
        if (!Directory.Exists(attachmentsPath) && !File.Exists(attachmentsPath))
            return Array.Empty<SessionAttachmentEntry>();

        if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpenNested(
                session.Directory,
                [ArtifactsSegment, SubdirectoryName],
                out var dir,
                createMissing: false,
                trustedHomePath: homePath))
        {
            warning = "The session attachments directory contains a symlink or reparse point and was skipped.";
            return Array.Empty<SessionAttachmentEntry>();
        }

        using (dir!)
        {
            var entries = new List<SessionAttachmentEntry>();
            try
            {
                var scanned = 0;
                foreach (var entryPath in Directory.EnumerateFileSystemEntries(dir.FullPath))
                {
                    if (++scanned > MaxScanEntries)
                    {
                        truncated = true;
                        break;
                    }

                    var fileName = Path.GetFileName(entryPath);
                    if (!IsSafeLeafFileName(fileName) ||
                        fileName.StartsWith('.') ||
                        fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (ImageAttachmentValidation.InferMediaType(fileName) is not { } mediaType)
                        continue;

                    if (!dir.TryGetRegularFileMetadata(fileName, out var length, out var updatedUtc))
                        continue;

                    if (entries.Count >= MaxListEntries)
                    {
                        truncated = true;
                        break;
                    }

                    entries.Add(new SessionAttachmentEntry(
                        $"{DisplayPrefix}/{fileName}",
                        fileName,
                        length,
                        updatedUtc,
                        mediaType));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                warning = "Some attachment metadata was unreadable and omitted.";
            }

            entries.Sort((a, b) => StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath));
            return entries;
        }
    }

    /// <summary>
    /// Resolves and loads an explicit session attachment selector (<c>artifacts/attachments/&lt;file&gt;</c>)
    /// through the pinned no-follow directory and regular-file boundary. Returns <see langword="null"/>
    /// when <paramref name="selector"/> does not target <c>artifacts/attachments/</c> so callers can
    /// fall through to workspace resolution. Throws <see cref="InvalidOperationException"/> when the
    /// selector targets <c>artifacts/attachments/</c> but is invalid, missing, symlinked, oversized,
    /// or fails signature validation (never falls back to the workspace).
    /// </summary>
    public static async Task<ImageAttachment?> TryLoadSelectorAsync(
        ManagedSession session,
        string? homePath,
        string selector,
        bool includeHeif,
        CancellationToken ct = default)
    {
        var result = await TryLoadSelectorDetailedAsync(session, homePath, selector, includeHeif, ct)
            .ConfigureAwait(false);
        return result.Status switch
        {
            SessionAttachmentLoadStatus.Loaded => result.Attachment,
            SessionAttachmentLoadStatus.NotFound when result.Error is null => null,
            _ => throw new InvalidOperationException(result.Error ?? "Failed to load offloaded attachment."),
        };
    }

    /// <summary>
    /// Confined selector load returning a typed <see cref="SessionAttachmentLoadStatus"/> so callers
    /// can distinguish verified <see cref="SessionAttachmentLoadStatus.NotFound"/> from unsafe/symlink/corrupt
    /// entries without parsing exception text.
    /// </summary>
    public static async Task<SessionAttachmentLoadResult> TryLoadSelectorDetailedAsync(
        ManagedSession session,
        string? homePath,
        string selector,
        bool includeHeif,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ct.ThrowIfCancellationRequested();

        if (!TryExtractSelectorLeaf(selector, out var leaf, out var selectorError))
        {
            if (selectorError is not null)
                return new SessionAttachmentLoadResult(SessionAttachmentLoadStatus.UnsafeOrInvalid, null, selectorError);
            return new SessionAttachmentLoadResult(SessionAttachmentLoadStatus.NotFound, null, null);
        }

        if (string.IsNullOrWhiteSpace(session.Directory))
        {
            return new SessionAttachmentLoadResult(
                SessionAttachmentLoadStatus.UnsafeOrInvalid,
                null,
                "No managed session directory is active for attachment selectors.");
        }

        var mediaType = ImageAttachmentValidation.InferMediaType(leaf, includeHeif);
        if (mediaType is null)
        {
            var supported = includeHeif
                ? ".png, .jpg, .jpeg, .gif, .webp, .heic, .heif, .pdf"
                : ".png, .jpg, .jpeg, .gif, .webp, .pdf";
            return new SessionAttachmentLoadResult(
                SessionAttachmentLoadStatus.UnsafeOrInvalid,
                null,
                $"Unsupported attachment type for '{DisplayPrefix}/{leaf}'. Supported extensions: {supported}.");
        }

        if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpenNested(
                session.Directory,
                [ArtifactsSegment, SubdirectoryName],
                out var dir,
                createMissing: false,
                trustedHomePath: homePath))
        {
            // Distinguish verified absence (neither artifacts/ nor artifacts/attachments/ exists and
            // session directory is clean) from a symlink/reparse/permission failure.
            if (IsAttachmentsDirectoryVerifiedAbsent(session, homePath))
            {
                return new SessionAttachmentLoadResult(
                    SessionAttachmentLoadStatus.NotFound,
                    null,
                    $"Offloaded attachment '{DisplayPrefix}/{leaf}' was not found.");
            }
            return new SessionAttachmentLoadResult(
                SessionAttachmentLoadStatus.UnsafeOrInvalid,
                null,
                $"Offloaded attachment '{DisplayPrefix}/{leaf}' is unavailable (unsafe or unreadable attachments directory).");
        }

        using (dir!)
        {
            if (!dir.TryOpenRegularFileForRead(leaf, out var stream, out var isMissing))
            {
                return new SessionAttachmentLoadResult(
                    isMissing ? SessionAttachmentLoadStatus.NotFound : SessionAttachmentLoadStatus.UnsafeOrInvalid,
                    null,
                    isMissing
                        ? $"Offloaded attachment '{DisplayPrefix}/{leaf}' was not found."
                        : $"Offloaded attachment '{DisplayPrefix}/{leaf}' is not a safe regular file.");
            }

            await using (stream!)
            {
                if (stream.Length <= 0)
                {
                    return new SessionAttachmentLoadResult(
                        SessionAttachmentLoadStatus.IoError,
                        null,
                        $"Offloaded attachment '{DisplayPrefix}/{leaf}' is empty.");
                }
                if (stream.Length > MaxAttachmentBytes)
                {
                    return new SessionAttachmentLoadResult(
                        SessionAttachmentLoadStatus.IoError,
                        null,
                        $"Offloaded attachment '{DisplayPrefix}/{leaf}' exceeds the {MaxAttachmentBytes:n0}-byte limit.");
                }

                var data = await ReadBoundedExactAsync(stream, MaxAttachmentBytes, ct).ConfigureAwait(false);
                if (data is null)
                {
                    return new SessionAttachmentLoadResult(
                        SessionAttachmentLoadStatus.IoError,
                        null,
                        $"Offloaded attachment '{DisplayPrefix}/{leaf}' exceeds the {MaxAttachmentBytes:n0}-byte limit.");
                }

                if (!ImageAttachmentValidation.HasValidSignature(data, mediaType))
                {
                    return new SessionAttachmentLoadResult(
                        SessionAttachmentLoadStatus.IoError,
                        null,
                        $"Offloaded attachment '{DisplayPrefix}/{leaf}' does not have a valid {mediaType} signature.");
                }

                return new SessionAttachmentLoadResult(
                    SessionAttachmentLoadStatus.Loaded,
                    new ImageAttachment
                    {
                        Data = data,
                        MediaType = mediaType,
                        Name = leaf,
                    },
                    null);
            }
        }
    }

    private static bool IsEntryVerifiedAbsent(string path)
    {
        try
        {
            if (Path.Exists(path))
                return false;
            return File.ResolveLinkTarget(path, returnFinalTarget: false) is null;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsAttachmentsDirectoryVerifiedAbsent(ManagedSession session, string? homePath)
    {
        if (string.IsNullOrWhiteSpace(session.Directory))
            return false;

        // Open the pinned session root itself first — if it fails (symlink/escape), it's NOT verified absent.
        if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpenNested(
                session.Directory, [], out var sessionDir, createMissing: false, trustedHomePath: homePath))
        {
            return false;
        }

        using (sessionDir!)
        {
            if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpenNested(
                    session.Directory, [ArtifactsSegment], out var artifactsDir, createMissing: false, trustedHomePath: homePath))
            {
                return IsEntryVerifiedAbsent(Path.Combine(sessionDir.FullPath, ArtifactsSegment));
            }

            using (artifactsDir!)
            {
                return IsEntryVerifiedAbsent(Path.Combine(artifactsDir.FullPath, SubdirectoryName));
            }
        }
    }

    /// <summary>
    /// Recognizes selectors targeting <c>artifacts/attachments/&lt;leaf&gt;</c>. Returns <see langword="true"/>
    /// with a validated single-segment <paramref name="leaf"/>; returns <see langword="false"/> with a
    /// non-null <paramref name="error"/> when the selector starts with <c>artifacts/attachments/</c>
    /// (or <c>attachments/</c> traversal) but is malformed; returns <see langword="false"/> with null
    /// <paramref name="error"/> when it is a normal workspace path.
    /// </summary>
    internal static bool TryExtractSelectorLeaf(string? selector, out string leaf, out string? error)
    {
        leaf = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(selector))
            return false;

        var normalized = selector.Trim().Replace('\\', '/');
        if (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];

        const string prefix = DisplayPrefix + "/";
        if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var remainder = normalized[prefix.Length..];
        if (remainder.Length == 0 || remainder.Contains('/') || !IsSafeLeafFileName(remainder) ||
            remainder.StartsWith('.') || remainder.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Invalid session attachment selector '{selector}': expected '{DisplayPrefix}/<filename>'.";
            return false;
        }

        leaf = remainder;
        return true;
    }

    /// <summary>True when <paramref name="fileName"/> is a single safe leaf filename with no separators or control chars.</summary>
    public static bool IsSafeLeafFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 128)
            return false;
        if (fileName is "." or "..")
            return false;
        if (fileName.IndexOfAny(['/', '\\']) >= 0 || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
        return !fileName.Any(char.IsControl);
    }

    private static bool IsStoreOwnedAttachmentFileName(string fileName, string expectedExtension)
    {
        if (!IsSafeLeafFileName(fileName) || fileName.StartsWith('.') || fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!TryParseSequencePrefix(fileName, out _))
            return false;
        return string.Equals(Path.GetExtension(fileName), expectedExtension, StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveExtension(string? mediaType, string? displayName)
    {
        var mt = ImageAttachmentValidation.NormalizeBaseMediaType(mediaType);
        var fromMedia = mt switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "image/heic" => ".heic",
            "image/heif" => ".heif",
            "application/pdf" => ".pdf",
            _ => null,
        };
        if (fromMedia is not null)
            return fromMedia;

        var leaf = ImageAttachmentValidation.SanitizeDisplayName(displayName);
        var ext = leaf is null ? null : Path.GetExtension(leaf)?.ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".heic" or ".heif" or ".pdf"
            ? ext
            : ".bin";
    }

    private static string SanitizeStem(string? displayName)
    {
        var leaf = ImageAttachmentValidation.SanitizeDisplayName(displayName);
        var rawStem = leaf is null ? string.Empty : Path.GetFileNameWithoutExtension(leaf);
        var sb = new StringBuilder(Math.Min(rawStem.Length, MaxStemLength));
        var lastWasDash = false;
        foreach (var ch in rawStem)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                lastWasDash = false;
            }
            else if (ch is '-' or '_' && sb.Length > 0 && !lastWasDash)
            {
                sb.Append(ch);
                lastWasDash = true;
            }
            else if (sb.Length > 0 && !lastWasDash)
            {
                sb.Append('-');
                lastWasDash = true;
            }

            if (sb.Length >= MaxStemLength)
                break;
        }

        var stem = sb.ToString().Trim('-', '_');
        return stem.Length == 0 ? "attachment" : stem;
    }

    private static bool TryParseSequencePrefix(string fileName, out int seq)
    {
        seq = 0;
        var dash = fileName.IndexOf('-');
        if (dash < 4 || dash > 9)
            return false;
        return int.TryParse(
            fileName.AsSpan(0, dash),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out seq) && seq > 0;
    }

    private static async Task<bool> StreamMatchesSha256BoundedAsync(
        Stream stream,
        byte[] expectedHash,
        long expectedLength,
        CancellationToken ct)
    {
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[16384];
            long total = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var remaining = expectedLength + 1 - total;
                if (remaining <= 0)
                    return false;
                var toRead = (int)Math.Min(buffer.Length, remaining);
                var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                if (read == 0)
                    break;
                total += read;
                if (total > expectedLength)
                    return false;
                hash.AppendData(buffer, 0, read);
            }

            if (total != expectedLength)
                return false;

            var actual = hash.GetHashAndReset();
            return actual.AsSpan().SequenceEqual(expectedHash);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<byte[]?> ReadBoundedExactAsync(Stream stream, long maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        long total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = maxBytes + 1 - total;
            if (remaining <= 0)
                return null;
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read == 0)
                break;
            total += read;
            if (total > maxBytes)
                return null;
            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }
}
