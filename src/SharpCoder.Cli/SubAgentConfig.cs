using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.AI;

namespace SharpCoder.Cli;

/// <summary>One resolved sub-agent model profile from <c>config.yaml</c>.</summary>
internal sealed record ResolvedSubAgentModel(
    string Id,
    string ModelName,
    string? Description,
    ReasoningEffort? ReasoningEffort,
    int? MaxSteps,
    int? ContextTokens,
    int? RetainTokens,
    bool SupportsVision,
    bool HasExplicitId);

/// <summary>Resolved runtime limits and model catalog for the CLI sub-agent feature.</summary>
internal sealed record ResolvedSubAgentsConfig(
    bool Enabled,
    int MaxConcurrent,
    TimeSpan DefaultTimeout,
    TimeSpan MaxTimeout,
    int MaxSteps,
    IReadOnlyList<ResolvedSubAgentModel> Models);

/// <summary>
/// Validates the <c>sub-agents:</c> YAML block. Invalid values fail closed at startup with the
/// offending key named; activation itself can still be forced on/off by the CLI flags.
/// </summary>
internal static class SubAgentConfigParser
{
    internal static ResolvedSubAgentsConfig Resolve(SubAgentsConfig? yaml, bool? cliOverride)
    {
        var maxConcurrent = yaml?.MaxConcurrent ?? 4;
        if (maxConcurrent < 1)
            throw new ArgumentException("sub-agents.max-concurrent must be >= 1.");

        var defaultTimeoutSeconds = yaml?.DefaultTimeoutSeconds ?? 600;
        if (defaultTimeoutSeconds < 1)
            throw new ArgumentException("sub-agents.default-timeout must be >= 1.");

        var maxTimeoutSeconds = yaml?.MaxTimeoutSeconds ?? 1800;
        if (maxTimeoutSeconds < 1)
            throw new ArgumentException("sub-agents.max-timeout must be >= 1.");
        if (maxTimeoutSeconds < defaultTimeoutSeconds)
            throw new ArgumentException("sub-agents.max-timeout must be >= sub-agents.default-timeout.");

        var maxSteps = yaml?.MaxSteps ?? 25;
        if (maxSteps < 1)
            throw new ArgumentException("sub-agents.max-steps must be >= 1.");

        var models = new List<ResolvedSubAgentModel>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (yaml?.Models is { Count: > 0 } configuredModels)
        {
            for (var i = 0; i < configuredModels.Count; i++)
            {
                var model = configuredModels[i]
                    ?? throw new ArgumentException($"sub-agents.models[{i}] must be a mapping.");
                if (string.IsNullOrWhiteSpace(model.Name))
                    throw new ArgumentException($"sub-agents.models[{i}].name is required.");

                var modelName = model.Name.Trim();
                var hasExplicitId = !string.IsNullOrWhiteSpace(model.Id);
                var id = hasExplicitId ? model.Id!.Trim() : modelName;
                if (!seenIds.Add(id))
                    throw new ArgumentException(
                        $"Duplicate sub-agent model id '{id}'. Each sub-agents.models entry needs a unique id.");

                ReasoningEffort? reasoning = null;
                if (!string.IsNullOrWhiteSpace(model.Reasoning))
                    reasoning = CliOptions.ParseReasoning(model.Reasoning);

                if (model.MaxSteps is < 1)
                    throw new ArgumentException($"sub-agents.models[{i}].max-steps must be >= 1.");

                int? contextTokens = null;
                if (!string.IsNullOrWhiteSpace(model.ContextTokens))
                    contextTokens = CliOptions.ParseContextTokens(
                        model.ContextTokens, $"sub-agents.models[{i}].context-tokens");

                int? retainTokens = null;
                if (!string.IsNullOrWhiteSpace(model.RetainTokens))
                    retainTokens = CliOptions.ParseContextTokens(
                        model.RetainTokens, $"sub-agents.models[{i}].retain-tokens");

                models.Add(new ResolvedSubAgentModel(
                    id,
                    modelName,
                    string.IsNullOrWhiteSpace(model.Description) ? null : model.Description.Trim(),
                    reasoning,
                    model.MaxSteps,
                    contextTokens,
                    retainTokens,
                    model.SupportsVision ?? false,
                    hasExplicitId));
            }
        }

        var enabled = cliOverride switch
        {
            false => false,
            true => true,
            null => yaml?.Enabled ?? models.Count > 0
        };

        return new ResolvedSubAgentsConfig(
            enabled,
            maxConcurrent,
            TimeSpan.FromSeconds(defaultTimeoutSeconds),
            TimeSpan.FromSeconds(maxTimeoutSeconds),
            maxSteps,
            models);
    }

    /// <summary>Builds the core <see cref="SubAgentModelInfo"/> catalog from resolved config.</summary>
    internal static IReadOnlyList<SharpCoder.SubAgents.SubAgentModelInfo> BuildModelCatalog(
        ResolvedSubAgentsConfig config)
    {
        return config.Models
            .Select(m => new SharpCoder.SubAgents.SubAgentModelInfo(
                m.Id,
                m.Description,
                m.ContextTokens,
                m.SupportsVision)
            {
                ReasoningEffort = m.ReasoningEffort,
                MaxSteps = m.MaxSteps,
                CompactionRetainTokens = m.RetainTokens
            })
            .ToList();
    }
}