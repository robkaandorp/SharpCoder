using System.Globalization;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace SharpCoder.Cli;

/// <summary>Result of resolving and loading a CLI YAML config file.</summary>
internal sealed record ConfigLoadResult(string Path, string Directory, ConfigFile? File);

/// <summary>
/// YAML representation of the CLI settings a user would otherwise repeat on the command line.
/// Session-specific state (work directory, one-shot tasks, session/home paths, session names,
/// per-session identity and secrets) and the config path itself are intentionally not represented.
/// System-wide session retention policy is represented because it applies to every session.
/// Nullable fields are omitted when the file is written.
/// </summary>
internal sealed class ConfigFile
{
    [YamlMember(Alias = "env", Order = 0)]
    public string? Env { get; set; }

    [YamlMember(Alias = "model", Order = 1)]
    public ModelConfig? Model { get; set; }

    [YamlMember(Alias = "markdown", Order = 2)]
    public string? Markdown { get; set; }

    [YamlMember(Alias = "verbose", Order = 3)]
    public bool? Verbose { get; set; }

    [YamlMember(Alias = "bash", Order = 4)]
    public bool? Bash { get; set; }

    [YamlMember(Alias = "read-only", Order = 5)]
    public bool? ReadOnly { get; set; }

    [YamlMember(Alias = "shell", Order = 6)]
    public string? Shell { get; set; }

    [YamlMember(Alias = "bash-timeout", Order = 7)]
    public int? BashTimeoutMs { get; set; }

    [YamlMember(Alias = "no-env-context", Order = 8)]
    public bool? NoEnvContext { get; set; }

    [YamlMember(Alias = "no-web-tools", Order = 9)]
    public bool? NoWebTools { get; set; }

    [YamlMember(Alias = "confirm-tools", Order = 10)]
    public string? ConfirmTools { get; set; }

    [YamlMember(Alias = "show-cursor", Order = 11)]
    public bool? ShowCursor { get; set; }

    /// <summary>System-wide age limit for retained session history, in days; 0 disables age pruning.</summary>
    [YamlMember(Alias = "session-retention-days", Order = 12)]
    public int? SessionRetentionDays { get; set; }

    /// <summary>System-wide cap on retained pre-compaction checkpoints; 0 disables count pruning.</summary>
    [YamlMember(Alias = "session-max-checkpoints", Order = 13)]
    public int? SessionMaxCheckpoints { get; set; }

    /// <summary>Container sandbox mode (off | container | docker | podman).</summary>
    [YamlMember(Alias = "sandbox", Order = 14)]
    public string? Sandbox { get; set; }

    /// <summary>Default container image when sandbox mode is enabled and no workspace devcontainer.json is used.</summary>
    [YamlMember(Alias = "sandbox-image", Order = 15)]
    public string? SandboxImage { get; set; }

    /// <summary>Container memory ceiling (e.g. 4g, 2g, 512m).</summary>
    [YamlMember(Alias = "sandbox-memory", Order = 16)]
    public string? SandboxMemory { get; set; }

    /// <summary>When true, ignore workspace devcontainer.json in sandbox mode.</summary>
    [YamlMember(Alias = "no-devcontainer", Order = 17)]
    public bool? NoDevContainer { get; set; }

    /// <summary>When true, start a host-side read-only NuGet auth proxy in sandbox mode.</summary>
    [YamlMember(Alias = "sandbox-nuget-auth", Order = 18)]
    public bool? SandboxNuGetAuth { get; set; }

    /// <summary>When true, mount host ~/.nuget/packages read-only into the sandbox container.</summary>
    [YamlMember(Alias = "sandbox-nuget-cache", Order = 19)]
    public bool? SandboxNuGetCache { get; set; }

    /// <summary>Show the inline status bar in eligible interactive ANSI terminals.</summary>
    [YamlMember(Alias = "status-bar", Order = 20)]
    public bool? StatusBar { get; set; }

    /// <summary>External editor command for Ctrl+E and /edit (e.g. code --wait, nvim).</summary>
    [YamlMember(Alias = "editor", Order = 21)]
    public string? Editor { get; set; }

    /// <summary>Optional sub-agent runtime limits and model catalog.</summary>
    [YamlMember(Alias = "sub-agents", Order = 22)]
    public SubAgentsConfig? SubAgents { get; set; }

    /// <summary>Default config directory, expanded from the current user's home.</summary>
    internal static string DefaultDirectory => SharpCoderHome.DefaultPath;

    /// <summary>Config directory for an already-resolved SharpCoder home.</summary>
    internal static string DefaultDirectoryFor(string? homeDirectory) =>
        string.IsNullOrWhiteSpace(homeDirectory)
            ? DefaultDirectory
            : Path.GetFullPath(EnvFile.ResolvePath(homeDirectory));

    /// <summary>Default config file path, optionally beneath a custom SharpCoder home.</summary>
    internal static string DefaultConfigPath(string? homeDirectory = null) =>
        Path.Combine(DefaultDirectoryFor(homeDirectory), "config.yaml");

    /// <summary>Default config file path.</summary>
    internal static string DefaultPath => DefaultConfigPath();

    internal static bool TryGetAssignedPath(string arg, out string path)
    {
        const string prefix = "--config=";
        if (arg.StartsWith(prefix, StringComparison.Ordinal))
        {
            path = arg[prefix.Length..];
            return true;
        }
        path = string.Empty;
        return false;
    }

    /// <summary>
    /// Resolves a user-supplied config path. A bare filename is placed under the effective
    /// SharpCoder home directory; paths containing separators and <c>~/…</c> are resolved
    /// as written (relative paths against the current directory).
    /// </summary>
    internal static string ResolveConfigPath(string? path) => ResolveConfigPath(path, null);

    /// <summary>
    /// Resolves a config path with the effective SharpCoder home as the bare-filename directory.
    /// Bare filenames and <c>/config save</c> names follow the home, while explicit path forms
    /// continue to resolve as written.
    /// </summary>
    internal static string ResolveConfigPath(string? path, string? homeDirectory)
    {
        var defaultDirectory = DefaultDirectoryFor(homeDirectory);
        if (string.IsNullOrWhiteSpace(path))
            return Path.Combine(defaultDirectory, "config.yaml");
        var trimmed = path.Trim();
        if (trimmed.StartsWith('~'))
            return EnvFile.ResolvePath(trimmed);
        if (Path.IsPathRooted(trimmed))
            return Path.GetFullPath(trimmed);
        if (!HasDirectorySeparator(trimmed))
            return Path.GetFullPath(Path.Combine(defaultDirectory, trimmed));
        return Path.GetFullPath(trimmed);
    }

    /// <summary>
    /// Resolves a path-valued config entry relative to the directory containing the config file.
    /// Absolute paths and <c>~/…</c> are resolved as written.
    /// </summary>
    internal static string ResolveConfigRelativePath(string value, string configDirectory)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Config path values cannot be empty.");
        var trimmed = value.Trim();
        if (trimmed.StartsWith('~') || Path.IsPathRooted(trimmed))
            return EnvFile.ResolvePath(trimmed);
        return Path.GetFullPath(Path.Combine(configDirectory, trimmed));
    }

    /// <summary>
    /// Loads the config selected by the command line. A missing default file is not an error; an
    /// explicitly selected missing file is. Help/version requests skip config loading entirely.
    /// </summary>
    public static ConfigLoadResult? LoadFromCommandLine(
        string[] args,
        Func<string?, string>? resolvePath = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        var resolver = resolvePath ?? ResolveConfigPath;

        string? requestedPath = null;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "-h" or "--help" or "-v" or "--version")
                return null;

            string? candidate;
            if (arg == "--config")
            {
                if (i + 1 >= args.Length)
                    throw new ArgumentException("Missing value for --config.");
                candidate = args[++i];
            }
            else if (arg.StartsWith("--config=", StringComparison.Ordinal))
            {
                candidate = arg["--config=".Length..];
            }
            else
            {
                continue;
            }

            candidate = EnvFile.RequireNonEmptyPath(candidate, "--config");
            if (requestedPath is not null)
                throw new ArgumentException("--config may be specified only once.");
            requestedPath = candidate;
        }

        var fullPath = resolver(requestedPath);
        var directory = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
        var explicitFile = requestedPath is not null;
        if (!File.Exists(fullPath))
        {
            if (explicitFile)
                throw new ArgumentException($"--config file not found: {fullPath}");
            return new ConfigLoadResult(fullPath, directory, null);
        }

        ConfigFile? file;
        try
        {
            var yaml = File.ReadAllText(fullPath);
            file = Deserialize(yaml) ?? new ConfigFile();
            file.Validate(fullPath);
        }
        catch (Exception ex) when (ex is YamlException or IOException or
                                   UnauthorizedAccessException or NotSupportedException or
                                   System.Security.SecurityException)
        {
            throw new ArgumentException(
                $"Could not read --config file '{fullPath}': {ex.Message}", nameof(args), ex);
        }

        return new ConfigLoadResult(fullPath, directory, file);
    }

    /// <summary>
    /// Applies the env file requested by the command line, or the config file's <c>env</c> entry.
    /// A command-line <c>--env</c> always wins. Config env paths are relative to the config file.
    /// </summary>
    public static EnvFileLoadResult? LoadEnvironment(string[] args, ConfigLoadResult? config)
    {
        ArgumentNullException.ThrowIfNull(args);
        var cliEnvPath = EnvFile.FindCommandLinePath(args);
        if (cliEnvPath is not null)
            return EnvFile.Load(cliEnvPath);

        if (config?.File?.Env is { } configEnv)
            return EnvFile.Load(ResolveConfigRelativePath(configEnv, config.Directory));

        return null;
    }

    /// <summary>Parses YAML text. Unknown keys are rejected by the strict deserializer.</summary>
    internal static ConfigFile? Deserialize(string yaml)
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(HyphenatedNamingConvention.Instance)
            .WithDuplicateKeyChecking()
            .Build();
        return deserializer.Deserialize<ConfigFile?>(yaml);
    }

    /// <summary>Serializes a config document, omitting null values.</summary>
    internal static string Serialize(ConfigFile file)
    {
        var serializer = new SerializerBuilder()
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
            .Build();
        return serializer.Serialize(file);
    }

    /// <summary>Converts config values into equivalent CLI arguments (excluding <c>env</c>).</summary>
    internal IReadOnlyList<string> ToCliArgs()
    {
        var args = new List<string>();
        void Add(string flag, string value)
        {
            args.Add(flag);
            args.Add(value);
        }

        if (Model is { } model)
        {
            if (!string.IsNullOrWhiteSpace(model.Name)) Add("--model", model.Name);
            if (!string.IsNullOrWhiteSpace(model.Reasoning)) Add("--reasoning", model.Reasoning);
            if (model.MaxSteps is { } maxSteps) Add("--max-steps", maxSteps.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(model.ContextTokens)) Add("--context-tokens", model.ContextTokens);
            if (!string.IsNullOrWhiteSpace(model.RetainTokens)) Add("--retain-tokens", model.RetainTokens);
        }
        if (!string.IsNullOrWhiteSpace(Markdown)) Add("--markdown", Markdown);
        if (Verbose == true) args.Add("--verbose");
        if (Bash == true) args.Add("--bash");
        if (ReadOnly == true) args.Add("--read-only");
        if (!string.IsNullOrWhiteSpace(Shell)) Add("--shell", Shell);
        if (BashTimeoutMs is { } timeout) Add("--bash-timeout", timeout.ToString(CultureInfo.InvariantCulture));
        if (NoEnvContext == true) args.Add("--no-env-context");
        if (NoWebTools == true) args.Add("--no-web-tools");
        if (!string.IsNullOrWhiteSpace(ConfirmTools)) Add("--confirm-tools", ConfirmTools);
        if (ShowCursor == true) args.Add("--show-cursor");
        if (StatusBar == true) args.Add("--status-bar");
        if (StatusBar == false) args.Add("--no-status-bar");
        if (!string.IsNullOrWhiteSpace(Editor)) Add("--editor", Editor);
        if (!string.IsNullOrWhiteSpace(Sandbox)) Add("--sandbox", Sandbox);
        if (!string.IsNullOrWhiteSpace(SandboxMemory)) Add("--sandbox-memory", SandboxMemory);
        if (NoDevContainer == true) args.Add("--no-devcontainer");
        if (SandboxNuGetAuth == true) args.Add("--sandbox-nuget-auth");
        if (SandboxNuGetCache == true) args.Add("--sandbox-nuget-cache");
        return args;
    }

    /// <summary>Canonical keys present in this config file, used for source labels in <c>/config</c>.</summary>
    internal HashSet<string> GetSpecifiedKeys()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(Env)) keys.Add("env");
        if (Model is { } model)
        {
            if (!string.IsNullOrWhiteSpace(model.Name)) keys.Add("model.name");
            if (!string.IsNullOrWhiteSpace(model.Reasoning)) keys.Add("model.reasoning");
            if (model.MaxSteps is not null) keys.Add("model.max-steps");
            if (!string.IsNullOrWhiteSpace(model.ContextTokens)) keys.Add("model.context-tokens");
            if (!string.IsNullOrWhiteSpace(model.RetainTokens)) keys.Add("model.retain-tokens");
        }
        if (!string.IsNullOrWhiteSpace(Markdown)) keys.Add("markdown");
        if (Verbose is not null) keys.Add("verbose");
        if (Bash is not null) keys.Add("bash");
        if (ReadOnly is not null) keys.Add("read-only");
        if (!string.IsNullOrWhiteSpace(Shell)) keys.Add("shell");
        if (BashTimeoutMs is not null) keys.Add("bash-timeout");
        if (NoEnvContext is not null) keys.Add("no-env-context");
        if (NoWebTools is not null) keys.Add("no-web-tools");
        if (!string.IsNullOrWhiteSpace(ConfirmTools)) keys.Add("confirm-tools");
        if (ShowCursor is not null) keys.Add("show-cursor");
        if (StatusBar is not null) keys.Add("status-bar");
        if (!string.IsNullOrWhiteSpace(Editor)) keys.Add("editor");
        if (SessionRetentionDays is not null) keys.Add("session-retention-days");
        if (SessionMaxCheckpoints is not null) keys.Add("session-max-checkpoints");
        if (!string.IsNullOrWhiteSpace(Sandbox)) keys.Add("sandbox");
        if (!string.IsNullOrWhiteSpace(SandboxImage)) keys.Add("sandbox-image");
        if (!string.IsNullOrWhiteSpace(SandboxMemory)) keys.Add("sandbox-memory");
        if (NoDevContainer is not null) keys.Add("no-devcontainer");
        if (SandboxNuGetAuth is not null) keys.Add("sandbox-nuget-auth");
        if (SandboxNuGetCache is not null) keys.Add("sandbox-nuget-cache");
        if (SubAgents is { } subAgents)
        {
            keys.Add("sub-agents");
            if (subAgents.Enabled is not null) keys.Add("sub-agents.enabled");
            if (subAgents.MaxConcurrent is not null) keys.Add("sub-agents.max-concurrent");
            if (subAgents.DefaultTimeoutSeconds is not null) keys.Add("sub-agents.default-timeout");
            if (subAgents.MaxTimeoutSeconds is not null) keys.Add("sub-agents.max-timeout");
            if (subAgents.MaxSteps is not null) keys.Add("sub-agents.max-steps");
            if (subAgents.Models is { Count: > 0 }) keys.Add("sub-agents.models");
        }
        return keys;
    }

    private void Validate(string path)
    {
        if (SessionRetentionDays is < 0)
            throw new ArgumentException("Invalid --config file: session-retention-days must be 0 or greater.");
        if (SessionMaxCheckpoints is < 0)
            throw new ArgumentException("Invalid --config file: session-max-checkpoints must be 0 or greater.");
        if (!string.IsNullOrWhiteSpace(SandboxImage))
            DevContainerConfig.ValidateImageReference(SandboxImage, "config.yaml sandbox-image");

        // Sub-agent config is intentionally excluded from ToCliArgs(): CliOptions.Parse reads it
        // directly from the ConfigLoadResult so --sub-agents/--no-sub-agents can override
        // activation and model profiles are never flattened into command-line arguments.
        try
        {
            _ = SubAgentConfigParser.Resolve(SubAgents, cliOverride: null);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"Invalid --config file '{path}': {ex.Message}", innerException: ex);
        }

        // Retention keys are intentionally excluded from ToCliArgs(): CliOptions.Parse reads them
        // directly from this ConfigLoadResult so environment variables can still override the file.
        var args = ToCliArgs().Concat(["chat"]).ToArray();
        try
        {
            _ = CliOptions.Parse(args, ollamaApiKey: null);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"Invalid --config file '{path}': {ex.Message}", innerException: ex);
        }
    }

    private static bool HasDirectorySeparator(string value) =>
        value.Contains(Path.DirectorySeparatorChar) || value.Contains(Path.AltDirectorySeparatorChar);
}

/// <summary>Sub-agent runtime limits stored under the YAML <c>sub-agents:</c> key.</summary>
internal sealed class SubAgentsConfig
{
    [YamlMember(Alias = "enabled", Order = 0)]
    public bool? Enabled { get; set; }

    [YamlMember(Alias = "max-concurrent", Order = 1)]
    public int? MaxConcurrent { get; set; }

    [YamlMember(Alias = "default-timeout", Order = 2)]
    public int? DefaultTimeoutSeconds { get; set; }

    [YamlMember(Alias = "max-timeout", Order = 3)]
    public int? MaxTimeoutSeconds { get; set; }

    [YamlMember(Alias = "max-steps", Order = 4)]
    public int? MaxSteps { get; set; }

    [YamlMember(Alias = "models", Order = 5)]
    public List<SubAgentModelConfig>? Models { get; set; }
}

/// <summary>One model profile stored under <c>sub-agents.models</c>.</summary>
internal sealed class SubAgentModelConfig
{
    [YamlMember(Alias = "id", Order = 0)]
    public string? Id { get; set; }

    [YamlMember(Alias = "name", Order = 1)]
    public string? Name { get; set; }

    [YamlMember(Alias = "description", Order = 2)]
    public string? Description { get; set; }

    [YamlMember(Alias = "reasoning", Order = 3)]
    public string? Reasoning { get; set; }

    [YamlMember(Alias = "max-steps", Order = 4)]
    public int? MaxSteps { get; set; }

    [YamlMember(Alias = "context-tokens", Order = 5)]
    public string? ContextTokens { get; set; }

    [YamlMember(Alias = "retain-tokens", Order = 6)]
    public string? RetainTokens { get; set; }

    [YamlMember(Alias = "supports-vision", Order = 7)]
    public bool? SupportsVision { get; set; }
}

/// <summary>Model-related CLI settings stored under the YAML <c>model:</c> key.</summary>
internal sealed class ModelConfig
{
    [YamlMember(Alias = "name", Order = 0)]
    public string? Name { get; set; }

    [YamlMember(Alias = "reasoning", Order = 1)]
    public string? Reasoning { get; set; }

    [YamlMember(Alias = "max-steps", Order = 2)]
    public int? MaxSteps { get; set; }

    /// <summary>Context-window size; plain integers and the CLI's <c>k</c>/<c>m</c> suffixes are accepted.</summary>
    [YamlMember(Alias = "context-tokens", Order = 3)]
    public string? ContextTokens { get; set; }

    /// <summary>Verbatim-tail token budget; plain integers and <c>k</c>/<c>m</c> suffixes are accepted.</summary>
    [YamlMember(Alias = "retain-tokens", Order = 4)]
    public string? RetainTokens { get; set; }
}
