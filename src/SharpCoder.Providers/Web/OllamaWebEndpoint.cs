namespace SharpCoder.Providers.Web;

/// <summary>
/// Validates and normalizes the host-supplied base URI, and resolves the two web-tool API paths
/// beneath it.
/// </summary>
internal static class OllamaWebEndpoint
{
    private const string SearchPath = "api/web_search";
    private const string FetchPath = "api/web_fetch";

    /// <summary>
    /// Requires an absolute <c>https</c> URI with no user info, query, or fragment. Any allowed
    /// path prefix is trimmed of trailing slashes and given exactly one trailing slash, so
    /// <c>api/web_search</c> / <c>api/web_fetch</c> always resolve beneath it.
    /// </summary>
    /// <param name="baseUri">The host-supplied base URI.</param>
    /// <returns>The two absolute endpoint URIs.</returns>
    /// <exception cref="ArgumentException">
    /// Thrown at construction time when <paramref name="baseUri"/> is null, relative, non-HTTPS,
    /// or carries user info, a query, or a fragment. No request is ever sent for such a value.
    /// </exception>
    internal static (Uri Search, Uri Fetch) Resolve(Uri? baseUri)
    {
        if (baseUri is null) throw new ArgumentException("An absolute HTTPS base URI is required.");
        if (!baseUri.IsAbsoluteUri) throw new ArgumentException("The base URI must be absolute.");
        if (!string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The base URI must use HTTPS.");

        // System.Uri silently canonicalizes mixed slash/backslash authority introducers. Reject
        // every noncanonical spelling before inspecting its lossy parsed representation.
        var original = baseUri.OriginalString;
        if (!original.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The base URI must use a canonical HTTPS authority introducer.");

        // Include the empty delimiter so https://@host is rejected even though UserInfo is empty.
        // Encoded path data and a literal '@' in the path are outside these authority components.
        var escapedAuthority = baseUri.GetComponents(
            UriComponents.UserInfo | UriComponents.Host | UriComponents.Port, UriFormat.UriEscaped);
        if (baseUri.UserInfo.Length != 0 || escapedAuthority.Contains('@', StringComparison.Ordinal))
            throw new ArgumentException("The base URI must not contain user info.");
        if (baseUri.Query.Length != 0) throw new ArgumentException("The base URI must not contain a query.");
        if (baseUri.Fragment.Length != 0) throw new ArgumentException("The base URI must not contain a fragment.");

        // Escaped path only: '%2F' or '%3F' inside a prefix is data, not a query or a segment
        // boundary. Trailing slashes are normalized to exactly one.
        var prefix = baseUri.GetComponents(UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');
        if (prefix.Length != 0) prefix += "/";

        // Parsed authority accessors discard an IPv6 scope, so retain the validated authority from
        // OriginalString WITHOUT Unicode trimming: U+00A0 is real parsed host data, not disposable
        // whitespace. The normalized escaped path excludes any trailing ASCII space System.Uri ignored.
        var authorityEnd = original.IndexOfAny(['/', '?', '#'], "https://".Length);
        var authority = authorityEnd < 0 ? original : original[..authorityEnd];
        if (authorityEnd < 0 && authority.EndsWith(' '))
        {
            // System.Uri discards trailing ASCII spaces in an authority. Strip only that exact
            // character (never Unicode whitespace such as U+00A0), then verify parsed identity below.
            authority = authority.TrimEnd(' ');
        }
        var root = authority + "/" + prefix;
        var search = new Uri(root + SearchPath, UriKind.Absolute);
        var fetch = new Uri(root + FetchPath, UriKind.Absolute);
        if (!SameAuthority(baseUri, search) || !SameAuthority(baseUri, fetch))
            throw new ArgumentException("The base URI authority cannot be preserved safely.");
        return (search, fetch);
    }

    private static bool SameAuthority(Uri expected, Uri actual) =>
        string.Equals(expected.DnsSafeHost, actual.DnsSafeHost, StringComparison.Ordinal) &&
        string.Equals(expected.IdnHost, actual.IdnHost, StringComparison.Ordinal) &&
        expected.Port == actual.Port;
}
