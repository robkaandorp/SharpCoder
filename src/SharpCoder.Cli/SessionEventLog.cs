using System.Text;
using System.Text.Json;

namespace SharpCoder.Cli;

/// <summary>Metadata-only row appended to <c>checkpoints.jsonl</c>.</summary>
internal sealed class CheckpointRecord
{
    /// <summary><c>pending</c>, <c>compacted</c>, <c>aborted</c> or <c>fork-source</c>.</summary>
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

    private static readonly SemaphoreSlim Gate = new(1, 1);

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
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var line = JsonSerializer.Serialize(record, RecordOptions);
            var existing = File.Exists(path)
                ? await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)
                : string.Empty;
            var newline = existing.Length == 0 || existing.EndsWith('\n') ? string.Empty : "\n";
            await AtomicFile.WriteTextAsync(path, existing + newline + line + "\n", ct)
                .ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    public static void Append(string path, object record) =>
        AppendAsync(path, record, CancellationToken.None).GetAwaiter().GetResult();
}
