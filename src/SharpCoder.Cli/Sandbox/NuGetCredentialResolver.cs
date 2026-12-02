using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SharpCoder.Cli;

/// <summary>Resolved HTTP Basic credentials for one upstream NuGet feed (never leaves the host).</summary>
internal sealed record NuGetFeedCredential(string Username, string Password);

/// <summary>Entry parsed from <c>VSS_NUGET_EXTERNAL_FEED_ENDPOINTS</c>.</summary>
internal sealed record VssExternalFeedEndpoint(string Endpoint, string? Username, string Password);

/// <summary>Resolves upstream credentials for private NuGet feeds on the host.</summary>
internal interface INuGetCredentialProvider
{
    Task<NuGetFeedCredential?> GetCredentialAsync(
        NuGetFeedSource source,
        bool isRetry,
        CancellationToken ct = default);
}

/// <summary>
/// Host-side credential resolver for private NuGet feeds.
/// <list type="bullet">
///   <item>Azure DevOps Artifacts: <c>VSS_NUGET_EXTERNAL_FEED_ENDPOINTS</c> → <c>CredentialProvider.Microsoft</c>
///         (reusing Visual Studio / Windows account broker sign-in) → <c>az account get-access-token</c> → host <c>NuGet.Config</c>.</item>
///   <item>GitHub Packages (<c>nuget.pkg.github.com</c>): <c>GH_TOKEN</c> / <c>GITHUB_TOKEN</c> → host <c>NuGet.Config</c> → <c>gh auth token</c>.</item>
///   <item>Other host-credentialed feeds: host <c>NuGet.Config</c> / <c>VSS_NUGET_EXTERNAL_FEED_ENDPOINTS</c> only.</item>
/// </list>
/// Credentials are strictly domain-scoped and cached in memory with a TTL so repeated package requests
/// within a restore do not re-spawn credential providers.
/// </summary>
internal sealed class NuGetCredentialResolver : INuGetCredentialProvider
{
    private const string AzureDevOpsResourceId = "499b84ac-1321-427f-aa17-267ca6975798";
    private const int ProviderTimeoutMs = 30_000;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(45);

    private readonly IContainerProcessRunner _processRunner;
    private readonly Func<string, string?> _getEnv;
    private readonly Func<string?> _discoverMicrosoftCredProvider;
    private readonly ConcurrentDictionary<string, (NuGetFeedCredential Credential, DateTimeOffset ExpiresAt)> _cache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public NuGetCredentialResolver(
        IContainerProcessRunner? processRunner = null,
        Func<string, string?>? getEnv = null,
        Func<string?>? discoverMicrosoftCredProvider = null)
    {
        _processRunner = processRunner ?? SystemContainerProcessRunner.Instance;
        _getEnv = getEnv ?? Environment.GetEnvironmentVariable;
        _discoverMicrosoftCredProvider = discoverMicrosoftCredProvider ?? DiscoverMicrosoftCredentialProvider;
    }

    public async Task<NuGetFeedCredential?> GetCredentialAsync(
        NuGetFeedSource source,
        bool isRetry,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(source.Value, UriKind.Absolute, out var feedUri) ||
            !feedUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var cacheKey = source.Value;
        if (!isRetry && _cache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            return cached.Credential;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!isRetry && _cache.TryGetValue(cacheKey, out cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
                return cached.Credential;

            var credential = source.Kind switch
            {
                NuGetFeedKind.AzureDevOps => await ResolveAzureDevOpsAsync(source, feedUri, isRetry, ct).ConfigureAwait(false),
                NuGetFeedKind.GitHubPackages => await ResolveGitHubPackagesAsync(source, feedUri, ct).ConfigureAwait(false),
                NuGetFeedKind.HostCredential => ResolveHostCredentialOnly(source, feedUri),
                _ => null,
            };

            if (credential is not null)
                _cache[cacheKey] = (credential, DateTimeOffset.UtcNow.Add(CacheTtl));

            return credential;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<NuGetFeedCredential?> ResolveAzureDevOpsAsync(
        NuGetFeedSource source,
        Uri feedUri,
        bool isRetry,
        CancellationToken ct)
    {
        // 1. VSS_NUGET_EXTERNAL_FEED_ENDPOINTS (explicit host override, e.g. CI or PAT)
        var vss = FindMatchingVssEndpoint(ParseVssExternalFeedEndpoints(_getEnv("VSS_NUGET_EXTERNAL_FEED_ENDPOINTS")), feedUri);
        if (vss is not null && !string.IsNullOrEmpty(vss.Password))
            return new NuGetFeedCredential(string.IsNullOrWhiteSpace(vss.Username) ? "VssSessionToken" : vss.Username, vss.Password);

        // 2. CredentialProvider.Microsoft (reuses Visual Studio / Windows account broker / MSAL cache)
        var providerPath = _discoverMicrosoftCredProvider();
        if (!string.IsNullOrWhiteSpace(providerPath))
        {
            var cred = await RunMicrosoftCredentialProviderAsync(providerPath, source.Value, isRetry, canShowDialog: false, ct).ConfigureAwait(false);
            if (cred is not null)
                return cred;

            // On Windows interactive desktops, retry once with CanShowDialog=true so WAM/VS broker can
            // silently acquire or refresh a token when the token cache is cold.
            if (OperatingSystem.IsWindows())
            {
                cred = await RunMicrosoftCredentialProviderAsync(providerPath, source.Value, isRetry: true, canShowDialog: true, ct).ConfigureAwait(false);
                if (cred is not null)
                    return cred;
            }
        }

        // 3. Azure CLI (`az account get-access-token` for Azure DevOps resource)
        var azCred = await TryResolveViaAzureCliAsync(ct).ConfigureAwait(false);
        if (azCred is not null)
            return azCred;

        // 4. Host user NuGet.Config ClearTextPassword
        if (!string.IsNullOrEmpty(source.HostClearTextPassword))
        {
            return new NuGetFeedCredential(
                string.IsNullOrWhiteSpace(source.HostUsername) ? "VssSessionToken" : source.HostUsername,
                source.HostClearTextPassword);
        }

        return null;
    }

    private async Task<NuGetFeedCredential?> ResolveGitHubPackagesAsync(
        NuGetFeedSource source,
        Uri feedUri,
        CancellationToken ct)
    {
        var defaultUser = ExtractGitHubOwnerFromFeedUri(feedUri) ?? "sharpcoder";

        // 1. GH_TOKEN / GITHUB_TOKEN (already set by users working with GitHub / Copilot)
        var ghToken = _getEnv("GH_TOKEN");
        if (string.IsNullOrWhiteSpace(ghToken))
            ghToken = _getEnv("GITHUB_TOKEN");
        if (!string.IsNullOrWhiteSpace(ghToken))
            return new NuGetFeedCredential(source.HostUsername ?? defaultUser, ghToken.Trim());

        // 2. Host user NuGet.Config ClearTextPassword
        if (!string.IsNullOrEmpty(source.HostClearTextPassword))
            return new NuGetFeedCredential(source.HostUsername ?? defaultUser, source.HostClearTextPassword);

        // 3. `gh auth token` fallback
        var ghResult = await _processRunner.RunAsync("gh", ["auth", "token"], 10_000, ct).ConfigureAwait(false);
        if (!ghResult.TimedOut && ghResult.ExitCode == 0 && !string.IsNullOrWhiteSpace(ghResult.StandardOutput))
            return new NuGetFeedCredential(source.HostUsername ?? defaultUser, ghResult.StandardOutput.Trim());

        return null;
    }

    private NuGetFeedCredential? ResolveHostCredentialOnly(NuGetFeedSource source, Uri feedUri)
    {
        if (!string.IsNullOrEmpty(source.HostClearTextPassword))
            return new NuGetFeedCredential(source.HostUsername ?? "user", source.HostClearTextPassword);

        var vss = FindMatchingVssEndpoint(ParseVssExternalFeedEndpoints(_getEnv("VSS_NUGET_EXTERNAL_FEED_ENDPOINTS")), feedUri);
        if (vss is not null && !string.IsNullOrEmpty(vss.Password))
            return new NuGetFeedCredential(string.IsNullOrWhiteSpace(vss.Username) ? "user" : vss.Username, vss.Password);

        return null;
    }

    private async Task<NuGetFeedCredential?> RunMicrosoftCredentialProviderAsync(
        string providerPath,
        string feedUrl,
        bool isRetry,
        bool canShowDialog,
        CancellationToken ct)
    {
        var isDll = providerPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var executable = isDll ? "dotnet" : providerPath;
        var args = new List<string>();
        if (isDll)
            args.Add(providerPath);

        args.Add("-Uri");
        args.Add(feedUrl);
        args.Add("-F");
        args.Add("Json");
        args.Add("-NonInteractive");
        if (isRetry)
            args.Add("-IsRetry");
        if (canShowDialog)
        {
            args.Add("-CanShowDialog");
            args.Add("true");
        }

        var result = await _processRunner.RunAsync(executable, args, ProviderTimeoutMs, ct).ConfigureAwait(false);
        if (result.TimedOut || result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
            return null;

        return ParseCredentialProviderJson(result.StandardOutput);
    }

    private async Task<NuGetFeedCredential?> TryResolveViaAzureCliAsync(CancellationToken ct)
    {
        // On Windows `az` is typically `az.cmd`; ProcessStartInfo without UseShellExecute may need `az.cmd` fallback.
        string[] candidates = OperatingSystem.IsWindows() ? ["az.cmd", "az"] : ["az"];
        foreach (var exe in candidates)
        {
            var res = await _processRunner.RunAsync(
                exe,
                ["account", "get-access-token", "--resource", AzureDevOpsResourceId, "--query", "accessToken", "-o", "tsv"],
                15_000,
                ct).ConfigureAwait(false);
            if (!res.TimedOut && res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StandardOutput))
            {
                var token = res.StandardOutput.Trim();
                if (!string.IsNullOrEmpty(token))
                    return new NuGetFeedCredential("az", token);
            }
            if (!res.ExecutableNotFound)
                break;
        }
        return null;
    }

    internal static NuGetFeedCredential? ParseCredentialProviderJson(string stdout)
    {
        // CredentialProvider.Microsoft may emit informational lines before or after the JSON object.
        var trimmed = stdout.Trim();
        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        if (start < 0 || end <= start)
            return null;

        try
        {
            using var doc = JsonDocument.Parse(trimmed[start..(end + 1)]);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            string? username = null;
            string? password = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "Username", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.String)
                    username = prop.Value.GetString();
                else if (string.Equals(prop.Name, "Password", StringComparison.OrdinalIgnoreCase) &&
                         prop.Value.ValueKind == JsonValueKind.String)
                    password = prop.Value.GetString();
            }

            if (string.IsNullOrEmpty(password))
                return null;

            return new NuGetFeedCredential(
                string.IsNullOrWhiteSpace(username) ? "VssSessionToken" : username,
                password);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static IReadOnlyList<VssExternalFeedEndpoint> ParseVssExternalFeedEndpoints(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return [];

            var list = new List<VssExternalFeedEndpoint>();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!string.Equals(prop.Name, "endpointCredentials", StringComparison.OrdinalIgnoreCase) ||
                    prop.Value.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var item in prop.Value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    string? endpoint = null;
                    string? username = null;
                    string? password = null;
                    foreach (var field in item.EnumerateObject())
                    {
                        if (field.Value.ValueKind != JsonValueKind.String)
                            continue;
                        if (string.Equals(field.Name, "endpoint", StringComparison.OrdinalIgnoreCase))
                            endpoint = field.Value.GetString();
                        else if (string.Equals(field.Name, "username", StringComparison.OrdinalIgnoreCase))
                            username = field.Value.GetString();
                        else if (string.Equals(field.Name, "password", StringComparison.OrdinalIgnoreCase))
                            password = field.Value.GetString();
                    }
                    if (!string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrEmpty(password))
                        list.Add(new VssExternalFeedEndpoint(endpoint.Trim(), username, password));
                }
            }
            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static VssExternalFeedEndpoint? FindMatchingVssEndpoint(
        IReadOnlyList<VssExternalFeedEndpoint> endpoints,
        Uri feedUri)
    {
        if (endpoints.Count == 0)
            return null;

        var feedText = feedUri.AbsoluteUri;
        VssExternalFeedEndpoint? best = null;
        foreach (var ep in endpoints)
        {
            if (!Uri.TryCreate(ep.Endpoint, UriKind.Absolute, out var epUri))
                continue;
            if (!string.Equals(epUri.Scheme, feedUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(epUri.Host, feedUri.Host, StringComparison.OrdinalIgnoreCase) ||
                epUri.Port != feedUri.Port)
                continue;

            var epNorm = epUri.AbsoluteUri.TrimEnd('/');
            if (feedText.Equals(epNorm, StringComparison.OrdinalIgnoreCase) ||
                feedText.StartsWith(epNorm + "/", StringComparison.OrdinalIgnoreCase))
            {
                if (best is null || ep.Endpoint.Length > best.Endpoint.Length)
                    best = ep;
            }
        }
        return best;
    }

    internal static string? ExtractGitHubOwnerFromFeedUri(Uri feedUri)
    {
        // https://nuget.pkg.github.com/<OWNER>/index.json -> <OWNER>
        var segments = feedUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 0 && !string.IsNullOrWhiteSpace(segments[0])
            ? segments[0]
            : null;
    }

    /// <summary>
    /// Searches standard host locations for <c>CredentialProvider.Microsoft</c> (including Visual Studio's
    /// bundled copy on Windows and user-level <c>~/.nuget/plugins</c>).
    /// </summary>
    internal static string? DiscoverMicrosoftCredentialProvider()
    {
        // 1. NUGET_PLUGIN_PATHS explicit env var
        var pluginPaths = Environment.GetEnvironmentVariable("NUGET_PLUGIN_PATHS");
        if (!string.IsNullOrWhiteSpace(pluginPaths))
        {
            foreach (var entry in pluginPaths.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = entry.Trim();
                if (File.Exists(trimmed) &&
                    Path.GetFileName(trimmed).Contains("CredentialProvider.Microsoft", StringComparison.OrdinalIgnoreCase))
                {
                    return trimmed;
                }
            }
        }

        // 2. ~/.nuget/plugins (standard location installed by artifacts-credprovider or Visual Studio)
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            string[] homeCandidates =
            [
                Path.Combine(home, ".nuget", "plugins", "netcore", "CredentialProvider.Microsoft", "CredentialProvider.Microsoft.dll"),
                Path.Combine(home, ".nuget", "plugins", "netfx", "CredentialProvider.Microsoft", "CredentialProvider.Microsoft.exe"),
            ];
            foreach (var c in homeCandidates)
            {
                if (File.Exists(c))
                    return c;
            }
        }

        // 3. Windows Visual Studio / LocalAppData bundled credential provider
        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                var localDll = Path.Combine(localAppData, "MicrosoftCredentialProvider", "CredentialProvider.Microsoft.dll");
                if (File.Exists(localDll))
                    return localDll;
                var localExe = Path.Combine(localAppData, "MicrosoftCredentialProvider", "CredentialProvider.Microsoft.exe");
                if (File.Exists(localExe))
                    return localExe;
            }

            // Probe standard Visual Studio installation roots (2022/2026/18/etc.)
            string[] programRoots =
            [
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            ];
            foreach (var root in programRoots.Where(r => !string.IsNullOrWhiteSpace(r)))
            {
                var vsRoot = Path.Combine(root, "Microsoft Visual Studio");
                if (!Directory.Exists(vsRoot))
                    continue;

                try
                {
                    foreach (var yearDir in Directory.EnumerateDirectories(vsRoot).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                    {
                        foreach (var editionDir in Directory.EnumerateDirectories(yearDir))
                        {
                            var baseSub = Path.Combine(editionDir, "Common7", "IDE", "CommonExtensions", "Microsoft", "NuGet", "Plugins", "CredentialProvider.Microsoft");
                            var exePath = Path.Combine(baseSub, "CredentialProvider.Microsoft.exe");
                            if (File.Exists(exePath))
                                return exePath;
                            var dllPath = Path.Combine(baseSub, "CredentialProvider.Microsoft.dll");
                            if (File.Exists(dllPath))
                                return dllPath;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        return null;
    }
}
