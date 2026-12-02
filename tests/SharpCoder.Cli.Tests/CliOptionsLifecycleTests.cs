namespace SharpCoder.Cli.Tests;

public class CliOptionsLifecycleTests
{
    [Fact]
    public void Parse_BareNew_CreatesFreshSessionWithoutOptionalName()
    {
        var options = Parse(["--new", "chat"]);

        Assert.True(options.NewSessionRequested);
        Assert.Null(options.NewSessionName);
        Assert.Null(options.OpenSessionName);
        Assert.Equal(Command.Chat, options.Command);
        Assert.Null(options.Task);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("chat")]
    public void Parse_NewLookahead_DoesNotConsumeCommandKeywords(string keyword)
    {
        string[] args = keyword == "run"
            ? ["--new", "run", "Fix the failing test"]
            : ["--new", "chat"];

        var options = Parse(args);

        Assert.True(options.NewSessionRequested);
        Assert.Null(options.NewSessionName);
        Assert.Equal(keyword == "run" ? Command.Run : Command.Chat, options.Command);
        Assert.Equal(keyword == "run" ? "Fix the failing test" : null, options.Task);
    }

    [Fact]
    public void Parse_NewLookahead_DoesNotConsumeOptionOrItsValue()
    {
        var options = Parse(["--new", "--model", "copilot/test", "chat"]);

        Assert.True(options.NewSessionRequested);
        Assert.Null(options.NewSessionName);
        Assert.Equal("copilot/test", options.Model);
        Assert.Equal(Command.Chat, options.Command);
        Assert.Null(options.Task);
    }

    [Fact]
    public void Parse_NewLookahead_DoesNotConsumeAQuotedTask()
    {
        var options = Parse(["--new", "fix the failing test"]);

        Assert.True(options.NewSessionRequested);
        Assert.Null(options.NewSessionName);
        Assert.Equal(Command.Run, options.Command);
        Assert.Equal("fix the failing test", options.Task);
    }

    [Fact]
    public void Parse_NewLookahead_ConsumesASingleTokenName()
    {
        var options = Parse(["--new", "review-1", "chat"]);

        Assert.True(options.NewSessionRequested);
        Assert.Equal("review-1", options.NewSessionName);
        Assert.Equal(Command.Chat, options.Command);
        Assert.Null(options.Task);
    }

    [Fact]
    public void Parse_NewAssignedForm_WorksWithCommandAndBareTask()
    {
        var withCommand = Parse(["--new=review-1", "run", "Fix the failing test"]);
        var withBareTask = Parse(["--new=review-1", "Fix the failing test"]);

        Assert.True(withCommand.NewSessionRequested);
        Assert.Equal("review-1", withCommand.NewSessionName);
        Assert.Equal(Command.Run, withCommand.Command);
        Assert.Equal("Fix the failing test", withCommand.Task);
        Assert.True(withBareTask.NewSessionRequested);
        Assert.Equal("review-1", withBareTask.NewSessionName);
        Assert.Equal(Command.Run, withBareTask.Command);
        Assert.Equal("Fix the failing test", withBareTask.Task);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Parse_OpenForms_SelectExistingSessionByName(bool assigned)
    {
        string[] args = assigned
            ? ["--open=review-1", "chat"]
            : ["--open", "review-1", "chat"];

        var options = Parse(args);

        Assert.False(options.NewSessionRequested);
        Assert.Equal("review-1", options.OpenSessionName);
        Assert.Equal(Command.Chat, options.Command);
    }

    [Fact]
    public void Parse_NewAndOpen_NewWinsAndIgnoresOpen()
    {
        var options = Parse(["--new", "--open", "old-session", "chat"]);

        Assert.True(options.NewSessionRequested);
        Assert.Null(options.NewSessionName);
        Assert.Null(options.OpenSessionName);
        Assert.Equal(Command.Chat, options.Command);
    }

    [Theory]
    [InlineData("--new")]
    [InlineData("--fork")]
    [InlineData("--open")]
    public void Parse_NoSessionHistory_ConflictsWithLifecycleFlags(string flag)
    {
        string[] args = flag switch
        {
            "--new" => ["--no-session-history", "--new", "chat"],
            "--fork" => ["--no-session-history", "--fork", "chat"],
            _ => ["--no-session-history", "--open", "review-1", "chat"],
        };

        var ex = Assert.Throws<ArgumentException>(() => Parse(args));

        Assert.Contains("require managed session history", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--session-history", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_SessionHistoryFlag_ReenablesLifecycleFlagAfterEnvironmentOptOut()
    {
        var options = Parse(["--session-history", "--new=review-1", "run", "task"],
            noHistoryFromEnvironment: true);

        Assert.False(options.NoSessionHistory);
        Assert.True(options.NewSessionRequested);
        Assert.Equal("review-1", options.NewSessionName);
    }

    [Fact]
    public void Parse_NoSessionHistoryEnvironment_ConflictsWithOpen()
    {
        Assert.Throws<ArgumentException>(() => Parse(
            ["--open", "review-1", "chat"],
            noHistoryFromEnvironment: true));
    }

    [Theory]
    [InlineData("--new=../escape")]
    [InlineData("--open=../escape")]
    public void Parse_AssignedForms_RejectUnsafeNames(string flag)
    {
        var ex = Assert.Throws<ArgumentException>(() => Parse([flag, "chat"]));

        Assert.Contains("Invalid session name", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_OpenSpaceForm_RejectsFilePath()
    {
        var ex = Assert.Throws<ArgumentException>(() => Parse(["--open", "old/session.json", "chat"]));

        Assert.Contains("Invalid session name", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_OpenSpaceForm_DoesNotSwallowFollowingFlagAsName()
    {
        var ex = Assert.Throws<ArgumentException>(() => Parse(["--open", "--verbose", "chat"]));

        Assert.Contains("cannot start with '-'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_DuplicateLifecycleFlags_ThrowActionableErrors()
    {
        Assert.Contains("only once", Assert.Throws<ArgumentException>(
            () => Parse(["--new", "--new=review-1", "chat"])).Message, StringComparison.Ordinal);
        Assert.Contains("only once", Assert.Throws<ArgumentException>(
            () => Parse(["--open", "one", "--open=two", "chat"])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_NewAssignedForm_RejectsEmptyName()
    {
        var ex = Assert.Throws<ArgumentException>(() => Parse(["--new=", "chat"]));

        Assert.Contains("Missing session name", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_BareFork_CreatesBranchWithoutOptionalName()
    {
        var options = Parse(["--fork", "chat"]);

        Assert.True(options.ForkSessionRequested);
        Assert.Null(options.ForkSessionName);
        Assert.False(options.NewSessionRequested);
        Assert.Null(options.OpenSessionName);
        Assert.Equal(Command.Chat, options.Command);
        Assert.Null(options.Task);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("chat")]
    public void Parse_ForkLookahead_DoesNotConsumeCommandKeywords(string keyword)
    {
        string[] args = keyword == "run"
            ? ["--fork", "run", "Fix the failing test"]
            : ["--fork", "chat"];

        var options = Parse(args);

        Assert.True(options.ForkSessionRequested);
        Assert.Null(options.ForkSessionName);
        Assert.Equal(keyword == "run" ? Command.Run : Command.Chat, options.Command);
        Assert.Equal(keyword == "run" ? "Fix the failing test" : null, options.Task);
    }

    [Fact]
    public void Parse_ForkLookahead_DoesNotConsumeOptionOrQuotedTask()
    {
        var withOption = Parse(["--fork", "--model", "copilot/test", "chat"]);
        var withTask = Parse(["--fork", "fix the failing test"]);

        Assert.True(withOption.ForkSessionRequested);
        Assert.Null(withOption.ForkSessionName);
        Assert.Equal("copilot/test", withOption.Model);
        Assert.Equal(Command.Chat, withOption.Command);
        Assert.True(withTask.ForkSessionRequested);
        Assert.Null(withTask.ForkSessionName);
        Assert.Equal(Command.Run, withTask.Command);
        Assert.Equal("fix the failing test", withTask.Task);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Parse_ForkForms_ConsumeExplicitName(bool assigned)
    {
        string[] args = assigned
            ? ["--fork=review-2", "run", "Explore an alternative"]
            : ["--fork", "review-2", "chat"];

        var options = Parse(args);

        Assert.True(options.ForkSessionRequested);
        Assert.Equal("review-2", options.ForkSessionName);
        Assert.False(options.NewSessionRequested);
    }

    [Fact]
    public void Parse_ForkWithOpen_KeepsOpenSessionAsSource()
    {
        var options = Parse(["--fork", "--open", "review-1", "chat"]);

        Assert.True(options.ForkSessionRequested);
        Assert.Null(options.ForkSessionName);
        Assert.Equal("review-1", options.OpenSessionName);
        Assert.Equal(Command.Chat, options.Command);
    }

    [Fact]
    public void Parse_ForkAssignedFormWithOpen_KeepsBothNames()
    {
        var options = Parse(["--fork=review-2", "--open=review-1", "run", "task"]);

        Assert.True(options.ForkSessionRequested);
        Assert.Equal("review-2", options.ForkSessionName);
        Assert.Equal("review-1", options.OpenSessionName);
        Assert.Equal(Command.Run, options.Command);
        Assert.Equal("task", options.Task);
    }

    [Theory]
    [InlineData("--new", "--fork")]
    [InlineData("--fork", "--new=review-2")]
    [InlineData("--new=review-1", "--fork=review-2")]
    public void Parse_NewAndFork_AreMutuallyExclusive(string first, string second)
    {
        var ex = Assert.Throws<ArgumentException>(() => Parse([first, second, "chat"]));

        Assert.Contains("mutually exclusive", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--new", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--fork", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_DuplicateForkFlags_ThrowActionableError() =>
        Assert.Contains("only once", Assert.Throws<ArgumentException>(
            () => Parse(["--fork", "--fork=review-2", "chat"])).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("--fork=../escape")]
    [InlineData("--fork=")]
    public void Parse_ForkAssignedForm_RejectsInvalidName(string flag)
    {
        var ex = Assert.Throws<ArgumentException>(() => Parse([flag, "chat"]));

        Assert.Contains(flag == "--fork=" ? "Missing session name" : "Invalid session name",
            ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void HelpText_DocumentsLifecycleAndForkCommands()
    {
        Assert.Contains("--new [name]", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("--new=<name>", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("--fork [name]", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("--fork=<name>", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("--open <name>", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("/new [name]", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("/fork [name]", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("/session list", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("--new=review-1", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("--fork=review-2", CliOptions.HelpText, StringComparison.Ordinal);
    }

    [Fact]
    public void HelpText_DocumentsBoundedArtifactTools()
    {
        Assert.Contains("list_session_artifacts", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("read_session_artifact", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("write_session_artifact", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("edit_session_artifact", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("delete_session_artifact", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("search_session_history", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("/session artifacts", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("--read-only", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("--confirm-tools", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("untrusted data", CliOptions.HelpText, StringComparison.OrdinalIgnoreCase);
    }

    private static CliOptions Parse(string[] args, bool noHistoryFromEnvironment = false) =>
        CliOptions.Parse(
            args,
            ollamaApiKey: null,
            envFile: null,
            config: null,
            home: new SharpCoderHome(
                Path.Combine(Path.GetTempPath(), "sharpcoder-parse-" + Guid.NewGuid().ToString("N")),
                SharpCoderHomeSource.Default),
            noSessionHistoryFromEnvironment: noHistoryFromEnvironment)!;
}
