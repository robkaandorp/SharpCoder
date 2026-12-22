using System.Collections.Frozen;

namespace SharpCoder.Providers;

/// <summary>
/// Validates and normalizes the Mistral API endpoint from <c>MISTRAL_API_URL</c>.
/// Only official verified HTTPS Mistral API hosts are allowed; any invalid value fails closed.
/// </summary>
internal static class MistralEndpoint
{
    internal const string EnvironmentVariable = "MISTRAL_API_URL";
    internal const string DefaultOrigin = "https://api.mistral.ai";

    private const string AllowedHostsDisplay =
        "https://api.mistral.ai, https://api.eu.mistral.ai, or https://api.us.mistral.ai";

    private static readonly FrozenSet<string> AllowedHosts = new[]
    {
        "api.mistral.ai",
        "api.eu.mistral.ai",
        "api.us.mistral.ai",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal readonly record struct ResolvedEndpoint(
        string NormalizedOrigin,
        Uri ResponsesApiBaseUri,
        Uri ModelsListUri);

    /// <summary>
    /// Resolves and validates <c>MISTRAL_API_URL</c> (defaulting to <c>https://api.mistral.ai</c>
    /// when unset or whitespace). Throws <see cref="InvalidOperationException"/> when invalid.
    /// </summary>
    internal static ResolvedEndpoint Resolve() => ResolveValue(Environment.GetEnvironmentVariable(EnvironmentVariable));

    /// <summary>
    /// Non-throwing variant for diagnostics and <c>DescribeModelListEndpoint</c>.
    /// Returns the normalized <c>https://&lt;host&gt;</c> origin, or <see langword="null"/> when invalid.
    /// </summary>
    internal static string? TryDescribeBase() => TryDescribeValue(Environment.GetEnvironmentVariable(EnvironmentVariable));

    internal static string? TryDescribeValue(string? rawValue)
        => TryResolveValue(rawValue, out var resolved, out _) ? resolved.NormalizedOrigin : null;

    internal static ResolvedEndpoint ResolveValue(string? rawValue)
    {
        if (TryResolveValue(rawValue, out var resolved, out var error))
            return resolved;

        throw new InvalidOperationException(error);
    }

    internal static bool TryResolveValue(string? rawValue, out ResolvedEndpoint resolved, out string error)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            resolved = CreateFromHost("api.mistral.ai");
            error = string.Empty;
            return true;
        }

        // Reject control characters anywhere in the raw value BEFORE trimming so trailing CR/LF
        // or escape sequences fail closed instead of being silently stripped.
        if (rawValue.Any(char.IsControl))
        {
            resolved = default;
            error = InvalidMessage("contains invalid characters");
            return false;
        }

        var trimmed = rawValue.Trim();

        // All official Mistral endpoints and allowed paths are strictly printable ASCII.
        // Rejecting non-ASCII / whitespace / backslashes upfront prevents System.Uri canonicalization
        // quirks and prevents Uri.IdnHost from ever throwing UriFormatException on malformed IDNs.
        if (trimmed.Contains('\\', StringComparison.Ordinal) ||
            trimmed.Any(c => c <= 0x20 || c >= 0x7f))
        {
            resolved = default;
            error = InvalidMessage("contains invalid characters");
            return false;
        }

        if (!trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            resolved = default;
            error = InvalidMessage("must use a canonical https:// URL");
            return false;
        }

        // Reject raw '?' or '#' explicitly because Uri.Query / Uri.Fragment return empty strings
        // for a trailing empty '?' or '#'.
        if (trimmed.Contains('?', StringComparison.Ordinal) || trimmed.Contains('#', StringComparison.Ordinal))
        {
            resolved = default;
            error = InvalidMessage("must not contain a query string or fragment");
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            resolved = default;
            error = InvalidMessage("must be a valid absolute https:// URL");
            return false;
        }

        // Include empty delimiter so https://@api.mistral.ai is rejected even though UserInfo is empty.
        var escapedAuthority = uri.GetComponents(
            UriComponents.UserInfo | UriComponents.Host | UriComponents.Port, UriFormat.UriEscaped);
        if (uri.UserInfo.Length != 0 || escapedAuthority.Contains('@', StringComparison.Ordinal))
        {
            resolved = default;
            error = InvalidMessage("must not contain user info");
            return false;
        }

        if (!uri.IsDefaultPort || uri.Port != 443)
        {
            resolved = default;
            error = InvalidMessage("must use the default HTTPS port (443)");
            return false;
        }

        string idnHost;
        try
        {
            idnHost = uri.IdnHost;
        }
        catch (UriFormatException)
        {
            resolved = default;
            error = InvalidMessage("host is not an allowed official Mistral API endpoint");
            return false;
        }

        if (uri.HostNameType != UriHostNameType.Dns || !AllowedHosts.Contains(idnHost))
        {
            resolved = default;
            error = InvalidMessage("host is not an allowed official Mistral API endpoint");
            return false;
        }

        // Validate the raw path component (and escaped path) so encoded traversals like /v1/%2e%2e
        // or doubled slashes like //v1 are rejected rather than normalized silently.
        // Note: Uri.GetComponents(UriComponents.Path, ...) omits the leading '/'.
        var afterScheme = trimmed["https://".Length..];
        var slashIndex = afterScheme.IndexOf('/');
        var rawPath = slashIndex < 0 ? string.Empty : afterScheme[slashIndex..];
        var escapedPath = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        if (!IsAllowedRawPath(rawPath) || !IsAllowedEscapedPath(escapedPath))
        {
            resolved = default;
            error = InvalidMessage("path must be empty, '/', '/v1', or '/v1/'");
            return false;
        }

        resolved = CreateFromHost(idnHost.ToLowerInvariant());
        error = string.Empty;
        return true;
    }

    private static bool IsAllowedRawPath(string path)
        => path is "" or "/" or "/v1" or "/v1/";

    private static bool IsAllowedEscapedPath(string path)
        => path is "" or "v1" or "v1/";

    private static ResolvedEndpoint CreateFromHost(string canonicalHost)
    {
        var origin = $"https://{canonicalHost}";
        return new ResolvedEndpoint(
            NormalizedOrigin: origin,
            ResponsesApiBaseUri: new Uri($"{origin}/v1", UriKind.Absolute),
            ModelsListUri: new Uri($"{origin}/v1/models", UriKind.Absolute));
    }

    private static string InvalidMessage(string reason)
        => $"{EnvironmentVariable} is invalid ({reason}). Allowed endpoints: {AllowedHostsDisplay}.";
}
