using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SharpCoder;
using SharpCoder.SubAgents;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// REPL <c>/subagents</c> commands: read-only status/model/health tables and cancellation.
/// Uses only the CLI-owned tracker for display; cancellation requires the live
/// <see cref="CodingAgent.ActiveSubAgentManager"/> snapshot.
/// </summary>
internal sealed class SubAgentCommandHandler
{
    private readonly ConsoleUi _ui;
    private readonly Func<ResolvedSubAgentsConfig> _configuration;
    private readonly Func<SubAgentTracker> _tracker;
    private readonly Func<SubAgentManager?> _manager;
    private readonly Func<bool>? _isSuppressedByRemoteOnlySsh;

    public SubAgentCommandHandler(
        ConsoleUi ui,
        Func<ResolvedSubAgentsConfig> configuration,
        Func<SubAgentTracker> tracker,
        Func<SubAgentManager?> manager,
        Func<bool>? isSuppressedByRemoteOnlySsh = null)
    {
        _ui = ui;
        _configuration = configuration;
        _tracker = tracker;
        _manager = manager;
        _isSuppressedByRemoteOnlySsh = isSuppressedByRemoteOnlySsh;
    }

    /// <summary>Handles <c>/subagents</c> and <c>/subagents cancel &lt;handle|all&gt;</c>.</summary>
    public async Task HandleAsync(string? arg, CancellationToken ct = default)
    {
        var trimmed = arg?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            ShowStatus();
            return;
        }

        var parts = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (!string.Equals(parts[0], "cancel", StringComparison.OrdinalIgnoreCase))
        {
            _ui.Error("usage: /subagents [cancel <handle|all>]");
            return;
        }

        var handle = parts.Length > 1 ? parts[1].Trim() : string.Empty;
        if (string.IsNullOrEmpty(handle))
        {
            _ui.Error("usage: /subagents cancel <handle|all>");
            return;
        }

        var manager = _manager();
        if (manager is null)
        {
            _ui.Error("sub-agents are not available in this session.");
            return;
        }

        if (string.Equals(handle, "all", StringComparison.OrdinalIgnoreCase))
        {
            await manager.CancelAllAsync().ConfigureAwait(false);
            _ui.Info("cancelled all running sub-agents.");
            return;
        }

        // Require the opaque process-unique run handle at the CLI boundary — either a displayed
        // 8-character handle (when unambiguous across ALL tracked runs) or a full 32-character
        // RunKey. Never fall back to bare manager-scoped ids ("sub-1") or arbitrary short prefixes.
        var targetKey = handle;
        var tracked = _tracker().GetAll();
        var exactTracked = tracked.FirstOrDefault(
            s => !string.IsNullOrEmpty(s.RunKey) && string.Equals(s.RunKey, handle, StringComparison.Ordinal));
        if (exactTracked is not null)
        {
            targetKey = exactTracked.RunKey;
        }
        else if (handle.Length == ShortRunKeyLength)
        {
            var prefixMatches = tracked
                .Where(s => !string.IsNullOrEmpty(s.RunKey) && s.RunKey.StartsWith(handle, StringComparison.Ordinal))
                .ToList();
            if (prefixMatches.Count > 1)
            {
                _ui.Error($"ambiguous run handle '{handle}'. Use the full run handle shown by /subagents.");
                return;
            }
            if (prefixMatches.Count == 1)
            {
                targetKey = prefixMatches[0].RunKey;
            }
        }
        else if (handle.Length < 32)
        {
            _ui.Error($"unknown or invalid sub-agent run handle '{handle}'. Use the 8-character or full run handle shown by /subagents.");
            return;
        }

        var info = await manager.CancelByRunKeyAsync(targetKey, ct).ConfigureAwait(false);
        if (info is null)
        {
            _ui.Error($"unknown or inactive sub-agent run handle '{handle}'. Use the run handle shown by /subagents.");
            return;
        }

        var run = string.IsNullOrEmpty(info.RunKey) ? string.Empty : $" ({DisplayRunHandle(info.RunKey, tracked)})";
        _ui.Info($"{info.Id} {info.Status.ToString().ToLowerInvariant()}{run}");
    }

    private void ShowStatus()
    {
        var config = _configuration();
        var tracker = _tracker();
        var suppressed = _isSuppressedByRemoteOnlySsh?.Invoke() == true;
        var status = !config.Enabled
            ? "[dim]disabled[/]"
            : suppressed
                ? $"[yellow]disabled (remote-only SSH profile)[/] · [dim]configured: {config.Models.Count} model(s), max {config.MaxConcurrent} concurrent[/]"
                : $"[green]enabled[/] · {config.Models.Count} model(s) · max {config.MaxConcurrent} concurrent · " +
                  $"{tracker.RunningCount} running";
        SpectreWidgets.WriteMarkupLine(_ui.RenderConsole, $"[bold]Sub-agents[/] {status}");
        SpectreWidgets.WriteBlankLine(_ui.RenderConsole);

        var health = tracker.GetModelHealth().ToDictionary(h => h.Id, StringComparer.Ordinal);
        var modelTable = new Table().Border(TableBorder.Rounded)
            .AddColumn("[dim]Id[/]")
            .AddColumn("[dim]Model[/]")
            .AddColumn("[dim]Reasoning[/]")
            .AddColumn("[dim]Steps[/]")
            .AddColumn("[dim]Context[/]")
            .AddColumn("[dim]Health[/]")
            .AddColumn("[dim]Description[/]");
        foreach (var model in config.Models)
        {
            health.TryGetValue(model.Id, out var healthRow);
            modelTable.AddRow(
                Markup.Escape(model.Id),
                Markup.Escape(model.ModelName),
                model.ReasoningEffort?.ToString().ToLowerInvariant() ?? "[dim]-[/]",
                model.MaxSteps?.ToString(CultureInfo.InvariantCulture) ?? "[dim]-[/]",
                model.ContextTokens?.ToString("n0", CultureInfo.InvariantCulture) ?? "[dim]-[/]",
                HealthMarkup(healthRow?.Health),
                Markup.Escape(Shorten(model.Description, 60) ?? "-"));
        }
        if (config.Models.Count == 0)
            modelTable.AddRow("[dim]default[/]", "[dim](active main model)[/]", "-", "-", "-", "[dim]-[/]", "[dim]-[/]");
        SpectreWidgets.WriteWidget(_ui.RenderConsole, modelTable);

        var runs = tracker.GetAll();
        var runTable = new Table().Border(TableBorder.Rounded)
            .AddColumn("[dim]Id[/]")
            .AddColumn("[dim]Status[/]")
            .AddColumn("[dim]Model[/]")
            .AddColumn("[dim]Elapsed[/]")
            .AddColumn("[dim]Tokens[/]")
            .AddColumn("[dim]Task[/]");
        foreach (var info in runs)
        {
            var elapsed = (info.CompletedAt ?? DateTimeOffset.UtcNow) - info.StartedAt;
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
            runTable.AddRow(
                Markup.Escape(string.IsNullOrEmpty(info.RunKey)
                    ? info.Id
                    : $"{info.Id} ({DisplayRunHandle(info.RunKey, runs)})"),
                StatusMarkup(info.Status),
                Markup.Escape(info.Model ?? "-"),
                ToolDisplayFormatters.Elapsed(elapsed),
                info.InputTokens is null && info.OutputTokens is null
                    ? "[dim]-[/]"
                    : $"{info.InputTokens ?? 0:n0} in / {info.OutputTokens ?? 0:n0} out",
                Markup.Escape(Shorten(info.Task, 60) ?? "-"));
        }
        if (runs.Count == 0)
            runTable.AddRow("[dim]-[/]", "[dim]no sub-agents started[/]", "-", "-", "-", "-");
        SpectreWidgets.WriteWidget(_ui.RenderConsole, runTable);
    }

    private static string HealthMarkup(SubAgentModelHealth? health) => health switch
    {
        SubAgentModelHealth.Ok => "[green]ok[/]",
        SubAgentModelHealth.Warning => "[yellow]warning[/]",
        SubAgentModelHealth.Unavailable => "[red]unavailable[/]",
        _ => "[dim]unchecked[/]",
    };

    private static string StatusMarkup(SubAgentStatus status) => status switch
    {
        SubAgentStatus.Running => "[cyan]running[/]",
        SubAgentStatus.Completed => "[green]completed[/]",
        SubAgentStatus.Cancelled => "[yellow]cancelled[/]",
        SubAgentStatus.TimedOut => "[yellow]timed out[/]",
        _ => "[red]failed[/]",
    };

    private const int ShortRunKeyLength = 8;

    private static string ShortRunKey(string? runKey)
        => string.IsNullOrEmpty(runKey) ? "-" : runKey.Length <= ShortRunKeyLength ? runKey : runKey[..ShortRunKeyLength];

    /// <summary>
    /// Shows the compact 8-character run handle when unique among tracked runs, and falls back to
    /// the full run key whenever two tracked runs share that 8-character prefix.
    /// </summary>
    private static string DisplayRunHandle(string runKey, IReadOnlyList<SubAgentInfo> allRuns)
    {
        var shortKey = ShortRunKey(runKey);
        var collisions = 0;
        foreach (var run in allRuns)
        {
            if (!string.IsNullOrEmpty(run.RunKey) &&
                string.Equals(ShortRunKey(run.RunKey), shortKey, StringComparison.Ordinal))
            {
                if (++collisions > 1)
                    return runKey;
            }
        }
        return shortKey;
    }

    private static string? Shorten(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var single = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')[0].Trim();
        return single.Length <= max ? single : single[..(max - 1)] + "…";
    }
}