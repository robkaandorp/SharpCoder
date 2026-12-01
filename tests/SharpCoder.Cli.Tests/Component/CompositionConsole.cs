using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests.Component;

/// <summary>Realistic interactive Spectre profile shared by CLI composition tests.</summary>
internal static class CompositionConsole
{
    public static TestConsole Interactive(int width = 100)
    {
        var console = new TestConsole { EmitAnsiSequences = true };
        console.Profile.Width = width;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.Ansi = true;
        console.Colors(ColorSystem.TrueColor);
        return console;
    }

    public static TestConsole Recording(int width = 80)
    {
        var console = new TestConsole { EmitAnsiSequences = false };
        console.Profile.Width = width;
        return console;
    }
}
