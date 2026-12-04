using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SharpCoder.Cli;

/// <summary>One private upstream feed mapped onto the host-side read-only NuGet proxy.</summary>
internal sealed record ProxiedNuGetFeed(
    int Id,
    NuGetFeedSource Source,
    Uri UpstreamUri,
    string UpstreamAuthority);

/// <summary>
/// Session-scoped, host-side, **read-only** (<c>GET</c>/<c>HEAD</c> only) HTTP/1.1 reverse proxy for
/// private NuGet feeds (Azure DevOps Artifacts, GitHub Packages, and host-credentialed feeds).
/// <para>
/// Real upstream credentials live strictly in the host process and are never written into the
/// container or exposed in environment variables. The container authenticates to this proxy using a
/// random per-session bearer secret, every request is pinned to a registered HTTPS feed authority,
/// cross-origin CDN redirects strip the <c>Authorization</c> header, and JSON service-index /
/// registration responses have same-authority upstream URLs rewritten back through the proxy.
/// </para>
/// </summary>
internal sealed class NuGetAuthProxy : IAsyncDisposable
{
    internal const string ProxyUsername = "sharpcoder-proxy";
    private const int MaxRedirects = 5;
    private const int MaxHeaderBytes = 32 * 1024;
    private const int MaxJsonRewriteBytes = 16 * 1024 * 1024;

    private readonly TcpListener _listener;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly INuGetCredentialProvider _credentialProvider;
    private readonly Dictionary<int, ProxiedNuGetFeed> _feedsById;
    private readonly byte[] _expectedAuthHeaderBytes;
    private readonly string _proxySecret;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private int _disposed;

    private NuGetAuthProxy(
        TcpListener listener,
        int port,
        string proxySecret,
        IReadOnlyList<ProxiedNuGetFeed> feeds,
        INuGetCredentialProvider credentialProvider,
        HttpClient httpClient,
        bool ownsHttpClient)
    {
        _listener = listener;
        Port = port;
        _proxySecret = proxySecret;
        Feeds = feeds;
        _feedsById = feeds.ToDictionary(f => f.Id);
        _credentialProvider = credentialProvider;
        _httpClient = httpClient;
        _ownsHttpClient = ownsHttpClient;

        var basicRaw = $"{ProxyUsername}:{proxySecret}";
        var basicHeader = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(basicRaw));
        _expectedAuthHeaderBytes = Encoding.UTF8.GetBytes(basicHeader);

        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    /// <summary>Ephemeral TCP port bound on the host.</summary>
    public int Port { get; }

    /// <summary>Per-session random password written into the container's temporary <c>NuGet.Config</c>.</summary>
    public string ProxySecret => _proxySecret;

    /// <summary>Registered private feeds served by this proxy.</summary>
    public IReadOnlyList<ProxiedNuGetFeed> Feeds { get; }

    /// <summary>Builds the container-visible proxy URL for a given feed.</summary>
    public string GetContainerFeedUrl(ProxiedNuGetFeed feed, string containerHostAddress)
    {
        var pathAndQuery = feed.UpstreamUri.PathAndQuery;
        if (!pathAndQuery.StartsWith('/'))
            pathAndQuery = "/" + pathAndQuery;
        return $"http://{containerHostAddress}:{Port}/feed/{feed.Id}/u{pathAndQuery}";
    }

    /// <summary>Starts a new read-only NuGet auth proxy for <paramref name="privateSources"/>.</summary>
    public static NuGetAuthProxy Start(
        IReadOnlyList<NuGetFeedSource> privateSources,
        INuGetCredentialProvider credentialProvider,
        bool bindAllInterfaces = false,
        HttpMessageHandler? upstreamHandler = null)
    {
        ArgumentNullException.ThrowIfNull(privateSources);
        ArgumentNullException.ThrowIfNull(credentialProvider);

        var feeds = new List<ProxiedNuGetFeed>(privateSources.Count);
        for (var i = 0; i < privateSources.Count; i++)
        {
            var src = privateSources[i];
            if (!Uri.TryCreate(src.Value, UriKind.Absolute, out var uri) ||
                !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"NuGet auth proxy only supports HTTPS feeds (got '{src.Value}').");
            }
            var authority = uri.IsDefaultPort
                ? uri.Host
                : $"{uri.Host}:{uri.Port.ToString(CultureInfo.InvariantCulture)}";
            feeds.Add(new ProxiedNuGetFeed(i, src, uri, authority));
        }

        var bindAddress = bindAllInterfaces ? IPAddress.Any : IPAddress.Loopback;
        var listener = new TcpListener(bindAddress, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var secretBytes = RandomNumberGenerator.GetBytes(32);
        var secret = Convert.ToHexString(secretBytes).ToLowerInvariant();

        HttpClient httpClient;
        bool ownsHttpClient;
        if (upstreamHandler is not null)
        {
            httpClient = new HttpClient(upstreamHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(120),
            };
            ownsHttpClient = true;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            };
            httpClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(120),
            };
            ownsHttpClient = true;
        }

        return new NuGetAuthProxy(listener, port, secret, feeds, credentialProvider, httpClient, ownsHttpClient);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.NoDelay = true;
            using var stream = client.GetStream();
            try
            {
                var request = await ReadHttpRequestHeadAsync(stream, ct).ConfigureAwait(false);
                if (request is null)
                    return;

                // 1. Enforce strictly read-only verbs (never allow nuget push / delete / mutating calls).
                var isGet = string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase);
                var isHead = string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase);
                if (!isGet && !isHead)
                {
                    await WriteSimpleResponseAsync(
                        stream, 405, "Method Not Allowed",
                        "SharpCoder NuGet proxy is strictly read-only (GET/HEAD only).",
                        extraHeaders: ["Allow: GET, HEAD"],
                        ct).ConfigureAwait(false);
                    return;
                }

                // 2. Authenticate container caller with constant-time comparison against per-session secret.
                if (!request.Headers.TryGetValue("authorization", out var authHeader) ||
                    !IsAuthorized(authHeader))
                {
                    await WriteSimpleResponseAsync(
                        stream, 401, "Unauthorized",
                        "Missing or invalid proxy credentials.",
                        extraHeaders: ["WWW-Authenticate: Basic realm=\"SharpCoder NuGet Proxy\""],
                        ct).ConfigureAwait(false);
                    return;
                }

                // 3. Parse `/feed/<id>/u/<upstreamPathAndQuery>` and verify feed ID + safe path.
                if (!TryParseFeedRoute(request.Target, out var feedId, out var upstreamPathAndQuery) ||
                    !_feedsById.TryGetValue(feedId, out var feed))
                {
                    await WriteSimpleResponseAsync(stream, 404, "Not Found", "Unknown NuGet proxy feed.", null, ct).ConfigureAwait(false);
                    return;
                }

                if (upstreamPathAndQuery.Contains("..", StringComparison.Ordinal) ||
                    upstreamPathAndQuery.Contains('\\', StringComparison.Ordinal))
                {
                    await WriteSimpleResponseAsync(stream, 400, "Bad Request", "Invalid upstream path.", null, ct).ConfigureAwait(false);
                    return;
                }

                var upstreamUri = new Uri($"https://{feed.UpstreamAuthority}{upstreamPathAndQuery}", UriKind.Absolute);
                if (!string.Equals(upstreamUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(GetAuthority(upstreamUri), feed.UpstreamAuthority, StringComparison.OrdinalIgnoreCase))
                {
                    await WriteSimpleResponseAsync(stream, 400, "Bad Request", "Upstream authority mismatch.", null, ct).ConfigureAwait(false);
                    return;
                }

                var method = isHead ? HttpMethod.Head : HttpMethod.Get;
                var acceptHeader = request.Headers.TryGetValue("accept", out var accept) ? accept : null;

                // 4. Send upstream request with host-resolved credentials (retry once with refreshed token on 401).
                using var upstreamResponse = await SendWithAuthAndRedirectsAsync(
                    feed, upstreamUri, method, acceptHeader, ct).ConfigureAwait(false);

                if (upstreamResponse is null)
                {
                    await WriteSimpleResponseAsync(
                        stream, 502, "Bad Gateway",
                        $"Host could not resolve credentials for NuGet feed '{feed.Source.Key}' ({feed.UpstreamAuthority}).",
                        null, ct).ConfigureAwait(false);
                    return;
                }

                // 5. Rewrite same-authority HTTPS URLs inside JSON service index / metadata documents so
                //    follow-up NuGet v3 resource calls stay routed through this proxy.
                var contentType = upstreamResponse.Content.Headers.ContentType?.MediaType;
                var isJson = contentType is not null &&
                    (contentType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
                     contentType.Equals("application/ld+json", StringComparison.OrdinalIgnoreCase) ||
                     contentType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));

                var statusCode = (int)upstreamResponse.StatusCode;
                var reasonPhrase = string.IsNullOrWhiteSpace(upstreamResponse.ReasonPhrase)
                    ? upstreamResponse.StatusCode.ToString()
                    : upstreamResponse.ReasonPhrase;

                if (isJson && isGet)
                {
                    var bodyBytes = await ReadBoundedBytesAsync(upstreamResponse.Content, MaxJsonRewriteBytes, ct).ConfigureAwait(false);
                    var requestHost = request.Headers.TryGetValue("host", out var h) && !string.IsNullOrWhiteSpace(h)
                        ? h.Trim()
                        : $"127.0.0.1:{Port}";

                    var jsonText = Encoding.UTF8.GetString(bodyBytes);
                    var rewrittenText = RewriteUpstreamUrlsInJson(jsonText, feed.UpstreamAuthority, requestHost, feed.Id);
                    var rewrittenBytes = Encoding.UTF8.GetBytes(rewrittenText);

                    await WriteBufferedResponseAsync(
                        stream, statusCode, reasonPhrase,
                        upstreamResponse.Content.Headers.ContentType?.ToString() ?? "application/json; charset=utf-8",
                        rewrittenBytes,
                        sendBody: true,
                        ct).ConfigureAwait(false);
                }
                else
                {
                    await WriteStreamedResponseAsync(stream, upstreamResponse, sendBody: isGet, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // Client disconnected or proxy shutting down.
            }
            catch (Exception ex)
            {
                try
                {
                    await WriteSimpleResponseAsync(
                        stream, 502, "Bad Gateway",
                        $"Upstream NuGet proxy error: {ex.Message}",
                        null, ct).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }
        }
    }

    private async Task<HttpResponseMessage?> SendWithAuthAndRedirectsAsync(
        ProxiedNuGetFeed feed,
        Uri initialUri,
        HttpMethod method,
        string? acceptHeader,
        CancellationToken ct)
    {
        var credential = await _credentialProvider.GetCredentialAsync(feed.Source, isRetry: false, ct).ConfigureAwait(false);
        var response = await SendFollowingSafeRedirectsAsync(
            initialUri, feed.UpstreamAuthority, method, acceptHeader, credential, ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            var refreshed = await _credentialProvider.GetCredentialAsync(feed.Source, isRetry: true, ct).ConfigureAwait(false);
            if (refreshed is not null)
            {
                response.Dispose();
                response = await SendFollowingSafeRedirectsAsync(
                    initialUri, feed.UpstreamAuthority, method, acceptHeader, refreshed, ct).ConfigureAwait(false);
            }
        }

        return response;
    }

    private async Task<HttpResponseMessage> SendFollowingSafeRedirectsAsync(
        Uri initialUri,
        string pinnedAuthority,
        HttpMethod method,
        string? acceptHeader,
        NuGetFeedCredential? credential,
        CancellationToken ct)
    {
        var currentUri = initialUri;
        for (var redirect = 0; redirect <= MaxRedirects; redirect++)
        {
            using var req = new HttpRequestMessage(method, currentUri);
            req.Headers.UserAgent.ParseAdd("SharpCoder-NuGetProxy/1.0");
            if (!string.IsNullOrWhiteSpace(acceptHeader))
                req.Headers.TryAddWithoutValidation("Accept", acceptHeader);

            // Attach upstream credentials ONLY when talking to the feed's pinned HTTPS authority.
            // Cross-origin redirects (Azure Blob SAS URLs, GitHub object storage) never receive Authorization.
            var isPinnedOrigin = string.Equals(GetAuthority(currentUri), pinnedAuthority, StringComparison.OrdinalIgnoreCase) &&
                currentUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
            if (isPinnedOrigin && credential is not null)
            {
                var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credential.Username}:{credential.Password}"));
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
            }

            var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (!IsRedirectStatus(resp.StatusCode) || resp.Headers.Location is null || redirect == MaxRedirects)
                return resp;

            var nextUri = resp.Headers.Location.IsAbsoluteUri
                ? resp.Headers.Location
                : new Uri(currentUri, resp.Headers.Location);

            // Refuse protocol downgrade on redirect.
            if (!nextUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return resp;

            resp.Dispose();
            currentUri = nextUri;
        }

        throw new InvalidOperationException("Exceeded maximum redirect count.");
    }

    /// <summary>
    /// Rewrites same-authority <c>https://&lt;authority&gt;/</c> URLs (and JSON-escaped
    /// <c>https:\/\/&lt;authority&gt;\/</c>) inside NuGet JSON payloads to point back at this proxy.
    /// </summary>
    internal static string RewriteUpstreamUrlsInJson(
        string jsonText,
        string upstreamAuthority,
        string proxyHostAndPort,
        int feedId)
    {
        var upstreamPrefix = $"https://{upstreamAuthority}/";
        var proxyPrefix = $"http://{proxyHostAndPort}/feed/{feedId}/u/";
        var result = jsonText.Replace(upstreamPrefix, proxyPrefix, StringComparison.OrdinalIgnoreCase);

        var escapedUpstreamPrefix = $"https:\\/\\/{upstreamAuthority}\\/";
        var escapedProxyPrefix = $"http:\\/\\/{proxyHostAndPort}\\/feed\\/{feedId}\\/u\\/";
        result = result.Replace(escapedUpstreamPrefix, escapedProxyPrefix, StringComparison.OrdinalIgnoreCase);
        return result;
    }

    internal static bool TryParseFeedRoute(string requestTarget, out int feedId, out string upstreamPathAndQuery)
    {
        feedId = -1;
        upstreamPathAndQuery = string.Empty;

        const string prefix = "/feed/";
        if (!requestTarget.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        var afterPrefix = requestTarget[prefix.Length..];
        var slashIdx = afterPrefix.IndexOf('/');
        if (slashIdx <= 0)
            return false;

        if (!int.TryParse(afterPrefix[..slashIdx], NumberStyles.None, CultureInfo.InvariantCulture, out feedId))
            return false;

        var remainder = afterPrefix[slashIdx..];
        if (remainder.Equals("/u", StringComparison.Ordinal))
        {
            upstreamPathAndQuery = "/";
            return true;
        }

        if (!remainder.StartsWith("/u/", StringComparison.Ordinal))
            return false;

        upstreamPathAndQuery = remainder[2..]; // keeps leading '/'
        return true;
    }

    private bool IsAuthorized(string authHeader)
    {
        var actual = Encoding.UTF8.GetBytes(authHeader.Trim());
        return CryptographicOperations.FixedTimeEquals(actual, _expectedAuthHeaderBytes);
    }

    private static bool IsRedirectStatus(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static string GetAuthority(Uri uri) =>
        uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port.ToString(CultureInfo.InvariantCulture)}";

    private sealed record ParsedHttpRequest(
        string Method,
        string Target,
        Dictionary<string, string> Headers);

    private static async Task<ParsedHttpRequest?> ReadHttpRequestHeadAsync(Stream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        var headerEndIndex = -1;

        while (ms.Length < MaxHeaderBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, MaxHeaderBytes - (int)ms.Length)), ct)
                .ConfigureAwait(false);
            if (read == 0)
                return null;
            ms.Write(buffer, 0, read);

            headerEndIndex = FindHeaderTerminator(ms.GetBuffer(), (int)ms.Length);
            if (headerEndIndex >= 0)
                break;
        }

        if (headerEndIndex < 0)
            return null;

        var headText = Encoding.ASCII.GetString(ms.GetBuffer(), 0, headerEndIndex);
        var lines = headText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
            return null;

        var parts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0)
                continue;
            var name = lines[i][..colon].Trim();
            var value = lines[i][(colon + 1)..].Trim();
            headers[name] = value;
        }

        return new ParsedHttpRequest(parts[0], parts[1], headers);
    }

    private static int FindHeaderTerminator(byte[] data, int length)
    {
        for (var i = 0; i <= length - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var src = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        int read;
        while ((read = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > maxBytes)
                throw new InvalidOperationException("Upstream JSON response exceeded safety size limit.");
            ms.Write(buf, 0, read);
        }
        return ms.ToArray();
    }

    private static async Task WriteSimpleResponseAsync(
        Stream stream,
        int statusCode,
        string reasonPhrase,
        string bodyText,
        IReadOnlyList<string>? extraHeaders,
        CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(bodyText);
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {statusCode} {reasonPhrase}\r\n");
        sb.Append("Content-Type: text/plain; charset=utf-8\r\n");
        sb.Append($"Content-Length: {bodyBytes.Length}\r\n");
        sb.Append("Connection: close\r\n");
        if (extraHeaders is not null)
        {
            foreach (var h in extraHeaders)
                sb.Append($"{h}\r\n");
        }
        sb.Append("\r\n");

        var headBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteBufferedResponseAsync(
        Stream stream,
        int statusCode,
        string reasonPhrase,
        string contentType,
        byte[] bodyBytes,
        bool sendBody,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {statusCode} {reasonPhrase}\r\n");
        sb.Append($"Content-Type: {contentType}\r\n");
        sb.Append($"Content-Length: {bodyBytes.Length}\r\n");
        sb.Append("Connection: close\r\n\r\n");

        var headBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
        if (sendBody && bodyBytes.Length > 0)
            await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteStreamedResponseAsync(
        Stream stream,
        HttpResponseMessage upstream,
        bool sendBody,
        CancellationToken ct)
    {
        var statusCode = (int)upstream.StatusCode;
        var reasonPhrase = string.IsNullOrWhiteSpace(upstream.ReasonPhrase)
            ? upstream.StatusCode.ToString()
            : upstream.ReasonPhrase;

        var contentType = upstream.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        var contentLength = upstream.Content.Headers.ContentLength;

        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {statusCode} {reasonPhrase}\r\n");
        sb.Append($"Content-Type: {contentType}\r\n");
        if (upstream.Headers.ETag is { } etag)
            sb.Append($"ETag: {etag}\r\n");

        var useChunked = sendBody && contentLength is null;
        if (contentLength is { } len)
            sb.Append($"Content-Length: {len.ToString(CultureInfo.InvariantCulture)}\r\n");
        else if (useChunked)
            sb.Append("Transfer-Encoding: chunked\r\n");
        else
            sb.Append("Content-Length: 0\r\n");

        sb.Append("Connection: close\r\n\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct).ConfigureAwait(false);

        if (sendBody)
        {
            await using var src = await upstream.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buf = new byte[64 * 1024];
            int read;
            if (useChunked)
            {
                while ((read = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    var chunkHead = Encoding.ASCII.GetBytes($"{read:x}\r\n");
                    await stream.WriteAsync(chunkHead, ct).ConfigureAwait(false);
                    await stream.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                    await stream.WriteAsync("\r\n"u8.ToArray(), ct).ConfigureAwait(false);
                }
                await stream.WriteAsync("0\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
            }
            else
            {
                while ((read = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                    await stream.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void DisposeSyncBestEffort()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { _cts.Cancel(); } catch (Exception) { }
        try { _listener.Stop(); } catch (Exception) { }
        if (_ownsHttpClient)
            try { _httpClient.Dispose(); } catch (Exception) { }
        try { _cts.Dispose(); } catch (Exception) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { _cts.Cancel(); } catch (Exception) { }
        try { _listener.Stop(); } catch (Exception) { }
        try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch (Exception) { }
        if (_ownsHttpClient)
            _httpClient.Dispose();
        _cts.Dispose();
    }
}
