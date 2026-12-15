using System;
using Microsoft.Extensions.AI;

namespace SharpCoder.Cli;

/// <summary>
/// Immutable snapshot of the model settings the REPL can change while the process runs:
/// the model, the reasoning effort and the context window. Managed sessions persist these
/// values in <c>session.json</c> and restore them when reopened (overriding <c>config.yaml</c>).
/// </summary>
internal sealed record ModelSettingsSnapshot(
    string? ConfiguredModel,
    string? ResolvedModel,
    ReasoningEffort? Reasoning,
    int MaxContextTokens,
    bool ContextTokensIsDefault)
{
    /// <summary>Best available model label: the resolved name, else the configured name.</summary>
    public string? DisplayModel => string.IsNullOrWhiteSpace(ResolvedModel) ? ConfiguredModel : ResolvedModel;
}

/// <summary>
/// Holds the live <see cref="ModelSettingsSnapshot"/> for one CLI process. Every change
/// publishes a whole new snapshot through a single write, so the status-bar heartbeat and
/// the other display surfaces always read one consistent set of values without a lock.
/// </summary>
internal sealed class RuntimeModelSettings
{
    private volatile ModelSettingsSnapshot _current;

    /// <summary>Raised on the publishing thread after a new snapshot is visible.</summary>
    public event Action? Changed;

    public RuntimeModelSettings(CliOptions options, string? resolvedModel = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _current = new ModelSettingsSnapshot(
            options.Model,
            string.IsNullOrWhiteSpace(resolvedModel) ? null : resolvedModel.Trim(),
            options.ReasoningEffort,
            options.ContextTokens ?? CliOptions.DefaultContextTokens,
            options.ContextTokens is null);
    }

    /// <summary>The currently published snapshot.</summary>
    public ModelSettingsSnapshot Current => _current;

    /// <summary>
    /// Replaces the snapshot with the value returned by <paramref name="update"/> and raises
    /// <see cref="Changed"/>. The whole update is published as one write.
    /// </summary>
    public ModelSettingsSnapshot Publish(Func<ModelSettingsSnapshot, ModelSettingsSnapshot> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        var next = update(_current);
        ArgumentNullException.ThrowIfNull(next);
        _current = next;
        Changed?.Invoke();
        return next;
    }

    /// <summary>
    /// Changes the reasoning level; <see langword="null"/> selects the provider default.
    /// </summary>
    public ModelSettingsSnapshot SetReasoning(ReasoningEffort? level)
        => Publish(current => current with { Reasoning = level });

    /// <summary>Changes the context window; pass <paramref name="isDefault"/> = <see langword="true"/> only when resetting to the built-in default.</summary>
    public ModelSettingsSnapshot SetContextWindow(int tokens, bool isDefault = false)
        => Publish(current => current with
        {
            MaxContextTokens = tokens,
            ContextTokensIsDefault = isDefault,
        });

    /// <summary>Changes the model; <see langword="null"/> selects the provider default.</summary>
    public ModelSettingsSnapshot SetModel(string? configuredModel, string? resolvedModel)
        => Publish(current => current with
        {
            ConfiguredModel = string.IsNullOrWhiteSpace(configuredModel) ? null : configuredModel.Trim(),
            ResolvedModel = string.IsNullOrWhiteSpace(resolvedModel) ? null : resolvedModel.Trim(),
        });

    /// <summary>Canonical lower-case name used by every REPL message and the status bar.</summary>
    public static string FormatReasoning(ReasoningEffort? level) => level is null
        ? "provider default"
        : level.Value switch
        {
            Microsoft.Extensions.AI.ReasoningEffort.None => "none",
            Microsoft.Extensions.AI.ReasoningEffort.Low => "low",
            Microsoft.Extensions.AI.ReasoningEffort.Medium => "medium",
            Microsoft.Extensions.AI.ReasoningEffort.High => "high",
            Microsoft.Extensions.AI.ReasoningEffort.ExtraHigh => "extra-high",
            _ => level.Value.ToString().ToLowerInvariant(),
        };

    /// <summary>
    /// Parses a live reasoning argument. Accepts the <c>--reasoning</c> spellings plus
    /// <c>default</c>/<c>auto</c>, which reset to the provider default; the flags cannot
    /// express that reset because omitting the flag already means "default".
    /// </summary>
    internal static ReasoningEffort? ParseLiveReasoning(string value)
    {
        var normalized = new string(value.Where(char.IsLetter).ToArray()).ToLowerInvariant();
        return normalized switch
        {
            "default" or "auto" => null,
            _ => CliOptions.ParseReasoning(value),
        };
    }
}
