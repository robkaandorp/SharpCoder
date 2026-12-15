using System.Globalization;
using System.Text;

namespace SharpCoder.Cli;

/// <summary>
/// Bounded, fail-closed parser for a documented safe subset of OpenSSH <c>~/.ssh/config</c>.
/// Reads user-owned SSH configuration only (never workspace files, <c>config.yaml</c>, or dotenv),
/// preserves hierarchical <c>Include</c> scoping, and defaults to fail-closed for unlisted directives.
/// </summary>
internal sealed class SshConfigParser
{
    public const int MaxIncludeDepth = 5;
    public const int MaxIncludedFiles = 32;
    public const int MaxTotalBytes = 1_048_576;
    public const int MaxIdentityFiles = 64;

    private readonly string _configPath;
    private readonly string _sshDirectory;
    private readonly string _userHome;
    private readonly string _defaultUserName;

    public SshConfigParser(
        string? configPath = null,
        string? sshDirectory = null,
        string? userHome = null,
        string? defaultUserName = null)
    {
        var home = userHome ?? EnvFile.ResolvePath("~");
        _userHome = Path.GetFullPath(home);
        _sshDirectory = Path.GetFullPath(sshDirectory ?? Path.Combine(_userHome, ".ssh"));
        _configPath = Path.GetFullPath(configPath ?? Path.Combine(_sshDirectory, "config"));
        _defaultUserName = string.IsNullOrWhiteSpace(defaultUserName) ? Environment.UserName : defaultUserName;
    }

    public string ConfigPath => _configPath;
    public string SshDirectory => _sshDirectory;
    public string UserHome => _userHome;

    /// <summary>Resolves OpenSSH configuration for <paramref name="target"/>.</summary>
    public SshResolvedConfig Resolve(
        SshTarget target,
        IReadOnlyList<string>? cliIdentityFiles = null,
        string? defaultKnownHostsDir = null)
    {
        ArgumentNullException.ThrowIfNull(target);

        var warnings = new List<string>();
        var state = new ParseState();
        var rootNodes = LoadFileRecursive(_configPath, depth: 0, state, optionalMissing: true);

        // Fail closed if any Match block exists anywhere in the parsed config tree.
        if (FindFirstMatch(rootNodes) is { } firstMatch)
        {
            throw new InvalidOperationException(
                $"SSH config uses unsupported 'Match' directive at {SanitizeDiag(firstMatch.FilePath)}:{firstMatch.LineNumber}. " +
                "Connect with an explicit host/port or remove the unsupported directive.");
        }

        var matchedDirectives = new List<ConfigDirective>();
        CollectMatchedDirectives(rootNodes, target.Host, enclosingActive: true, matchedDirectives);

        ValidateMatchedDirectives(matchedDirectives, target.OriginalInput);

        string? cfgHostName = null;
        string? cfgUser = null;
        int? cfgPort = null;
        bool? cfgIdentitiesOnly = null;
        int? cfgServerAlive = null;
        int? cfgConnectTimeout = null;
        IReadOnlyList<string>? cfgKnownHostsTokens = null;
        bool cfgGlobalKnownHostsSeen = false;
        bool cfgGlobalKnownHostsDisabled = false;
        SshStrictHostKeyChecking? cfgStrict = null;
        var cfgIdentityFiles = new List<string>();

        foreach (var d in matchedDirectives)
        {
            var kw = d.Keyword.ToLowerInvariant();
            switch (kw)
            {
                case "hostname":
                    cfgHostName ??= RequireSingleValue(d);
                    break;
                case "user":
                    cfgUser ??= RequireSingleValue(d);
                    break;
                case "port":
                    if (cfgPort is null)
                    {
                        var portStr = RequireSingleValue(d);
                        if (!int.TryParse(portStr, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPort) ||
                            parsedPort < 1 || parsedPort > 65535)
                        {
                            throw new InvalidOperationException(
                                $"Invalid Port '{SanitizeDiag(portStr)}' in SSH config at {SanitizeDiag(d.FilePath)}:{d.LineNumber}.");
                        }
                        cfgPort = parsedPort;
                    }
                    break;
                case "identitiesonly":
                    cfgIdentitiesOnly ??= ParseYesNo(d);
                    break;
                case "serveraliveinterval":
                    if (cfgServerAlive is null)
                    {
                        var val = RequireSingleValue(d);
                        if (!int.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out var sec) || sec < 0 || sec > 86_400)
                            throw new InvalidOperationException($"Invalid ServerAliveInterval '{SanitizeDiag(val)}' at {SanitizeDiag(d.FilePath)}:{d.LineNumber}.");
                        cfgServerAlive = sec;
                    }
                    break;
                case "connecttimeout":
                    if (cfgConnectTimeout is null)
                    {
                        var val = RequireSingleValue(d);
                        if (!int.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out var sec) || sec < 1 || sec > 600)
                            throw new InvalidOperationException($"Invalid ConnectTimeout '{SanitizeDiag(val)}' at {SanitizeDiag(d.FilePath)}:{d.LineNumber}.");
                        cfgConnectTimeout = sec;
                    }
                    break;
                case "userknownhostsfile":
                    cfgKnownHostsTokens ??= d.Arguments;
                    break;
                case "globalknownhostsfile":
                    if (!cfgGlobalKnownHostsSeen)
                    {
                        cfgGlobalKnownHostsSeen = true;
                        if (d.Arguments.Count == 1 && d.Arguments[0].Equals("none", StringComparison.OrdinalIgnoreCase))
                        {
                            cfgGlobalKnownHostsDisabled = true;
                        }
                        else if (!IsDefaultGlobalKnownHosts(d.Arguments))
                        {
                            throw new InvalidOperationException(
                                $"SSH config for '{SanitizeDiag(target.OriginalInput)}' uses unsupported GlobalKnownHostsFile at {SanitizeDiag(d.FilePath)}:{d.LineNumber}.");
                        }
                    }
                    break;
                case "stricthostkeychecking":
                    if (cfgStrict is null)
                    {
                        var val = RequireSingleValue(d).ToLowerInvariant();
                        switch (val)
                        {
                            case "yes":
                                cfgStrict = SshStrictHostKeyChecking.Yes;
                                break;
                            case "ask":
                                cfgStrict = SshStrictHostKeyChecking.Ask;
                                break;
                            case "no":
                            case "off":
                            case "accept-new":
                                cfgStrict = SshStrictHostKeyChecking.ClampedFromPermissive;
                                warnings.Add(
                                    $"SSH config sets StrictHostKeyChecking {val} at {SanitizeDiag(d.FilePath)}:{d.LineNumber}; SharpCoder clamps host-key verification to 'ask'.");
                                break;
                            default:
                                throw new InvalidOperationException(
                                    $"Unsupported StrictHostKeyChecking value '{SanitizeDiag(val)}' at {SanitizeDiag(d.FilePath)}:{d.LineNumber}.");
                        }
                    }
                    break;
                case "identityfile":
                    if (cfgIdentityFiles.Count >= MaxIdentityFiles)
                        throw new InvalidOperationException($"SSH config exceeded max {MaxIdentityFiles} IdentityFile entries.");
                    cfgIdentityFiles.Add(RequireSingleValue(d));
                    break;
            }
        }

        // Resolution precedence: explicit CLI/target > ssh_config > defaults
        var finalUser = target.User ?? cfgUser ?? _defaultUserName;
        var finalPort = target.Port ?? cfgPort ?? 22;

        // OpenSSH expands %h and %n inside HostName against the original target hostname.
        var finalHostName = cfgHostName is null
            ? target.Host
            : ExpandTokensStrict(
                cfgHostName,
                resolvedHost: target.Host,
                port: finalPort,
                user: finalUser,
                originalTargetHost: target.Host,
                expandTilde: false,
                allowedTokens: "hn%",
                directiveName: "HostName");

        SshTargetParser.ValidateHost(finalHostName);
        SshTargetParser.ValidateUser(finalUser);
        if (finalPort < 1 || finalPort > 65535)
            throw new InvalidOperationException($"Resolved SSH port '{finalPort}' is out of range (1..65535).");

        var resolvedIdentities = new List<string>();
        if (cliIdentityFiles is not null)
        {
            foreach (var cliKey in cliIdentityFiles)
            {
                if (string.IsNullOrWhiteSpace(cliKey))
                    continue;
                var expanded = ResolveCliPath(cliKey.Trim(), "IdentityFile");
                if (!resolvedIdentities.Contains(expanded, StringComparer.Ordinal))
                    resolvedIdentities.Add(expanded);
            }
        }

        foreach (var rawId in cfgIdentityFiles)
        {
            if (string.Equals(rawId, "none", StringComparison.OrdinalIgnoreCase))
                continue;
            var expanded = ExpandTokensStrict(
                rawId,
                resolvedHost: finalHostName,
                port: finalPort,
                user: finalUser,
                originalTargetHost: target.Host,
                expandTilde: true,
                allowedTokens: "hprn%",
                directiveName: "IdentityFile");
            var rooted = ResolveConfigDerivedPath(expanded, "IdentityFile");
            if (!resolvedIdentities.Contains(rooted, StringComparer.Ordinal))
                resolvedIdentities.Add(rooted);
        }

        var knownHostsPaths = new List<string>();
        var knownHostsDisabled = false;
        if (cfgKnownHostsTokens is not null)
        {
            if (cfgKnownHostsTokens.Count == 1 &&
                cfgKnownHostsTokens[0].Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                knownHostsDisabled = true;
            }
            else
            {
                foreach (var tok in cfgKnownHostsTokens)
                {
                    if (tok.Equals("none", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("UserKnownHostsFile cannot combine 'none' with other file paths.");
                    var expanded = ExpandTokensStrict(
                        tok,
                        resolvedHost: finalHostName,
                        port: finalPort,
                        user: finalUser,
                        originalTargetHost: target.Host,
                        expandTilde: true,
                        allowedTokens: "hprn%",
                        directiveName: "UserKnownHostsFile");
                    var rooted = ResolveConfigDerivedPath(expanded, "UserKnownHostsFile");
                    if (!knownHostsPaths.Contains(rooted, StringComparer.Ordinal))
                        knownHostsPaths.Add(rooted);
                }
            }
        }
        else
        {
            var khDir = defaultKnownHostsDir ?? _sshDirectory;
            knownHostsPaths.Add(Path.Combine(khDir, "known_hosts"));
            knownHostsPaths.Add(Path.Combine(khDir, "known_hosts2"));
        }

        return new SshResolvedConfig(
            HostName: finalHostName,
            User: finalUser,
            Port: finalPort,
            IdentityFiles: resolvedIdentities,
            IdentitiesOnly: cfgIdentitiesOnly ?? false,
            ServerAliveIntervalSeconds: cfgServerAlive ?? 30,
            ConnectTimeoutSeconds: cfgConnectTimeout ?? 15,
            KnownHostsPaths: knownHostsPaths,
            KnownHostsDisabled: knownHostsDisabled,
            GlobalKnownHostsDisabled: cfgGlobalKnownHostsDisabled,
            StrictHostKeyChecking: cfgStrict ?? SshStrictHostKeyChecking.Ask,
            Warnings: warnings);
    }

    /// <summary>Enumerates non-wildcard <c>Host</c> aliases in <c>~/.ssh/config</c> for <c>/ssh hosts</c>.</summary>
    public IReadOnlyList<SshHostAliasEntry> ListAliases(int maxEntries = 200)
    {
        var state = new ParseState();
        List<ConfigNode> rootNodes;
        try
        {
            rootNodes = LoadFileRecursive(_configPath, depth: 0, state, optionalMissing: true);
        }
        catch (InvalidOperationException)
        {
            return Array.Empty<SshHostAliasEntry>();
        }

        var hasMatch = FindFirstMatch(rootNodes) is not null;
        var aliases = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectNonWildcardAliases(rootNodes, aliases, seen);

        var result = new List<SshHostAliasEntry>(Math.Min(aliases.Count, maxEntries));
        foreach (var alias in aliases.Take(maxEntries))
        {
            var matched = new List<ConfigDirective>();
            CollectMatchedDirectives(rootNodes, alias, enclosingActive: true, matched);

            string? hostName = null;
            string? user = null;
            int? port = null;
            string? identity = null;
            string? unsupportedDir = null;
            string? unsupportedReason = null;

            if (hasMatch)
            {
                unsupportedDir = "Match";
                unsupportedReason = "Config contains unsupported Match directive.";
            }

            foreach (var d in matched)
            {
                var kw = d.Keyword.ToLowerInvariant();
                if (unsupportedDir is null && TryGetUnsupportedReason(d, out var dirName, out var reason))
                {
                    unsupportedDir = TerminalSanitizer.SanitizeSingleLine(dirName, 64);
                    unsupportedReason = TerminalSanitizer.SanitizeSingleLine(reason, 160);
                }

                switch (kw)
                {
                    case "hostname": hostName ??= d.Arguments.FirstOrDefault(); break;
                    case "user": user ??= d.Arguments.FirstOrDefault(); break;
                    case "port":
                        if (port is null && int.TryParse(d.Arguments.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var p))
                            port = p;
                        break;
                    case "identityfile": identity ??= d.Arguments.FirstOrDefault(); break;
                }
            }

            result.Add(new SshHostAliasEntry(
                Alias: TerminalSanitizer.SanitizeSingleLine(alias, 64),
                HostName: hostName is null ? null : TerminalSanitizer.SanitizeSingleLine(hostName, 128),
                User: user is null ? null : TerminalSanitizer.SanitizeSingleLine(user, 64),
                Port: port,
                IdentityFile: identity is null ? null : TerminalSanitizer.SanitizeSingleLine(identity, 128),
                UnsupportedDirective: unsupportedDir,
                UnsupportedReason: unsupportedReason));
        }

        return result;
    }

    private List<ConfigNode> LoadFileRecursive(
        string filePath,
        int depth,
        ParseState state,
        bool optionalMissing)
    {
        if (depth > MaxIncludeDepth)
            throw new InvalidOperationException($"SSH config Include recursion depth exceeded {MaxIncludeDepth}.");

        var canonical = Path.GetFullPath(filePath);
        if (!state.VisitedFiles.Add(canonical))
            throw new InvalidOperationException($"SSH config Include cycle detected involving '{SanitizeDiag(canonical)}'.");

        try
        {
            var rawBytes = ReadBoundedRegularConfigFile(canonical, state, optionalMissing, out var notFound);
            if (notFound)
                return [];

            var content = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(rawBytes);
            var lines = content.Split('\n');
            var nodes = new List<ConfigNode>();

            for (var idx = 0; idx < lines.Length; idx++)
            {
                var lineNum = idx + 1;
                var line = lines[idx].TrimEnd('\r').Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                    continue;

                if (!TryParseDirectiveLine(line, out var keyword, out var args))
                    throw new InvalidOperationException($"Malformed SSH config line at {SanitizeDiag(canonical)}:{lineNum}.");

                if (keyword.Equals("Host", StringComparison.OrdinalIgnoreCase))
                {
                    nodes.Add(new HostNode(args, canonical, lineNum));
                    continue;
                }

                if (keyword.Equals("Match", StringComparison.OrdinalIgnoreCase))
                {
                    nodes.Add(new MatchNode(canonical, lineNum));
                    continue;
                }

                if (keyword.Equals("Include", StringComparison.OrdinalIgnoreCase))
                {
                    var children = new List<List<ConfigNode>>();
                    foreach (var pat in args)
                    {
                        foreach (var inc in ExpandConfinedIncludePattern(pat, state, canonical, lineNum))
                        {
                            children.Add(LoadFileRecursive(inc, depth + 1, state, optionalMissing: false));
                        }
                    }
                    nodes.Add(new IncludeNode(children));
                    continue;
                }

                nodes.Add(new DirectiveNode(new ConfigDirective(keyword, args, canonical, lineNum)));
            }

            return nodes;
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidOperationException($"SSH config '{SanitizeDiag(canonical)}' is not valid UTF-8.", ex);
        }
        finally
        {
            state.VisitedFiles.Remove(canonical);
        }
    }

    private static byte[] ReadBoundedRegularConfigFile(
        string canonicalPath,
        ParseState state,
        bool optionalMissing,
        out bool notFound)
    {
        notFound = false;
        try
        {
            var fi = new FileInfo(canonicalPath);
            if (fi.LinkTarget is not null ||
                (fi.Attributes != (FileAttributes)(-1) && fi.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            {
                throw new InvalidOperationException($"Refusing symlink/reparse SSH config file '{SanitizeDiag(canonicalPath)}'.");
            }
        }
        catch (FileNotFoundException) when (optionalMissing)
        {
            notFound = true;
            return Array.Empty<byte>();
        }
        catch (DirectoryNotFoundException) when (optionalMissing)
        {
            notFound = true;
            return Array.Empty<byte>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Failed to inspect SSH config '{SanitizeDiag(canonicalPath)}': {SanitizeDiag(ex.Message)}", ex);
        }

        FileStream fs;
        try
        {
            fs = new FileStream(canonicalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (FileNotFoundException) when (optionalMissing)
        {
            notFound = true;
            return Array.Empty<byte>();
        }
        catch (DirectoryNotFoundException) when (optionalMissing)
        {
            notFound = true;
            return Array.Empty<byte>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException($"Failed to read SSH config '{SanitizeDiag(canonicalPath)}': {SanitizeDiag(ex.Message)}", ex);
        }

        using (fs)
        {
            if (fs.SafeFileHandle.Type != FileHandleType.RegularFile)
                throw new InvalidOperationException($"SSH config '{SanitizeDiag(canonicalPath)}' is not a regular file.");

            using var ms = new MemoryStream();
            var buf = new byte[8192];
            int read;
            while ((read = fs.Read(buf, 0, buf.Length)) > 0)
            {
                state.TotalBytes += read;
                if (state.TotalBytes > MaxTotalBytes)
                    throw new InvalidOperationException($"SSH config exceeded max total size of {MaxTotalBytes} bytes.");
                ms.Write(buf, 0, read);
            }
            return ms.ToArray();
        }
    }

    private IEnumerable<string> ExpandConfinedIncludePattern(
        string rawPattern,
        ParseState state,
        string sourceFile,
        int lineNumber)
    {
        var expanded = ExpandHomeRaw(rawPattern, "Include");
        var rooted = Path.IsPathRooted(expanded)
            ? Path.GetFullPath(expanded)
            : Path.GetFullPath(Path.Combine(_sshDirectory, expanded));

        // Confine config Includes strictly under user-owned _sshDirectory so an Include cannot
        // pull in files from the workspace or outside ~/.ssh.
        if (!IsPathUnderDirectory(rooted, _sshDirectory))
        {
            throw new InvalidOperationException(
                $"SSH config Include '{SanitizeDiag(rawPattern)}' at {SanitizeDiag(sourceFile)}:{lineNumber} escapes '{SanitizeDiag(_sshDirectory)}'.");
        }

        var dir = Path.GetDirectoryName(rooted);
        var filePat = Path.GetFileName(rooted);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(filePat))
            return Array.Empty<string>();

        if (!filePat.Contains('*', StringComparison.Ordinal) && !filePat.Contains('?', StringComparison.Ordinal))
        {
            // Explicit file include: missing file is optional per OpenSSH, but errors fail closed.
            if (!Path.Exists(rooted))
                return Array.Empty<string>();
            if (++state.IncludedFileCount > MaxIncludedFiles)
                throw new InvalidOperationException($"SSH config exceeded max {MaxIncludedFiles} included files.");
            return [rooted];
        }

        if (!Directory.Exists(dir))
            return Array.Empty<string>();

        var dirInfo = new DirectoryInfo(dir);
        if (dirInfo.LinkTarget is not null || dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"SSH config Include directory '{SanitizeDiag(dir)}' must not be a symlink.");

        // Bound file count while enumerating BEFORE sorting.
        var matches = new List<string>();
        foreach (var candidate in Directory.EnumerateFiles(dir, filePat, SearchOption.TopDirectoryOnly))
        {
            if (++state.IncludedFileCount > MaxIncludedFiles)
                throw new InvalidOperationException($"SSH config exceeded max {MaxIncludedFiles} included files.");
            matches.Add(Path.GetFullPath(candidate));
        }

        matches.Sort(StringComparer.Ordinal);
        return matches;
    }

    private static MatchNode? FindFirstMatch(List<ConfigNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node is MatchNode m)
                return m;
            if (node is IncludeNode inc)
            {
                foreach (var child in inc.Children)
                {
                    if (FindFirstMatch(child) is { } found)
                        return found;
                }
            }
        }
        return null;
    }

    private static void CollectNonWildcardAliases(List<ConfigNode> nodes, List<string> aliases, HashSet<string> seen)
    {
        foreach (var node in nodes)
        {
            if (node is HostNode h)
            {
                foreach (var pat in h.Patterns)
                {
                    if (string.IsNullOrWhiteSpace(pat) ||
                        pat.Contains('*', StringComparison.Ordinal) ||
                        pat.Contains('?', StringComparison.Ordinal) ||
                        pat.StartsWith('!'))
                        continue;
                    if (seen.Add(pat))
                        aliases.Add(pat);
                }
            }
            else if (node is IncludeNode inc)
            {
                foreach (var child in inc.Children)
                    CollectNonWildcardAliases(child, aliases, seen);
            }
        }
    }

    /// <summary>
    /// Evaluates hierarchical Host/Include scoping:
    /// - Directives before the first <c>Host</c> in a file inherit <paramref name="enclosingActive"/>.
    /// - An <c>Include</c> inside an inactive <c>Host</c> block is skipped completely (its internal
    ///   <c>Host</c> blocks cannot reactivate matching!).
    /// - Exiting an <c>Include</c> restores the parent's <c>currentActive</c> state!
    /// </summary>
    private static void CollectMatchedDirectives(
        List<ConfigNode> nodes,
        string host,
        bool enclosingActive,
        List<ConfigDirective> matched)
    {
        var currentActive = enclosingActive;
        foreach (var node in nodes)
        {
            switch (node)
            {
                case HostNode h:
                    currentActive = enclosingActive && MatchesHostPatterns(host, h.Patterns);
                    break;
                case IncludeNode inc:
                    if (currentActive)
                    {
                        foreach (var child in inc.Children)
                            CollectMatchedDirectives(child, host, enclosingActive: true, matched);
                    }
                    break;
                case DirectiveNode d:
                    if (currentActive)
                        matched.Add(d.Directive);
                    break;
            }
        }
    }

    internal static bool MatchesHostPatterns(string target, IReadOnlyList<string> patterns)
    {
        var anyPositiveMatch = false;
        foreach (var pat in patterns)
        {
            if (string.IsNullOrEmpty(pat))
                continue;
            if (pat.StartsWith('!'))
            {
                if (WildcardMatch(target, pat[1..]))
                    return false;
            }
            else if (WildcardMatch(target, pat))
            {
                anyPositiveMatch = true;
            }
        }
        return anyPositiveMatch;
    }

    internal static bool WildcardMatch(string input, string pattern)
    {
        int i = 0, p = 0, starIdx = -1, matchIdx = 0;
        while (i < input.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(input[i])))
            {
                i++;
                p++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                starIdx = p++;
                matchIdx = i;
            }
            else if (starIdx != -1)
            {
                p = starIdx + 1;
                i = ++matchIdx;
            }
            else
            {
                return false;
            }
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    private static void ValidateMatchedDirectives(List<ConfigDirective> matched, string targetLabel)
    {
        foreach (var d in matched)
        {
            if (TryGetUnsupportedReason(d, out var dirName, out var reason))
            {
                throw new InvalidOperationException(
                    $"SSH config for '{SanitizeDiag(targetLabel)}' uses unsupported directive '{SanitizeDiag(dirName)}' at {SanitizeDiag(d.FilePath)}:{d.LineNumber}: {SanitizeDiag(reason)} " +
                    "Connect with an explicit host/port or remove the unsupported directive.");
            }
        }
    }

    private static bool TryGetUnsupportedReason(ConfigDirective d, out string directiveName, out string reason)
    {
        directiveName = d.Keyword;
        var kw = d.Keyword.ToLowerInvariant();
        var val = d.Arguments.Count > 0 ? d.Arguments[0] : string.Empty;

        switch (kw)
        {
            case "host":
            case "hostname":
            case "user":
            case "port":
            case "identitiesonly":
            case "serveraliveinterval":
            case "connecttimeout":
            case "userknownhostsfile":
            case "stricthostkeychecking":
            case "identityfile":
            case "include":
                reason = string.Empty;
                return false;

            case "globalknownhostsfile":
                if ((d.Arguments.Count == 1 && val.Equals("none", StringComparison.OrdinalIgnoreCase)) ||
                    IsDefaultGlobalKnownHosts(d.Arguments))
                {
                    reason = string.Empty;
                    return false;
                }
                reason = "Custom GlobalKnownHostsFile paths are not supported.";
                return true;

            // Safe client UI / cosmetic / non-security directives
            case "compression":
            case "serveralivecountmax":
            case "tcpkeepalive":
            case "addkeystoagent":
            case "usekeychain":
            case "visualhostkey":
            case "sendenv":
            case "setenv":
            case "requesttty":
            case "controlmaster":
            case "controlpath":
            case "controlpersist":
            case "loglevel":
            case "hashknownhosts":
            case "updatehostkeys":
            case "forwardx11":
            case "ignoreunknown":
                reason = string.Empty;
                return false;

            // Harmless no-op forms of directives whose active forms alter routing/security
            case "proxyjump":
            case "proxycommand":
            case "remotecommand":
                if (d.Arguments.Count == 1 && val.Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    reason = string.Empty;
                    return false;
                }
                reason = $"{d.Keyword} is not supported in v1.";
                return true;

            case "permitlocalcommand":
            case "canonicalizehostname":
            case "forwardagent":
            case "verifyhostkeydns":
                if (d.Arguments.Count == 1 && val.Equals("no", StringComparison.OrdinalIgnoreCase))
                {
                    reason = string.Empty;
                    return false;
                }
                reason = $"{d.Keyword} '{val}' alters routing, trust, or execution.";
                return true;

            default:
                // Default-deny for all unlisted security/auth/algorithm/routing directives
                // (including CheckHostIP, BatchMode, IdentityAgent, PasswordAuthentication,
                // HostKeyAlgorithms, PubkeyAcceptedAlgorithms, PreferredAuthentications,
                // CertificateFile, RevokedHostKeys, HostKeyAlias, LocalCommand, etc.).
                reason = $"Directive '{d.Keyword}' is not in the supported OpenSSH subset.";
                return true;
        }
    }

    private static bool IsDefaultGlobalKnownHosts(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
            return false;
        foreach (var a in args)
        {
            if (!a.Equals("/etc/ssh/ssh_known_hosts", StringComparison.Ordinal) &&
                !a.Equals("/etc/ssh/ssh_known_hosts2", StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private string ExpandTokensStrict(
        string value,
        string resolvedHost,
        int port,
        string user,
        string originalTargetHost,
        bool expandTilde,
        string allowedTokens,
        string directiveName)
    {
        var working = expandTilde ? ExpandHomeRaw(value, directiveName) : value;
        var sb = new StringBuilder(working.Length);
        for (var i = 0; i < working.Length; i++)
        {
            if (working[i] == '%')
            {
                if (i + 1 >= working.Length)
                {
                    throw new InvalidOperationException(
                        $"Dangling '%' token in SSH config {directiveName}.");
                }

                var next = working[++i];
                if (!allowedTokens.Contains(next, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Unsupported token '%{next}' in SSH config {directiveName}.");
                }

                switch (next)
                {
                    case '%': sb.Append('%'); break;
                    case 'h': sb.Append(resolvedHost); break;
                    case 'p': sb.Append(port.ToString(CultureInfo.InvariantCulture)); break;
                    case 'r': sb.Append(user); break;
                    case 'n': sb.Append(originalTargetHost); break;
                }
                continue;
            }
            sb.Append(working[i]);
        }
        return sb.ToString();
    }

    private string ExpandHomeRaw(string path, string directive)
    {
        if (path == "~")
            return _userHome;
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var remainder = path[2..];
            if (remainder.Length == 0)
                return _userHome;
            if (Path.IsPathRooted(remainder) || remainder.StartsWith('/') || remainder.StartsWith('\\'))
                throw new InvalidOperationException($"Invalid tilde path in SSH config {directive}.");
            return Path.Combine(_userHome, remainder);
        }
        return path;
    }

    private string ResolveConfigDerivedPath(string expandedPath, string directive)
    {
        ValidateResolvedPath(expandedPath, directive);
        // Relative paths in user ~/.ssh/config MUST resolve relative to user home, never workspace CWD!
        var combined = Path.IsPathRooted(expandedPath)
            ? expandedPath
            : Path.Combine(_userHome, expandedPath);
        return Path.GetFullPath(combined);
    }

    private string ResolveCliPath(string rawPath, string directive)
    {
        var expanded = ExpandHomeRaw(rawPath, directive);
        ValidateResolvedPath(expanded, directive);
        return Path.GetFullPath(expanded);
    }

    private static void ValidateResolvedPath(string path, string directive)
    {
        if (string.IsNullOrWhiteSpace(path) || TerminalSanitizer.ContainsControlOrBidi(path))
            throw new InvalidOperationException($"Resolved SSH config {directive} path is empty or contains disallowed characters.");
    }

    private static bool IsPathUnderDirectory(string candidatePath, string directoryPath)
    {
        var rel = Path.GetRelativePath(directoryPath, candidatePath);
        return rel != ".." &&
               !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
               !rel.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal) &&
               !Path.IsPathRooted(rel);
    }

    private static string RequireSingleValue(ConfigDirective d)
    {
        if (d.Arguments.Count != 1 || string.IsNullOrWhiteSpace(d.Arguments[0]))
        {
            throw new InvalidOperationException(
                $"SSH config directive '{SanitizeDiag(d.Keyword)}' requires exactly one argument at {SanitizeDiag(d.FilePath)}:{d.LineNumber}.");
        }
        return d.Arguments[0];
    }

    private static bool ParseYesNo(ConfigDirective d)
    {
        var val = RequireSingleValue(d);
        if (val.Equals("yes", StringComparison.OrdinalIgnoreCase) || val.Equals("true", StringComparison.OrdinalIgnoreCase))
            return true;
        if (val.Equals("no", StringComparison.OrdinalIgnoreCase) || val.Equals("false", StringComparison.OrdinalIgnoreCase))
            return false;
        throw new InvalidOperationException(
            $"Invalid boolean value '{SanitizeDiag(val)}' for '{SanitizeDiag(d.Keyword)}' at {SanitizeDiag(d.FilePath)}:{d.LineNumber}.");
    }

    private static bool TryParseDirectiveLine(
        string line,
        out string keyword,
        out List<string> args)
    {
        keyword = string.Empty;
        args = [];

        var i = 0;
        while (i < line.Length && !char.IsWhiteSpace(line[i]) && line[i] != '=')
            i++;

        if (i == 0)
            return false;

        keyword = line[..i];
        while (i < line.Length && char.IsWhiteSpace(line[i]))
            i++;
        if (i < line.Length && line[i] == '=')
        {
            i++;
            while (i < line.Length && char.IsWhiteSpace(line[i]))
                i++;
        }

        if (i >= line.Length)
            return false;

        return TryTokenizeArguments(line[i..], out args) && args.Count > 0;
    }

    internal static bool TryTokenizeArguments(string raw, out List<string> tokens)
    {
        tokens = [];
        var i = 0;
        while (i < raw.Length)
        {
            while (i < raw.Length && char.IsWhiteSpace(raw[i]))
                i++;
            if (i >= raw.Length)
                break;

            // Unquoted '#' at token start begins an inline comment.
            if (raw[i] == '#')
                break;

            var sb = new StringBuilder();
            var inDoubleQuotes = false;
            while (i < raw.Length)
            {
                var c = raw[i];
                if (inDoubleQuotes)
                {
                    if (c == '\\' && i + 1 < raw.Length && raw[i + 1] == '"')
                    {
                        sb.Append('"');
                        i += 2;
                        continue;
                    }
                    if (c == '"')
                    {
                        inDoubleQuotes = false;
                        i++;
                        continue;
                    }
                    sb.Append(c);
                    i++;
                }
                else
                {
                    if (c == '"')
                    {
                        inDoubleQuotes = true;
                        i++;
                        continue;
                    }
                    if (char.IsWhiteSpace(c))
                        break;
                    sb.Append(c);
                    i++;
                }
            }

            if (inDoubleQuotes)
            {
                // Unterminated quote -> fail closed.
                tokens.Clear();
                return false;
            }

            tokens.Add(sb.ToString());
        }
        return true;
    }

    private static string SanitizeDiag(string text) => TerminalSanitizer.SanitizeSingleLine(text, 160);

    private sealed class ParseState
    {
        public HashSet<string> VisitedFiles { get; } = new(StringComparer.Ordinal);
        public int IncludedFileCount { get; set; }
        public long TotalBytes { get; set; }
    }

    private abstract record ConfigNode;
    private sealed record HostNode(IReadOnlyList<string> Patterns, string FilePath, int LineNumber) : ConfigNode;
    private sealed record MatchNode(string FilePath, int LineNumber) : ConfigNode;
    private sealed record IncludeNode(IReadOnlyList<List<ConfigNode>> Children) : ConfigNode;
    private sealed record DirectiveNode(ConfigDirective Directive) : ConfigNode;

    private sealed record ConfigDirective(
        string Keyword,
        IReadOnlyList<string> Arguments,
        string FilePath,
        int LineNumber);
}
