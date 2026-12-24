using Microsoft.Extensions.AI;

namespace SharpCoder.Providers;

/// <summary>
/// What a model provider reports about one model in its catalog. Every field except
/// <see cref="Id"/> is optional: the catalog response is untrusted, optional-everything data and
/// a missing field simply stays <see langword="null"/> (or empty).
/// </summary>
/// <param name="Id">Exactly what the chat client needs as the model name; never the dated <c>version</c>.</param>
/// <param name="DisplayName">Human-readable name, sanitized of control characters.</param>
/// <param name="ContextWindowTokens">Total context window, when the provider reports it.</param>
/// <param name="MaxPromptTokens">Usable input budget (GitHub Copilot only); can be lower than the window.</param>
/// <param name="MaxOutputTokens">Output limit, when reported.</param>
/// <param name="Reasoning">The reasoning levels the provider reports.</param>
/// <param name="Capabilities">Capability words such as <c>tools</c>, <c>vision</c>, <c>thinking</c>; empty when none were reported.</param>
/// <param name="SupportsTools">Whether tool calling is reported as supported; <see langword="null"/> when the provider said nothing.</param>
/// <param name="Preview">Whether the provider marks the model as a preview.</param>
/// <param name="Type">
/// The model kind: <c>chat</c>, <c>embeddings</c>, <c>decision</c>, <c>image</c>, … or <see langword="null"/>
/// when not reported. Only <see cref="IsChat"/> models can be used with <c>/model</c>.
/// </param>
/// <param name="SupportedEndpoints">API paths the model accepts (GitHub Copilot only); <see langword="null"/> when not reported.</param>
/// <param name="Hidden">GitHub Copilot <c>model_picker_enabled == false</c>: valid, but not offered in the model picker.</param>
/// <param name="Vendor">Who provides the model, as the provider reports it (GitHub Copilot: <c>Anthropic</c>, <c>OpenAI</c>, <c>Google</c>, …); <see langword="null"/> when not reported (Ollama).</param>
public sealed record ProviderModelInfo(
    string Id,
    string? DisplayName = null,
    int? ContextWindowTokens = null,
    int? MaxPromptTokens = null,
    int? MaxOutputTokens = null,
    ProviderReasoningInfo? Reasoning = null,
    IReadOnlyList<string>? Capabilities = null,
    bool? SupportsTools = null,
    bool? Preview = null,
    string? Type = null,
    IReadOnlyList<string>? SupportedEndpoints = null,
    bool Hidden = false,
    string? Vendor = null)
{
    /// <summary>The reasoning information; never <see langword="null"/>.</summary>
    public ProviderReasoningInfo ReasoningInfo => Reasoning ?? ProviderReasoningInfo.Unknown;

    /// <summary>The reported capabilities; never <see langword="null"/>.</summary>
    public IReadOnlyList<string> CapabilityList => Capabilities ?? [];

    /// <summary>
    /// Structured vision/image/PDF capabilities and limits reported by the provider, or
    /// <see langword="null"/> when the catalog carried no media metadata.
    /// </summary>
    public ProviderMediaCapabilities? Media { get; init; }

    private static readonly HashSet<string> StandardImageMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/gif",
        "image/webp",
    };

    /// <summary>
    /// <see langword="true"/> only when the provider catalog explicitly advertises
    /// <c>application/pdf</c> in <see cref="ProviderMediaCapabilities.SupportedMediaTypes"/>.
    /// </summary>
    public bool ExplicitlySupportsPdf =>
        Media?.SupportedMediaTypes is { Count: > 0 } types &&
        types.Any(t => string.Equals(t, "application/pdf", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Evaluates whether the model supports the given IANA media type. PDFs and HEIC/HEIF fail closed:
    /// <c>application/pdf</c>, <c>image/heic</c>, and <c>image/heif</c> return
    /// <see cref="MediaSupportLevel.Unsupported"/> unless explicitly listed in
    /// <see cref="ProviderMediaCapabilities.SupportedMediaTypes"/>. Standard images return
    /// <see cref="MediaSupportLevel.Unknown"/> when the catalog carried no vision metadata, and
    /// <see cref="MediaSupportLevel.Unsupported"/> when the catalog proves vision is unavailable or
    /// excludes the specific MIME type. Non-image, non-PDF types return
    /// <see cref="MediaSupportLevel.Unsupported"/>.
    /// </summary>
    public MediaSupportLevel EvaluateMediaSupport(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
            return MediaSupportLevel.Unknown;

        var span = mediaType.AsSpan().Trim();
        var semi = span.IndexOf(';');
        if (semi >= 0)
            span = span[..semi].Trim();
        if (span.Length == 0)
            return MediaSupportLevel.Unknown;

        var normalized = span.ToString().ToLowerInvariant();
        if (normalized == "application/pdf")
            return ExplicitlySupportsPdf ? MediaSupportLevel.Supported : MediaSupportLevel.Unsupported;

        if (!normalized.StartsWith("image/", StringComparison.Ordinal))
            return MediaSupportLevel.Unsupported;

        // HEIC/HEIF are only supported by a small subset of models (e.g. Gemini) and must be
        // explicitly advertised in SupportedMediaTypes rather than falling through to Unknown.
        if (normalized is "image/heic" or "image/heif")
        {
            return Media?.SupportedMediaTypes is { Count: > 0 } explicitTypes &&
                   explicitTypes.Any(t => string.Equals(t, normalized, StringComparison.OrdinalIgnoreCase))
                ? MediaSupportLevel.Supported
                : MediaSupportLevel.Unsupported;
        }

        if (Media is not { } media)
            return MediaSupportLevel.Unknown;

        if (media.SupportsVision == false)
            return MediaSupportLevel.Unsupported;

        if (media.SupportedMediaTypes is { Count: > 0 } supportedTypes)
        {
            return supportedTypes.Any(t => string.Equals(t, normalized, StringComparison.OrdinalIgnoreCase))
                ? MediaSupportLevel.Supported
                : MediaSupportLevel.Unsupported;
        }

        if (media.SupportsVision == true)
            return StandardImageMediaTypes.Contains(normalized)
                ? MediaSupportLevel.Supported
                : MediaSupportLevel.Unknown;

        return MediaSupportLevel.Unknown;
    }

    /// <summary>
    /// <see langword="true"/> when the model can be used for chat: the provider reports type
    /// <c>chat</c>, or reports no type at all.
    /// </summary>
    public bool IsChat => Type is null || string.Equals(Type, "chat", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Finds <paramref name="model"/> in <paramref name="models"/> the way every model check does:
    /// exact ordinal match for Mistral (whose wire IDs are case-sensitive), case-insensitive on
    /// <see cref="Id"/> for Copilot and Ollama, and for the Ollama providers a missing tag equals
    /// <c>:latest</c> (<c>llama3</c> matches <c>llama3:latest</c>).
    /// </summary>
    /// <param name="models">The fetched list.</param>
    /// <param name="provider">The provider the list belongs to (<c>copilot</c>, <c>ollama-cloud</c>, <c>ollama-local</c>, <c>mistral</c>).</param>
    /// <param name="model">The id to look for, without a provider prefix.</param>
    /// <returns>The entry, or <see langword="null"/> when the list does not contain the model.</returns>
    public static ProviderModelInfo? Find(IReadOnlyList<ProviderModelInfo> models, string? provider, string? model)
    {
        ArgumentNullException.ThrowIfNull(models);
        if (string.IsNullOrWhiteSpace(model))
            return null;

        var mistral = string.Equals(provider, "mistral", StringComparison.OrdinalIgnoreCase);
        var ollama = !mistral && provider is not null && provider.StartsWith("ollama", StringComparison.OrdinalIgnoreCase);
        var comparison = mistral ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var wanted = Canonical(model.Trim(), ollama);
        foreach (var entry in models)
        {
            if (string.Equals(Canonical(entry.Id, ollama), wanted, comparison))
                return entry;
        }

        return null;
    }

    private static string Canonical(string id, bool ollama)
    {
        if (!ollama)
            return id;
        return id.EndsWith(":latest", StringComparison.OrdinalIgnoreCase) ? id[..^":latest".Length] : id;
    }
}

/// <summary>The reasoning levels a provider reports for one model, as the provider spells them.</summary>
/// <param name="Reporting">What the provider said about reasoning support.</param>
/// <param name="Values">The wire values as reported (for example <c>low</c>, <c>high</c>, <c>false</c>); empty when none.</param>
/// <param name="CanDisable">Ollama <c>false</c> / Copilot <c>none</c> is listed.</param>
/// <param name="Default">The provider's default level, when reported.</param>
public sealed record ProviderReasoningInfo(
    ReasoningReporting Reporting,
    IReadOnlyList<string> Values,
    bool CanDisable = false,
    string? Default = null)
{
    /// <summary>Nothing is known about the model's reasoning support.</summary>
    public static ProviderReasoningInfo Unknown { get; } = new(ReasoningReporting.Unknown, []);
}

/// <summary>What a provider reported about a model's reasoning support.</summary>
public enum ReasoningReporting
{
    /// <summary>The entry carried no information at all (no capability data); nothing can be concluded.</summary>
    Unknown = 0,

    /// <summary>Copilot chat entry without <c>reasoning_effort</c>; Ollama capabilities lack <c>thinking</c>.</summary>
    NotSupported,

    /// <summary>Ollama capability <c>thinking</c> but no <c>thinking</c> object in <c>/api/show</c> (or not loaded yet).</summary>
    SupportedNoLevels,

    /// <summary>An explicit list of values.</summary>
    Levels,

    /// <summary>Ollama <c>[false, true]</c>: thinking can only be switched on or off.</summary>
    OnOffOnly,
}

/// <summary>The outcome of checking one of our reasoning levels against a model (see <c>ChatClientFactory.CheckReasoning</c>).</summary>
public enum ReasoningCheckKind
{
    /// <summary>The wire value is listed (or nothing was requested).</summary>
    Supported,

    /// <summary>Levels were reported and the wire value is not among them.</summary>
    Unsupported,

    /// <summary>An on/off-only model; every level other than <c>none</c> is sent as "on".</summary>
    CollapsesToOn,

    /// <summary>The provider reports no reasoning support at all for the model.</summary>
    NotSupported,

    /// <summary>The model thinks, but the provider gives no level list.</summary>
    LevelsNotReported,

    /// <summary>Nothing is known (detail missing or could not be fetched); callers print nothing.</summary>
    Unknown,
}

/// <summary>Result of <c>ChatClientFactory.CheckReasoning</c>.</summary>
/// <param name="Kind">The outcome.</param>
/// <param name="WireValue">The value that would be sent to the provider for the requested level.</param>
/// <param name="Offered">The values the provider reported; empty when none.</param>
public sealed record ReasoningCheck(ReasoningCheckKind Kind, string? WireValue, IReadOnlyList<string> Offered);

/// <summary>Structured vision/image/PDF capabilities and limits reported for one model.</summary>
/// <param name="SupportsVision">
/// Whether vision is supported: <see langword="true"/> when advertised, <see langword="false"/> when
/// reported capabilities exclude vision, or <see langword="null"/> when unknown.
/// </param>
/// <param name="SupportedMediaTypes">Normalized lowercase IANA media types advertised by the provider, or <see langword="null"/> when not listed.</param>
/// <param name="MaxPromptImages">Maximum number of images allowed per prompt, when reported.</param>
/// <param name="MaxPromptImageSizeBytes">Maximum per-image payload size in bytes, when reported.</param>
public sealed record ProviderMediaCapabilities(
    bool? SupportsVision = null,
    IReadOnlyList<string>? SupportedMediaTypes = null,
    int? MaxPromptImages = null,
    long? MaxPromptImageSizeBytes = null);

/// <summary>Result of evaluating whether a model supports a given attachment media type.</summary>
public enum MediaSupportLevel
{
    /// <summary>The provider catalog carried no decisive metadata for this media type.</summary>
    Unknown = 0,

    /// <summary>The provider catalog indicates this media type is supported.</summary>
    Supported,

    /// <summary>The provider catalog excludes this media type (or PDF support was not explicitly advertised).</summary>
    Unsupported,
}

/// <summary>Which GitHub Copilot HTTP endpoint a model is sent to.</summary>
public enum CopilotEndpointKind
{
    /// <summary><c>/chat/completions</c>.</summary>
    ChatCompletions,

    /// <summary><c>/responses</c>.</summary>
    Responses,
}
