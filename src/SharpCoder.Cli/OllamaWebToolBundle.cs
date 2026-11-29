using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;
using SharpCoder.Providers.Web;

namespace SharpCoder.Cli;

/// <summary>
/// Host wiring for the optional model-facing <c>web_search</c> / <c>web_fetch</c> tools. The
/// Providers package deliberately owns no ambient configuration: the CLI supplies the endpoint,
/// credential accessor, HTTP client and mandatory output transform, and owns their lifetime.
/// </summary>
internal sealed class OllamaWebToolBundle : IDisposable
{
    /// <summary>Bearer credential variable used by both the Ollama chat provider and its web API.</summary>
    internal const string ApiKeyVariable = "OLLAMA_API_KEY";

    /// <summary>Environment variable that can point the web tools at an absolute HTTPS backend.</summary>
    internal const string BaseUriVariable = "OLLAMA_WEB_URL";

    /// <summary>Public Ollama web API host. The transport resolves the two API paths beneath it.</summary>
    internal static Uri DefaultBaseUri { get; } = new("https://ollama.com/");

    private readonly HttpClient _httpClient;

    private OllamaWebToolBundle(HttpClient httpClient, IReadOnlyList<AITool> tools)
    {
        _httpClient = httpClient;
        Tools = tools;
    }

    /// <summary>The two model-visible tools, in deterministic search/fetch order.</summary>
    public IReadOnlyList<AITool> Tools { get; }

    /// <summary>
    /// Creates the tools. <paramref name="credentialAccessor"/> is invoked once per tool call so a
    /// rotated key is picked up and a removed key fails closed without sending a request.
    /// </summary>
    /// <param name="credentialAccessor">Host-supplied credential reader.</param>
    /// <param name="baseUri">Host-selected absolute HTTPS backend base URI. An invalid value fails here.</param>
    /// <param name="handler">Optional test seam; production uses a redirect-disabled socket handler.</param>
    public static OllamaWebToolBundle Create(
        Func<string?> credentialAccessor,
        Uri baseUri,
        HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(credentialAccessor);
        baseUri = CanonicalizeBaseUri(baseUri);

        // A request-scoped Authorization header must never follow a redirect to another host. The
        // library's own deadline covers send through the final body read, so HttpClient.Timeout
        // is left infinite rather than competing with it.
        var httpClient = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        try
        {
            var client = new OllamaWebClient(new OllamaWebClientOptions
            {
                BaseUri = baseUri,
                HttpClient = httpClient,
                CredentialAccessor = credentialAccessor,
            });
            var tools = new OllamaWebTools(client, new OllamaWebToolsOptions
            {
                OutputTransform = WebToolOutputTransform.ApplyAsync,
            });
            return new OllamaWebToolBundle(httpClient, tools.Tools);
        }
        catch
        {
            httpClient.Dispose();
            throw;
        }
    }

    public void Dispose() => _httpClient.Dispose();

    /// <summary>
    /// Validates host-selected configuration and rebuilds it from parsed authority/path components,
    /// so parser-discarded characters in <c>OriginalString</c> cannot become request destination or
    /// display characters. The transport independently validates the resulting URI at construction.
    /// </summary>
    private static Uri CanonicalizeBaseUri(Uri baseUri)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        if (!baseUri.IsAbsoluteUri ||
            !string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !baseUri.OriginalString.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            baseUri.UserInfo.Length != 0 ||
            baseUri.GetComponents(UriComponents.UserInfo | UriComponents.Host | UriComponents.Port,
                UriFormat.UriEscaped).Contains('@', StringComparison.Ordinal) ||
            baseUri.Query.Length != 0 ||
            baseUri.Fragment.Length != 0)
        {
            throw new ArgumentException(
                $"{BaseUriVariable} must be an absolute HTTPS URL with no user info, query or fragment.");
        }

        var host = baseUri.HostNameType == UriHostNameType.IPv6
            ? "[" + baseUri.DnsSafeHost + "]"
            : baseUri.DnsSafeHost;
        var authority = host + (baseUri.IsDefaultPort
            ? string.Empty
            : ":" + baseUri.Port.ToString(CultureInfo.InvariantCulture));
        var prefix = baseUri.GetComponents(UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');
        if (prefix.Length != 0) prefix += "/";
        var canonical = new Uri("https://" + authority + "/" + prefix, UriKind.Absolute);
        if (!string.Equals(baseUri.DnsSafeHost, canonical.DnsSafeHost, StringComparison.Ordinal) ||
            !string.Equals(baseUri.IdnHost, canonical.IdnHost, StringComparison.Ordinal) ||
            baseUri.Port != canonical.Port)
        {
            throw new ArgumentException($"{BaseUriVariable} authority cannot be preserved safely.");
        }
        return canonical;
    }
}

/// <summary>
/// The CLI's mandatory web-tool output transform. Remote content is untrusted data: strip C0/C1
/// control characters (notably terminal escape sequences) from every model-visible field before
/// the Providers renderer applies its logical-line and UTF-8 byte caps. Ordinary tabs and line
/// breaks are preserved; no dynamic text is added and no field is logged.
/// </summary>
internal static class WebToolOutputTransform
{
    /// <summary>
    /// Returns a sanitized field. Caller cancellation propagates; a <c>null</c> result is treated
    /// by the adapter as a transform fault and replaced with a fixed safe message.
    /// </summary>
    public static Task<string?> ApplyAsync(string value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (value.Length == 0) return Task.FromResult<string?>(value);

        StringBuilder? builder = null;
        var segmentStart = 0;
        for (var index = 0; index < value.Length; index++)
        {
            if ((index & 0x3FF) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (IsAllowed(value[index])) continue;

            // Allocate only on a field that actually contains a control character. Clean runs are
            // appended in bulk, so a large field does not turn into per-character appends.
            builder ??= new StringBuilder(Math.Min(value.Length, 4096));
            builder.Append(value, segmentStart, index - segmentStart);
            segmentStart = index + 1;
        }

        if (builder is not null)
            builder.Append(value, segmentStart, value.Length - segmentStart);

        // Preserve the caller's token through the whole scan (a huge field is bounded by the
        // transport's 1 MiB response cap, but cancellation should still win promptly).
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<string?>(builder is null ? value : builder.ToString());
    }

    // UnicodeCategory.Control is exactly C0, DEL and C1; surrogate pairs, formatting characters
    // and ordinary non-ASCII text are retained. ESC (0x1B) is therefore always removed.
    private static bool IsAllowed(char character) =>
        character is '\t' or '\n' or '\r' || !char.IsControl(character);
}
