namespace SharpCoder.Cli.Tests;

public class CliToolHelpTests
{
    [Fact]
    public void HelpTextDocumentsBothInvocationNames()
    {
        Assert.Contains("sharpcoder [command]", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("SharpCoder.Cli [command]", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("(installed .NET tool)", CliOptions.HelpText, StringComparison.Ordinal);
    }
}
