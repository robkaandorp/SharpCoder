using Microsoft.Extensions.AI;
using SharpCoder.Providers;

namespace SharpCoder.Cli;

/// <summary>
/// The model-list operations the CLI needs, behind a seam so tests never touch the network and the
/// existing factory tests keep their behaviour. The production implementation only delegates to
/// <see cref="ChatClientFactory"/>; the CLI holds no provider knowledge of its own.
/// </summary>
internal interface IModelCatalog
{
    /// <summary>Extracts the provider and optional model id using the catalog's default provider when no recognized prefix is given.</summary>
    (string Provider, string? Model) ParseProviderAndModel(string? modelOverride);

    /// <summary>Whether a list request can be made: the provider has a list and its credentials are present.</summary>
    bool CanList(string? provider);

    /// <summary>Whether the user set the provider up (token, key or explicit URL); no I/O.</summary>
    bool IsConfigured(string? provider);

    /// <summary>Scheme, host and port of an Ollama server for messages, or <see langword="null"/>.</summary>
    string? DescribeEndpoint(string? provider);

    /// <summary>The model the provider would use when none is configured.</summary>
    string? GetDefaultModel(string? provider);

    /// <summary>Lists a provider's models (cached unless <paramref name="refresh"/>).</summary>
    Task<IReadOnlyList<ProviderModelInfo>> ListAsync(string? provider, bool refresh, CancellationToken ct);

    /// <summary>Returns one model's detail, or <see langword="null"/> when the list does not contain it.</summary>
    Task<ProviderModelInfo?> GetAsync(string? provider, string model, bool refresh, CancellationToken ct);

    /// <summary>Checks one reasoning level against a model.</summary>
    ReasoningCheck CheckReasoning(string? provider, ProviderModelInfo model, ReasoningEffort? effort);

    /// <summary>The Copilot endpoint the client for <paramref name="model"/> would use; <see langword="null"/> for other providers.</summary>
    CopilotEndpointKind? GetCopilotEndpointKind(string? provider, string model);
}

/// <summary>Production <see cref="IModelCatalog"/> over <see cref="ChatClientFactory"/>.</summary>
internal sealed class ProviderModelCatalogClient : IModelCatalog
{
    public static ProviderModelCatalogClient Instance { get; } = new();

    public (string Provider, string? Model) ParseProviderAndModel(string? modelOverride)
        => ChatClientFactory.ParseProviderAndModel(modelOverride);

    public bool CanList(string? provider) => ChatClientFactory.CanListModels(provider);

    public bool IsConfigured(string? provider) => ChatClientFactory.IsProviderConfigured(provider);

    public string? DescribeEndpoint(string? provider) => ChatClientFactory.DescribeModelListEndpoint(provider);

    public string? GetDefaultModel(string? provider) => ChatClientFactory.GetDefaultModel(provider);

    public Task<IReadOnlyList<ProviderModelInfo>> ListAsync(string? provider, bool refresh, CancellationToken ct)
        => ChatClientFactory.ListModelsAsync(provider, refresh, ct);

    public Task<ProviderModelInfo?> GetAsync(string? provider, string model, bool refresh, CancellationToken ct)
        => ChatClientFactory.GetModelAsync(provider, model, refresh, ct);

    public ReasoningCheck CheckReasoning(string? provider, ProviderModelInfo model, ReasoningEffort? effort)
        => ChatClientFactory.CheckReasoning(provider, model, effort);

    public CopilotEndpointKind? GetCopilotEndpointKind(string? provider, string model)
        => string.Equals(provider, "copilot", StringComparison.OrdinalIgnoreCase)
            ? ChatClientFactory.GetCopilotEndpointKind(model)
            : null;
}

/// <summary>A catalog that offers nothing: used where model lists are not wired (existing test seams).</summary>
internal sealed class NullModelCatalog : IModelCatalog
{
    public static NullModelCatalog Instance { get; } = new();

    public (string Provider, string? Model) ParseProviderAndModel(string? modelOverride)
        => ChatClientFactory.ParseProviderAndModel(modelOverride, defaultProvider: "copilot");

    public bool CanList(string? provider) => false;

    public bool IsConfigured(string? provider) => false;

    public string? DescribeEndpoint(string? provider) => null;

    public string? GetDefaultModel(string? provider) => null;

    public Task<IReadOnlyList<ProviderModelInfo>> ListAsync(string? provider, bool refresh, CancellationToken ct)
        => throw new InvalidOperationException("model lists are not available in this session.");

    public Task<ProviderModelInfo?> GetAsync(string? provider, string model, bool refresh, CancellationToken ct)
        => throw new InvalidOperationException("model lists are not available in this session.");

    public ReasoningCheck CheckReasoning(string? provider, ProviderModelInfo model, ReasoningEffort? effort)
        => new(ReasoningCheckKind.Unknown, null, []);

    public CopilotEndpointKind? GetCopilotEndpointKind(string? provider, string model) => null;
}
