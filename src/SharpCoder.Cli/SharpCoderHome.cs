namespace SharpCoder.Cli;

/// <summary>Where the effective SharpCoder home directory came from.</summary>
public enum SharpCoderHomeSource
{
    /// <summary>The default <c>~/.sharpcoder</c> directory is in use.</summary>
    Default,

    /// <summary><c>SHARPCODER_HOME</c> supplied the directory.</summary>
    Environment,

    /// <summary>An explicit <c>--home</c> command-line option supplied the directory.</summary>
    CommandLine,
}

/// <summary>
/// Resolves the CLI home before loading the default YAML config. The home owns configuration,
/// managed sessions and the workspace registry. It is deliberately never a config-file key.
/// </summary>
internal sealed record SharpCoderHome(string Path, SharpCoderHomeSource Source)
{
    public const string HomeEnvironmentVariable = "SHARPCODER_HOME";
    public const string NoSessionHistoryVariable = "SHARPCODER_NO_SESSION_HISTORY";
    public const string SessionRetentionDaysVariable = "SHARPCODER_SESSION_RETENTION_DAYS";
    public const string SessionMaxCheckpointsVariable = "SHARPCODER_SESSION_MAX_CHECKPOINTS";

    private const string LongOption = "--home";

    /// <summary>Default home directory, expanded from the current user's profile.</summary>
    public static string DefaultPath { get; } =
        System.IO.Path.Combine(EnvFile.ResolvePath("~"), ".sharpcoder");

    /// <summary>Default config file path.</summary>
    public string ConfigPath => System.IO.Path.Combine(Path, "config.yaml");

    /// <summary>Root directory containing one folder per managed session.</summary>
    public string SessionsPath => System.IO.Path.Combine(Path, "sessions");

    /// <summary>Registry mapping canonical workdirs to their latest managed session.</summary>
    public string RegistryPath => System.IO.Path.Combine(Path, "workspaces.json");

    /// <summary>
    /// Resolves the home with precedence <c>--home</c> &gt; <c>SHARPCODER_HOME</c> &gt; default.
    /// Help/version requests short-circuit, so usage can never depend on a home path.
    /// </summary>
    public static SharpCoderHome Resolve(string[] args, Func<string, string?>? getEnvironmentVariable = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        var env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;

        string? requested = null;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "-h" or "--help" or "-v" or "--version")
                return DefaultHome();

            string? candidate;
            if (arg == LongOption)
            {
                if (i + 1 >= args.Length)
                    throw new ArgumentException($"Missing value for {LongOption}.");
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

            candidate = EnvFile.RequireNonEmptyPath(candidate, LongOption);
            if (requested is not null)
                throw new ArgumentException($"{LongOption} may be specified only once.");
            requested = candidate;
        }

        if (requested is not null)
            return new SharpCoderHome(EnvFile.ResolvePath(requested), SharpCoderHomeSource.CommandLine);

        var fromEnvironment = env(HomeEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
            return new SharpCoderHome(EnvFile.ResolvePath(fromEnvironment), SharpCoderHomeSource.Environment);

        return DefaultHome();
    }

    /// <summary>Recognizes the unambiguous <c>--home=&lt;dir&gt;</c> form.</summary>
    public static bool TryGetAssignedPath(string arg, out string path)
    {
        var prefix = LongOption + "=";
        if (arg.StartsWith(prefix, StringComparison.Ordinal))
        {
            path = arg[prefix.Length..];
            return true;
        }
        path = string.Empty;
        return false;
    }

    /// <summary>Recognizes common opt-in values without interpreting arbitrary text as true.</summary>
    public static bool IsTruthy(string? value) =>
        value is not null &&
        (value.Trim().Equals("1", StringComparison.Ordinal) ||
         value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) ||
         value.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase) ||
         value.Trim().Equals("on", StringComparison.OrdinalIgnoreCase));

    private static SharpCoderHome DefaultHome() =>
        new(DefaultPath, SharpCoderHomeSource.Default);
}
