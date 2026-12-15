using System.Globalization;
using Microsoft.Extensions.AI;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Owns the REPL's view of effective CLI settings: loaded config values, explicit command-line
/// overrides, defaults, and live <c>/markdown</c> / <c>/verbose</c> / <c>/statusbar</c> changes. It renders <c>/config</c>
/// and writes only non-default, non-secret values for <c>/config save</c>.
/// </summary>
internal sealed class ConfigManager
{
    private readonly CliOptions _options;
    private readonly ConsoleUi _ui;
    private readonly HashSet<string> _cliKeys;
    private readonly HashSet<string> _configKeys;
    private readonly HashSet<string> _sessionKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _liveKeys = new(StringComparer.Ordinal);
    private readonly Func<string?, string> _resolveSavePath;
    private readonly Func<string, bool> _confirmCreateFolder;
    private readonly Func<bool> _canPromptInteractively;
    private readonly Func<char?> _readCreateFolderKey;
    private readonly RuntimeModelSettings? _settings;
    private readonly bool? _cliSubAgentsEnabled;
    private readonly InputOwnershipGate? _inputOwnership;
    private readonly Func<bool>? _isRemoteOnlySsh;
    private string _activePath;
    private bool _configFileLoaded;

    /// <param name="settings">
    /// Live model settings changed by <c>/model</c>, <c>/reasoning</c> and
    /// <c>/context-window</c>. When supplied, <c>/config</c> and <c>/config save</c> use its
    /// values instead of the startup <see cref="CliOptions"/>; otherwise they are unchanged.
    /// </param>
    public ConfigManager(
        CliOptions options,
        ConsoleUi ui,
        ConfigLoadResult? config,
        string[] args,
        Func<string?, string>? resolveSavePath = null,
        Func<string, bool>? confirmCreateFolder = null,
        Func<bool>? canPromptInteractively = null,
        Func<char?>? readCreateFolderKey = null,
        RuntimeModelSettings? settings = null,
        InputOwnershipGate? inputOwnership = null,
        Func<bool>? isRemoteOnlySsh = null)
    {
        _options = options;
        _ui = ui;
        _settings = settings;
        _inputOwnership = inputOwnership ?? ui.InputOwnership;
        _isRemoteOnlySsh = isRemoteOnlySsh;
        _activePath = config?.Path ?? options.ConfigPath ?? ConfigFile.DefaultConfigPath(options.HomePath);
        _configFileLoaded = config?.File is not null || options.ConfigFileLoaded;
        _configKeys = config?.File?.GetSpecifiedKeys() ?? new HashSet<string>(StringComparer.Ordinal);
        _cliKeys = ScanCommandLineKeys(args);
        _cliSubAgentsEnabled = ScanSubAgentsEnabled(args);
        _resolveSavePath = resolveSavePath ??
            (path => ConfigFile.ResolveConfigPath(path, options.HomePath));
        _confirmCreateFolder = confirmCreateFolder ?? ConfirmCreateFolder;
        _canPromptInteractively = canPromptInteractively ?? CanPromptInteractively;
        _readCreateFolderKey = readCreateFolderKey ?? (() => ReadCreateFolderKey(ui.RenderConsole));
    }

    /// <summary>Marks a setting as changed by a REPL slash command.</summary>
    public void MarkLive(string key) => _liveKeys.Add(key);

    /// <summary>
    /// Updates source attribution for the per-session model settings (<c>model.name</c>,
    /// <c>model.reasoning</c>, <c>model.context-tokens</c>) after startup session restoration,
    /// <c>/session open</c>, or <c>/new</c>.
    /// </summary>
    public void ApplySessionModelSources(
        bool modelFromSession,
        bool reasoningFromSession,
        bool contextTokensFromSession,
        bool keepModelSource = false)
    {
        if (!keepModelSource)
        {
            _liveKeys.Remove("model.name");
            if (modelFromSession)
                _sessionKeys.Add("model.name");
            else
                _sessionKeys.Remove("model.name");
        }

        _liveKeys.Remove("model.reasoning");
        if (reasoningFromSession)
            _sessionKeys.Add("model.reasoning");
        else
            _sessionKeys.Remove("model.reasoning");

        _liveKeys.Remove("model.context-tokens");
        if (contextTokensFromSession)
            _sessionKeys.Add("model.context-tokens");
        else
            _sessionKeys.Remove("model.context-tokens");
    }

    /// <summary>Model name from the live settings when present, else from the startup options.</summary>
    private string? LiveModelName => _settings is null ? _options.Model : _settings.Current.ConfiguredModel;

    /// <summary>
    /// Reasoning level from the live settings when present, else from the startup options. With live
    /// settings a <see langword="null"/> level is an explicit reset to the provider default
    /// (<c>/reasoning default</c>) and must not fall back to the startup value.
    /// </summary>
    private ReasoningEffort? LiveReasoning => _settings is null ? _options.ReasoningEffort : _settings.Current.Reasoning;

    /// <summary>Context window to show: the startup value without live settings, else null while the default is in effect.</summary>
    private int? DisplayContextTokens => _settings is null
        ? _options.ContextTokens
        : _settings.Current.ContextTokensIsDefault ? null : _settings.Current.MaxContextTokens;

    /// <summary>
    /// Uses the parsed option unless <c>/statusbar</c> changed the live UI setting. This keeps
    /// recording hosts that never enable terminal styling from accidentally persisting a false.
    /// </summary>
    private bool EffectiveStatusBarEnabled => _liveKeys.Contains("status-bar")
        ? _ui.StatusBarEnabled
        : _options.ShowStatusBar;

    /// <summary>Renders the effective, non-secret configuration with source labels.</summary>
    public void Show()
    {
        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("[dim]Setting[/]")
            .AddColumn("[dim]Value[/]")
            .AddColumn("[dim]Source[/]");
        table.AddRow("config file", Markup.Escape(_activePath),
            _configFileLoaded ? "[dim]loaded[/]" : "[dim]not found[/]");

        AddSetting(table, "env", _options.EnvFilePath is { } env
            ? Markup.Escape(env)
            : "[dim]none[/]", "env");
        AddSetting(table, "model.name", LiveModelName is { } model
            ? Markup.Escape(model)
            : $"[dim]default ($LLM_PROVIDER → {Markup.Escape(Environment.GetEnvironmentVariable("LLM_PROVIDER") ?? "copilot")})[/]", "model.name");
        AddSetting(table, "model.reasoning", LiveReasoning is { } liveReasoning
            ? Markup.Escape(RuntimeModelSettings.FormatReasoning(liveReasoning))
            : "[dim]provider default[/]", "model.reasoning");
        AddSetting(table, "model.max-steps", _options.MaxSteps.ToString(), "model.max-steps");
        var liveContext = DisplayContextTokens;
        AddSetting(table, "model.context-tokens", liveContext is null
            ? $"[dim]{CliOptions.DefaultContextTokens:n0} (default)[/]"
            : liveContext.Value.ToString("n0"), "model.context-tokens");
        AddSetting(table, "model.retain-tokens", _options.RetainTokens is { } retain
            ? retain.ToString("n0")
            : "[dim]library default[/]", "model.retain-tokens");
        AddSetting(table, "markdown", _ui.MarkdownMode.ToString().ToLowerInvariant(), "markdown");
        AddSetting(table, "verbose", _ui.VerboseToolResults ? "on" : "[dim]off[/]", "verbose");
        AddSetting(table, "bash", _options.EnableBash ? "on" : "[dim]off[/]", "bash");
        AddSetting(table, "sandbox", _options.Sandbox == SandboxMode.Off
            ? "[dim]off[/]"
            : _options.Sandbox.ToString().ToLowerInvariant(), "sandbox");
        AddSetting(table, "sandbox-image", _options.SandboxImage is { } sandboxImg
            ? Markup.Escape(sandboxImg)
            : "[dim]none (uses devcontainer.json when present)[/]", "sandbox-image");
        AddSetting(table, "sandbox-memory", _options.SandboxMemory is { } sandboxMem
            ? Markup.Escape(sandboxMem)
            : $"[dim]{ContainerSandbox.DefaultMemoryLimit} (default)[/]", "sandbox-memory");
        AddSetting(table, "no-devcontainer", _options.NoDevContainer ? "on" : "[dim]off[/]", "no-devcontainer");
        AddSetting(table, "sandbox-nuget-auth", _options.SandboxNuGetAuth ? "on" : "[dim]off[/]", "sandbox-nuget-auth");
        AddSetting(table, "sandbox-nuget-cache", _options.SandboxNuGetCache ? "on" : "[dim]off[/]", "sandbox-nuget-cache");
        AddSetting(table, "read-only", _options.ReadOnly ? "on" : "[dim]off[/]", "read-only");
        AddSetting(table, "shell", _options.Shell.ToString().ToLowerInvariant(), "shell");
        AddSetting(table, "bash-timeout", _options.BashTimeoutMs is { } timeout
            ? timeout.ToString()
            : "[dim]library default[/]", "bash-timeout");
        AddSetting(table, "no-env-context", _options.NoEnvContext ? "on" : "[dim]off[/]", "no-env-context");
        AddSetting(table, "no-web-tools", _options.NoWebTools ? "on" : "[dim]off[/]", "no-web-tools");
        AddSetting(table, "confirm-tools", _options.ConfirmTools.ToString().ToLowerInvariant(), "confirm-tools");
        AddSetting(table, "show-cursor", _options.HideCursor ? "[dim]off[/]" : "on", "show-cursor");
        AddSetting(table, "status-bar", EffectiveStatusBarEnabled ? "on" : "[dim]off[/]", "status-bar");
        var subAgents = _options.SubAgents;
        var remoteOnlySsh = _isRemoteOnlySsh?.Invoke() == true;
        AddSetting(table, "sub-agents", subAgents.Enabled
            ? remoteOnlySsh
                ? "[yellow]disabled (remote-only SSH)[/]"
                : (subAgents.Models.Count == 0
                    ? "on [dim](main model)[/]"
                    : $"on [dim]({subAgents.Models.Count} model(s))[/]")
            : "[dim]off[/]", "sub-agents.enabled");
        if (subAgents.Enabled || subAgents.Models.Count > 0)
        {
            AddSetting(table, "sub-agents.models", subAgents.Models.Count == 0
                ? "[dim]none (uses main model)[/]"
                : Markup.Escape(string.Join(", ", subAgents.Models.Select(m => m.Id))),
                "sub-agents.models");
            AddSetting(table, "sub-agents.max-concurrent", subAgents.MaxConcurrent.ToString(),
                "sub-agents.max-concurrent");
            AddSetting(table, "sub-agents.timeouts",
                $"default {subAgents.DefaultTimeout.TotalSeconds:0}s · max {subAgents.MaxTimeout.TotalSeconds:0}s",
                "sub-agents.default-timeout");
            AddSetting(table, "sub-agents.max-steps", subAgents.MaxSteps.ToString(),
                "sub-agents.max-steps");
            if (subAgents.Models.Count > 0)
            {
                foreach (var profile in subAgents.Models)
                {
                    var overrides = new List<string>();
                    if (profile.ReasoningEffort is { } effort)
                        overrides.Add($"reasoning {RuntimeModelSettings.FormatReasoning(effort)}");
                    if (profile.MaxSteps is { } maxSteps)
                        overrides.Add($"max-steps {maxSteps}");
                    if (profile.ContextTokens is { } contextTokens)
                        overrides.Add($"context-tokens {contextTokens:n0}");
                    if (profile.RetainTokens is { } retainTokens)
                        overrides.Add($"retain-tokens {retainTokens:n0}");
                    if (profile.SupportsVision)
                        overrides.Add("vision");
                    var suffix = overrides.Count == 0 ? string.Empty : " [dim](" + string.Join(" · ", overrides) + ")[/]";
                    AddSetting(table, $"sub-agent.{profile.Id}",
                        Markup.Escape(profile.ModelName) + suffix, "sub-agents.models");
                }
            }
        }
        AddSetting(table, "editor", _options.Editor is { } editorCmd
            ? Markup.Escape(editorCmd)
            : $"[dim]{Markup.Escape(ExternalEditorLauncher.ResolveEditorCommand(null))} (auto)[/]", "editor");
        AddRetentionSetting(table, "session-retention-days", _options.SessionRetentionDays,
            SharpCoderHome.SessionRetentionDaysVariable);
        AddRetentionSetting(table, "session-max-checkpoints", _options.SessionMaxCheckpoints,
            SharpCoderHome.SessionMaxCheckpointsVariable);
        table.AddRow("session home", Markup.Escape(_options.HomePath),
            $"[dim]{HomeSourceLabel(_options.HomeSource)}[/]");
        table.AddRow("session history", _options.NoSessionHistory ? "[dim]off[/]" : "on",
            $"[dim]{SessionHistorySource()}[/]");

        SpectreWidgets.WriteWidget(_ui.RenderConsole, table);
    }

    /// <summary>
    /// Writes the effective non-default settings to the active config path or another file.
    /// A missing parent directory is created only after an explicit confirmation (default no).
    /// </summary>
    public void Save(string? filename)
    {
        var path = string.IsNullOrWhiteSpace(filename)
            ? _activePath
            : _resolveSavePath(filename);
        path = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory))
            directory = Directory.GetCurrentDirectory();

        if (!Directory.Exists(directory))
        {
            if (!_confirmCreateFolder(directory))
                throw new InvalidOperationException($"config not saved; folder '{directory}' was not created.");
            Directory.CreateDirectory(directory);
        }

        var file = BuildSaveDocument(directory);
        var yaml = file.GetSpecifiedKeys().Count == 0
            ? string.Empty
            : ConfigFile.Serialize(file);
        WriteAtomic(path, yaml);

        _activePath = path;
        _configFileLoaded = true;
        _configKeys.Clear();
        _configKeys.UnionWith(file.GetSpecifiedKeys());
        _cliKeys.Clear();
        _sessionKeys.Clear();
        _liveKeys.Clear();
        _ui.Info($"config saved: {path}");
    }

    private ConfigFile BuildSaveDocument(string targetDirectory)
    {
        var defaults = new SharpCoder.AgentOptions();
        var file = new ConfigFile();
        var model = new ModelConfig();

        if (LiveModelName is { } modelName)
            model.Name = modelName;
        if (LiveReasoning is { } reasoning)
            model.Reasoning = RuntimeModelSettings.FormatReasoning(reasoning);
        if (_options.MaxSteps != 25)
            model.MaxSteps = _options.MaxSteps;
        var contextTokens = _settings?.Current.MaxContextTokens ?? _options.ContextTokens;
        if (contextTokens is { } context && context != CliOptions.DefaultContextTokens)
            model.ContextTokens = context.ToString(CultureInfo.InvariantCulture);
        if (_options.RetainTokens is { } retain && retain != defaults.CompactionRetainTokens)
            model.RetainTokens = retain.ToString(CultureInfo.InvariantCulture);

        if (model.Name is not null || model.Reasoning is not null || model.MaxSteps is not null ||
            !string.IsNullOrWhiteSpace(model.ContextTokens) || !string.IsNullOrWhiteSpace(model.RetainTokens))
        {
            file.Model = model;
        }

        if (_ui.MarkdownMode != MarkdownMode.Auto)
            file.Markdown = _ui.MarkdownMode.ToString().ToLowerInvariant();
        if (_ui.VerboseToolResults)
            file.Verbose = true;
        if (_options.EnableBash)
            file.Bash = true;
        if (_options.Sandbox != SandboxMode.Off)
            file.Sandbox = _options.Sandbox.ToString().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(_options.SandboxImage))
            file.SandboxImage = _options.SandboxImage;
        if (!string.IsNullOrWhiteSpace(_options.SandboxMemory) &&
            !string.Equals(_options.SandboxMemory, ContainerSandbox.DefaultMemoryLimit, StringComparison.OrdinalIgnoreCase))
            file.SandboxMemory = _options.SandboxMemory;
        if (_options.NoDevContainer)
            file.NoDevContainer = true;
        if (_options.SandboxNuGetAuth)
            file.SandboxNuGetAuth = true;
        if (_options.SandboxNuGetCache)
            file.SandboxNuGetCache = true;
        if (_options.ReadOnly)
            file.ReadOnly = true;
        if (_options.Shell != SharpCoder.ShellPreference.Auto)
            file.Shell = _options.Shell.ToString().ToLowerInvariant();
        if (_options.BashTimeoutMs is { } timeout && timeout != defaults.BashTimeoutMs)
            file.BashTimeoutMs = timeout;
        if (_options.NoEnvContext)
            file.NoEnvContext = true;
        if (_options.NoWebTools)
            file.NoWebTools = true;
        if (_options.ConfirmTools != ToolConfirmationMode.Auto)
            file.ConfirmTools = _options.ConfirmTools.ToString().ToLowerInvariant();
        if (!_options.HideCursor)
            file.ShowCursor = true;
        var effectiveStatusBar = EffectiveStatusBarEnabled;
        if (effectiveStatusBar != true ||
            _liveKeys.Contains("status-bar") ||
            _cliKeys.Contains("status-bar") ||
            _configKeys.Contains("status-bar"))
        {
            file.StatusBar = effectiveStatusBar;
        }
        if (!string.IsNullOrWhiteSpace(_options.Editor))
            file.Editor = _options.Editor;
        if (_options.EnvFilePath is { } envPath)
        {
            var relative = Path.GetRelativePath(targetDirectory, envPath);
            file.Env = relative
                .Replace(Path.DirectorySeparatorChar, '/')
                .Replace(Path.AltDirectorySeparatorChar, '/');
        }
        if (_options.SessionRetentionDays is not null)
            file.SessionRetentionDays = _options.SessionRetentionDays;
        if (_options.SessionMaxCheckpoints is not null)
            file.SessionMaxCheckpoints = _options.SessionMaxCheckpoints;

        var subAgents = _options.SubAgents;
        if (_options.SubAgentsYaml is { } subAgentsYaml)
        {
            file.SubAgents = CloneSubAgents(subAgentsYaml);
            if (_cliSubAgentsEnabled is { } cliEnabled)
                file.SubAgents.Enabled = cliEnabled;
        }
        else if (subAgents.Enabled)
        {
            // --sub-agents enabled with no catalog: persist the activation only, not runtime
            // defaults (those remain implicit and would just be noise in config.yaml).
            file.SubAgents = new SubAgentsConfig { Enabled = true };
        }

        return file;
    }

    private static SubAgentsConfig CloneSubAgents(SubAgentsConfig source)
    {
        var clone = new SubAgentsConfig
        {
            Enabled = source.Enabled,
            MaxConcurrent = source.MaxConcurrent,
            DefaultTimeoutSeconds = source.DefaultTimeoutSeconds,
            MaxTimeoutSeconds = source.MaxTimeoutSeconds,
            MaxSteps = source.MaxSteps
        };
        if (source.Models is { Count: > 0 })
        {
            clone.Models = source.Models.Select(m => new SubAgentModelConfig
            {
                Id = m.Id,
                Name = m.Name,
                Description = m.Description,
                Reasoning = m.Reasoning,
                MaxSteps = m.MaxSteps,
                ContextTokens = m.ContextTokens,
                RetainTokens = m.RetainTokens,
                SupportsVision = m.SupportsVision
            }).ToList();
        }
        return clone;
    }

    private void AddSetting(Table table, string key, string value, string sourceKey)
    {
        var source = _liveKeys.Contains(sourceKey)
            ? "repl"
            : _sessionKeys.Contains(sourceKey)
                ? "session"
                : _cliKeys.Contains(sourceKey)
                    ? "cli"
                    : _configKeys.Contains(sourceKey)
                        ? "config"
                        : "default";
        table.AddRow(Markup.Escape(key), value, $"[dim]{source}[/]");
    }

    /// <summary>
    /// Renders a system-wide retention value. Explicit CLI flags win over the environment, which
    /// wins over the YAML config, which wins over the built-in "off" default.
    /// </summary>
    private void AddRetentionSetting(Table table, string key, int? value, string environmentVariable)
    {
        var source = _cliKeys.Contains(key)
            ? "cli"
            : !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(environmentVariable))
                ? "env"
                : _configKeys.Contains(key)
                    ? "config"
                    : "default";
        var display = value is { } number
            ? (number == 0 ? "[dim]off (0)[/]" : number.ToString(CultureInfo.InvariantCulture))
            : "[dim]off[/]";
        table.AddRow(Markup.Escape(key), display, $"[dim]{source}[/]");
    }

    private static string HomeSourceLabel(SharpCoderHomeSource source) => source switch
    {
        SharpCoderHomeSource.CommandLine => "cli",
        SharpCoderHomeSource.Environment => "env",
        _ => "default",
    };

    private string SessionHistorySource() =>
        _cliKeys.Contains("no-session-history")
            ? "cli"
            : SharpCoderHome.IsTruthy(Environment.GetEnvironmentVariable(SharpCoderHome.NoSessionHistoryVariable))
                ? "env"
                : "default";

    private static void WriteAtomic(string path, string yaml)
    {
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, yaml);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    private bool ConfirmCreateFolder(string directory)
    {
        if (!_canPromptInteractively())
            throw new InvalidOperationException(
                $"Config folder '{directory}' does not exist; create it or rerun interactively.");
        using var inputLease = _inputOwnership?.EnterForeground();
        return AskCreateFolder(_ui.RenderConsole, directory, _readCreateFolderKey);
    }

    /// <summary>
    /// Writes the question without a trailing newline, reads one key, and echoes the result on the
    /// same line. Only <c>y</c>/<c>Y</c> accepts; any other key (or EOF) keeps the default no.
    /// </summary>
    internal static bool AskCreateFolder(IAnsiConsole console, string directory, Func<char?> readKey)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(readKey);

        SpectreWidgets.WriteMarkup(console, CreateFolderPrompt(directory) + " ");
        var key = readKey();
        var accepted = key is 'y' or 'Y';
        SpectreWidgets.WriteMarkupLine(console, accepted ? "[green]yes[/]" : "[red]no[/]");
        return accepted;
    }

    private static bool CanPromptInteractively() =>
        !Console.IsInputRedirected && !Console.IsOutputRedirected;

    private static char? ReadCreateFolderKey(IAnsiConsole console)
    {
        try
        {
            // Read through Spectre's input port. Intercept the key so the echoed yes/no is the
            // only visible answer.
            return console.Input.ReadKey(intercept: true)?.KeyChar;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            return null; // EOF or no interactive console: keep the default no.
        }
    }

    /// <summary>
    /// Builds the folder-creation prompt. The literal <c>[y/N]</c> answer hint must be escaped,
    /// otherwise Spectre.Console treats it as a color/style tag and rendering fails.
    /// </summary>
    internal static string CreateFolderPrompt(string directory) =>
        $"[yellow]?[/] Config folder [dim]{Markup.Escape(directory)}[/] does not exist. " +
        $"Create it? [dim]{Markup.Escape("[y/N]")}[/]";

    /// <summary>
    /// Last <c>--sub-agents</c>/<c>--no-sub-agents</c> on the command line, or null when neither
    /// was passed. Used so <c>/config save</c> persists the CLI activation decision even when the
    /// caller's <see cref="CliOptions.SubAgents"/> was built from the same args.
    /// </summary>
    private static bool? ScanSubAgentsEnabled(string[] args)
    {
        bool? enabled = null;
        foreach (var arg in args)
        {
            if (arg == "--sub-agents") enabled = true;
            else if (arg == "--no-sub-agents") enabled = false;
        }
        return enabled;
    }

    private static HashSet<string> ScanCommandLineKeys(string[] args)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (TryMapValueOption(arg, out var valueKey))
            {
                if (valueKey is not null)
                    keys.Add(valueKey);
                if (i + 1 < args.Length)
                    i++;
                continue;
            }
            if (TryMapBooleanOption(arg, out var boolKey))
            {
                keys.Add(boolKey);
                continue;
            }
            if (EnvFile.TryGetAssignedPath(arg, out _))
            {
                keys.Add("env");
                continue;
            }
            if (ConfigFile.TryGetAssignedPath(arg, out _))
                continue;
            if (arg.StartsWith("--sandbox=", StringComparison.Ordinal))
            {
                keys.Add("sandbox");
                continue;
            }
            if (arg.StartsWith("--sandbox-image=", StringComparison.Ordinal))
            {
                keys.Add("sandbox-image");
                continue;
            }
            if (arg.StartsWith("--sandbox-memory=", StringComparison.Ordinal))
            {
                keys.Add("sandbox-memory");
                continue;
            }
            if (arg.StartsWith("--session-retention=", StringComparison.Ordinal))
            {
                keys.Add("session-retention-days");
                continue;
            }
            if (arg.StartsWith("--session-max-checkpoints=", StringComparison.Ordinal))
            {
                keys.Add("session-max-checkpoints");
                continue;
            }
        }
        return keys;
    }

    private static bool TryMapValueOption(string arg, out string? key)
    {
        switch (arg)
        {
            case "-m":
            case "--model":
                key = "model.name";
                return true;
            case "--reasoning":
                key = "model.reasoning";
                return true;
            case "-n":
            case "--max-steps":
                key = "model.max-steps";
                return true;
            case "--context-tokens":
                key = "model.context-tokens";
                return true;
            case "--retain-tokens":
                key = "model.retain-tokens";
                return true;
            case "--markdown":
                key = "markdown";
                return true;
            case "--shell":
                key = "shell";
                return true;
            case "--bash-timeout":
                key = "bash-timeout";
                return true;
            case "--sandbox":
                key = "sandbox";
                return true;
            case "--sandbox-image":
                key = "sandbox-image";
                return true;
            case "--sandbox-memory":
                key = "sandbox-memory";
                return true;
            case "--confirm-tools":
                key = "confirm-tools";
                return true;
            case "--editor":
                key = "editor";
                return true;
            case "--session-retention":
                key = "session-retention-days";
                return true;
            case "--session-max-checkpoints":
                key = "session-max-checkpoints";
                return true;
            case "-e":
            case "--env":
                key = "env";
                return true;
            case "-w":
            case "--workdir":
            case "--home":
            case "--config":
                key = null;
                return true;
            default:
                key = null;
                return false;
        }
    }

    private static bool TryMapBooleanOption(string arg, out string key)
    {
        key = arg switch
        {
            "--verbose" or "--no-verbose" or "--compact" => "verbose",
            "--bash" or "--no-bash" => "bash",
            "--no-devcontainer" or "--devcontainer" => "no-devcontainer",
            "--sandbox-nuget-auth" or "--no-sandbox-nuget-auth" => "sandbox-nuget-auth",
            "--sandbox-nuget-cache" or "--no-sandbox-nuget-cache" => "sandbox-nuget-cache",
            "--read-only" or "--no-writes" or "--writes" => "read-only",
            "--no-env-context" or "--env-context" => "no-env-context",
            "--no-web-tools" or "--web-tools" => "no-web-tools",
            "-y" or "--yes" => "confirm-tools",
            "--show-cursor" or "--hide-cursor" => "show-cursor",
            "--status-bar" or "--no-status-bar" => "status-bar",
            "--sub-agents" or "--no-sub-agents" => "sub-agents.enabled",
            "--no-session-history" or "--session-history" => "no-session-history",
            _ => string.Empty,
        };
        return key.Length > 0;
    }
}
