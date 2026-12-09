using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace SharpCoder.Cli;

/// <summary>Metadata-only row appended to <c>checkpoints.jsonl</c>.</summary>
internal sealed class CheckpointRecord
{
    /// <summary>
    /// <c>initial</c>, <c>pending</c>, <c>compacted</c>, <c>aborted</c>, <c>fork-source</c> or
    /// <c>cleared</c> (a <c>/compact clear</c>, which has no <c>pending</c> row).
    /// </summary>
    public string Kind { get; set; } = string.Empty;

    public DateTimeOffset TimestampUtc { get; set; }

    public int Number { get; set; }

    public string? File { get; set; }

    public string? Reason { get; set; }

    public string? Model { get; set; }

    public string? WorkDirectoryKey { get; set; }

    public string? SessionId { get; set; }

    /// <summary>Source session name for a <c>fork-source</c> record.</summary>
    public string? FromName { get; set; }

    /// <summary>Immutable source session ID for a <c>fork-source</c> record.</summary>
    public string? FromSessionId { get; set; }

    public int? MessagesBefore { get; set; }

    public long? TokensBefore { get; set; }

    public int? MessagesAfter { get; set; }

    public long? TokensAfter { get; set; }

    public long? TokensElided { get; set; }

    public int? ReductionPercent { get; set; }

    public string? Error { get; set; }
}

/// <summary>Bounded, sanitized preview of one message in <c>events.jsonl</c>.</summary>
internal sealed class SessionMessageRecord
{
    public string? Role { get; set; }

    public int Chars { get; set; }

    public string? Preview { get; set; }
}

/// <summary>Bounded, sanitized record appended to <c>events.jsonl</c>.</summary>
internal sealed class SessionEventRecord
{
    public string Kind { get; set; } = string.Empty;

    public DateTimeOffset TimestampUtc { get; set; }

    public string? SessionId { get; set; }

    public string? Name { get; set; }

    public string? Reason { get; set; }

    public int? Checkpoint { get; set; }

    public string? File { get; set; }

    public string? Detail { get; set; }

    /// <summary>
    /// Process-unique run identity for sub-agent lifecycle rows. Short manager-scoped ids can
    /// restart after a model switch, so the run key is what makes event history unambiguous.
    /// </summary>
    public string? RunKey { get; set; }

    public string? UserInput { get; set; }

    public int? TotalMessages { get; set; }

    public IReadOnlyList<SessionMessageRecord>? Messages { get; set; }
}

/// <summary>
/// Append-only metadata/event logs. Every append rewrites the file through
/// <see cref="AtomicFile.WriteTextAsync"/> (temp file + atomic replace), so a reader never sees a
/// half-written JSON line. A process-wide gate prevents two in-process writers from dropping
/// each other's logical append. Records are bounded and stripped of terminal-control characters;
/// transcript bodies live only in <c>latest.json</c> and the numbered context snapshots.
/// </summary>
internal static class SessionEventLog
{
    public const int MaxPreviewChars = 500;
    public const int MaxDetailChars = 200;
    public const int MaxMessagesPerTurn = 50;
    public const long MaxLogBytes = 16 * 1024 * 1024;
    public const long MaxMetadataReadBytes = 4 * 1024 * 1024;

    // Per-file gate prevents concurrent in-process writers on the same log from dropping each
    // other's logical append without letting a large file in one session stall unrelated logs.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathGates =
        new(WorkspacePaths.Comparer);

    private static SemaphoreSlim GateFor(string fullPath) =>
        PathGates.GetOrAdd(fullPath, static _ => new SemaphoreSlim(1, 1));

    // JSONL requires one complete object per physical line, so metadata records must never use
    // SessionJson's indented presentation options.
    private static readonly JsonSerializerOptions RecordOptions = new(SessionJson.Options)
    {
        WriteIndented = false,
    };

    /// <summary>Strips control characters and truncates untrusted content before it reaches a log.</summary>
    public static string Sanitize(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var builder = new StringBuilder(Math.Min(text.Length, maxChars));
        foreach (var ch in text)
        {
            if (builder.Length >= maxChars)
                break;
            builder.Append(char.IsControl(ch) ? ' ' : ch);
        }
        return builder.ToString();
    }

    public static async Task AppendAsync(string path, object record, CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(path);
        var sessionRoot = Path.GetDirectoryName(fullPath);
        var fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(sessionRoot) || string.IsNullOrEmpty(fileName))
            throw new IOException($"Session log path '{path}' has no parent directory.");

        var gate = GateFor(fullPath);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpen(sessionRoot, childDirectoryName: null, out var dir))
                throw new IOException($"Refusing to append to session log in invalid or symlinked directory '{sessionRoot}'.");

            using (dir!)
            {
                var line = JsonSerializer.Serialize(record, RecordOptions);
                string existing;
                if (dir!.TryOpenRegularFileForRead(fileName, out var stream, out var isMissing))
                {
                    await using (stream!)
                    {
                        if (stream!.Length > MaxLogBytes)
                            throw new IOException($"Session log '{fileName}' exceeds maximum size limit ({MaxLogBytes:n0} bytes).");
                        existing = await ReadBoundedTextAsync(stream, MaxLogBytes, fileName, ct).ConfigureAwait(false);
                    }
                }
                else if (isMissing)
                {
                    existing = string.Empty;
                }
                else
                {
                    throw new IOException(
                        $"Refusing to append to non-regular or symlinked session log '{fileName}'.");
                }

                var newline = existing.Length == 0 || existing.EndsWith('\n') ? string.Empty : "\n";
                await dir.WriteFileAtomicallyAsync(fileName, existing + newline + line + "\n", ct)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Reads complete JSONL lines under the per-file gate, bounded by <see cref="MaxLogBytes"/>.</summary>
    public static async Task<IReadOnlyList<string>> ReadAllLinesAsync(
        string path,
        CancellationToken ct = default)
    {
        var (lines, _) = await ReadBoundedLinesAsync(path, int.MaxValue, MaxLogBytes, ct).ConfigureAwait(false);
        return lines;
    }

    /// <summary>
    /// Reads at most <paramref name="maxLines"/> lines and <paramref name="maxBytes"/> bytes from a
    /// session JSONL log through a directory-pinned regular-file handle, reporting whether the file
    /// was truncated so callers such as retention can refuse destructive work on an incomplete view.
    /// </summary>
    public static async Task<(IReadOnlyList<string> Lines, bool Truncated)> ReadBoundedLinesAsync(
        string path,
        int maxLines,
        long maxBytes,
        CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(path);
        var sessionRoot = Path.GetDirectoryName(fullPath);
        var fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(sessionRoot) || string.IsNullOrEmpty(fileName))
            throw new IOException($"Session log path '{path}' has no parent directory.");

        var gate = GateFor(fullPath);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpen(sessionRoot, childDirectoryName: null, out var dir))
                throw new IOException($"Refusing to read session log in invalid or symlinked directory '{sessionRoot}'.");

            using (dir!)
            {
                if (dir!.TryOpenRegularFileForRead(fileName, out var stream, out var isMissing))
                {
                    await using (stream!)
                    {
                        return await ReadBoundedLinesFromStreamAsync(stream!, maxLines, maxBytes, ct)
                            .ConfigureAwait(false);
                    }
                }

                if (isMissing)
                    return (Array.Empty<string>(), false);

                throw new IOException(
                    $"Refusing to read non-regular or symlinked session log '{fileName}'.");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Atomically rewrites a JSONL file after applying a line transform. The per-file gate and
    /// pinned directory handle are held across the read and replace so a concurrent append cannot
    /// be lost and path swaps cannot escape the session directory. Returns the number of lines
    /// removed; a no-op transform leaves the file untouched.
    /// </summary>
    public static async Task<int> TransformAsync(
        string path,
        Func<IReadOnlyList<string>, IReadOnlyList<string>> transform,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(transform);
        var fullPath = Path.GetFullPath(path);
        var sessionRoot = Path.GetDirectoryName(fullPath);
        var fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(sessionRoot) || string.IsNullOrEmpty(fileName))
            throw new IOException($"Session log path '{path}' has no parent directory.");

        var gate = GateFor(fullPath);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpen(sessionRoot, childDirectoryName: null, out var dir))
                throw new IOException($"Refusing to rewrite session log in invalid or symlinked directory '{sessionRoot}'.");

            using (dir!)
            {
                IReadOnlyList<string> existing;
                if (dir!.TryOpenRegularFileForRead(fileName, out var stream, out var isMissing))
                {
                    await using (stream!)
                    {
                        if (stream!.Length > MaxLogBytes)
                            throw new IOException($"Session log '{fileName}' exceeds maximum size limit ({MaxLogBytes:n0} bytes).");
                        var (lines, truncated) = await ReadBoundedLinesFromStreamAsync(
                            stream, int.MaxValue, MaxLogBytes, ct).ConfigureAwait(false);
                        if (truncated)
                            throw new IOException($"Session log '{fileName}' exceeds maximum size limit ({MaxLogBytes:n0} bytes).");
                        existing = lines;
                    }
                }
                else if (isMissing)
                {
                    return 0;
                }
                else
                {
                    throw new IOException(
                        $"Refusing to rewrite non-regular or symlinked session log '{fileName}'.");
                }

                var kept = transform(existing);
                if (kept.Count == existing.Count)
                    return 0;

                var text = kept.Count == 0 ? string.Empty : string.Join("\n", kept) + "\n";
                await dir.WriteFileAtomicallyAsync(fileName, text, ct).ConfigureAwait(false);
                return existing.Count - kept.Count;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<string> ReadBoundedTextAsync(
        Stream stream,
        long maxBytes,
        string fileName,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        long total = 0;
        while (true)
        {
            var remaining = maxBytes - total;
            var toRead = (int)Math.Min(buffer.Length, remaining + 1);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read == 0)
                break;
            total += read;
            if (total > maxBytes)
                throw new IOException($"Session log '{fileName}' exceeds maximum size limit ({maxBytes:n0} bytes).");
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static async Task<(IReadOnlyList<string> Lines, bool Truncated)> ReadBoundedLinesFromStreamAsync(
        Stream stream,
        int maxLines,
        long maxBytes,
        CancellationToken ct)
    {
        // Hard-cap raw bytes read from the stream to maxBytes + 1 BEFORE decoding lines so a
        // giant single line with no newline can never allocate beyond maxBytes.
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        long total = 0;
        var byteTruncated = false;
        while (true)
        {
            var remaining = maxBytes - total;
            var toRead = (int)Math.Min(buffer.Length, remaining + 1);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read == 0)
                break;
            if (total + read > maxBytes)
            {
                var fit = (int)(maxBytes - total);
                if (fit > 0)
                    ms.Write(buffer, 0, fit);
                byteTruncated = true;
                break;
            }
            ms.Write(buffer, 0, read);
            total += read;
        }

        ms.Position = 0;
        var lines = new List<string>();
        var lineTruncated = false;
        using var reader = new StreamReader(ms, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (lines.Count >= maxLines)
            {
                lineTruncated = true;
                break;
            }
            lines.Add(line);
        }
        return (lines, byteTruncated || lineTruncated);
    }

    public static void Append(string path, object record) =>
        AppendAsync(path, record, CancellationToken.None).GetAwaiter().GetResult();
}
