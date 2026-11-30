namespace SharpCoder.Cli.Tests;

public class SessionConfigurationTests
{
    [Fact]
    public void ConfigManager_Show_ReportsHomeAndHistorySources()
    {
        using var root = new SessionTestRoot();
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var options = new CliOptions
        {
            HomePath = root.HomePath,
            HomeSource = SharpCoderHomeSource.Environment,
            NoSessionHistory = true,
        };
        var manager = new ConfigManager(options, ui, null, ["--no-session-history"]);

        manager.Show();

        Assert.Contains("session home", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(root.HomePath, console.Output, StringComparison.Ordinal);
        Assert.Contains("env", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("session history", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cli", console.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("home: /tmp/custom")]
    [InlineData("sessions-dir: /tmp/custom")]
    [InlineData("session-name: experiment")]
    [InlineData("session: session.json")]
    [InlineData("save: session.json")]
    [InlineData("new: experiment")]
    [InlineData("open: experiment")]
    [InlineData("no-session-history: true")]
    [InlineData("api-key: secret")]
    public void ConfigFile_SessionHomeOrSecretKey_IsRejected(string yaml)
    {
        using var root = new SessionTestRoot();
        Directory.CreateDirectory(root.HomePath);
        var path = Path.Combine(root.HomePath, "config.yaml");
        File.WriteAllText(path, yaml + "\n");

        var ex = Assert.Throws<ArgumentException>(() =>
            ConfigFile.LoadFromCommandLine(["--config", path], _ => path));

        Assert.Contains("--config file", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Configuration_ManagedSessionInfo_AddsNameFolderHomeAndWarningRows()
    {
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var info = new ManagedSessionInfo(
            Name: "feature-session",
            Directory: "/home/user/.sharpcoder/sessions/feature-session",
            HomePath: "/home/user/.sharpcoder",
            HomeSource: SharpCoderHomeSource.CommandLine,
            HistoryEnabled: true,
            Restored: false,
            Warning: "previous state was preserved");

        ui.Configuration(
            model: "copilot/test",
            workDirectory: "/repo",
            maxSteps: 25,
            enableBash: false,
            readOnly: false,
            noEnvContext: false,
            confirmTools: ToolConfirmationMode.Auto,
            reasoning: null,
            contextTokens: 200_000,
            shell: SharpCoder.ShellPreference.Auto,
            managedSession: info);

        Assert.Contains("Session home", console.Output, StringComparison.Ordinal);
        Assert.Contains("/home/user/.sharpcoder", console.Output, StringComparison.Ordinal);
        Assert.Contains("Session name", console.Output, StringComparison.Ordinal);
        Assert.Contains("feature-session", console.Output, StringComparison.Ordinal);
        Assert.Contains("Session folder", console.Output, StringComparison.Ordinal);
        Assert.Contains("Session warning", console.Output, StringComparison.Ordinal);
        Assert.Contains("previous state was preserved", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Session file", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void SessionActive_WritesManagedSessionWidgetToInjectedConsole()
    {
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var session = AgentSession.Create("managed-id");
        var info = new ManagedSessionInfo(
            Name: "managed",
            Directory: "/sessions/managed",
            HomePath: "/home",
            HomeSource: SharpCoderHomeSource.Default,
            HistoryEnabled: true,
            Restored: true,
            Warning: null);

        ui.SessionActive(info, session);

        Assert.Contains("Restored session", console.Output, StringComparison.Ordinal);
        Assert.Contains("managed", console.Output, StringComparison.Ordinal);
        Assert.Contains("managed-id", console.Output, StringComparison.Ordinal);
        Assert.Contains("/sessions/managed", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("[green]", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowSessionStats_ManagedSessionInfo_ReportsNameFolderHomeAndHistory()
    {
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };
        var info = new ManagedSessionInfo(
            Name: "stats-session",
            Directory: "/sessions/stats-session",
            HomePath: "/home",
            HomeSource: SharpCoderHomeSource.Environment,
            HistoryEnabled: false,
            Restored: false,
            Warning: null);

        ui.ShowSessionStats(AgentSession.Create("stats-id"), managedSession: info);

        Assert.Contains("Session name", console.Output, StringComparison.Ordinal);
        Assert.Contains("stats-session", console.Output, StringComparison.Ordinal);
        Assert.Contains("Session folder", console.Output, StringComparison.Ordinal);
        Assert.Contains("Session home", console.Output, StringComparison.Ordinal);
        Assert.Contains("History", console.Output, StringComparison.Ordinal);
        Assert.Contains("stats-id", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowReplHelp_RemovesSaveAndDocumentsAutomaticManagedPersistence()
    {
        var console = TestConsoleFactory.Create(width: 200);
        var ui = new ConsoleUi { RenderConsole = console };

        ui.ShowReplHelp();

        Assert.DoesNotContain("/save", console.Output, StringComparison.Ordinal);
        Assert.Contains("active managed session", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Save the managed session", console.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StartupErrorHints_HomeFailure_SuggestsHomeFlagAndVariable()
    {
        var hint = StartupErrorHints.For("SHARPCODER_HOME could not be resolved");

        Assert.Contains("--home", hint!, StringComparison.Ordinal);
        Assert.Contains("SHARPCODER_HOME", hint, StringComparison.Ordinal);
    }
}
