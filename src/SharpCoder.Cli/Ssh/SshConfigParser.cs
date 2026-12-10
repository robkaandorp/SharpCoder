using System.Globalization;
using System.Text;

namespace SharpCoder.Cli;

/// <summary>
/// Bounded, fail-closed parser for a documented safe subset of OpenSSH <c>~/.ssh/config</c>.
/// Reads user-owned SSH configuration only (never workspace files, <c>config.yaml</c>, or dotenv).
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

    /// <summary>Resolves OpenSSH configuration for <paramref name="target"/>.</summary>
    public SshResolvedConfig Resolve(
        SshTarget target,
        IReadOnlyList<string>? cliIdentityFiles = null,
        string? defaultKnownHostsDir = null)
    {
        ArgumentNullException.ThrowIfNull(target);

        var warnings = new List<string>();
        var state = new ParseState();
        var directives = new List<ConfigDirective>();

        if (File.Exists(_configPath))
        {
            LoadFileRecursive(_configPath, depth: 0, state, directives, includeErrorsFatal: true);
        }

        // Fail closed if any Match block exists in the active config, because Match conditions
        // (exec/tagged/localnetwork/user/etc.) are not evaluated and could alter routing or trust.
        var firstMatch = directives.FirstOrDefault(d =>
            d.Keyword.Equals("Match", StringComparison.OrdinalIgnoreCase));
        if (firstMatch is not null)
        {
            throw new InvalidOperationException(
                $"SSH config uses unsupported 'Match' directive at {firstMatch.FilePath}:{firstMatch.LineNumber}. " +
                "Connect with an explicit host/port or remove the unsupported directive.");
        }

        var matchName = target.Host;
        var matchedDirectives = FilterDirectivesForHost(directives, matchName);

        // Validate fail-closed security/routing/algorithm directives on matched blocks before applying.
        ValidateMatchedDirectives(matchedDirectives, target.OriginalInput);

        string? cfgHostName = null;
        string? cfgUser = null;
        int? cfgPort = null;
        bool? cfgIdentitiesOnly = null;
        int? cfgServerAlive = null;
        int? cfgConnectTimeout = null;
        string? cfgKnownHostsRaw = null;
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
                                $"Invalid Port '{portStr}' in SSH config at {d.FilePath}:{d.LineNumber}.");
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
                            throw new InvalidOperationException($"Invalid ServerAliveInterval '{val}' at {d.FilePath}:{d.LineNumber}.");
                        cfgServerAlive = sec;
                    }
                    break;
                case "connecttimeout":
                    if (cfgConnectTimeout is null)
                    {
                        var val = RequireSingleValue(d);
                        if (!int.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out var sec) || sec < 1 || sec > 600)
                            throw new InvalidOperationException($"Invalid ConnectTimeout '{val}' at {d.FilePath}:{d.LineNumber}.");
                        cfgConnectTimeout = sec;
                    }
                    break;
                case "userknownhostsfile":
                    cfgKnownHostsRaw ??= d.RawArguments;
                    break;
                case "globalknownhostsfile":
                    if (!cfgGlobalKnownHostsDisabled)
                    {
                        var val = RequireSingleValue(d);
                        if (val.Equals("none", StringComparison.OrdinalIgnoreCase))
                        {
                            cfgGlobalKnownHostsDisabled = true;
                        }
                        else if (!IsDefaultGlobalKnownHosts(d.Arguments))
                        {
                            throw new InvalidOperationException(
                                $"SSH config for '{target.OriginalInput}' uses unsupported GlobalKnownHostsFile '{val}' at {d.FilePath}:{d.LineNumber}.");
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
                                    $"SSH config sets StrictHostKeyChecking {val} at {d.FilePath}:{d.LineNumber}; SharpCoder clamps host-key verification to 'ask'.");
                                break;
                            default:
                                throw new InvalidOperationException(
                                    $"Unsupported StrictHostKeyChecking value '{val}' at {d.FilePath}:{d.LineNumber}.");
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

        // Resolution precedence: CLI / target > ssh_config > defaults
        var finalUser = target.User ?? cfgUser ?? _defaultUserName;
        var finalPort = target.Port ?? cfgPort ?? 22;
        var rawHostName = cfgHostName ?? target.Host;
        var finalHostName = ExpandTokens(rawHostName, rawHostName, finalPort, finalUser, target.Host, expandTilde: false);

        // Post-expansion validation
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
                var expanded = ExpandHomeAndValidatePath(cliKey.Trim(), "IdentityFile");
                if (!resolvedIdentities.Contains(expanded, StringComparer.Ordinal))
                    resolvedIdentities.Add(expanded);
            }
        }

        foreach (var rawId in cfgIdentityFiles)
        {
            if (string.Equals(rawId, "none", StringComparison.OrdinalIgnoreCase))
                continue;
            var expanded = ExpandTokens(rawId, finalHostName, finalPort, finalUser, target.Host, expandTilde: true);
            ValidateResolvedPath(expanded, "IdentityFile");
            if (!resolvedIdentities.Contains(expanded, StringComparer.Ordinal))
                resolvedIdentities.Add(expanded);
        }

        var knownHostsPaths = new List<string>();
        var knownHostsDisabled = false;
        if (cfgKnownHostsRaw is not null)
        {
            var tokens = TokenizeArguments(cfgKnownHostsRaw);
            if (tokens.Count == 1 && tokens[0].Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                knownHostsDisabled = true;
            }
            else
            {
                foreach (var tok in tokens)
                {
                    if (tok.Equals("none", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var expanded = ExpandTokens(tok, finalHostName, finalPort, finalUser, target.Host, expandTilde: true);
                    ValidateResolvedPath(expanded, "UserKnownHostsFile");
                    if (!knownHostsPaths.Contains(expanded, StringComparer.Ordinal))
                        knownHostsPaths.Add(expanded);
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
        if (!File.Exists(_configPath))
            return Array.Empty<SshHostAliasEntry>();

        var state = new ParseState();
        var directives = new List<ConfigDirective>();
        LoadFileRecursive(_configPath, depth: 0, state, directives, includeErrorsFatal: false);

        var hasMatch = directives.Any(d => d.Keyword.Equals("Match", StringComparison.OrdinalIgnoreCase));
        var aliases = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in directives)
        {
            if (!d.Keyword.Equals("Host", StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var pat in d.Arguments)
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

        var result = new List<SshHostAliasEntry>(Math.Min(aliases.Count, maxEntries));
        foreach (var alias in aliases.Take(maxEntries))
        {
            var matched = FilterDirectivesForHost(directives, alias);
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
                    unsupportedDir = dirName;
                    unsupportedReason = reason;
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

    private void LoadFileRecursive(
        string filePath,
        int depth,
        ParseState state,
        List<ConfigDirective> output,
        bool includeErrorsFatal)
    {
        if (depth > MaxIncludeDepth)
            throw new InvalidOperationException($"SSH config Include recursion depth exceeded {MaxIncludeDepth} at '{filePath}'.");

        var canonical = Path.GetFullPath(filePath);
        if (!state.VisitedFiles.Add(canonical))
            throw new InvalidOperationException($"SSH config Include cycle detected involving '{canonical}'.");

        try
        {
            if (depth > 0)
            {
                if (++state.IncludedFileCount > MaxIncludedFiles)
                    throw new InvalidOperationException($"SSH config exceeded max {MaxIncludedFiles} included files.");
            }

            byte[] rawBytes;
            try
            {
                rawBytes = File.ReadAllBytes(canonical);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (includeErrorsFatal)
                    throw new InvalidOperationException($"Failed to read SSH config '{canonical}': {ex.Message}", ex);
                return;
            }

            state.TotalBytes += rawBytes.Length;
            if (state.TotalBytes > MaxTotalBytes)
                throw new InvalidOperationException($"SSH config exceeded max total size of {MaxTotalBytes} bytes.");

            var content = Encoding.UTF8.GetString(rawBytes);
            var lines = content.Split('\n');
            if (depth == 0)
                output.Add(new ConfigDirective("Host", "*", ["*"], canonical, 0));

            for (var idx = 0; idx < lines.Length; idx++)
            {
                var lineNum = idx + 1;
                var line = lines[idx].TrimEnd('\r').Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                    continue;

                if (!TryParseDirectiveLine(line, out var keyword, out var rawArgs, out var args))
                    throw new InvalidOperationException($"Malformed SSH config line at {canonical}:{lineNum}.");

                if (keyword.Equals("Host", StringComparison.OrdinalIgnoreCase))
                {
                    output.Add(new ConfigDirective(keyword, rawArgs, args, canonical, lineNum));
                    continue;
                }

                if (keyword.Equals("Match", StringComparison.OrdinalIgnoreCase))
                {
                    output.Add(new ConfigDirective(keyword, rawArgs, args, canonical, lineNum));
                    continue;
                }

                if (keyword.Equals("Include", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var pat in args)
                    {
                        var includePaths = ExpandIncludePattern(pat);
                        foreach (var inc in includePaths)
                            LoadFileRecursive(inc, depth + 1, state, output, includeErrorsFatal);
                    }
                    continue;
                }

                output.Add(new ConfigDirective(keyword, rawArgs, args, canonical, lineNum));
            }
        }
        finally
        {
            state.VisitedFiles.Remove(canonical);
        }
    }

    private IEnumerable<string> ExpandIncludePattern(string rawPattern)
    {
        var expanded = ExpandHomeRaw(rawPattern);
        var rooted = Path.IsPathRooted(expanded)
            ? expanded
            : Path.Combine(_sshDirectory, expanded);

        var dir = Path.GetDirectoryName(rooted);
        var filePat = Path.GetFileName(rooted);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(filePat))
            return Array.Empty<string>();

        if (!filePat.Contains('*', StringComparison.Ordinal) && !filePat.Contains('?', StringComparison.Ordinal))
        {
            return File.Exists(rooted) ? [rooted] : Array.Empty<string>();
        }

        if (!Directory.Exists(dir))
            return Array.Empty<string>();

        return Directory.EnumerateFiles(dir, filePat, SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.Ordinal);
    }

    private static List<ConfigDirective> FilterDirectivesForHost(List<ConfigDirective> all, string host)
    {
        var matched = new List<ConfigDirective>();
        var currentBlockMatches = true; // Directives before any Host block apply globally (Host *)

        foreach (var d in all)
        {
            if (d.Keyword.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                currentBlockMatches = MatchesHostPatterns(host, d.Arguments);
                continue;
            }
            if (currentBlockMatches)
                matched.Add(d);
        }

        return matched;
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
                    $"SSH config for '{targetLabel}' uses unsupported directive '{dirName}' at {d.FilePath}:{d.LineNumber}: {reason} " +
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
                if (val.Equals("none", StringComparison.OrdinalIgnoreCase) || IsDefaultGlobalKnownHosts(d.Arguments))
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
                if (val.Equals("none", StringComparison.OrdinalIgnoreCase))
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
                if (val.Equals("no", StringComparison.OrdinalIgnoreCase))
                {
                    reason = string.Empty;
                    return false;
                }
                reason = $"{d.Keyword} '{val}' alters routing, trust, or execution.";
                return true;

            case "checkhostip":
                if (val.Equals("yes", StringComparison.OrdinalIgnoreCase))
                {
                    reason = string.Empty;
                    return false;
                }
                reason = "Disabling CheckHostIP is not supported.";
                return true;

            default:
                // Default-deny for any unlisted security/auth/algorithm/routing directive (e.g.
                // BatchMode, IdentityAgent, PasswordAuthentication, HostKeyAlgorithms,
                // PubkeyAcceptedAlgorithms, PreferredAuthentications, CertificateFile,
                // RevokedHostKeys, HostKeyAlias, LocalCommand, etc.).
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

    private string ExpandTokens(
        string value,
        string resolvedHost,
        int port,
        string user,
        string originalTargetHost,
        bool expandTilde)
    {
        var working = expandTilde ? ExpandHomeRaw(value) : value;
        var sb = new StringBuilder(working.Length);
        for (var i = 0; i < working.Length; i++)
        {
            if (working[i] == '%' && i + 1 < working.Length)
            {
                var next = working[i + 1];
                switch (next)
                {
                    case '%': sb.Append('%'); i++; continue;
                    case 'h': sb.Append(resolvedHost); i++; continue;
                    case 'p': sb.Append(port.ToString(CultureInfo.InvariantCulture)); i++; continue;
                    case 'r': sb.Append(user); i++; continue;
                    case 'n': sb.Append(originalTargetHost); i++; continue;
                }
            }
            sb.Append(working[i]);
        }
        return sb.ToString();
    }

    private string ExpandHomeRaw(string path)
    {
        if (path == "~")
            return _userHome;
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            return Path.Combine(_userHome, path[2..]);
        return path;
    }

    private string ExpandHomeAndValidatePath(string path, string directive)
    {
        var expanded = Path.GetFullPath(ExpandHomeRaw(path));
        ValidateResolvedPath(expanded, directive);
        return expanded;
    }

    private static void ValidateResolvedPath(string path, string directive)
    {
        if (string.IsNullOrWhiteSpace(path) || TerminalSanitizer.ContainsControlOrBidi(path))
            throw new InvalidOperationException($"Resolved SSH config {directive} path is empty or contains disallowed characters.");
    }

    private static string RequireSingleValue(ConfigDirective d)
    {
        if (d.Arguments.Count == 0 || string.IsNullOrWhiteSpace(d.Arguments[0]))
            throw new InvalidOperationException($"SSH config directive '{d.Keyword}' is missing a value at {d.FilePath}:{d.LineNumber}.");
        return d.Arguments[0];
    }

    private static bool ParseYesNo(ConfigDirective d)
    {
        var val = RequireSingleValue(d);
        if (val.Equals("yes", StringComparison.OrdinalIgnoreCase) || val.Equals("true", StringComparison.OrdinalIgnoreCase))
            return true;
        if (val.Equals("no", StringComparison.OrdinalIgnoreCase) || val.Equals("false", StringComparison.OrdinalIgnoreCase))
            return false;
        throw new InvalidOperationException($"Invalid boolean value '{val}' for '{d.Keyword}' at {d.FilePath}:{d.LineNumber}.");
    }

    private static bool TryParseDirectiveLine(
        string line,
        out string keyword,
        out string rawArgs,
        out List<string> args)
    {
        keyword = string.Empty;
        rawArgs = string.Empty;
        args = [];

        var i = 0;
        while (i < line.Length && !char.IsWhiteSpace(line[i]) && line[i] != '=')
            i++;

        if (i == 0)
            return false;

        keyword = line[..i];
        while (i < line.Length && (char.IsWhiteSpace(line[i]) || line[i] == '='))
            i++;

        if (i >= line.Length)
            return false;

        rawArgs = StripTrailingInlineComment(line[i..]).Trim();
        args = TokenizeArguments(rawArgs);
        return args.Count > 0;
    }

    private static string StripTrailingInlineComment(string s)
    {
        var inQuotes = false;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '"')
                inQuotes = !inQuotes;
            else if (s[i] == '#' && !inQuotes && (i == 0 || char.IsWhiteSpace(s[i - 1])))
                return s[..i];
        }
        return s;
    }

    internal static List<string> TokenizeArguments(string raw)
    {
        var list = new List<string>();
        var i = 0;
        while (i < raw.Length)
        {
            while (i < raw.Length && char.IsWhiteSpace(raw[i]))
                i++;
            if (i >= raw.Length)
                break;

            var sb = new StringBuilder();
            var inQuotes = false;
            while (i < raw.Length)
            {
                var c = raw[i];
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    i++;
                    continue;
                }
                if (!inQuotes && char.IsWhiteSpace(c))
                    break;
                sb.Append(c);
                i++;
            }
            list.Add(sb.ToString());
        }
        return list;
    }

    private sealed class ParseState
    {
        public HashSet<string> VisitedFiles { get; } = new(StringComparer.Ordinal);
        public int IncludedFileCount { get; set; }
        public long TotalBytes { get; set; }
    }

    private sealed record ConfigDirective(
        string Keyword,
        string RawArguments,
        IReadOnlyList<string> Arguments,
        string FilePath,
        int LineNumber);
}
