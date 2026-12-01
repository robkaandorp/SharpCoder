namespace SharpCoder.Cli.Tests;

/// <summary>Config/env/CLI precedence for the system-wide phase-6 retention policy.</summary>
public class SessionRetentionConfigTests
{
    private static ConfigLoadResult RetentionConfig(int days = 30, int maxCheckpoints = 7) =>
        new("/resolved/config.yaml", "/resolved", new ConfigFile
        {
            SessionRetentionDays = days,
            SessionMaxCheckpoints = maxCheckpoints,
        });

    [Fact]
    public void ConfigDefault_IsUsedWhenNoEnvOrCliOverrideExists()
    {
        var options = CliOptions.Parse(["chat"], null, null, RetentionConfig())!;

        Assert.Equal(30, options.SessionRetentionDays);
        Assert.Equal(7, options.SessionMaxCheckpoints);
    }

    [Fact]
    public void EnvironmentVariables_OverrideConfigDefaults()
    {
        var options = CliOptions.Parse(
            ["chat"], null, null, RetentionConfig(), null, null, "5", "2")!;

        Assert.Equal(5, options.SessionRetentionDays);
        Assert.Equal(2, options.SessionMaxCheckpoints);
    }

    [Fact]
    public void AssignedCliFlags_OverrideEnvironmentAndConfig()
    {
        var options = CliOptions.Parse(
            ["--session-retention=1", "--session-max-checkpoints=3", "chat"],
            null, null, RetentionConfig(), null, null, "5", "2")!;

        Assert.Equal(1, options.SessionRetentionDays);
        Assert.Equal(3, options.SessionMaxCheckpoints);
    }

    [Fact]
    public void SpaceSeparatedCliFlags_AcceptZeroToDisable()
    {
        var options = CliOptions.Parse(
            ["--session-retention", "0", "--session-max-checkpoints", "4", "chat"],
            null, null, RetentionConfig())!;

        Assert.Equal(0, options.SessionRetentionDays);
        Assert.Equal(4, options.SessionMaxCheckpoints);
    }

    [Fact]
    public void RetentionFlags_ConflictWithNoSessionHistory()
    {
        var ex = Assert.Throws<ArgumentException>(() => CliOptions.Parse(
            ["--no-session-history", "--session-retention", "5", "chat"], null, null, null));

        Assert.Contains("require managed session history", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--session-retention", "-1")]
    [InlineData("--session-retention", "abc")]
    [InlineData("--session-max-checkpoints", "-2")]
    [InlineData("--session-max-checkpoints", "many")]
    public void InvalidRetentionValues_Throw(string flag, string value)
    {
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(
            [flag, value, "chat"], null, null, null));
    }

    [Fact]
    public void InvalidEnvironmentValue_Throws()
    {
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(
            ["chat"], null, null, null, null, null, "not-a-number", null));
    }

    [Fact]
    public void ConfigFile_ToCliArgsOmitsRetentionKeysSoEnvironmentCanWin()
    {
        var file = ConfigFile.Deserialize(
            """
            session-retention-days: 30
            session-max-checkpoints: 7
            """)!;

        var args = file.ToCliArgs();

        Assert.DoesNotContain("--session-retention", args, StringComparer.Ordinal);
        Assert.DoesNotContain("--session-max-checkpoints", args, StringComparer.Ordinal);
        Assert.Contains("session-retention-days", file.GetSpecifiedKeys(), StringComparer.Ordinal);
        Assert.Contains("session-max-checkpoints", file.GetSpecifiedKeys(), StringComparer.Ordinal);
    }
}
