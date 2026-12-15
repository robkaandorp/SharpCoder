using System;
using System.Collections.Generic;
using Microsoft.Extensions.AI;
using ReasoningEffortLevel = Microsoft.Extensions.AI.ReasoningEffort;

namespace SharpCoder.Cli;

/// <summary>
/// Effective model settings resolved for startup or a REPL session switch, together with
/// provenance flags indicating which fields were restored from the managed session manifest.
/// </summary>
internal sealed record ResolvedSessionModelSettings(
    string? Model,
    bool ModelFromSession,
    ReasoningEffortLevel? Reasoning,
    bool ReasoningFromSession,
    int MaxContextTokens,
    bool ContextTokensIsDefault,
    bool ContextTokensFromSession,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Serialization and precedence helpers for per-session model settings stored in
/// <c>session.json</c> (<see cref="SessionManifest.Model"/>,
/// <see cref="SessionManifest.Reasoning"/>, <see cref="SessionManifest.ContextTokens"/>).
/// </summary>
internal static class SessionModelSettings
{
    /// <summary>
    /// Canonical value written to <c>session.json</c> when the session uses the provider's
    /// default reasoning effort (as opposed to <see langword="null"/>, which indicates a legacy
    /// manifest that never recorded a reasoning setting).
    /// </summary>
    public const string DefaultReasoningToken = "default";

    /// <summary>Formats a <see cref="ReasoningEffortLevel"/> for storage in <c>session.json</c>.</summary>
    public static string FormatManifestReasoning(ReasoningEffortLevel? level) =>
        level is null ? DefaultReasoningToken : RuntimeModelSettings.FormatReasoning(level);

    /// <summary>
    /// Normalizes a live reasoning string (for example <c>"provider default"</c>, <c>"default"</c>,
    /// <c>"high"</c>, <c>"extra-high"</c>) for storage in <c>session.json</c>.
    /// </summary>
    public static string NormalizeManifestReasoning(string? value)
    {
        if (TryParseManifestReasoning(value, out var parsed))
            return FormatManifestReasoning(parsed);
        return DefaultReasoningToken;
    }

    /// <summary>
    /// Parses a reasoning value read from <c>session.json</c>. Returns <see langword="false"/> when
    /// the field is absent/blank (legacy manifest) or unrecognized; returns <see langword="true"/>
    /// with <paramref name="level"/> set to <see langword="null"/> when the session explicitly
    /// stored the provider default (<c>"default"</c>, <c>"auto"</c>, or <c>"provider default"</c>).
    /// </summary>
    public static bool TryParseManifestReasoning(string? raw, out ReasoningEffortLevel? level)
    {
        level = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "provider default", StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            level = RuntimeModelSettings.ParseLiveReasoning(trimmed);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Resolves startup model settings for an active session. Precedence per field is:
    /// explicit CLI flag &gt; saved session manifest (when <paramref name="restoreFromSession"/> is
    /// <see langword="true"/>) &gt; <c>config.yaml</c> &gt; built-in/provider default.
    /// </summary>
    public static ResolvedSessionModelSettings ResolveForStartup(
        CliOptions options,
        SessionManifest? manifest,
        bool restoreFromSession)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!restoreFromSession || manifest is null)
            return FromOptions(options);

        var warnings = new List<string>();

        string? model;
        bool modelFromSession;
        if (options.ModelFromExplicitCli)
        {
            model = options.Model;
            modelFromSession = false;
        }
        else if (!string.IsNullOrWhiteSpace(manifest.Model))
        {
            model = manifest.Model.Trim();
            modelFromSession = true;
        }
        else
        {
            model = options.Model;
            modelFromSession = false;
        }

        ReasoningEffortLevel? reasoning;
        bool reasoningFromSession;
        if (options.ReasoningFromExplicitCli)
        {
            reasoning = options.ReasoningEffort;
            reasoningFromSession = false;
        }
        else if (manifest.Reasoning is not null)
        {
            if (TryParseManifestReasoning(manifest.Reasoning, out var parsedReasoning))
            {
                reasoning = parsedReasoning;
                reasoningFromSession = true;
            }
            else
            {
                warnings.Add(
                    $"session manifest has unrecognized reasoning '{ModelListFormatter.Clean(manifest.Reasoning)}'; using configured default.");
                reasoning = options.ReasoningEffort;
                reasoningFromSession = false;
            }
        }
        else
        {
            reasoning = options.ReasoningEffort;
            reasoningFromSession = false;
        }

        int maxContextTokens;
        bool contextTokensIsDefault;
        bool contextTokensFromSession;
        if (options.ContextTokensFromExplicitCli)
        {
            maxContextTokens = options.ContextTokens ?? CliOptions.DefaultContextTokens;
            contextTokensIsDefault = options.ContextTokens is null;
            contextTokensFromSession = false;
        }
        else if (manifest.ContextTokens is { } savedContext)
        {
            if (savedContext > 0)
            {
                maxContextTokens = savedContext;
                contextTokensIsDefault = false;
                contextTokensFromSession = true;
            }
            else
            {
                warnings.Add(
                    $"session manifest has invalid context window '{savedContext}'; using configured default.");
                maxContextTokens = options.ContextTokens ?? CliOptions.DefaultContextTokens;
                contextTokensIsDefault = options.ContextTokens is null;
                contextTokensFromSession = false;
            }
        }
        else
        {
            maxContextTokens = options.ContextTokens ?? CliOptions.DefaultContextTokens;
            contextTokensIsDefault = options.ContextTokens is null;
            contextTokensFromSession = false;
        }

        return new ResolvedSessionModelSettings(
            Model: model,
            ModelFromSession: modelFromSession,
            Reasoning: reasoning,
            ReasoningFromSession: reasoningFromSession,
            MaxContextTokens: maxContextTokens,
            ContextTokensIsDefault: contextTokensIsDefault,
            ContextTokensFromSession: contextTokensFromSession,
            Warnings: warnings);
    }

    /// <summary>
    /// Resolves model settings for a REPL session switch (<c>/session open</c> or <c>/new</c>).
    /// <c>/new</c> resets to the process's startup/config defaults; <c>/session open</c> restores
    /// the target session's saved settings (falling back to startup/config defaults for any field
    /// absent or invalid in a legacy manifest).
    /// </summary>
    public static ResolvedSessionModelSettings ResolveForSwitch(
        CliOptions options,
        SessionManifest? manifest,
        bool isNewSession)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (isNewSession || manifest is null)
            return FromOptions(options);

        var warnings = new List<string>();

        string? model;
        bool modelFromSession;
        if (!string.IsNullOrWhiteSpace(manifest.Model))
        {
            model = manifest.Model.Trim();
            modelFromSession = true;
        }
        else
        {
            model = options.Model;
            modelFromSession = false;
        }

        ReasoningEffortLevel? reasoning;
        bool reasoningFromSession;
        if (manifest.Reasoning is not null)
        {
            if (TryParseManifestReasoning(manifest.Reasoning, out var parsedReasoning))
            {
                reasoning = parsedReasoning;
                reasoningFromSession = true;
            }
            else
            {
                warnings.Add(
                    $"session manifest has unrecognized reasoning '{ModelListFormatter.Clean(manifest.Reasoning)}'; using configured default.");
                reasoning = options.ReasoningEffort;
                reasoningFromSession = false;
            }
        }
        else
        {
            reasoning = options.ReasoningEffort;
            reasoningFromSession = false;
        }

        int maxContextTokens;
        bool contextTokensIsDefault;
        bool contextTokensFromSession;
        if (manifest.ContextTokens is { } savedContext)
        {
            if (savedContext > 0)
            {
                maxContextTokens = savedContext;
                contextTokensIsDefault = false;
                contextTokensFromSession = true;
            }
            else
            {
                warnings.Add(
                    $"session manifest has invalid context window '{savedContext}'; using configured default.");
                maxContextTokens = options.ContextTokens ?? CliOptions.DefaultContextTokens;
                contextTokensIsDefault = options.ContextTokens is null;
                contextTokensFromSession = false;
            }
        }
        else
        {
            maxContextTokens = options.ContextTokens ?? CliOptions.DefaultContextTokens;
            contextTokensIsDefault = options.ContextTokens is null;
            contextTokensFromSession = false;
        }

        return new ResolvedSessionModelSettings(
            Model: model,
            ModelFromSession: modelFromSession,
            Reasoning: reasoning,
            ReasoningFromSession: reasoningFromSession,
            MaxContextTokens: maxContextTokens,
            ContextTokensIsDefault: contextTokensIsDefault,
            ContextTokensFromSession: contextTokensFromSession,
            Warnings: warnings);
    }

    private static ResolvedSessionModelSettings FromOptions(CliOptions options) =>
        new(
            Model: options.Model,
            ModelFromSession: false,
            Reasoning: options.ReasoningEffort,
            ReasoningFromSession: false,
            MaxContextTokens: options.ContextTokens ?? CliOptions.DefaultContextTokens,
            ContextTokensIsDefault: options.ContextTokens is null,
            ContextTokensFromSession: false,
            Warnings: Array.Empty<string>());
}
