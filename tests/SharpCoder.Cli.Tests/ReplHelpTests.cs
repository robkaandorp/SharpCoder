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
        Assert.Contains("/new [name]", console.Output, StringComparison.Ordinal);
        Assert.Contains("/fork [name]", console.Output, StringComparison.Ordinal);
        Assert.Contains("/compact", console.Output, StringComparison.Ordinal);
        Assert.Contains("Compact the active session history now", console.Output, StringComparison.Ordinal);
        Assert.Contains("fork", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/session open [name]", console.Output, StringComparison.Ordinal);
        Assert.Contains("/session rename [name]", console.Output, StringComparison.Ordinal);
        Assert.Contains("/session list [all]", console.Output, StringComparison.Ordinal);
        Assert.Contains("/session path", console.Output, StringComparison.Ordinal);
        Assert.Contains("/session artifacts", console.Output, StringComparison.Ordinal);
        Assert.Contains("/session checkpoints", console.Output, StringComparison.Ordinal);
        Assert.Contains("/session prune", console.Output, StringComparison.Ordinal);
    }
}
