using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;
using SharpCoder.Tools;

namespace SharpCoder.Tests;

public class SearchToolsTests : IDisposable
{
    private readonly string _testDir;
    private readonly FileTools _tools;

    public SearchToolsTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "SharpCoderSearch_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDir);
        _tools = new FileTools(_testDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDir))
        {
            Directory.Delete(_testDir, true);
        }
    }

    [Fact]
    public async Task Glob_And_Grep_Work()
    {
        var ct = TestContext.Current.CancellationToken;
        var subdir = Path.Combine(_testDir, "src");
        Directory.CreateDirectory(subdir);
        await File.WriteAllTextAsync(Path.Combine(subdir, "app.cs"), "public class App { public void Run() { } }", ct);
        await File.WriteAllTextAsync(Path.Combine(_testDir, "README.md"), "This is an app.", ct);

        var globResult = _tools.glob("**/*.cs");
        Assert.Contains("app.cs", globResult);
        Assert.DoesNotContain("README.md", globResult);

        var grepResult = await _tools.grep(@"Run()", ct: ct);
        Assert.Contains("app.cs", grepResult);
        Assert.Contains("public void Run()", grepResult);

        var grepIncludeResult = await _tools.grep("app", "*.md", ct);
        Assert.Contains("README.md", grepIncludeResult);
        Assert.DoesNotContain("app.cs", grepIncludeResult);
    }

    [Fact]
    public async Task Glob_RespectsPathPrefix()
    {
        var ct = TestContext.Current.CancellationToken;
        var srcDir = Path.Combine(_testDir, "src");
        var testsDir = Path.Combine(_testDir, "tests");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(testsDir);
        await File.WriteAllTextAsync(Path.Combine(srcDir, "App.cs"), "class App {}", ct);
        await File.WriteAllTextAsync(Path.Combine(testsDir, "AppTests.cs"), "class AppTests {}", ct);

        // src/**/*.cs should only find files under src/
        var result = _tools.glob("src/**/*.cs");
        Assert.Contains("App.cs", result);
        Assert.DoesNotContain("AppTests.cs", result);

        // tests/**/*.cs should only find files under tests/
        var testResult = _tools.glob("tests/**/*.cs");
        Assert.Contains("AppTests.cs", testResult);
        Assert.DoesNotContain("App.cs", testResult);
    }

    [Fact]
    public void Glob_WithoutGlobstar_SearchesTopLevel()
    {
        var subdir = Path.Combine(_testDir, "sub");
        Directory.CreateDirectory(subdir);
        File.WriteAllText(Path.Combine(_testDir, "root.txt"), "root");
        File.WriteAllText(Path.Combine(subdir, "nested.txt"), "nested");

        // *.txt without ** should only match top-level
        var result = _tools.glob("*.txt");
        Assert.Contains("root.txt", result);
        Assert.DoesNotContain("nested.txt", result);
    }

    [Fact]
    public void Glob_DirectoryPrefix_WithoutGlobstar()
    {
        var subdir = Path.Combine(_testDir, "lib");
        Directory.CreateDirectory(subdir);
        File.WriteAllText(Path.Combine(subdir, "util.cs"), "class Util {}");
        File.WriteAllText(Path.Combine(_testDir, "main.cs"), "class Main {}");

        // lib/*.cs should only match in lib/
        var result = _tools.glob("lib/*.cs");
        Assert.Contains("util.cs", result);
        Assert.DoesNotContain("main.cs", result);
    }

    [Fact]
    public void Glob_PathTraversal_ReturnsError()
    {
        var result = _tools.glob("../../**/*.cs");
        Assert.Contains("Error", result);
        Assert.Contains("outside the work directory", result);
    }

    [Fact]
    public async Task Grep_InvalidRegex_ReturnsError()
    {
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(_testDir, "dummy.txt"), "some content", ct);

        var result = await _tools.grep("[invalid(regex", ct: ct);
        Assert.Contains("Error", result);
        Assert.Contains("Invalid regex", result);
    }

    [Fact]
    public void Glob_NonexistentSubdirectory_ReturnsError()
    {
        var result = _tools.glob("nonexistent_dir/*.cs");
        Assert.Contains("Error", result);
        Assert.Contains("does not exist", result);
    }

    [Fact]
    public async Task Grep_SkipsBinaryFilesContainingNulBytes()
    {
        var ct = TestContext.Current.CancellationToken;
        // Write a binary file (like a .dll) containing NUL bytes and the search marker on a huge line.
        var binaryBytes = new byte[4096];
        binaryBytes[0] = (byte)'M';
        binaryBytes[1] = (byte)'Z';
        binaryBytes[2] = 0x00;
        var markerBytes = System.Text.Encoding.ASCII.GetBytes("ChatFinishReason");
        Array.Copy(markerBytes, 0, binaryBytes, 100, markerBytes.Length);
        await File.WriteAllBytesAsync(Path.Combine(_testDir, "FakeOpenAI.dll"), binaryBytes, ct);
        await File.WriteAllTextAsync(Path.Combine(_testDir, "Code.cs"), "public enum ChatFinishReason { Stop }\n", ct);

        var result = await _tools.grep("ChatFinishReason", ct: ct);

        Assert.Contains("Code.cs", result);
        Assert.DoesNotContain("FakeOpenAI.dll", result);
    }

    [Fact]
    public async Task Grep_AllowsUtf16BomTextFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var utf16Path = Path.Combine(_testDir, "unicode.txt");
        await File.WriteAllTextAsync(utf16Path, "Hello ChatFinishReason World\n", System.Text.Encoding.Unicode, ct);

        var result = await _tools.grep("ChatFinishReason", ct: ct);

        Assert.Contains("unicode.txt", result);
        Assert.Contains("Hello ChatFinishReason World", result);
    }

    [Fact]
    public async Task Grep_SkipsExcludedDirectories()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var dirName in new[] { "bin", "obj", ".git", ".vs", ".scratch", "node_modules" })
        {
            var excluded = Path.Combine(_testDir, dirName);
            Directory.CreateDirectory(excluded);
            await File.WriteAllTextAsync(Path.Combine(excluded, "ignored.txt"), "NEEDLE_TOKEN", ct);
        }

        var src = Path.Combine(_testDir, "src");
        Directory.CreateDirectory(src);
        await File.WriteAllTextAsync(Path.Combine(src, "real.txt"), "NEEDLE_TOKEN", ct);

        var result = await _tools.grep("NEEDLE_TOKEN", ct: ct);

        Assert.Contains("real.txt", result);
        Assert.DoesNotContain("ignored.txt", result);
    }

    [Fact]
    public async Task Grep_TruncatesVeryLongMatchingLine()
    {
        var ct = TestContext.Current.CancellationToken;
        var longLine = "PREFIX_NEEDLE_" + new string('x', FileTools.MaxGrepLineChars + 2_000);
        await File.WriteAllTextAsync(Path.Combine(_testDir, "minified.js"), longLine, ct);

        var result = await _tools.grep("PREFIX_NEEDLE_", ct: ct);

        Assert.Contains("minified.js", result);
        Assert.Contains("PREFIX_NEEDLE_", result);
        Assert.Contains("chars truncated", result);
        Assert.True(result.Length < FileTools.MaxGrepLineChars + 200,
            $"Expected truncated grep output, got {result.Length} chars.");
    }

    [Fact]
    public void TruncateGrepLine_SurrogatePairAtBoundary_IsNotSplit()
    {
        // Place a UTF-16 surrogate pair (😀) straddling MaxGrepLineChars - 1 .. MaxGrepLineChars.
        var line = new string('a', FileTools.MaxGrepLineChars - 1) + "\uD83D\uDE00" + "tail";
        var truncated = FileTools.TruncateGrepLine(line);

        Assert.DoesNotContain("\uD83D", truncated);
        Assert.Contains("(+6 chars truncated)", truncated);
    }

    [Fact]
    public async Task Grep_EnforcesTotalOutputCharacterCap()
    {
        var ct = TestContext.Current.CancellationToken;
        // Write 95 matching lines in separate files with long file paths + 500-char lines so total
        // formatted output exceeds MaxGrepOutputChars (50,000) before MaxGrepMatches (100) is hit.
        var nestedDir = Path.Combine(_testDir, new string('d', 40), new string('e', 40));
        Directory.CreateDirectory(nestedDir);
        var payload = "MATCH_" + new string('z', FileTools.MaxGrepLineChars + 100);
        for (int i = 0; i < 95; i++)
        {
            var fileName = Path.Combine(nestedDir, $"file_{i:D3}_{new string('f', 40)}.txt");
            await File.WriteAllTextAsync(fileName, payload + "\n", ct);
        }

        var result = await _tools.grep("MATCH_", ct: ct);

        Assert.Contains("output size limit reached, truncating", result);
        Assert.True(result.Length <= FileTools.MaxGrepOutputChars + 256,
            $"Expected grep output bounded by {FileTools.MaxGrepOutputChars} chars, got {result.Length}.");
    }

    [Fact]
    public async Task Grep_EnforcesMatchCountCap()
    {
        var ct = TestContext.Current.CancellationToken;
        var lines = new string[FileTools.MaxGrepMatches + 25];
        for (int i = 0; i < lines.Length; i++)
            lines[i] = $"SHORT_MATCH_{i}";
        await File.WriteAllLinesAsync(Path.Combine(_testDir, "many.txt"), lines, ct);

        var result = await _tools.grep("SHORT_MATCH_", ct: ct);

        Assert.Contains("too many matches, truncating", result);
        Assert.Contains($"SHORT_MATCH_{FileTools.MaxGrepMatches - 1}", result);
        Assert.DoesNotContain($"SHORT_MATCH_{FileTools.MaxGrepMatches}", result);
    }

    [Fact]
    public async Task Grep_MatchesExtensionlessFilesWhenIncludeIsOmitted()
    {
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(_testDir, "Dockerfile"), "FROM mcr.microsoft.com/dotnet/sdk:11.0\n", ct);

        var result = await _tools.grep("dotnet/sdk", ct: ct);

        Assert.Contains("Dockerfile", result);
    }

    [Fact]
    public async Task Grep_SkipsOversizedFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        var oversizedPath = Path.Combine(_testDir, "huge.log");
        using (var fs = new FileStream(oversizedPath, FileMode.Create, FileAccess.Write))
        {
            var header = System.Text.Encoding.UTF8.GetBytes("OVERSIZED_MARKER\n");
            await fs.WriteAsync(header, ct);
            fs.SetLength(FileTools.MaxGrepFileBytes + 1);
        }

        await File.WriteAllTextAsync(Path.Combine(_testDir, "small.log"), "OVERSIZED_MARKER\n", ct);

        var result = await _tools.grep("OVERSIZED_MARKER", ct: ct);

        Assert.Contains("small.log", result);
        Assert.DoesNotContain("huge.log", result);
    }
}
