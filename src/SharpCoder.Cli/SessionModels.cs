using System.Text.Json;
using System.Text.Json.Serialization;

namespace SharpCoder.Cli;

/// <summary>Serializer settings shared by the workspace registry, manifests and lock files.</summary>
internal static class SessionJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>Maps canonical workdirs to their latest managed session.</summary>
internal sealed class WorkspaceRegistry
{
    public int SchemaVersion { get; set; } = 1;

    public Dictionary<string, WorkspaceRegistryEntry> Entries { get; set; } =
        new(WorkspacePaths.Comparer);
}

/// <summary>One workdir's current session pointer.</summary>
internal sealed class WorkspaceRegistryEntry
{
    public string SessionName { get; set; } = string.Empty;

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// Metadata-only session descriptor. Transcript contents live in <c>latest.json</c> and the
/// context snapshots; no environment values or secrets are stored here.
/// </summary>
internal sealed class SessionManifest
{
    public int SchemaVersion { get; set; } = 1;

    public string Name { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Immutable <see cref="SharpCoder.AgentSession.SessionId"/> value.</summary>
    public string SessionId { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public string WorkDirectory { get; set; } = string.Empty;

    public string WorkDirectoryKey { get; set; } = string.Empty;

    public string? Model { get; set; }

    /// <summary>
    /// Last reasoning effort active for this session (<c>none</c>, <c>low</c>, <c>medium</c>,
    /// <c>high</c>, <c>extra-high</c>, or <c>default</c> for provider default). <see langword="null"/>
    /// only on legacy manifests created before per-session model settings were stored.
    /// </summary>
    public string? Reasoning { get; set; }

    /// <summary>
    /// Last context window size (in tokens) active for this session. <see langword="null"/> only on
    /// legacy manifests created before per-session model settings were stored.
    /// </summary>
    public int? ContextTokens { get; set; }

    public string CliVersion { get; set; } = string.Empty;

    public string Latest { get; set; } = "latest.json";

    /// <summary>Number to use for the next numbered context snapshot (initial snapshot is 0).</summary>
    public int NextCheckpoint { get; set; } = 1;

    public SessionLineage? Lineage { get; set; }

    public SessionRetentionSnapshot Retention { get; set; } = new();
}

/// <summary>Fork lineage recorded when a managed session is branched.</summary>
internal sealed class SessionLineage
{
    public string? ForkedFromName { get; set; }

    public string? ForkedFromSessionId { get; set; }

    public DateTimeOffset? ForkedAt { get; set; }
}

/// <summary>Retention settings captured when the session was created.</summary>
internal sealed class SessionRetentionSnapshot
{
    public int? RetentionDays { get; set; }

    public int? MaxCheckpoints { get; set; }
}

/// <summary>Owner details for the best-effort single-writer lock.</summary>
internal sealed class SessionLockInfo
{
    public int SchemaVersion { get; set; } = 1;

    public int ProcessId { get; set; }

    /// <summary>PID plus process-start timestamp; distinguishes a reused PID.</summary>
    public string ProcessStartToken { get; set; } = string.Empty;

    /// <summary>Per-acquisition unique token; prevents rollback or disposal from deleting another owner's lock.</summary>
    public string? LockToken { get; set; }

    public DateTimeOffset ProcessStartedAt { get; set; }

    public DateTimeOffset AcquiredAt { get; set; }

    public string MachineName { get; set; } = string.Empty;
}

/// <summary>Metadata-only row for <c>/session list</c>; never contains transcript contents.</summary>
internal sealed record SessionListEntry(
    string Name,
    string DisplayName,
    string Directory,
    string WorkDirectory,
    bool CurrentWorkdir,
    DateTimeOffset UpdatedAt,
    string SessionId,
    bool Active);

/// <summary>Result of listing managed sessions, including a bounded warning for skipped folders.</summary>
internal sealed record SessionListResult(IReadOnlyList<SessionListEntry> Sessions, string? Warning);

/// <summary>Metadata-only row for <c>/session checkpoints</c>; never contains transcript contents.</summary>
internal sealed record SessionCheckpointEntry(
    int Number,
    string Kind,
    string Status,
    DateTimeOffset? TimestampUtc,
    string? File,
    long? Bytes,
    string? Reason,
    int? MessagesBefore,
    int? MessagesAfter,
    int? ReductionPercent,
    string? Error);

/// <summary>
/// Outcome of <c>/compact clear</c>. <see cref="Cleared"/> is <see langword="false"/> only when the
/// context was already empty. <see cref="File"/> (relative, <c>context/NNNNNN-pre-clear.json</c>) and
/// <see cref="Number"/> are <see langword="null"/> when nothing was archived
/// (<c>--no-session-history</c>).
/// </summary>
internal sealed record SessionClearResult(
    bool Cleared,
    int MessagesBefore,
    long TokensBefore,
    int? Number,
    string? File);

/// <summary>Bounded checkpoint listing plus warnings for skipped metadata or truncated output.</summary>
internal sealed record SessionCheckpointListResult(
    IReadOnlyList<SessionCheckpointEntry> Checkpoints,
    bool Truncated,
    string? Warning);

/// <summary>Bounded summary of one retention pass.</summary>
internal sealed record SessionPruneResult(
    int DeletedCheckpointFiles,
    int DeletedCheckpointRows,
    int DeletedEventLines,
    long FreedBytes,
    string? Warning);

/// <summary>Read-only display details for the active managed session.</summary>
public sealed record ManagedSessionInfo(
    string? Name,
    string? Directory,
    string HomePath,
    SharpCoderHomeSource HomeSource,
    bool HistoryEnabled,
    bool Restored,
    string? Warning)
{
    /// <summary>Compact source label used by configuration tables.</summary>
    public string HomeSourceLabel => HomeSource switch
    {
        SharpCoderHomeSource.CommandLine => "cli",
        SharpCoderHomeSource.Environment => "env",
        _ => "default",
    };
}
