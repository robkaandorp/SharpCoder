namespace SharpCoder.Cli.Tests;

public class CliOptionsSessionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Parse_HomeForms_StoreResolvedHomeAndKeepTask(bool assigned)
    {
        using var root = new SessionTestRoot();
        string[] args = assigned
            ? [$"--home={root.HomePath}", "run", "task"]
            : ["--home", root.HomePath, "run", "task"];
        var home = new SharpCoderHome(Path.GetFullPath(root.HomePath), SharpCoderHomeSource.CommandLine);

        var options = CliOptions.Parse(args, null, null, null, home, false)!;

        Assert.Equal(Path.GetFullPath(root.HomePath), options.HomePath);
        Assert.Equal(SharpCoderHomeSource.CommandLine, options.HomeSource);
        Assert.Equal(Command.Run, options.Command);
        Assert.Equal("task", options.Task);
        Assert.False(options.NoSessionHistory);
    }

    [Fact]
    public void Parse_NoSessionHistoryFlag_EnablesEphemeralMode()
    {
        using var root = new SessionTestRoot();
        var home = root.Home();

        var options = CliOptions.Parse(
            ["--no-session-history", "chat"],
            null,
            null,
            null,
            home,
            false)!;

        Assert.True(options.NoSessionHistory);
        Assert.Equal(Command.Chat, options.Command);
    }

    [Fact]
    public void Parse_SessionHistoryFlag_OverridesNoSessionHistoryEnvironment()
    {
        using var root = new SessionTestRoot();

        var options = CliOptions.Parse(
            ["--session-history", "run", "task"],
            null,
            null,
            null,
            root.Home(),
            true)!;

        Assert.False(options.NoSessionHistory);
    }

    [Fact]
    public void Parse_NoSessionHistoryEnvironment_IsDefaultWithoutOverride()
    {
        using var root = new SessionTestRoot();

        var options = CliOptions.Parse(
            ["run", "task"],
            null,
            null,
            null,
            root.Home(),
            true)!;

        Assert.True(options.NoSessionHistory);
    }

    [Theory]
    [InlineData("--session", "old.json")]
    [InlineData("--save", "old.json")]
    [InlineData("--session=old.json", null)]
    [InlineData("--save=old.json", null)]
    public void Parse_LegacySessionFlags_ThrowActionableRemovedError(string flag, string? value)
    {
        string[] args = value is null ? [flag, "run", "task"] : [flag, value, "run", "task"];

        var ex = Assert.Throws<ArgumentException>(() => CliOptions.Parse(args, null)!);

        Assert.Contains("was removed", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--home", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--no-session-history", ex.Message, StringComparison.Ordinal);
        Assert.Contains("/session", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Managed sessions are automatic", StartupErrorHints.For(ex.Message)!, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_DuplicateHome_ThrowsActionableError()
    {
        using var root = new SessionTestRoot();

        Assert.Throws<ArgumentException>(() => CliOptions.Parse(
            ["--home", root.HomePath, $"--home={root.HomePath}", "chat"],
            null)!);
    }

    [Fact]
    public void HelpText_DocumentsManagedSessionsAndOmitsLegacyFlags()
    {
        Assert.Contains("--home <dir>", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("--no-session-history", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("SHARPCODER_HOME", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("MANAGED SESSIONS", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("workspaces.json", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("latest.json", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("context/000000-initial.json", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.DoesNotContain("--session <file>", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.DoesNotContain("--save <file>", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.DoesNotContain("/save", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("current folder", CliOptions.HelpText, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfigPath_CustomHome_ResolvesBareAndDefaultFilesUnderHome()
    {
        using var root = new SessionTestRoot();

        Assert.Equal(
            Path.Combine(root.HomePath, "work.yaml"),
            ConfigFile.ResolveConfigPath("work.yaml", root.HomePath));
        Assert.Equal(
            Path.Combine(root.HomePath, "config.yaml"),
            ConfigFile.ResolveConfigPath(null, root.HomePath));

        var result = ConfigFile.LoadFromCommandLine(
            ["run", "task"],
            path => ConfigFile.ResolveConfigPath(path, root.HomePath));
        Assert.Equal(Path.Combine(root.HomePath, "config.yaml"), result!.Path);
    }
}
