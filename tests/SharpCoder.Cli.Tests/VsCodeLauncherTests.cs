using System.ComponentModel;
using System.Diagnostics;
using SharpCoder.Cli;
using Xunit;

namespace SharpCoder.Cli.Tests;

/// <summary>Regressions for the host-side <c>/code</c> VS Code launcher: resolution, arguments and failure reporting.</summary>
public class VsCodeLauncherTests
{
    [Fact]
    public void ResolveCodeCommand_OverrideThenEnvironmentThenDefault()
    {
        Assert.Equal("codium", VsCodeLauncher.ResolveCodeCommand("  codium  "));
        Assert.Equal("code-insiders", VsCodeLauncher.ResolveCodeCommand(null, _ => "code-insiders"));
        Assert.Equal("code", VsCodeLauncher.ResolveCodeCommand(null, _ => "   "));
        Assert.Equal("code", VsCodeLauncher.ResolveCodeCommand());
    }

    [Fact]
    public async Task ResolveTarget_DefaultsToWorkdirAndResolvesRelativeExistingPath()
    {
        using var root = new TempRoot();
        var file = Path.Combine(root.Path, "src", "Program.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "x", TestContext.Current.CancellationToken);

        Assert.Equal(root.Path, VsCodeLauncher.ResolveTarget(root.Path, null));
        Assert.Equal(root.Path, VsCodeLauncher.ResolveTarget(root.Path, "   "));
        Assert.Equal(file, VsCodeLauncher.ResolveTarget(root.Path, "src/Program.cs"));
        Assert.Equal(file, VsCodeLauncher.ResolveTarget(root.Path, file));
    }

    [Fact]
    public void ResolveTarget_MissingPath_ThrowsWithBoundedMessage()
    {
        using var root = new TempRoot();

        var ex = Assert.Throws<FileNotFoundException>(() => VsCodeLauncher.ResolveTarget(root.Path, "nope/missing.cs"));

        Assert.Contains("nope/missing.cs", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(root.Path, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildProcessStartInfo_NonWindows_UsesCommandArgumentsAndWorkdir()
    {
        using var root = new TempRoot();

        var psi = VsCodeLauncher.BuildProcessStartInfo(
            "code-insiders --new-window",
            root.Path,
            root.Path,
            isWindows: false);

        Assert.Equal("code-insiders", psi.FileName);
        Assert.False(psi.UseShellExecute);
        Assert.Equal(root.Path, psi.WorkingDirectory);
        Assert.Equal(["--new-window", root.Path], psi.ArgumentList);
    }

    [Fact]
    public async Task BuildProcessStartInfo_Windows_ResolvesCodeCmdOnPathThroughCmdExe()
    {
        using var bin = new TempRoot();
        var shim = Path.Combine(bin.Path, "code.cmd");
        await File.WriteAllTextAsync(shim, "@echo off", TestContext.Current.CancellationToken);

        var psi = VsCodeLauncher.BuildProcessStartInfo(
            "code",
            @"C:\repo",
            @"C:\repo",
            isWindows: true,
            pathEnv: @"C:\Windows;""" + bin.Path + @"""",
            // Real PATHEXT is uppercase and Windows is case-insensitive; include the lowercase
            // extension so the fake shim is also found by the case-sensitive Linux file system.
            pathExtEnv: ".COM;.EXE;.CMD;.cmd",
            fileExists: File.Exists);

        var comSpec = Environment.GetEnvironmentVariable("COMSPEC");
        Assert.Equal(string.IsNullOrWhiteSpace(comSpec) ? "cmd.exe" : comSpec, psi.FileName);
        Assert.StartsWith("/d /s /c \"", psi.Arguments, StringComparison.Ordinal);
        // Windows' case-insensitive file system may resolve the shim as code.CMD.
        Assert.Contains(Path.Combine(bin.Path, "code.cmd"), psi.Arguments, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("C:\\repo\"", psi.Arguments, StringComparison.Ordinal);
        Assert.False(psi.UseShellExecute);
        Assert.Equal(@"C:\repo", psi.WorkingDirectory);
    }

    [Fact]
    public async Task BuildProcessStartInfo_Windows_FallsBackToDefaultInstallFolderThenFails()
    {
        using var fake = new TempRoot();
        var programFiles = Path.Combine(fake.Path, "ProgramFiles");
        var bin = Path.Combine(programFiles, "Microsoft VS Code", "bin");
        Directory.CreateDirectory(bin);
        var shim = Path.Combine(bin, "code.cmd");
        await File.WriteAllTextAsync(shim, "@echo off", TestContext.Current.CancellationToken);

        var psi = VsCodeLauncher.BuildProcessStartInfo(
            "code",
            @"C:\repo",
            @"C:\repo",
            isWindows: true,
            pathEnv: string.Empty,
            pathExtEnv: ".CMD",
            localAppDataEnv: string.Empty,
            programFilesEnv: programFiles,
            fileExists: File.Exists);
        Assert.Contains(shim, psi.Arguments, StringComparison.OrdinalIgnoreCase);

        var ex = Assert.Throws<FileNotFoundException>(() => VsCodeLauncher.BuildProcessStartInfo(
            "code",
            @"C:\repo",
            @"C:\repo",
            isWindows: true,
            pathEnv: string.Empty,
            pathExtEnv: ".CMD",
            localAppDataEnv: string.Empty,
            programFilesEnv: string.Empty,
            fileExists: _ => false));
        Assert.Contains(VsCodeLauncher.CodeEnvVariable, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LaunchAsync_RunsResolvedCommandInWorkdirAndReportsSuccess()
    {
        using var root = new TempRoot();
        ProcessStartInfo? started = null;
        var calls = 0;

        var result = await VsCodeLauncher.LaunchAsync(
            root.Path,
            commandOverride: "code",
            runner: (psi, _) =>
            {
                calls++;
                started = psi;
                return Task.FromResult(0);
            },
            cancellationToken: TestContext.Current.CancellationToken,
            isWindows: false);

        Assert.True(result.Succeeded);
        Assert.Null(result.ErrorMessage);
        Assert.Equal(1, calls);
        Assert.NotNull(started);
        Assert.Equal("code", started!.FileName);
        Assert.Equal([root.Path], started.ArgumentList);
        Assert.Equal(root.Path, started.WorkingDirectory);
    }

    [Fact]
    public async Task LaunchAsync_NonZeroExit_ReportsFailureWithoutThrowing()
    {
        using var root = new TempRoot();

        var result = await VsCodeLauncher.LaunchAsync(
            root.Path,
            runner: (_, _) => Task.FromResult(1),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("exited with code 1", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LaunchAsync_StartFailure_ReportsMessageWithOverrideHint()
    {
        using var root = new TempRoot();

        var result = await VsCodeLauncher.LaunchAsync(
            root.Path,
            runner: (_, _) => throw new Win32Exception("No such file or directory"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("No such file or directory", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains(VsCodeLauncher.CodeEnvVariable, result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LaunchAsync_MissingTarget_DoesNotStartAProcess()
    {
        using var root = new TempRoot();

        var result = await VsCodeLauncher.LaunchAsync(
            root.Path,
            path: "missing.cs",
            runner: (_, _) => throw new InvalidOperationException("must not start"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("missing.cs", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/code", true, null)]
    [InlineData("/CODE", true, null)]
    [InlineData("/code src/Program.cs", true, "src/Program.cs")]
    [InlineData("/code   C:\\repo\\file.cs  ", true, "C:\\repo\\file.cs")]
    [InlineData("/codex", false, null)]
    [InlineData("code .", false, null)]
    [InlineData("/config", false, null)]
    public void TryParseCodeCommand_RecognizesCommandAndOptionalPath(string input, bool expected, string? path)
    {
        Assert.Equal(expected, Program.TryParseCodeCommand(input, out var actual));
        Assert.Equal(path, actual);
    }

    private sealed class TempRoot : IDisposable
    {
        public TempRoot()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "sharpcoder-vscode-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
