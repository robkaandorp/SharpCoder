using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace SharpCoder.Providers;

/// <summary>
/// Fetches, parses and caches the model lists of the providers that publish one (GitHub Copilot,
/// Ollama cloud and Ollama local), and checks reasoning levels against what a model reports.
/// </summary>
/// <remarks>
/// <para>
/// <b>Untrusted data.</b> A catalog response is remote data: it is size-capped, parsed with
/// optional-everything helpers (an unknown shape degrades to "id only" and never throws), its
/// strings are stripped of terminal-control characters, and an entry whose <c>id</c> contains
/// such characters is dropped instead of being "fixed", because the id must match what the
/// provider expects byte for byte.
/// </para>
/// <para>
/// <b>Own transport.</b> Every request uses its own <see cref="HttpClient"/> (no resilience
/// policy, no retries, no redirects, no diagnostics capture), like
/// <see cref="CopilotEndpointDiscovery"/>. The Copilot token is sent only to the endpoint host
/// that discovery trusts.
/// </para>
/// <para>
/// <b>Cache.</b> In memory, per process, keyed by provider plus a SHA-256 of the credential (or of
/// the Ollama base URL); the raw credential is never stored. Failures are never cached.
/// </para>
/// </remarks>
internal static class ProviderModelCatalog
{
    internal const string CopilotApiVersion = "2025-04-01";
    internal const string GithubRetiredMessage =
        "the github provider (GitHub Models) was retired on 2026-07-30 and has no model list.";

    private const int MaxResponseBytes = 2 * 1024 * 1024;
    private const int MaxEntries = 2000;
    private const int MaxIdLength = 200;
    private const string DefaultOllamaUrl = "http://localhost:11434";
    private const string OllamaCloudUrl = "https://ollama.com";
    private const string JsonMediaType = "application/json";

    private static readonly object SyncRoot = new();
    private static readonly Dictionary<string, ListEntry> ListCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, DetailEntry> DetailCache = new(StringComparer.Ordinal);

    // Endpoint preference per Copilot credential. Deliberately independent of the list TTL: once a
    // catalog has been seen, a model keeps its endpoint for the whole process, so an expired list
    // can never flip the endpoint of an active model.
    private static readonly Dictionary<string, IReadOnlyDictionary<string, CopilotEndpointKind>> CopilotEndpoints =
        new(StringComparer.Ordinal);

    private sealed record ListEntry(DateTimeOffset FetchedAt, IReadOnlyList<ProviderModelInfo> Models);

    private sealed record DetailEntry(DateTimeOffset FetchedAt, ProviderModelInfo Model);

    /// <summary>A fetch failure with a short, credential-free reason; the exception message is that reason.</summary>
    private sealed class CatalogFetchException(string reason, Exception? inner = null, HttpStatusCode? status = null)
        : HttpRequestException(reason, inner, status);

    /// <summary>How long a fetched list is reused.</summary>
    internal static TimeSpan CacheLifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Overall deadline of one request, including reading the body.</summary>
    internal static TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Test seam: the transport handler; <see langword="null"/> means a real, non-redirecting handler.</summary>
    internal static HttpMessageHandler? Handler { get; set; }

    /// <summary>Test seam: the clock used for the cache lifetime.</summary>
    internal static TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>Test seam: forgets every cached list, detail and endpoint preference.</summary>
    internal static void ResetCache()
    {
        lock (SyncRoot)
        {
            ListCache.Clear();
            DetailCache.Clear();
            CopilotEndpoints.Clear();
        }
    }

    internal static string NormalizeProvider(string? provider)
    {
        var resolved = string.IsNullOrWhiteSpace(provider)
            ? ChatClientFactory.ParseProviderAndModel(null).provider
            : provider.Trim().ToLowerInvariant();
        return resolved;
    }

    // ------------------------------------------------------------------ public surface helpers

    internal static bool CanList(string? provider)
    {
        switch (NormalizeProvider(provider))
        {
            case "copilot": return ChatClientFactory.ResolveCopilotToken() is not null;
            case "ollama-cloud": return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OLLAMA_API_KEY"));
            case "ollama-local": return true;
            default: return false;
        }
    }

    /// <summary>
    /// Whether the user has set the provider up: a Copilot token, an <c>OLLAMA_API_KEY</c>, or an explicit
    /// <c>OLLAMA_URL</c>. Unlike <see cref="CanList"/>, a bare local Ollama (default URL) is not "configured".
    /// </summary>
    internal static bool IsConfigured(string? provider)
    {
        switch (NormalizeProvider(provider))
        {
            case "copilot": return ChatClientFactory.ResolveCopilotToken() is not null;
            case "ollama-cloud": return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OLLAMA_API_KEY"));
            case "ollama-local": return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OLLAMA_URL"));
            default: return false;
        }
    }

    /// <summary>Scheme, host and port of the Ollama server; never userinfo, path or query. <see langword="null"/> for Copilot.</summary>
    internal static string? DescribeEndpoint(string? provider)
    {
        switch (NormalizeProvider(provider))
        {
            case "ollama-cloud":
                return OllamaCloudUrl;
            case "ollama-local":
                var uri = TryGetLocalBase();
                return uri is null ? null : $"{uri.Scheme}://{uri.Authority.Split('@')[^1]}";
            default:
                return null;
        }
    }

    internal static async Task<IReadOnlyList<ProviderModelInfo>> ListAsync(
        string? provider, bool refresh, CancellationToken ct)
    {
        try
        {
            return await ListCoreAsync(provider, refresh, ct).ConfigureAwait(false);
        }
        catch (CatalogFetchException ex)
        {
            // The private subclass never leaves this type: callers catch HttpRequestException.
            throw new HttpRequestException(ex.Message, ex.InnerException, ex.StatusCode);
        }
    }

    private static async Task<IReadOnlyList<ProviderModelInfo>> ListCoreAsync(
        string? provider, bool refresh, CancellationToken ct)
    {
        var name = NormalizeProvider(provider);
        var key = ListKey(name);

        if (!refresh && TryGetFresh(ListCache, key, e => e.FetchedAt, out var cached))
            return cached.Models;

        using var request = await BuildListRequestAsync(name, ct).ConfigureAwait(false);
        var body = await SendAsync(request, ct).ConfigureAwait(false);
        var models = name == "copilot" ? ParseCopilot(body) : ParseOllamaTags(body);

        lock (SyncRoot)
        {
            ListCache[key] = new ListEntry(Time.GetUtcNow(), models);
            if (name == "copilot")
                CopilotEndpoints[CredentialKey(ChatClientFactory.ResolveCopilotToken())] = BuildEndpointPreferences(models);
        }

        return models;
    }

    internal static async Task<ProviderModelInfo?> GetAsync(
        string? provider, string model, bool refresh, CancellationToken ct)
    {
        try
        {
            return await GetCoreAsync(provider, model, refresh, ct).ConfigureAwait(false);
        }
        catch (CatalogFetchException ex)
        {
            throw new HttpRequestException(ex.Message, ex.InnerException, ex.StatusCode);
        }
    }

    private static async Task<ProviderModelInfo?> GetCoreAsync(
        string? provider, string model, bool refresh, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        var name = NormalizeProvider(provider);
        var list = await ListCoreAsync(name, refresh, ct).ConfigureAwait(false);
        var entry = ProviderModelInfo.Find(list, name, model);
        if (entry is null || name == "copilot")
            return entry;

        // Ollama: the list carries capabilities only; context length and thinking levels need /api/show.
        var detailKey = DescribeKey(name) + "|" + entry.Id.ToLowerInvariant();
        if (!refresh && TryGetFresh(DetailCache, detailKey, e => e.FetchedAt, out var cached))
            return cached.Model;

        using var request = BuildOllamaShapeRequest(name, "api/show", entry.Id);
        var body = await SendAsync(request, ct).ConfigureAwait(false);
        var detailed = MergeOllamaShow(entry, body);

        lock (SyncRoot)
            DetailCache[detailKey] = new DetailEntry(Time.GetUtcNow(), detailed);
        return detailed;
    }

    // ------------------------------------------------------------------ Copilot endpoint choice

    /// <summary>
    /// The endpoint a Copilot model is sent to: the catalog's choice when it is decisive (exactly one
    /// of <c>/responses</c> and <c>/chat/completions</c> is listed), otherwise the name-based choice.
    /// Never performs I/O.
    /// </summary>
    internal static CopilotEndpointKind GetCopilotEndpointKind(string model, string? token)
    {
        if (!string.IsNullOrWhiteSpace(model) && !string.IsNullOrWhiteSpace(token))
        {
            lock (SyncRoot)
            {
                if (CopilotEndpoints.TryGetValue(CredentialKey(token), out var map)
                    && map.TryGetValue(model.Trim().ToLowerInvariant(), out var kind))
                {
                    return kind;
                }
            }
        }

        return ChatClientFactory.RequiresResponsesEndpoint(model ?? string.Empty)
            ? CopilotEndpointKind.Responses
            : CopilotEndpointKind.ChatCompletions;
    }

    private static Dictionary<string, CopilotEndpointKind> BuildEndpointPreferences(IReadOnlyList<ProviderModelInfo> models)
    {
        var map = new Dictionary<string, CopilotEndpointKind>(StringComparer.Ordinal);
        foreach (var model in models)
        {
            if (!model.IsChat || model.SupportedEndpoints is null)
                continue;

            // ws:/responses is the WebSocket variant; it is never evidence for the HTTP endpoint.
            var responses = model.SupportedEndpoints.Any(e => string.Equals(e, "/responses", StringComparison.OrdinalIgnoreCase));
            var chat = model.SupportedEndpoints.Any(e => string.Equals(e, "/chat/completions", StringComparison.OrdinalIgnoreCase));
            if (responses && !chat)
                map[model.Id.ToLowerInvariant()] = CopilotEndpointKind.Responses;
            else if (chat && !responses)
                map[model.Id.ToLowerInvariant()] = CopilotEndpointKind.ChatCompletions;
        }

        return map;
    }

    // ------------------------------------------------------------------ reasoning check

    /// <summary>The value our <paramref name="effort"/> becomes on the wire for <paramref name="provider"/>.</summary>
    internal static string? WireValue(string provider, ReasoningEffort? effort)
    {
        if (effort is null)
            return null;

        var copilot = provider == "copilot";
        var level = effort.Value;
        if (level == ReasoningEffort.None) return copilot ? "none" : "false";
        if (level == ReasoningEffort.Low) return "low";
        if (level == ReasoningEffort.Medium) return "medium";
        if (level == ReasoningEffort.High) return "high";
        if (level == ReasoningEffort.ExtraHigh) return copilot ? ChatClientFactory.CopilotExtraHighMapping : ChatClientFactory.OllamaExtraHighMapping;
        return level.ToString().ToLowerInvariant();
    }

    internal static ReasoningCheck CheckReasoning(string? provider, ProviderModelInfo model, ReasoningEffort? effort)
    {
        ArgumentNullException.ThrowIfNull(model);
        var name = NormalizeProvider(provider);
        var wire = WireValue(name, effort);
        var info = model.ReasoningInfo;
        IReadOnlyList<string> offered = info.Values;

        // Nothing is requested for the provider default, so there is nothing to warn about.
        if (effort is null)
            return new ReasoningCheck(ReasoningCheckKind.Supported, null, offered);

        switch (info.Reporting)
        {
            case ReasoningReporting.NotSupported:
                return new ReasoningCheck(ReasoningCheckKind.NotSupported, wire, offered);
            case ReasoningReporting.SupportedNoLevels:
                return new ReasoningCheck(ReasoningCheckKind.LevelsNotReported, wire, offered);
            case ReasoningReporting.OnOffOnly:
                return new ReasoningCheck(
                    effort.Value == ReasoningEffort.None ? ReasoningCheckKind.Supported : ReasoningCheckKind.CollapsesToOn,
                    wire, offered);
            case ReasoningReporting.Levels:
                var listed = offered.Any(v => string.Equals(v, wire, StringComparison.OrdinalIgnoreCase));
                return new ReasoningCheck(listed ? ReasoningCheckKind.Supported : ReasoningCheckKind.Unsupported, wire, offered);
            default:
                return new ReasoningCheck(ReasoningCheckKind.Unknown, wire, offered);
        }
    }

    // ------------------------------------------------------------------ requests

    /// <summary>
    /// The cache key of a provider's list, after checking that the provider exists and has its
    /// credentials. Throws the same messages as <see cref="ChatClientFactory.Create"/>.
    /// </summary>
    private static string ListKey(string provider)
    {
        switch (provider)
        {
            case "copilot":
                {
                    var token = ChatClientFactory.ResolveCopilotToken()
                        ?? throw new InvalidOperationException("GH_TOKEN or GITHUB_TOKEN is required for copilot provider");
                    return "copilot|" + CredentialKey(token);
                }

            case "ollama-cloud":
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OLLAMA_API_KEY")))
                    throw new InvalidOperationException("OLLAMA_API_KEY is required for ollama-cloud provider");
                return DescribeKey(provider);

            case "ollama-local":
                return DescribeKey(provider);

            case "github":
                throw new InvalidOperationException(GithubRetiredMessage);

            default:
                throw new InvalidOperationException($"Unknown LLM provider: '{provider}'");
        }
    }

    private static async Task<HttpRequestMessage> BuildListRequestAsync(string provider, CancellationToken ct)
    {
        if (provider != "copilot")
            return BuildOllamaShapeRequest(provider, "api/tags", null);

        var token = ChatClientFactory.ResolveCopilotToken()!;
        var endpoint = await ChatClientFactory.GetCopilotApiEndpointAsync(token, ct).ConfigureAwait(false);
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint, "/models"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Copilot-Integration-Id", ChatClientFactory.CopilotIntegrationId);
        request.Headers.Add("X-GitHub-Api-Version", CopilotApiVersion);
        request.Headers.UserAgent.ParseAdd("SharpCoder");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonMediaType));
        return request;
    }

    private static string DescribeKey(string provider)
    {
        if (provider == "ollama-cloud")
            return "ollama-cloud|" + CredentialKey(Environment.GetEnvironmentVariable("OLLAMA_API_KEY"));
        if (provider == "ollama-local")
            return "ollama-local|" + CredentialKey(Environment.GetEnvironmentVariable("OLLAMA_URL") ?? DefaultOllamaUrl);
        return provider;
    }

    private static Uri? TryGetLocalBase()
    {
        var url = Environment.GetEnvironmentVariable("OLLAMA_URL");
        if (string.IsNullOrWhiteSpace(url))
            url = DefaultOllamaUrl;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return null;
        return uri;
    }

    private static HttpRequestMessage BuildOllamaShapeRequest(string provider, string path, string? showModel)
    {
        Uri baseUri;
        string? apiKey = null;
        if (provider == "ollama-cloud")
        {
            baseUri = new Uri(OllamaCloudUrl);
            apiKey = Environment.GetEnvironmentVariable("OLLAMA_API_KEY");
        }
        else
        {
            baseUri = TryGetLocalBase()
                ?? throw new InvalidOperationException("OLLAMA_URL must be an absolute http or https URL");
        }

        var text = baseUri.AbsoluteUri;
        if (!text.EndsWith('/'))
            text += "/";

        var request = new HttpRequestMessage(showModel is null ? HttpMethod.Get : HttpMethod.Post, new Uri(new Uri(text), path));
        if (showModel is not null)
        {
            request.Content = new StringContent(
                JsonSerializer.Serialize(new Dictionary<string, string> { ["model"] = showModel }),
                Encoding.UTF8, JsonMediaType);
        }

        if (!string.IsNullOrEmpty(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonMediaType));
        return request;
    }

    private static async Task<string> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var injected = Handler;
        using var client = injected is null
            ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = true }, disposeHandler: true)
            : new HttpClient(injected, disposeHandler: false);
        client.Timeout = Timeout.InfiniteTimeSpan;

        // One deadline for headers and body together; HttpClient.Timeout alone ends at the headers.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestTimeout);

        try
        {
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                throw new CatalogFetchException($"HTTP {(int)response.StatusCode}", null, response.StatusCode);

            if (response.Content.Headers.ContentLength is > MaxResponseBytes)
                throw new CatalogFetchException("response too large");

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, cts.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxResponseBytes)
                    throw new CatalogFetchException("response too large");
                buffer.Write(chunk, 0, read);
            }

            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"timed out after {RequestTimeout.TotalSeconds:0.##} s");
        }
        catch (CatalogFetchException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new CatalogFetchException(DescribeNetworkFailure(ex), ex);
        }
    }

    private static string DescribeNetworkFailure(HttpRequestException ex)
    {
        for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is SocketException socket)
            {
                return socket.SocketErrorCode switch
                {
                    SocketError.ConnectionRefused => "connection refused",
                    SocketError.HostNotFound or SocketError.NoData => "host not found",
                    SocketError.TimedOut => "connection timed out",
                    _ => "connection failed",
                };
            }
        }

        return ex.HttpRequestError == HttpRequestError.NameResolutionError ? "host not found" : "connection failed";
    }

    private static bool TryGetFresh<T>(Dictionary<string, T> cache, string key, Func<T, DateTimeOffset> at, out T entry)
    {
        lock (SyncRoot)
        {
            if (cache.TryGetValue(key, out var found) && Time.GetUtcNow() - at(found) < CacheLifetime)
            {
                entry = found;
                return true;
            }
        }

        entry = default!;
        return false;
    }

    private static string CredentialKey(string? secret)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret ?? string.Empty)));

    // ------------------------------------------------------------------ parsing: Copilot

    internal static IReadOnlyList<ProviderModelInfo> ParseCopilot(string json)
    {
        using var doc = ParseDocument(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
        {
            throw new CatalogFetchException("unrecognised response");
        }

        var result = new List<ProviderModelInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in data.EnumerateArray())
        {
            if (result.Count >= MaxEntries)
                break;
            if (item.ValueKind != JsonValueKind.Object || !TryReadId(item, "id", out var id) || !seen.Add(id))
                continue;

            var caps = Obj(item, "capabilities");
            var limits = caps is { } c ? Obj(c, "limits") : null;
            var supports = caps is { } c2 ? Obj(c2, "supports") : null;
            var type = caps is { } c3 ? Text(c3, "type", 32) : null;

            var effort = supports is { } s ? Strings(s, "reasoning_effort", 32) : null;
            var capabilities = new List<string>();
            if (supports is { } s2)
            {
                if (Bool(s2, "tool_calls") == true) capabilities.Add("tools");
                if (Bool(s2, "vision") == true) capabilities.Add("vision");
                if (effort is { Count: > 0 }) capabilities.Add("thinking");
            }

            ProviderReasoningInfo reasoning;
            var chat = type is null || string.Equals(type, "chat", StringComparison.OrdinalIgnoreCase);
            if (effort is { Count: > 0 })
                reasoning = new ProviderReasoningInfo(ReasoningReporting.Levels, effort,
                    effort.Any(v => string.Equals(v, "none", StringComparison.OrdinalIgnoreCase)));
            else if (chat && supports is not null)
                reasoning = new ProviderReasoningInfo(ReasoningReporting.NotSupported, []);
            else
                reasoning = ProviderReasoningInfo.Unknown;

            result.Add(new ProviderModelInfo(
                id,
                Text(item, "name", 100),
                limits is { } l ? Int(l, "max_context_window_tokens") : null,
                limits is { } l2 ? Int(l2, "max_prompt_tokens") : null,
                limits is { } l3 ? Int(l3, "max_output_tokens") : null,
                reasoning,
                capabilities,
                supports is { } s3 ? Bool(s3, "tool_calls") : null,
                Bool(item, "preview"),
                type,
                Strings(item, "supported_endpoints", 64),
                Hidden: Bool(item, "model_picker_enabled") == false,
                Vendor: Text(item, "vendor", 64)));
        }

        return result;
    }

    // ------------------------------------------------------------------ parsing: Ollama

    internal static IReadOnlyList<ProviderModelInfo> ParseOllamaTags(string json)
    {
        using var doc = ParseDocument(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("models", out var models)
            || models.ValueKind != JsonValueKind.Array)
        {
            throw new CatalogFetchException("unrecognised response");
        }

        var result = new List<ProviderModelInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in models.EnumerateArray())
        {
            if (result.Count >= MaxEntries)
                break;
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            if (!TryReadId(item, "name", out var id) && !TryReadId(item, "model", out id))
                continue;
            if (!seen.Add(id))
                continue;

            // A list entry without a capabilities field is unknown, not known to lack anything.
            var capabilities = Strings(item, "capabilities", 32);
            result.Add(ApplyOllamaCapabilities(new ProviderModelInfo(id), capabilities));
        }

        return result;
    }

    private static ProviderModelInfo ApplyOllamaCapabilities(ProviderModelInfo model, List<string>? capabilities)
    {
        if (capabilities is null)
            return model;

        var thinks = capabilities.Contains("thinking", StringComparer.OrdinalIgnoreCase);
        return model with
        {
            Capabilities = capabilities,
            SupportsTools = capabilities.Contains("tools", StringComparer.OrdinalIgnoreCase),
            Type = capabilities.Contains("decision", StringComparer.OrdinalIgnoreCase) ? "decision" : "chat",
            Reasoning = new ProviderReasoningInfo(
                thinks ? ReasoningReporting.SupportedNoLevels : ReasoningReporting.NotSupported, []),
        };
    }

    internal static ProviderModelInfo MergeOllamaShow(ProviderModelInfo listEntry, string json)
    {
        using var doc = ParseDocument(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new CatalogFetchException("unrecognised response");

        var merged = listEntry;
        var showCaps = Strings(root, "capabilities", 32);
        if (showCaps is not null)
            merged = ApplyOllamaCapabilities(merged, showCaps);

        // Context length: the key is prefixed by the architecture ("gptoss.context_length").
        int? context = null;
        if (Obj(root, "model_info") is { } info)
        {
            foreach (var property in info.EnumerateObject())
            {
                if (property.Name.EndsWith(".context_length", StringComparison.Ordinal)
                    && property.Value.ValueKind == JsonValueKind.Number
                    && property.Value.TryGetInt64(out var value)
                    && value is > 0 and <= int.MaxValue)
                {
                    context = (int)value;
                    break;
                }
            }
        }

        var thinks = merged.Reasoning is { Reporting: ReasoningReporting.SupportedNoLevels or ReasoningReporting.Levels or ReasoningReporting.OnOffOnly };
        ProviderReasoningInfo? reasoning = merged.Reasoning;
        if (Obj(root, "thinking") is { } thinking && thinking.TryGetProperty("values", out var values)
            && values.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>();
            foreach (var v in values.EnumerateArray())
            {
                var text = v.ValueKind switch
                {
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.String => Sanitize(v.GetString(), 32),
                    _ => null,
                };
                if (!string.IsNullOrEmpty(text) && list.Count < 16)
                    list.Add(text);
            }

            // A thinking object proves the model thinks, even when the list entry carried no capabilities.
            if (list.Count > 0 && (thinks || merged.Capabilities is null))
            {
                var onOff = list.All(v => v is "true" or "false");
                reasoning = new ProviderReasoningInfo(
                    onOff ? ReasoningReporting.OnOffOnly : ReasoningReporting.Levels,
                    list,
                    list.Contains("false"),
                    Text(thinking, "default", 32));
            }
        }

        return merged with { ContextWindowTokens = context ?? merged.ContextWindowTokens, Reasoning = reasoning };
    }

    // ------------------------------------------------------------------ JSON helpers

    private static JsonDocument ParseDocument(string json)
    {
        try
        {
            return JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException)
        {
            throw new CatalogFetchException("unrecognised response");
        }
    }

    private static JsonElement? Obj(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object
           && parent.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.Object ? value : null;

    private static bool? Bool(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value)
            ? value.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null }
            : null;

    private static int? Int(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object
           && parent.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetInt64(out var number)
           && number is > 0 and <= int.MaxValue ? (int)number : null;

    private static string? Text(JsonElement parent, string name, int maxLength)
        => parent.ValueKind == JsonValueKind.Object
           && parent.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.String
            ? Sanitize(value.GetString(), maxLength) is { Length: > 0 } text ? text : null
            : null;

    private static List<string>? Strings(JsonElement parent, string name, int maxLength)
    {
        if (parent.ValueKind != JsonValueKind.Object
            || !parent.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || list.Count >= 32)
                continue;
            if (Sanitize(item.GetString(), maxLength) is { Length: > 0 } text)
                list.Add(text);
        }

        return list;
    }

    private static bool TryReadId(JsonElement item, string name, out string id)
    {
        id = string.Empty;
        if (!item.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return false;

        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxIdLength || text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || IsFormat(c)))
            return false;

        id = text;
        return true;
    }

    private static bool IsFormat(char c)
        => char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format
            or System.Globalization.UnicodeCategory.LineSeparator
            or System.Globalization.UnicodeCategory.ParagraphSeparator;

    /// <summary>Removes terminal-control and bidi/format characters and caps the length.</summary>
    internal static string Sanitize(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var builder = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var c in value)
        {
            if (char.IsControl(c) || IsFormat(c))
                continue;
            builder.Append(c);
            if (builder.Length >= maxLength)
                break;
        }

        return builder.ToString().Trim();
    }
}
