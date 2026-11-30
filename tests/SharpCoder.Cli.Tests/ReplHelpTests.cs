namespace SharpCoder.Cli.Tests;

public class ReplHelpTests
{
    [Fact]
    public void ShowReplHelp_UsesInjectedConsoleAndListsConfigCommands()
    {
        var console = TestConsoleFactory.Create(width: 140);
        var ui = new ConsoleUi { RenderConsole = console };

        ui.ShowReplHelp();

        Assert.Contains("/config", console.Output, StringComparison.Ordinal);
        Assert.Contains("/config save [file]", console.Output, StringComparison.Ordinal);
        Assert.Contains("effective config", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("non-default settings", console.Output, StringComparison.OrdinalIgnoreCase);
    }
}
