namespace SharpCoder.Cli;

/// <summary>Compact rendering data for one finished sub-agent tool call.</summary>
internal readonly record struct SubAgentToolDisplayResult(
    CompactSubject Subject,
    string Metrics,
    bool Failed);
