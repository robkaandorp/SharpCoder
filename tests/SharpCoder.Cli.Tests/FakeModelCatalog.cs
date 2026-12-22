using Microsoft.Extensions.AI;
using SharpCoder.Providers;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// A scripted <see cref="IModelCatalog"/>: lists and details come from dictionaries, failures and hangs
/// can be injected, and every call is recorded in order. Never touches the network.
/// </summary>
internal sealed class FakeModelCatalog : IModelCatalog
{
    private readonly List<string> _calls = [];

    public Dictionary<string, IReadOnlyList<ProviderModelInfo>> Lists { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, Exception> ListFailures { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Detail overrides by <c>provider/id</c>; otherwise the list entry is returned (like Copilot).</summary>
    public Dictionary<string, ProviderModelInfo> Details { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Exception? DetailFailure { get; set; }

    public HashSet<string> Credentialed { get; } = new(["copilot", "ollama-cloud", "ollama-local"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Providers the user "set up" (token, key or URL); defaults to all three.</summary>
    public HashSet<string> Configured { get; } = new(["copilot", "ollama-cloud", "ollama-local"], StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> Defaults { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["copilot"] = "claude-sonnet-4.6",
        ["ollama-cloud"] = "gpt-oss:120b",
        ["ollama-local"] = "llama3",
        ["mistral"] = "mistral-5-flash",
    };

    public string? MistralEndpoint { get; set; } = "https://api.mistral.ai";

    public string? LocalEndpoint { get; set; } = "http://localhost:11434";

    /// <summary>Default provider used when a model string carries no recognized provider prefix (never reads process env).</summary>
    public string DefaultProvider { get; set; } = "copilot";

    public Dictionary<string, CopilotEndpointKind> EndpointKinds { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When set, the list call never completes unless the token is cancelled.</summary>
    public bool HangList { get; set; }

    /// <summary>When set, the list call ignores cancellation completely (a misbehaving catalog).</summary>
    public bool HangListIgnoringCancellation { get; set; }

    public Action<string>? OnCall { get; set; }

    public IReadOnlyList<string> Calls => _calls;

    public int ListCalls => _calls.Count(c => c.StartsWith("list:", StringComparison.Ordinal));

    public (string Provider, string? Model) ParseProviderAndModel(string? modelOverride)
        => ChatClientFactory.ParseProviderAndModel(modelOverride, DefaultProvider);

    public bool CanList(string? provider) => provider is not null && Credentialed.Contains(provider);

    public bool IsConfigured(string? provider) => provider is not null && Configured.Contains(provider);

    public string? DescribeEndpoint(string? provider)
        => string.Equals(provider, "ollama-cloud", StringComparison.OrdinalIgnoreCase) ? "https://ollama.com"
            : string.Equals(provider, "ollama-local", StringComparison.OrdinalIgnoreCase) ? LocalEndpoint
            : string.Equals(provider, "mistral", StringComparison.OrdinalIgnoreCase) ? MistralEndpoint
            : null;

    public string? GetDefaultModel(string? provider) => provider is not null && Defaults.TryGetValue(provider, out var m) ? m : null;

    public async Task<IReadOnlyList<ProviderModelInfo>> ListAsync(string? provider, bool refresh, CancellationToken ct)
    {
        var key = provider ?? "?";
        Record($"list:{key}{(refresh ? ":refresh" : string.Empty)}");
        if (HangListIgnoringCancellation)
            await new TaskCompletionSource().Task;
        if (HangList)
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        ct.ThrowIfCancellationRequested();
        if (ListFailures.TryGetValue(key, out var failure))
            throw failure;
        return Lists.TryGetValue(key, out var list) ? list : throw new InvalidOperationException($"no list scripted for {key}");
    }

    public Task<ProviderModelInfo?> GetAsync(string? provider, string model, bool refresh, CancellationToken ct)
    {
        Record($"get:{provider}/{model}");
        ct.ThrowIfCancellationRequested();
        if (DetailFailure is { } failure)
            throw failure;
        if (Details.TryGetValue($"{provider}/{model}", out var detail))
            return Task.FromResult<ProviderModelInfo?>(detail);
        var list = Lists.TryGetValue(provider ?? "?", out var l) ? l : [];
        return Task.FromResult(ProviderModelInfo.Find(list, provider, model));
    }

    public ReasoningCheck CheckReasoning(string? provider, ProviderModelInfo model, ReasoningEffort? effort)
        => ChatClientFactory.CheckReasoning(provider, model, effort);

    public CopilotEndpointKind? GetCopilotEndpointKind(string? provider, string model)
    {
        if (!string.Equals(provider, "copilot", StringComparison.OrdinalIgnoreCase))
            return null;
        return EndpointKinds.TryGetValue(model, out var kind) ? kind : CopilotEndpointKind.ChatCompletions;
    }

    private void Record(string call)
    {
        _calls.Add(call);
        OnCall?.Invoke(call);
    }

    // ------------------------------------------------------------ builders

    public static ProviderModelInfo Chat(
        string id, bool hidden = false, int? context = null, int? prompt = null, bool? tools = true,
        ProviderReasoningInfo? reasoning = null, bool preview = false, string? vendor = null)
        => new(id, null, context, prompt, null, reasoning ?? ProviderReasoningInfo.Unknown,
            tools == true ? ["tools"] : [], tools, preview ? true : null, "chat", null, hidden, vendor);

    public static ProviderModelInfo OfType(string id, string type) => new(id, Type: type);

    public static ProviderReasoningInfo Levels(params string[] values)
        => new(ReasoningReporting.Levels, values, values.Contains("none") || values.Contains("false"));

    public static ProviderReasoningInfo OnOff() => new(ReasoningReporting.OnOffOnly, ["false", "true"], true);

    public static ProviderReasoningInfo NotSupported() => new(ReasoningReporting.NotSupported, []);

    public static ProviderReasoningInfo NoLevels() => new(ReasoningReporting.SupportedNoLevels, []);
}
