using System;
using System.Collections.Generic;
using System.Linq;
using SharpCoder.SubAgents;

namespace SharpCoder.Cli;

/// <summary>Startup availability of one configured sub-agent model profile.</summary>
internal enum SubAgentModelHealth
{
    Unchecked,
    Ok,
    Warning,
    Unavailable,
}

/// <summary>Health row for one configured sub-agent model.</summary>
internal sealed record SubAgentModelHealthInfo(string Id, SubAgentModelHealth Health, string? Message);

/// <summary>
/// Thread-safe CLI view of sub-agent lifecycle state: the latest snapshot per id and the startup
/// model-health verdicts. Used by the status bar, completion notices and <c>/subagents</c>.
/// </summary>
internal sealed class SubAgentTracker
{
    private const int MaxTrackedRuns = 100;
    private readonly object _lock = new();
    private readonly Dictionary<string, SubAgentInfo> _byRun = new(StringComparer.Ordinal);
    private List<SubAgentModelHealthInfo> _modelHealth = [];
    private int _runningCount;

    /// <summary>Number of tracked runs whose latest snapshot is still running.</summary>
    public int RunningCount
    {
        get
        {
            lock (_lock)
                return _runningCount;
        }
    }

    /// <summary>
    /// Adds or replaces the snapshot for <paramref name="info"/>. Manager-scoped ids restart for
    /// every agent/manager generation, so the process-unique run key is the dictionary identity;
    /// legacy snapshots without a run key fall back to their id.
    /// </summary>
    public void OnSubAgentChanged(SubAgentInfo info)
    {
        if (info is null || string.IsNullOrEmpty(info.Id)) return;
        var key = string.IsNullOrEmpty(info.RunKey) ? "id:" + info.Id : info.RunKey;
        lock (_lock)
        {
            if (_byRun.TryGetValue(key, out var previous))
            {
                if (previous.Status == SubAgentStatus.Running)
                    _runningCount--;
            }
            else if (_byRun.Count >= MaxTrackedRuns)
            {
                var oldest = _byRun.Values
                    .Where(i => i.Status != SubAgentStatus.Running)
                    .OrderBy(i => i.CompletedAt ?? i.StartedAt)
                    .FirstOrDefault();
                if (oldest is not null)
                    _byRun.Remove(KeyOf(oldest));
            }

            _byRun[key] = Snapshot(info);
            if (info.Status == SubAgentStatus.Running)
                _runningCount++;
        }
    }

    /// <summary>Drops all run history while preserving process-wide model-health results.</summary>
    public void ResetRuns()
    {
        lock (_lock)
        {
            _byRun.Clear();
            _runningCount = 0;
        }
    }

    /// <summary>Drops model-health verdicts; used only when the catalog itself is reconfigured.</summary>
    public void ResetModelHealth()
    {
        lock (_lock)
            _modelHealth = [];
    }

    private static string KeyOf(SubAgentInfo info) =>
        string.IsNullOrEmpty(info.RunKey) ? "id:" + info.Id : info.RunKey;

    /// <summary>Replaces the configured model health rows.</summary>
    public void SetModelHealth(IEnumerable<SubAgentModelHealthInfo> health)
    {
        ArgumentNullException.ThrowIfNull(health);
        lock (_lock)
            _modelHealth = health.ToList();
    }

    /// <summary>Returns a detached copy of the model health rows.</summary>
    public IReadOnlyList<SubAgentModelHealthInfo> GetModelHealth()
    {
        lock (_lock)
            return _modelHealth.ToList();
    }

    /// <summary>Returns every tracked snapshot, oldest first.</summary>
    public IReadOnlyList<SubAgentInfo> GetAll()
    {
        lock (_lock)
            return _byRun.Values.OrderBy(i => i.StartedAt).Select(Snapshot).ToList();
    }

    /// <summary>Returns running snapshots only, oldest first.</summary>
    public IReadOnlyList<SubAgentInfo> GetRunning()
    {
        lock (_lock)
            return _byRun.Values
                .Where(i => i.Status == SubAgentStatus.Running)
                .OrderBy(i => i.StartedAt)
                .Select(Snapshot)
                .ToList();
    }

    private static SubAgentInfo Snapshot(SubAgentInfo info) => new()
    {
        Id = info.Id,
        RunKey = info.RunKey,
        Task = info.Task,
        Status = info.Status,
        StartedAt = info.StartedAt,
        CompletedAt = info.CompletedAt,
        Elapsed = info.Elapsed,
        Model = info.Model,
        Summary = info.Summary,
        Error = info.Error,
        InputTokens = info.InputTokens,
        OutputTokens = info.OutputTokens,
        Usage = info.Usage?.Clone()
    };
}