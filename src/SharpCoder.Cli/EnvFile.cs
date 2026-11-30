using System.Text;

namespace SharpCoder.Cli;

/// <summary>Startup summary of a dotenv file. Contains no variable values.</summary>
internal sealed record EnvFileLoadResult(string Path, int AppliedCount, int SkippedExistingCount);

/// <summary>One parsed <c>KEY=value</c> entry.</summary>
internal sealed record EnvFileEntry(string Key, string Value);

/// <summary>
/// Loads simple dotenv files into the process environment before CLI options and providers are
/// resolved. Existing non-blank process environment variables take precedence, so a shell or CI
/// secret is never silently replaced by a file. Values are never logged or displayed.
/// </summary>
internal static class EnvFile
{
    private const string LongOption = "--env";
    private const string ShortOption = "-e";

    internal static bool IsValueOption(string arg) => arg is LongOption or ShortOption;

    internal static bool TryGetAssignedPath(string arg, out string path)
    {
        if (arg.StartsWith(LongOption + "=", StringComparison.Ordinal))
        {
            path = arg[(LongOption.Length + 1)..];
            return true;
        }
        if (arg.StartsWith(ShortOption + "=", StringComparison.Ordinal))
        {
            path = arg[(ShortOption.Length + 1)..];
            return true;
        }
        path = string.Empty;
        return false;
    }

    internal static string RequireNonEmptyPath(string? path, string flag) =>
        string.IsNullOrWhiteSpace(path)
            ? throw new ArgumentException($"{flag} requires a non-empty file path.")
            : path;

    /// <summary>
    /// Finds and applies the command line's env file. Help/version requests skip loading entirely,
    /// so printing usage can never depend on a readable secrets file.
    /// </summary>
    public static EnvFileLoadResult? LoadFromCommandLine(string[] args)
    {
        var path = FindCommandLinePath(args);
        return path is null ? null : Load(path);
    }

    /// <summary>
    /// Returns the explicitly requested env-file path, or <c>null</c> when none was supplied (or
    /// help/version was requested). Used by config startup to apply CLI-over-config precedence.
    /// </summary>
    internal static string? FindCommandLinePath(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        string? path = null;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "-h" or "--help" or "-v" or "--version")
                return null;

            string? candidate;
            if (IsValueOption(arg))
            {
                if (i + 1 >= args.Length)
                    throw new ArgumentException($"Missing value for {arg}.");
                candidate = args[++i];
            }
            else if (TryGetAssignedPath(arg, out var assigned))
            {
                candidate = assigned;
            }
            else
            {
                continue;
            }

            candidate = RequireNonEmptyPath(candidate, arg);
            if (path is not null)
                throw new ArgumentException("--env may be specified only once.");
            path = candidate;
        }

        return path;
    }

    /// <summary>Reads one dotenv file and applies its entries to the current process.</summary>
    public static EnvFileLoadResult Load(string path)
    {
        path = RequireNonEmptyPath(path, LongOption);

        string fullPath;
        string[] lines;
        try
        {
            fullPath = ResolvePath(path);
            lines = File.ReadAllLines(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or
                                   UnauthorizedAccessException or NotSupportedException or
                                   System.Security.SecurityException)
        {
            throw new ArgumentException(
                $"Could not read --env file '{path}': {ex.Message}", nameof(path), ex);
        }

        var entries = Parse(lines);
        return Apply(
            fullPath,
            entries,
            key => Environment.GetEnvironmentVariable(key),
            (key, value) => Environment.SetEnvironmentVariable(key, value));
    }

    /// <summary>Parses dotenv lines without touching the process environment. Used by tests.</summary>
    internal static IReadOnlyList<EnvFileEntry> Parse(IReadOnlyList<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var entries = new List<EnvFileEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (i == 0 && line.Length > 0 && line[0] == '\uFEFF')
                line = line[1..];

            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] is '#' or ';')
                continue;

            // Common dotenv spelling: `export KEY=value`. Require whitespace after the keyword so
            // a variable named `exportFOO` is still parsed as an ordinary key.
            if (trimmed.StartsWith("export", StringComparison.Ordinal) &&
                trimmed.Length > 6 && char.IsWhiteSpace(trimmed[6]))
            {
                trimmed = trimmed[6..].TrimStart();
            }

            var equals = trimmed.IndexOf('=');
            if (equals <= 0)
                throw new ArgumentException($"Invalid --env entry on line {i + 1}: expected KEY=value.");

            var key = trimmed[..equals].Trim();
            if (!IsValidKey(key))
                throw new ArgumentException(
                    $"Invalid --env variable name on line {i + 1}; use letters, digits and underscores, starting with a letter or underscore.");

            if (!seen.Add(key))
                throw new ArgumentException(
                    $"Duplicate --env key on line {i + 1}; each variable may appear only once.");

            var rawValue = trimmed[(equals + 1)..].Trim();
            entries.Add(new EnvFileEntry(key, ParseValue(rawValue, i + 1)));
        }

        return entries;
    }

    /// <summary>Applies parsed entries through injectable accessors, returning only counts.</summary>
    internal static EnvFileLoadResult Apply(
        string fullPath,
        IReadOnlyList<EnvFileEntry> entries,
        Func<string, string?> getExisting,
        Action<string, string?> set)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(getExisting);
        ArgumentNullException.ThrowIfNull(set);

        var applied = 0;
        var skipped = 0;
        foreach (var entry in entries)
        {
            var existing = getExisting(entry.Key);
            if (!string.IsNullOrWhiteSpace(existing))
            {
                skipped++;
                continue;
            }
            set(entry.Key, entry.Value);
            applied++;
        }

        return new EnvFileLoadResult(fullPath, applied, skipped);
    }

    internal static string ResolvePath(string path)
    {
        var expanded = path.Trim();
        var separator = Path.DirectorySeparatorChar;
        var altSeparator = Path.AltDirectorySeparatorChar;
        if (expanded == "~" ||
            expanded.StartsWith("~" + separator, StringComparison.Ordinal) ||
            expanded.StartsWith("~" + altSeparator, StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
                throw new ArgumentException("Could not resolve the user's home directory for --env.");
            var remainder = expanded[1..].TrimStart(separator, altSeparator);
            expanded = Path.Combine(home, remainder);
        }
        return Path.GetFullPath(expanded);
    }

    private static bool IsValidKey(string key)
    {
        if (key.Length == 0 || !(char.IsLetter(key[0]) || key[0] == '_'))
            return false;
        for (var i = 1; i < key.Length; i++)
        {
            if (!(char.IsLetterOrDigit(key[i]) || key[i] == '_'))
                return false;
        }
        return true;
    }

    private static string ParseValue(string raw, int lineNumber)
    {
        if (raw.Length == 0)
            return string.Empty;

        if (raw[0] is '\'' or '"')
        {
            var quote = raw[0];
            var closing = FindClosingQuote(raw, quote);
            if (closing < 0)
                throw new ArgumentException($"Invalid --env value on line {lineNumber}; the closing quote is missing.");

            var trailing = raw[(closing + 1)..].Trim();
            if (trailing.Length > 0 && trailing[0] is not ('#' or ';'))
                throw new ArgumentException($"Invalid --env value on line {lineNumber}; remove text after the closing quote.");

            var inner = raw[1..closing];
            return quote == '"' ? UnescapeDoubleQuoted(inner, lineNumber) : inner;
        }

        // Unquoted values support trailing ` # comment` / ` ; comment`. A hash directly inside a
        // token (for example in a secret) is preserved.
        var comment = FindInlineComment(raw);
        return comment < 0 ? raw : raw[..comment].TrimEnd();
    }

    private static int FindClosingQuote(string text, char quote)
    {
        for (var i = 1; i < text.Length; i++)
        {
            if (quote == '"' && text[i] == '\\')
            {
                i++;
                continue;
            }
            if (text[i] == quote)
                return i;
        }
        return -1;
    }

    private static int FindInlineComment(string text)
    {
        for (var i = 1; i < text.Length; i++)
        {
            if ((text[i] is '#' or ';') && char.IsWhiteSpace(text[i - 1]))
                return i;
        }
        return -1;
    }

    private static string UnescapeDoubleQuoted(string value, int lineNumber)
    {
        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '\\')
            {
                builder.Append(value[i]);
                continue;
            }
            if (i + 1 >= value.Length)
                throw new ArgumentException($"Invalid --env value on line {lineNumber}; a trailing backslash is not supported.");

            builder.Append(value[++i] switch
            {
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                '\\' => '\\',
                '"' => '"',
                _ => throw new ArgumentException(
                    $"Invalid --env value on line {lineNumber}; unsupported escape sequence. Supported escapes are n, r, t, backslash and double quote."),
            });
        }
        return builder.ToString();
    }
}
