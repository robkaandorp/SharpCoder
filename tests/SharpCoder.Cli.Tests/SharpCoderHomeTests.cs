namespace SharpCoder.Cli.Tests;

public class SharpCoderHomeTests
{
    [Fact]
    public void Resolve_NoOverrides_UsesDefaultHome()
    {
        var home = SharpCoderHome.Resolve(["run", "task"], _ => null);

        Assert.Equal(SharpCoderHome.DefaultPath, home.Path);
        Assert.Equal(SharpCoderHomeSource.Default, home.Source);
        Assert.Equal(Path.Combine(home.Path, "config.yaml"), home.ConfigPath);
        Assert.Equal(Path.Combine(home.Path, "sessions"), home.SessionsPath);
        Assert.Equal(Path.Combine(home.Path, "workspaces.json"), home.RegistryPath);
    }

    [Fact]
    public void Resolve_EnvironmentVariable_UsesExpandedAbsolutePath()
    {
        using var root = new SessionTestRoot();
        var relative = Path.Combine("..", "custom-home");

        var home = SharpCoderHome.Resolve(
            ["run", "task"],
            key => key == SharpCoderHome.HomeEnvironmentVariable ? relative : null);

        Assert.Equal(Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), relative)), home.Path);
        Assert.Equal(SharpCoderHomeSource.Environment, home.Source);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Resolve_CommandLineWinsOverEnvironment(bool assigned)
    {
        using var root = new SessionTestRoot();
        var envPath = Path.Combine(root.Root, "from-env");
        var cliPath = Path.Combine(root.Root, "from-cli");
        string[] args = assigned
            ? [$"--home={cliPath}", "run", "task"]
            : ["--home", cliPath, "run", "task"];

        var home = SharpCoderHome.Resolve(
            args,
            key => key == SharpCoderHome.HomeEnvironmentVariable ? envPath : null);

        Assert.Equal(Path.GetFullPath(cliPath), home.Path);
        Assert.Equal(SharpCoderHomeSource.CommandLine, home.Source);
    }

    [Fact]
    public void Resolve_DuplicateHome_ThrowsActionableError()
    {
        using var root = new SessionTestRoot();
        var ex = Assert.Throws<ArgumentException>(() => SharpCoderHome.Resolve(
            ["--home", root.HomePath, $"--home={root.HomePath}", "chat"],
            _ => null));

        Assert.Contains("--home may be specified only once", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_MissingHomeValue_ThrowsActionableError()
    {
        var ex = Assert.Throws<ArgumentException>(() => SharpCoderHome.Resolve(["--home"], _ => null));

        Assert.Contains("Missing value for --home", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("--version")]
    public void Resolve_HelpOrVersion_SkipsHomeResolution(string flag)
    {
        var home = SharpCoderHome.Resolve([flag, "--home"], _ => null);

        Assert.Equal(SharpCoderHome.DefaultPath, home.Path);
        Assert.Equal(SharpCoderHomeSource.Default, home.Source);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("YES", true)]
    [InlineData("on", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsTruthy_RecognizesExplicitOptInValues(string? value, bool expected)
    {
        Assert.Equal(expected, SharpCoderHome.IsTruthy(value));
    }
}
