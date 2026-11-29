namespace SharpCoder.Cli;

/// <summary>
/// Structured start-time data for a Bash tool call. The effective exit state is unknown until
/// completion, but the command and timeout are available in the tool-call argument snapshot.
/// </summary>
internal sealed record BashToolStart(
    string Command,
    long? TimeoutMs,
    bool TimeoutIsDefault);
