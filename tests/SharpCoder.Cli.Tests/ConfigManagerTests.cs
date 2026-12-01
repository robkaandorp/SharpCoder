using Spectre.Console;
using Spectre.Console.Testing;
using ReasoningEffortLevel = Microsoft.Extensions.AI.ReasoningEffort;

namespace SharpCoder.Cli.Tests;

public class ConfigManagerTests
{
    [Fact]
    public void Show_LabelsSourcesAndActiveConfigFile()
    {
        using var dir = new TempDir();
        var configPath = Path.Combine(dir.Path, "config.yaml");
        var configFile = ConfigFile.Deserialize(
            """
            model:
              name: copilot/from-config
              max-steps: 40
            bash: true
            """)!;
        var config = new ConfigLoadResult(configPath, dir.Path, configFile);
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            MarkdownMode = MarkdownMode.Raw,
            ToolDisplay = ToolDisplayMode.Verbose,
        };
        var options = new CliOptions
        {
            ConfigPath = configPath,
            ConfigFileLoaded = true,
            Model = "copilot/from-config",
            MaxSteps = 40,
            EnableBash = false,
        };
        var manager = new ConfigManager(options, ui, config, ["--no-bash"]);
        manager.MarkLive("markdown");

        manager.Show();

        Assert.Contains("config file", console.Output, StringComparison.Ordinal);
        Assert.Contains(configPath, console.Output, StringComparison.Ordinal);
        Assert.Contains("loaded", console.Output, StringComparison.Ordinal);
        Assert.Contains("model.name", console.Output, StringComparison.Ordinal);
        Assert.Contains("copilot/from-config", console.Output, StringComparison.Ordinal);
        Assert.Contains("config", console.Output, StringComparison.Ordinal);
        Assert.Contains("cli", console.Output, StringComparison.Ordinal);
        Assert.Contains("repl", console.Output, StringComparison.Ordinal);
        Assert.Contains("default", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Show_WithoutLoadedConfigFile_ReportsDefaultPathAsNotFound()
    {
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var manager = new ConfigManager(new CliOptions(), ui, null, []);

        manager.Show();

        Assert.Contains(ConfigFile.DefaultPath, console.Output, StringComparison.Ordinal);
        Assert.Contains("not found", console.Output, StringComparison.Ordinal);
        Assert.Contains("default", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_AllDefaults_WritesEmptyFileAndReportsPath()
    {
        using var dir = new TempDir();
        var configPath = Path.Combine(dir.Path, "config.yaml");
        var config = new ConfigLoadResult(configPath, dir.Path, null);
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var libraryDefaults = new SharpCoder.AgentOptions();
        var options = new CliOptions
        {
            ConfigPath = configPath,
            MaxSteps = 25,
            ContextTokens = CliOptions.DefaultContextTokens,
            RetainTokens = libraryDefaults.CompactionRetainTokens,
            Markdown = MarkdownMode.Auto,
            Shell = SharpCoder.ShellPreference.Auto,
            BashTimeoutMs = libraryDefaults.BashTimeoutMs,
            ConfirmTools = ToolConfirmationMode.Auto,
            HideCursor = true,
        };
        var manager = new ConfigManager(options, ui, config, []);

        manager.Save(null);

        Assert.True(File.Exists(configPath));
        Assert.Equal(string.Empty, File.ReadAllText(configPath));
        Assert.Contains("config saved", console.Output, StringComparison.Ordinal);
        Assert.Contains(configPath, console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_NonDefaultEffectiveSettings_WritesNestedModelAndOmitsDefaults()
    {
        using var dir = new TempDir();
        var configPath = Path.Combine(dir.Path, "config.yaml");
        var envPath = Path.Combine(dir.Path, ".env");
        var config = new ConfigLoadResult(configPath, dir.Path, null);
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            MarkdownMode = MarkdownMode.Raw,
            ToolDisplay = ToolDisplayMode.Verbose,
        };
        var options = new CliOptions
        {
            ConfigPath = configPath,
            EnvFilePath = envPath,
            Model = "copilot/saved",
            ReasoningEffort = ReasoningEffortLevel.High,
            MaxSteps = 40,
            ContextTokens = 200_000,
            RetainTokens = 8_000,
            EnableBash = true,
            ReadOnly = true,
            Shell = SharpCoder.ShellPreference.Pwsh,
            BashTimeoutMs = 45_000,
            NoEnvContext = true,
            NoWebTools = true,
            ConfirmTools = ToolConfirmationMode.Never,
            HideCursor = false,
            WorkDirectory = dir.Path,
            Task = "one-shot task that must not be saved",
            HomePath = Path.Combine(dir.Path, "custom-home"),
            HomeSource = SharpCoderHomeSource.CommandLine,
            NoSessionHistory = true,
        };
        var manager = new ConfigManager(options, ui, config, []);

        manager.Save(null);

        var yaml = File.ReadAllText(configPath);
        Assert.Contains("env: .env", yaml, StringComparison.Ordinal);
        Assert.Contains("model:", yaml, StringComparison.Ordinal);
        Assert.Contains("name: copilot/saved", yaml, StringComparison.Ordinal);
        Assert.Contains("reasoning: high", yaml, StringComparison.Ordinal);
        Assert.Contains("max-steps: 40", yaml, StringComparison.Ordinal);
        Assert.Contains("context-tokens: 200000", yaml, StringComparison.Ordinal);
        Assert.Contains("retain-tokens: 8000", yaml, StringComparison.Ordinal);
        Assert.Contains("markdown: raw", yaml, StringComparison.Ordinal);
        Assert.Contains("verbose: true", yaml, StringComparison.Ordinal);
        Assert.Contains("bash: true", yaml, StringComparison.Ordinal);
        Assert.Contains("read-only: true", yaml, StringComparison.Ordinal);
        Assert.Contains("shell: pwsh", yaml, StringComparison.Ordinal);
        Assert.Contains("bash-timeout: 45000", yaml, StringComparison.Ordinal);
        Assert.Contains("no-env-context: true", yaml, StringComparison.Ordinal);
        Assert.Contains("no-web-tools: true", yaml, StringComparison.Ordinal);
        Assert.Contains("confirm-tools: never", yaml, StringComparison.Ordinal);
        Assert.Contains("show-cursor: true", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("workdir", yaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("session.json", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("save.json", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("custom-home", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("home", yaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("session-history", yaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("one-shot task", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("GH_TOKEN=", yaml, StringComparison.Ordinal);

        var roundTrip = ConfigFile.Deserialize(yaml)!;
        Assert.Equal(".env", roundTrip.Env);
        Assert.Equal("copilot/saved", roundTrip.Model!.Name);
        Assert.Equal("high", roundTrip.Model.Reasoning);
        Assert.Equal(40, roundTrip.Model.MaxSteps!.Value);
        Assert.Equal("200000", roundTrip.Model.ContextTokens);
        Assert.Equal("8000", roundTrip.Model.RetainTokens);
        Assert.Equal("raw", roundTrip.Markdown);
        Assert.True(roundTrip.Verbose == true);
        Assert.True(roundTrip.Bash == true);
        Assert.True(roundTrip.ReadOnly == true);
        Assert.Equal("pwsh", roundTrip.Shell);
        Assert.Equal(45_000, roundTrip.BashTimeoutMs!.Value);
        Assert.True(roundTrip.NoEnvContext == true);
        Assert.True(roundTrip.NoWebTools == true);
        Assert.Equal("never", roundTrip.ConfirmTools);
        Assert.True(roundTrip.ShowCursor == true);
    }

    [Fact]
    public void Save_MissingFolder_PromptsBeforeCreating()
    {
        using var dir = new TempDir();
        var missingDirectory = Path.Combine(dir.Path, "missing");
        var path = Path.Combine(missingDirectory, "custom.yaml");
        var requestedPaths = new List<string?>();
        var promptedDirectories = new List<string>();
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var declined = new ConfigManager(
            new CliOptions(),
            ui,
            null,
            [],
            requested =>
            {
                requestedPaths.Add(requested);
                return path;
            },
            directory =>
            {
                promptedDirectories.Add(directory);
                return false;
            });

        var ex = Assert.Throws<InvalidOperationException>(() => declined.Save("custom.yaml"));

        Assert.Equal("custom.yaml", Assert.Single(requestedPaths));
        Assert.Equal(Path.GetFullPath(missingDirectory), Assert.Single(promptedDirectories));
        Assert.False(Directory.Exists(missingDirectory));
        Assert.False(File.Exists(path));
        Assert.Contains("config not saved", ex.Message, StringComparison.Ordinal);

        var confirmed = new ConfigManager(
            new CliOptions(),
            ui,
            null,
            [],
            requested =>
            {
                requestedPaths.Add(requested);
                return path;
            },
            directory =>
            {
                promptedDirectories.Add(directory);
                return true;
            });

        confirmed.Save("custom.yaml");

        Assert.True(Directory.Exists(missingDirectory));
        Assert.True(File.Exists(path));
        Assert.Equal(2, promptedDirectories.Count);
    }

    [Fact]
    public void CreateFolderPrompt_RendersLiteralAnswerHintWithoutMarkupError()
    {
        var console = TestConsoleFactory.Create(width: 160);
        var directory = Path.Combine(Path.GetTempPath(), "config [red]");

        // Rendering is the assertion: unescaped [y/N] makes Spectre.Console throw
        // "Could not find color or style 'y/N'" before any output is recorded.
        console.MarkupLine(ConfigManager.CreateFolderPrompt(directory));

        Assert.Contains("Create it?", console.Output, StringComparison.Ordinal);
        Assert.Contains("[y/N]", console.Output, StringComparison.Ordinal);
        Assert.Contains("config [red]", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_MissingFolder_ReadsSingleKeyOnPromptLine()
    {
        using var dir = new TempDir();
        var missingDirectory = Path.Combine(dir.Path, "missing");
        var path = Path.Combine(missingDirectory, "custom.yaml");
        var console = TestConsoleFactory.Create(width: 240);
        var ui = new ConsoleUi { RenderConsole = console };
        string? outputAtKeyRead = null;
        var keyReadCount = 0;
        var manager = new ConfigManager(
            new CliOptions(),
            ui,
            null,
            [],
            _ => path,
            canPromptInteractively: () => true,
            readCreateFolderKey: () =>
            {
                keyReadCount++;
                outputAtKeyRead = console.Output;
                return 'y';
            });

        manager.Save("custom.yaml");

        Assert.Equal(1, keyReadCount);
        Assert.NotNull(outputAtKeyRead);
        var promptAtKeyRead = outputAtKeyRead!;
        Assert.Contains("Create it?", promptAtKeyRead, StringComparison.Ordinal);
        Assert.Contains("[y/N]", promptAtKeyRead, StringComparison.Ordinal);
        Assert.False(promptAtKeyRead.EndsWith("\n", StringComparison.Ordinal) ||
                     promptAtKeyRead.EndsWith("\r", StringComparison.Ordinal));
        Assert.Contains("[y/N] yes", console.Output, StringComparison.Ordinal);
        Assert.True(Directory.Exists(missingDirectory));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Save_MissingFolder_DefaultKeyReader_UsesSpectreConsoleInput()
    {
        using var dir = new TempDir();
        var missingDirectory = Path.Combine(dir.Path, "missing");
        var path = Path.Combine(missingDirectory, "custom.yaml");
        var console = TestConsoleFactory.Create(width: 240);
        console.Input.PushCharacter('y');
        var ui = new ConsoleUi { RenderConsole = console };
        var manager = new ConfigManager(
            new CliOptions(),
            ui,
            null,
            [],
            _ => path,
            canPromptInteractively: () => true);

        manager.Save("custom.yaml");

        Assert.Contains("Create it?", console.Output, StringComparison.Ordinal);
        Assert.Contains("[y/N] yes", console.Output, StringComparison.Ordinal);
        Assert.True(Directory.Exists(missingDirectory));
        Assert.True(File.Exists(path));
    }

    [Theory]
    [InlineData('y', true, "yes")]
    [InlineData('Y', true, "yes")]
    [InlineData('n', false, "no")]
    [InlineData('x', false, "no")]
    public void AskCreateFolder_MapsSingleKeyAnswer(char key, bool expected, string expectedAnswer)
    {
        var console = TestConsoleFactory.Create(width: 200);
        var keyReadCount = 0;

        var result = ConfigManager.AskCreateFolder(
            console,
            "/tmp/config",
            () =>
            {
                keyReadCount++;
                return key;
            });

        Assert.Equal(expected, result);
        Assert.Equal(1, keyReadCount);
        Assert.Contains($"[y/N] {expectedAnswer}", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void AskCreateFolder_NullKey_DefaultsToNo()
    {
        var console = TestConsoleFactory.Create(width: 200);

        var result = ConfigManager.AskCreateFolder(console, "/tmp/config", () => null);

        Assert.False(result);
        Assert.Contains("[y/N] no", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_MissingFolder_NonInteractive_FailsBeforeWritingPrompt()
    {
        using var dir = new TempDir();
        var missingDirectory = Path.Combine(dir.Path, "missing");
        var path = Path.Combine(missingDirectory, "custom.yaml");
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var manager = new ConfigManager(
            new CliOptions(),
            ui,
            null,
            [],
            _ => path,
            canPromptInteractively: () => false);

        var ex = Assert.Throws<InvalidOperationException>(() => manager.Save("custom.yaml"));

        Assert.Contains("create it or rerun interactively", ex.Message, StringComparison.Ordinal);
        Assert.Equal(string.Empty, console.Output);
        Assert.False(Directory.Exists(missingDirectory));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Save_BareFilename_UsesConfigPathResolver()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "work.yaml");
        string? requested = null;
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var manager = new ConfigManager(
            new CliOptions(),
            ui,
            null,
            [],
            value =>
            {
                requested = value;
                return path;
            },
            _ => true);

        manager.Save("work.yaml");

        Assert.Equal("work.yaml", requested);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Show_ReportsSystemWideRetentionWithConfigSource()
    {
        using var dir = new TempDir();
        var configPath = Path.Combine(dir.Path, "config.yaml");
        var configFile = ConfigFile.Deserialize(
            """
            session-retention-days: 30
            session-max-checkpoints: 7
            """)!;
        var config = new ConfigLoadResult(configPath, dir.Path, configFile);
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var options = new CliOptions
        {
            ConfigPath = configPath,
            ConfigFileLoaded = true,
            SessionRetentionDays = 30,
            SessionMaxCheckpoints = 7,
        };
        var manager = new ConfigManager(options, ui, config, []);

        manager.Show();

        Assert.Contains("session-retention-days", console.Output, StringComparison.Ordinal);
        Assert.Contains("session-max-checkpoints", console.Output, StringComparison.Ordinal);
        Assert.Contains("30", console.Output, StringComparison.Ordinal);
        Assert.Contains("7", console.Output, StringComparison.Ordinal);
        Assert.Contains("config", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_PersistsSystemWideRetentionSettings()
    {
        using var dir = new TempDir();
        var configPath = Path.Combine(dir.Path, "config.yaml");
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var options = new CliOptions
        {
            ConfigPath = configPath,
            SessionRetentionDays = 14,
            SessionMaxCheckpoints = 3,
        };
        var manager = new ConfigManager(
            options, ui, new ConfigLoadResult(configPath, dir.Path, null), []);

        manager.Save(null);

        var yaml = File.ReadAllText(configPath);
        Assert.Contains("session-retention-days: 14", yaml, StringComparison.Ordinal);
        Assert.Contains("session-max-checkpoints: 3", yaml, StringComparison.Ordinal);
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "sharpcoder-config-manager-" + Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
