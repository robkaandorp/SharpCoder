using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace SharpCoder.Cli;

/// <summary>Classification of a NuGet package source discovered from host and workspace configs.</summary>
internal enum NuGetFeedKind
{
    /// <summary>Public HTTPS source (e.g. nuget.org); accessed directly by the container.</summary>
    Public,

    /// <summary>Azure DevOps Artifacts feed (pkgs.dev.azure.com, *.pkgs.visualstudio.com, etc.).</summary>
    AzureDevOps,

    /// <summary>GitHub Packages NuGet feed (nuget.pkg.github.com).</summary>
    GitHubPackages,

    /// <summary>Other HTTPS feed that has explicit host-side credentials (NuGet.Config or VSS_NUGET_EXTERNAL_FEED_ENDPOINTS).</summary>
    HostCredential,

    /// <summary>Local directory source mapped inside the container workspace.</summary>
    LocalWorkspace,
}

/// <summary>One resolved NuGet package source.</summary>
internal sealed record NuGetFeedSource(
    string Key,
    string Value,
    NuGetFeedKind Kind,
    string? HostUsername = null,
    string? HostClearTextPassword = null);

/// <summary>Merged NuGet configuration prepared for the container sandbox.</summary>
internal sealed record NuGetMergedConfig(
    IReadOnlyList<NuGetFeedSource> Sources,
    IReadOnlyList<(string SourceKey, IReadOnlyList<string> Patterns)> PackageSourceMappings,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Discovers, merges, and classifies NuGet package sources across host user and workspace
/// <c>NuGet.Config</c> files, then emits a self-contained container <c>NuGet.Config</c> whose
/// private feeds point at the host-side read-only <see cref="NuGetAuthProxy"/> using ephemeral
/// per-session proxy credentials (zero real host credentials ever written to the container file).
/// </summary>
internal static class NuGetConfigMerger
{
    private static readonly Regex XmlHexEscapeRegex = new("_x([0-9A-Fa-f]{4})_", RegexOptions.Compiled);

    /// <summary>Returns the host user's default NuGet.Config path for the current OS.</summary>
    internal static string? GetDefaultHostUserConfigPath()
    {
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(appData))
            {
                var path = Path.Combine(appData, "NuGet", "NuGet.Config");
                if (File.Exists(path))
                    return path;
            }
            return null;
        }

        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!string.IsNullOrWhiteSpace(xdg))
        {
            var xdgPath = Path.Combine(xdg, "NuGet", "NuGet.Config");
            if (File.Exists(xdgPath))
                return xdgPath;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var path = Path.Combine(home, ".nuget", "NuGet", "NuGet.Config");
            if (File.Exists(path))
                return path;
        }

        return null;
    }

    /// <summary>Resolves the host global NuGet packages directory (<c>NUGET_PACKAGES</c> or <c>~/.nuget/packages</c>).</summary>
    internal static string? ResolveHostPackagesDirectory(
        string? nugetPackagesEnvOverride = null,
        string? userProfileOverride = null)
    {
        var envVal = nugetPackagesEnvOverride ?? Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (!string.IsNullOrWhiteSpace(envVal))
        {
            var full = Path.GetFullPath(envVal.Trim());
            return Directory.Exists(full) ? full : null;
        }

        var home = userProfileOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            return null;

        var defaultPath = Path.Combine(home, ".nuget", "packages");
        return Directory.Exists(defaultPath) ? Path.GetFullPath(defaultPath) : null;
    }

    /// <summary>
    /// Collects NuGet.Config files in outermost-to-innermost NuGet precedence order:
    /// host user config first, then ancestor directories from root down to <paramref name="workDirectory"/>.
    /// </summary>
    internal static IReadOnlyList<string> DiscoverConfigFiles(
        string workDirectory,
        string? hostUserConfigPath = null)
    {
        var files = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(hostUserConfigPath) && File.Exists(hostUserConfigPath))
        {
            var full = Path.GetFullPath(hostUserConfigPath);
            if (seen.Add(full))
                files.Add(full);
        }

        var fullWorkDir = Path.GetFullPath(workDirectory);
        var chain = new Stack<string>();
        var dir = new DirectoryInfo(fullWorkDir);
        while (dir is not null)
        {
            chain.Push(dir.FullName);
            dir = dir.Parent;
        }

        while (chain.Count > 0)
        {
            var current = chain.Pop();
            var candidate = FindNuGetConfigInDirectory(current);
            if (candidate is not null && seen.Add(candidate))
                files.Add(candidate);
        }

        return files;
    }

    /// <summary>
    /// Loads and merges the discovered NuGet.Config files, resolves credentials from host-user config
    /// and <c>VSS_NUGET_EXTERNAL_FEED_ENDPOINTS</c>, filters out host-only local paths, and classifies
    /// every active source.
    /// </summary>
    internal static NuGetMergedConfig LoadAndMerge(
        string workDirectory,
        string workspaceFolder,
        string? hostUserConfigPath = null,
        string? vssEndpointsJson = null)
    {
        var fullWorkDir = Path.GetFullPath(workDirectory);
        var normalizedWorkspaceFolder = workspaceFolder.TrimEnd('/');
        var warnings = new List<string>();

        var configFiles = DiscoverConfigFiles(fullWorkDir, hostUserConfigPath);
        var hostUserFullPath = string.IsNullOrWhiteSpace(hostUserConfigPath)
            ? null
            : Path.GetFullPath(hostUserConfigPath);

        var sources = new List<(string Key, string Value, string ConfigDir)>();
        var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hostCredentials = new Dictionary<string, (string? Username, string? ClearTextPassword)>(StringComparer.OrdinalIgnoreCase);
        var mappings = new List<(string SourceKey, List<string> Patterns)>();

        foreach (var file in configFiles)
        {
            XDocument doc;
            try
            {
                var settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                };
                using var reader = XmlReader.Create(file, settings);
                doc = XDocument.Load(reader);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
            {
                warnings.Add($"Skipped unreadable NuGet.Config '{file}': {ex.Message}");
                continue;
            }

            var root = doc.Root;
            if (root is null || !string.Equals(root.Name.LocalName, "configuration", StringComparison.OrdinalIgnoreCase))
                continue;

            var configDir = Path.GetDirectoryName(file) ?? fullWorkDir;
            var isHostUserConfig = hostUserFullPath is not null &&
                string.Equals(file, hostUserFullPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

            // <packageSources>
            foreach (var section in ElementsNamed(root, "packageSources"))
            {
                foreach (var child in section.Elements())
                {
                    var name = child.Name.LocalName;
                    if (string.Equals(name, "clear", StringComparison.OrdinalIgnoreCase))
                    {
                        sources.Clear();
                    }
                    else if (string.Equals(name, "remove", StringComparison.OrdinalIgnoreCase))
                    {
                        var key = Attr(child, "key");
                        if (!string.IsNullOrWhiteSpace(key))
                            sources.RemoveAll(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));
                    }
                    else if (string.Equals(name, "add", StringComparison.OrdinalIgnoreCase))
                    {
                        var key = Attr(child, "key");
                        var value = Attr(child, "value");
                        if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
                        {
                            sources.RemoveAll(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));
                            sources.Add((key.Trim(), value.Trim(), configDir));
                        }
                    }
                }
            }

            // <disabledPackageSources>
            foreach (var section in ElementsNamed(root, "disabledPackageSources"))
            {
                foreach (var child in section.Elements())
                {
                    var name = child.Name.LocalName;
                    if (string.Equals(name, "clear", StringComparison.OrdinalIgnoreCase))
                    {
                        disabled.Clear();
                    }
                    else if (string.Equals(name, "remove", StringComparison.OrdinalIgnoreCase))
                    {
                        var key = Attr(child, "key");
                        if (!string.IsNullOrWhiteSpace(key))
                            disabled.Remove(key);
                    }
                    else if (string.Equals(name, "add", StringComparison.OrdinalIgnoreCase))
                    {
                        var key = Attr(child, "key");
                        var val = Attr(child, "value");
                        if (!string.IsNullOrWhiteSpace(key))
                        {
                            if (string.Equals(val, "true", StringComparison.OrdinalIgnoreCase))
                                disabled.Add(key.Trim());
                            else
                                disabled.Remove(key.Trim());
                        }
                    }
                }
            }

            // <packageSourceMapping>
            foreach (var section in ElementsNamed(root, "packageSourceMapping"))
            {
                foreach (var child in section.Elements())
                {
                    var name = child.Name.LocalName;
                    if (string.Equals(name, "clear", StringComparison.OrdinalIgnoreCase))
                    {
                        mappings.Clear();
                    }
                    else if (string.Equals(name, "packageSource", StringComparison.OrdinalIgnoreCase))
                    {
                        var key = Attr(child, "key");
                        if (string.IsNullOrWhiteSpace(key))
                            continue;
                        var patterns = ElementsNamed(child, "package")
                            .Select(p => Attr(p, "pattern"))
                            .Where(p => !string.IsNullOrWhiteSpace(p))
                            .Select(p => p!.Trim())
                            .ToList();
                        if (patterns.Count > 0)
                        {
                            mappings.RemoveAll(m => string.Equals(m.SourceKey, key, StringComparison.OrdinalIgnoreCase));
                            mappings.Add((key.Trim(), patterns));
                        }
                    }
                }
            }

            // <packageSourceCredentials> — ONLY trusted from host user config, never from a repo config
            if (isHostUserConfig)
            {
                foreach (var section in ElementsNamed(root, "packageSourceCredentials"))
                {
                    foreach (var sourceNode in section.Elements())
                    {
                        var sourceKey = DecodeNuGetConfigKey(sourceNode.Name.LocalName);
                        string? username = null;
                        string? clearTextPassword = null;
                        foreach (var add in ElementsNamed(sourceNode, "add"))
                        {
                            var k = Attr(add, "key");
                            var v = Attr(add, "value");
                            if (string.Equals(k, "Username", StringComparison.OrdinalIgnoreCase))
                                username = v;
                            else if (string.Equals(k, "ClearTextPassword", StringComparison.OrdinalIgnoreCase))
                                clearTextPassword = v;
                        }
                        if (!string.IsNullOrEmpty(clearTextPassword))
                            hostCredentials[sourceKey] = (username, clearTextPassword);
                    }
                }
            }
        }

        // Parse VSS_NUGET_EXTERNAL_FEED_ENDPOINTS (host-only) to identify additional host-credentialed feeds.
        var vssEndpoints = NuGetCredentialResolver.ParseVssExternalFeedEndpoints(vssEndpointsJson);

        var resolvedSources = new List<NuGetFeedSource>();
        foreach (var (key, rawValue, configDir) in sources)
        {
            if (disabled.Contains(key))
                continue;

            if (Uri.TryCreate(rawValue, UriKind.Absolute, out var uri) &&
                (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                 uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
            {
                if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add($"NuGet source '{key}' uses insecure HTTP ({rawValue}); keeping direct without host credential injection.");
                    resolvedSources.Add(new NuGetFeedSource(key, rawValue, NuGetFeedKind.Public));
                    continue;
                }

                hostCredentials.TryGetValue(key, out var hostCred);
                var vssMatch = NuGetCredentialResolver.FindMatchingVssEndpoint(vssEndpoints, uri);
                var effectiveUser = hostCred.Username ?? vssMatch?.Username;
                var effectivePass = hostCred.ClearTextPassword ?? vssMatch?.Password;

                var kind = ClassifyHttpsFeed(uri, hasHostCredential: !string.IsNullOrEmpty(effectivePass));
                resolvedSources.Add(new NuGetFeedSource(key, rawValue, kind, effectiveUser, effectivePass));
                continue;
            }

            // Local filesystem path: keep ONLY if it resolves inside WorkDirectory (remapped to workspaceFolder).
            // Host-only paths such as C:\Program Files (x86)\Microsoft SDKs\NuGetPackages\ don't exist in Linux.
            if (TryMapLocalSourceToContainer(rawValue, configDir, fullWorkDir, normalizedWorkspaceFolder, out var containerPath))
            {
                resolvedSources.Add(new NuGetFeedSource(key, containerPath, NuGetFeedKind.LocalWorkspace));
            }
            else
            {
                warnings.Add($"NuGet local source '{key}' ({rawValue}) is outside the workspace and was omitted from the container NuGet.Config.");
            }
        }

        // Keep only packageSourceMappings that reference an active source.
        var activeKeys = new HashSet<string>(resolvedSources.Select(s => s.Key), StringComparer.OrdinalIgnoreCase);
        var activeMappings = mappings
            .Where(m => activeKeys.Contains(m.SourceKey))
            .Select(m => (m.SourceKey, (IReadOnlyList<string>)m.Patterns))
            .ToList();

        return new NuGetMergedConfig(resolvedSources, activeMappings, warnings);
    }

    /// <summary>Classifies an HTTPS NuGet feed URL into Public, AzureDevOps, GitHubPackages, or HostCredential.</summary>
    internal static NuGetFeedKind ClassifyHttpsFeed(Uri uri, bool hasHostCredential)
    {
        var host = uri.Host;
        if (string.Equals(host, "pkgs.dev.azure.com", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".pkgs.visualstudio.com", StringComparison.OrdinalIgnoreCase) ||
            (host.EndsWith(".dev.azure.com", StringComparison.OrdinalIgnoreCase) &&
             uri.AbsolutePath.Contains("/_packaging/", StringComparison.OrdinalIgnoreCase)))
        {
            return NuGetFeedKind.AzureDevOps;
        }

        if (string.Equals(host, "nuget.pkg.github.com", StringComparison.OrdinalIgnoreCase))
            return NuGetFeedKind.GitHubPackages;

        if (hasHostCredential)
            return NuGetFeedKind.HostCredential;

        return NuGetFeedKind.Public;
    }

    /// <summary>True when this feed kind should be routed through the host-side read-only auth proxy.</summary>
    internal static bool RequiresAuthProxy(NuGetFeedKind kind) =>
        kind is NuGetFeedKind.AzureDevOps or NuGetFeedKind.GitHubPackages or NuGetFeedKind.HostCredential;

    /// <summary>
    /// Generates the container's <c>NuGet.Config</c> XML string. Private feeds are rewritten to point
    /// at the host proxy URLs with ephemeral per-session proxy credentials; zero real host credentials
    /// are ever written into the XML.
    /// </summary>
    internal static string GenerateContainerNuGetConfig(
        NuGetMergedConfig merged,
        IReadOnlyDictionary<string, string> proxiedSourceUrlsByKey,
        string proxyUsername,
        string proxyPassword,
        string? containerFallbackCachePath = null)
    {
        var packageSources = new XElement("packageSources", new XElement("clear"));
        var credentials = new XElement("packageSourceCredentials");
        var hasProxyCredentials = false;

        foreach (var source in merged.Sources)
        {
            if (proxiedSourceUrlsByKey.TryGetValue(source.Key, out var proxyUrl))
            {
                packageSources.Add(new XElement("add",
                    new XAttribute("key", source.Key),
                    new XAttribute("value", proxyUrl),
                    new XAttribute("allowInsecureConnections", "true")));

                var encodedKey = EncodeNuGetConfigKey(source.Key);
                credentials.Add(new XElement(encodedKey,
                    new XElement("add", new XAttribute("key", "Username"), new XAttribute("value", proxyUsername)),
                    new XElement("add", new XAttribute("key", "ClearTextPassword"), new XAttribute("value", proxyPassword))));
                hasProxyCredentials = true;
            }
            else
            {
                packageSources.Add(new XElement("add",
                    new XAttribute("key", source.Key),
                    new XAttribute("value", source.Value)));
            }
        }

        var root = new XElement("configuration", packageSources);

        if (hasProxyCredentials)
            root.Add(credentials);

        if (merged.PackageSourceMappings.Count > 0)
        {
            var mappingEl = new XElement("packageSourceMapping", new XElement("clear"));
            foreach (var (sourceKey, patterns) in merged.PackageSourceMappings)
            {
                var sourceEl = new XElement("packageSource", new XAttribute("key", sourceKey));
                foreach (var pattern in patterns)
                    sourceEl.Add(new XElement("package", new XAttribute("pattern", pattern)));
                mappingEl.Add(sourceEl);
            }
            root.Add(mappingEl);
        }

        if (!string.IsNullOrWhiteSpace(containerFallbackCachePath))
        {
            root.Add(new XElement("fallbackPackageFolders",
                new XElement("add",
                    new XAttribute("key", "SharpCoderHostCache"),
                    new XAttribute("value", containerFallbackCachePath))));
        }

        var doc = new XDocument(new XDeclaration("1.0", "utf-8", null), root);
        using var sw = new Utf8StringWriter();
        doc.Save(sw);
        return sw.ToString();
    }

    internal static string DecodeNuGetConfigKey(string encoded) =>
        XmlHexEscapeRegex.Replace(encoded, m =>
            ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());

    internal static string EncodeNuGetConfigKey(string key) =>
        XmlConvert.EncodeName(key);

    private static string? FindNuGetConfigInDirectory(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
                return null;
            foreach (var name in new[] { "NuGet.Config", "nuget.config", "NuGet.config" })
            {
                var candidate = Path.Combine(directory, name);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            // Case-insensitive scan for unusual casing on Linux.
            foreach (var entry in Directory.EnumerateFiles(directory))
            {
                if (string.Equals(Path.GetFileName(entry), "nuget.config", StringComparison.OrdinalIgnoreCase))
                    return Path.GetFullPath(entry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    private static bool TryMapLocalSourceToContainer(
        string rawValue,
        string configDir,
        string fullWorkDir,
        string normalizedWorkspaceFolder,
        out string containerPath)
    {
        containerPath = string.Empty;
        try
        {
            // Detect Windows drive-rooted paths on Linux hosts too (e.g. "C:\...")
            if (rawValue.Length >= 2 && char.IsLetter(rawValue[0]) && rawValue[1] == ':' && !OperatingSystem.IsWindows())
                return false;

            var combined = Path.IsPathRooted(rawValue)
                ? Path.GetFullPath(rawValue)
                : Path.GetFullPath(Path.Combine(configDir, rawValue));

            if (!WorkspacePaths.IsAtOrUnder(combined, fullWorkDir))
                return false;

            var rel = Path.GetRelativePath(fullWorkDir, combined).Replace('\\', '/');
            containerPath = rel == "."
                ? normalizedWorkspaceFolder
                : $"{normalizedWorkspaceFolder}/{rel}";
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static IEnumerable<XElement> ElementsNamed(XElement parent, string localName) =>
        parent.Elements().Where(e => string.Equals(e.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase));

    private static string? Attr(XElement element, string name) =>
        element.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value;

    private sealed class Utf8StringWriter : StringWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
    }
}
