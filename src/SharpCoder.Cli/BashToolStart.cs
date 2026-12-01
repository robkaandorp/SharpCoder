namespace SharpCoder.Cli;

/// <summary>
/// Base type for structured start-time data passed to the shared turn-status channel. It lets a
/// tool preview reserve either the two-row Bash region or a one-row compact finished-style line.
/// </summary>
internal abstract record ToolCallStart;

/// <summary>
/// Structured start-time data for a Bash tool call. The effective exit state is unknown until
/// completion, but the command and timeout are available in the tool-call argument snapshot.
/// </summary>
internal sealed record BashToolStart(
    string Command,
    long? TimeoutMs,
    bool TimeoutIsDefault) : ToolCallStart;

/// <summary>
/// Start-time data for a compact non-Bash tool preview: the friendly label and the same styled
/// subject used by the permanent compact result line.
/// </summary>
internal sealed record CompactToolStart(string Label, CompactSubject Subject) : ToolCallStart;
