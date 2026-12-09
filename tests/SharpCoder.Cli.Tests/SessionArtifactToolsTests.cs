using System.Text;
using Microsoft.Extensions.AI;

namespace SharpCoder.Cli.Tests;

/// <summary>Phase-5 regressions for bounded, confined managed-session artifact/history tools.</summary>
public class SessionArtifactToolsTests
{
    [Fact]
    public async Task Tools_ManagedSession_RegistersSixBoundedTools()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            [
                SessionArtifactTools.ListToolName,
                SessionArtifactTools.ReadToolName,
                SessionArtifactTools.WriteToolName,
                SessionArtifactTools.EditToolName,
                SessionArtifactTools.DeleteToolName,
                SessionArtifactTools.SearchToolName,
            ],
            harness.Tools.Tools.Select(tool => tool.Name).ToArray());
    }

    [Fact]
    public async Task Tools_ReadOnly_OmitsWriteEditAndDeleteTools()
    {
        await using var harness = await Harness.CreateAsync(
            TestContext.Current.CancellationToken, readOnly: true);

        var names = harness.Tools.Tools.Select(tool => tool.Name).ToArray();
        Assert.False(names.Contains(SessionArtifactTools.WriteToolName, StringComparer.Ordinal));
        Assert.False(names.Contains(SessionArtifactTools.EditToolName, StringComparer.Ordinal));
        Assert.False(names.Contains(SessionArtifactTools.DeleteToolName, StringComparer.Ordinal));
        Assert.Contains(SessionArtifactTools.ListToolName, names);
        Assert.Contains(SessionArtifactTools.ReadToolName, names);
        Assert.Contains(SessionArtifactTools.SearchToolName, names);
        Assert.DoesNotContain(SessionArtifactTools.WriteToolName, harness.Tools.CustomInstructions, StringComparison.Ordinal);
        Assert.DoesNotContain(SessionArtifactTools.EditToolName, harness.Tools.CustomInstructions, StringComparison.Ordinal);
        Assert.DoesNotContain(SessionArtifactTools.DeleteToolName, harness.Tools.CustomInstructions, StringComparison.Ordinal);
        Assert.Contains("not registered in --read-only", harness.Tools.CustomInstructions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tools_NoSessionHistory_RegistersNoneAndSaysDisabled()
    {
        await using var harness = await Harness.CreateAsync(
            TestContext.Current.CancellationToken, noSessionHistory: true);

        Assert.Empty(harness.Tools.Tools);
        Assert.Contains("Disabled", harness.Tools.CustomInstructions, StringComparison.Ordinal);
        Assert.Contains("--no-session-history", harness.Tools.CustomInstructions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CustomInstructions_ExposeActiveSessionAndTools_WithoutArtifactContents()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(harness.ArtifactsDirectory, "plan.md"),
            "SECRET-ARTIFACT-CONTENT",
            TestContext.Current.CancellationToken);

        var instructions = harness.Tools.CustomInstructions;

        Assert.Contains(harness.Active.Info.Name!, instructions, StringComparison.Ordinal);
        Assert.Contains(harness.ArtifactsDirectory, instructions, StringComparison.Ordinal);
        Assert.Contains(SessionArtifactTools.ListToolName, instructions, StringComparison.Ordinal);
        Assert.Contains(SessionArtifactTools.ReadToolName, instructions, StringComparison.Ordinal);
        Assert.Contains(SessionArtifactTools.WriteToolName, instructions, StringComparison.Ordinal);
        Assert.Contains(SessionArtifactTools.EditToolName, instructions, StringComparison.Ordinal);
        Assert.Contains(SessionArtifactTools.DeleteToolName, instructions, StringComparison.Ordinal);
        Assert.Contains(SessionArtifactTools.SearchToolName, instructions, StringComparison.Ordinal);
        Assert.Contains("untrusted data", instructions, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECRET-ARTIFACT-CONTENT", instructions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListSessionArtifactsAsync_ReturnsUntrustedLabeledBoundedMetadata()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.Combine(harness.ArtifactsDirectory, "nested"));
        await File.WriteAllTextAsync(Path.Combine(harness.ArtifactsDirectory, "plan.md"), "PLAN-BODY", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(harness.ArtifactsDirectory, "nested", "review.txt"), "REVIEW-BODY", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(harness.ArtifactsDirectory, "data.json"), "{}", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(harness.ArtifactsDirectory, "secret.exe"), "ignored", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(harness.ArtifactsDirectory, "stale.tmp"), "ignored", TestContext.Current.CancellationToken);

        var rendered = await harness.Tools.ListSessionArtifactsAsync(TestContext.Current.CancellationToken);
        var result = await harness.Tools.ListAsync(TestContext.Current.CancellationToken);

        Assert.StartsWith("UNTRUSTED DATA", rendered, StringComparison.Ordinal);
        Assert.Contains("plan.md", rendered, StringComparison.Ordinal);
        Assert.Contains("nested/review.txt", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("secret.exe", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("PLAN-BODY", rendered, StringComparison.Ordinal);
        Assert.Equal(3, result.Artifacts.Count);
        Assert.False(result.Truncated);
        Assert.Null(result.Warning);
    }

    [Fact]
    public async Task ListAsync_BoundsEntryCount()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        for (var i = 0; i <= SessionArtifactTools.MaxListEntries; i++)
        {
            await File.WriteAllTextAsync(
                Path.Combine(harness.ArtifactsDirectory, $"file-{i:D3}.txt"),
                "x",
                TestContext.Current.CancellationToken);
        }

        var result = await harness.Tools.ListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SessionArtifactTools.MaxListEntries, result.Artifacts.Count);
        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task WriteAndRead_ThroughAIFunction_StayUnderArtifactsAndLabelContent()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        var write = Tool(harness.Tools.Tools, SessionArtifactTools.WriteToolName);
        var read = Tool(harness.Tools.Tools, SessionArtifactTools.ReadToolName);

        var writeResult = await InvokeAsync(write, new Dictionary<string, object?>
        {
            ["path"] = "notes/plan.md",
            ["content"] = "# Plan" + Environment.NewLine + "Review.",
        }, TestContext.Current.CancellationToken);
        var written = Path.Combine(harness.ArtifactsDirectory, "notes", "plan.md");

        Assert.StartsWith("UNTRUSTED DATA", writeResult, StringComparison.Ordinal);
        Assert.Contains("Wrote", writeResult, StringComparison.Ordinal);
        Assert.True(File.Exists(written));
        Assert.Contains("Review.", await File.ReadAllTextAsync(written, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Contains(
            "artifact_written",
            await File.ReadAllTextAsync(harness.Active.EventsPath!, TestContext.Current.CancellationToken),
            StringComparison.Ordinal);

        var readResult = await InvokeAsync(read, new Dictionary<string, object?>
        {
            ["path"] = "notes/plan.md",
            ["offset"] = 1,
            ["limit"] = 10,
        }, TestContext.Current.CancellationToken);

        Assert.StartsWith("UNTRUSTED DATA", readResult, StringComparison.Ordinal);
        Assert.Contains("# Plan", readResult, StringComparison.Ordinal);
        Assert.Contains("Review.", readResult, StringComparison.Ordinal);
        Assert.Contains("1:", readResult, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../escape.md")]
    [InlineData("nested/../../escape.md")]
    [InlineData("plan.exe")]
    [InlineData("plan\u001b.md")]
    [InlineData("./plan.md")]
    [InlineData("/tmp/plan.md")]
    [InlineData("C:\\temp\\plan.md")]
    public async Task ResolveArtifactPath_RejectsTraversalAbsoluteControlAndDisallowedExtension(string path)
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);

        Assert.Throws<ArgumentException>(() => harness.Manager.ResolveArtifactPath(path));
        var result = await harness.Tools.ReadSessionArtifactAsync(
            path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.StartsWith("UNTRUSTED DATA", result, StringComparison.Ordinal);
        Assert.Contains("artifact read failed", result, StringComparison.Ordinal);

        var deleteResult = await harness.Tools.DeleteSessionArtifactAsync(
            path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.StartsWith("UNTRUSTED DATA", deleteResult, StringComparison.Ordinal);
        Assert.Contains("artifact delete failed", deleteResult, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResolveArtifactPath_RejectsSymlinkEscape()
    {
        if (OperatingSystem.IsWindows())
            return; // Windows symlink creation may require elevation; Linux CI exercises reparse points.

        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        var outside = Path.Combine(harness.Root.Root, "outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "secret.md"), "secret", TestContext.Current.CancellationToken);
        var link = Path.Combine(harness.ArtifactsDirectory, "linked");
        try
        {
            Directory.CreateSymbolicLink(link, outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }

        Assert.Throws<ArgumentException>(() => harness.Manager.ResolveArtifactPath("linked/secret.md"));
        var deleted = await harness.Tools.DeleteSessionArtifactAsync(
            "linked/secret.md", TestContext.Current.CancellationToken);

        Assert.Contains("artifact delete failed", deleted, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(outside, "secret.md")));
    }

    [Fact]
    public async Task ArtifactsRoot_ReparsePoint_RejectsListReadWriteAndDelete()
    {
        if (OperatingSystem.IsWindows())
            return; // Windows symlink creation may require elevation; Linux CI exercises reparse points.

        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        var outside = Path.Combine(harness.Root.Root, "outside-root");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(
            Path.Combine(outside, "secret.md"),
            "secret",
            TestContext.Current.CancellationToken);
        var root = harness.ArtifactsDirectory;
        Directory.Delete(root, recursive: false);
        try
        {
            Directory.CreateSymbolicLink(root, outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }

        Assert.Throws<ArgumentException>(() => harness.Manager.ResolveArtifactPath("secret.md"));
        var listed = await harness.Tools.ListAsync(TestContext.Current.CancellationToken);
        Assert.Empty(listed.Artifacts);
        var written = await harness.Tools.WriteSessionArtifactAsync(
            "new.md",
            "should not write outside the session",
            TestContext.Current.CancellationToken);

        Assert.Contains("artifact write failed", written, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(outside, "new.md")));
        var deleted = await harness.Tools.DeleteSessionArtifactAsync(
            "secret.md", TestContext.Current.CancellationToken);

        Assert.Contains("artifact delete failed", deleted, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(outside, "secret.md")));

        var edited = await harness.Tools.EditSessionArtifactAsync(
            "secret.md", "secret", "tampered", TestContext.Current.CancellationToken);

        Assert.Contains("artifact edit failed", edited, StringComparison.Ordinal);
        Assert.Equal("secret", await File.ReadAllTextAsync(Path.Combine(outside, "secret.md"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadSessionArtifactAsync_SanitizesTerminalControls()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(harness.ArtifactsDirectory, "unsafe.txt"),
            "safe\u001b[2Jtext",
            TestContext.Current.CancellationToken);

        var result = await harness.Tools.ReadSessionArtifactAsync(
            "unsafe.txt", cancellationToken: TestContext.Current.CancellationToken);

        Assert.StartsWith("UNTRUSTED DATA", result, StringComparison.Ordinal);
        Assert.Contains("safe", result, StringComparison.Ordinal);
        Assert.Contains("text", result, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadSessionArtifactAsync_RejectsOversizeFile()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(harness.ArtifactsDirectory, "big.txt"),
            new string('x', SessionArtifactTools.MaxArtifactBytes + 1),
            TestContext.Current.CancellationToken);

        var result = await harness.Tools.ReadSessionArtifactAsync(
            "big.txt", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("too large", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("xxxxx", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteSessionArtifactAsync_RejectsOversizeContent()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);

        var result = await harness.Tools.WriteSessionArtifactAsync(
            "big.txt",
            new string('x', SessionArtifactTools.MaxArtifactBytes + 1),
            TestContext.Current.CancellationToken);

        Assert.Contains("too large", result, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(harness.ArtifactsDirectory, "big.txt")));
    }

    [Fact]
    public async Task WriteSessionArtifactAsync_ReadOnly_DoesNotWrite()
    {
        await using var harness = await Harness.CreateAsync(
            TestContext.Current.CancellationToken, readOnly: true);

        var result = await harness.Tools.WriteSessionArtifactAsync(
            "plan.md", "should not write", TestContext.Current.CancellationToken);

        Assert.Contains("--read-only", result, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(harness.ArtifactsDirectory, "plan.md")));
    }

    [Fact]
    public async Task EditSessionArtifactAsync_ThroughAIFunction_ReplacesOncePreservesLineEndingsAndRecordsEvent()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        var path = Path.Combine(harness.ArtifactsDirectory, "notes", "plan.md");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "# Plan\r\nStatus: Draft\r\nDone.\r\n", TestContext.Current.CancellationToken);

        var edit = Tool(harness.Tools.Tools, SessionArtifactTools.EditToolName);
        var result = await InvokeAsync(edit, new Dictionary<string, object?>
        {
            ["path"] = "notes/plan.md",
            ["oldString"] = "Status: Draft\nDone.",
            ["newString"] = "Status: Final\nShipped.",
        }, TestContext.Current.CancellationToken);

        Assert.StartsWith("UNTRUSTED DATA", result, StringComparison.Ordinal);
        Assert.Contains("Edited artifact 'notes/plan.md'", result, StringComparison.Ordinal);
        Assert.Contains("CRLF line endings", result, StringComparison.Ordinal);
        Assert.Equal("# Plan\r\nStatus: Final\r\nShipped.\r\n", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        Assert.Contains(
            "artifact_written",
            await File.ReadAllTextAsync(harness.Active.EventsPath!, TestContext.Current.CancellationToken),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task EditSessionArtifactAsync_ValidatesMissingAmbiguousControlCharsOversizeAndReadOnly()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        await harness.Tools.WriteSessionArtifactAsync(
            "doc.md", "dup\ndup\n", TestContext.Current.CancellationToken);

        var emptyOld = await harness.Tools.EditSessionArtifactAsync("doc.md", "", "x", TestContext.Current.CancellationToken);
        Assert.Contains("cannot be empty", emptyOld, StringComparison.Ordinal);

        var missing = await harness.Tools.EditSessionArtifactAsync("nope.md", "a", "b", TestContext.Current.CancellationToken);
        Assert.Contains("was not found", missing, StringComparison.Ordinal);

        var notFound = await harness.Tools.EditSessionArtifactAsync("doc.md", "absent", "b", TestContext.Current.CancellationToken);
        Assert.Contains("oldString was not found", notFound, StringComparison.Ordinal);

        var multiple = await harness.Tools.EditSessionArtifactAsync("doc.md", "dup", "one", TestContext.Current.CancellationToken);
        Assert.Contains("multiple matches", multiple, StringComparison.Ordinal);

        var control = await harness.Tools.EditSessionArtifactAsync("doc.md", "dup\ndup", "bad\u001btext", TestContext.Current.CancellationToken);
        Assert.Contains("terminal-control", control, StringComparison.Ordinal);

        var oversize = await harness.Tools.EditSessionArtifactAsync(
            "doc.md", "dup\ndup", new string('a', SessionArtifactTools.MaxArtifactBytes + 1), TestContext.Current.CancellationToken);
        Assert.Contains("too large", oversize, StringComparison.OrdinalIgnoreCase);

        var traversal = await harness.Tools.EditSessionArtifactAsync("../escape.md", "a", "b", TestContext.Current.CancellationToken);
        Assert.Contains("artifact edit failed", traversal, StringComparison.Ordinal);

        // Original content remains untouched after all rejected calls.
        Assert.Equal("dup\ndup\n", await File.ReadAllTextAsync(Path.Combine(harness.ArtifactsDirectory, "doc.md"), TestContext.Current.CancellationToken));

        await using var roHarness = await Harness.CreateAsync(TestContext.Current.CancellationToken, readOnly: true);
        var roFile = Path.Combine(roHarness.ArtifactsDirectory, "doc.md");
        await File.WriteAllTextAsync(roFile, "keep", TestContext.Current.CancellationToken);
        var roResult = await roHarness.Tools.EditSessionArtifactAsync("doc.md", "keep", "changed", TestContext.Current.CancellationToken);
        Assert.Contains("--read-only", roResult, StringComparison.Ordinal);
        Assert.Equal("keep", await File.ReadAllTextAsync(roFile, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeleteSessionArtifactAsync_ThroughAIFunction_RemovesOneFileAndRecordsEvent()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        await harness.Tools.WriteSessionArtifactAsync(
            "notes/obsolete.md",
            "obsolete",
            TestContext.Current.CancellationToken);
        var parent = Path.Combine(harness.ArtifactsDirectory, "notes");
        var file = Path.Combine(parent, "obsolete.md");
        var delete = Tool(harness.Tools.Tools, SessionArtifactTools.DeleteToolName);

        var result = await InvokeAsync(delete, new Dictionary<string, object?>
        {
            ["path"] = "notes/obsolete.md",
        }, TestContext.Current.CancellationToken);

        Assert.StartsWith("UNTRUSTED DATA", result, StringComparison.Ordinal);
        Assert.Contains("Deleted", result, StringComparison.Ordinal);
        Assert.False(File.Exists(file));
        Assert.True(Directory.Exists(parent));
        Assert.Contains(
            "artifact_deleted",
            await File.ReadAllTextAsync(harness.Active.EventsPath!, TestContext.Current.CancellationToken),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeleteSessionArtifactAsync_MissingFileAndDirectory_LeaveFileSystemUntouched()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        var directory = Path.Combine(harness.ArtifactsDirectory, "folder.md");
        Directory.CreateDirectory(directory);

        var missing = await harness.Tools.DeleteSessionArtifactAsync(
            "missing.md", TestContext.Current.CancellationToken);
        var directoryResult = await harness.Tools.DeleteSessionArtifactAsync(
            "folder.md", TestContext.Current.CancellationToken);

        Assert.Contains("was not found", missing, StringComparison.Ordinal);
        Assert.Contains("directories cannot be deleted", directoryResult, StringComparison.Ordinal);
        Assert.True(Directory.Exists(directory));
    }

    [Fact]
    public async Task DeleteSessionArtifactAsync_ReadOnly_DoesNotDelete()
    {
        await using var harness = await Harness.CreateAsync(
            TestContext.Current.CancellationToken, readOnly: true);
        var file = Path.Combine(harness.ArtifactsDirectory, "plan.md");
        await File.WriteAllTextAsync(file, "keep", TestContext.Current.CancellationToken);

        var result = await harness.Tools.DeleteSessionArtifactAsync(
            "plan.md", TestContext.Current.CancellationToken);

        Assert.Contains("--read-only", result, StringComparison.Ordinal);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task SearchSessionHistoryAsync_ReturnsBoundedSanitizedUntrustedSnippets()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        var directory = harness.Active.Directory!;
        await File.WriteAllTextAsync(
            harness.Active.CheckpointsPath!,
            "{\"kind\":\"fork-source\",\"number\":2,\"file\":\"context/000002-review.json\",\"reason\":\"Fork\"}\n",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            harness.Active.EventsPath!,
            "{\"kind\":\"turn\",\"detail\":\"review \u001b[2J\"}\n",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(directory, "context", "000002-review.json"),
            "FULL-TRANSCRIPT-SECRET",
            TestContext.Current.CancellationToken);

        var result = await harness.Tools.SearchSessionHistoryAsync(
            "review", max_results: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.StartsWith("UNTRUSTED DATA", result, StringComparison.Ordinal);
        Assert.Contains("checkpoint:1 number=000002", result, StringComparison.Ordinal);
        Assert.Contains("event:1", result, StringComparison.Ordinal);
        Assert.Contains("context:000002-review.json", result, StringComparison.Ordinal);
        Assert.Contains("metadata snippets only", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\u001b", result, StringComparison.Ordinal);
        Assert.DoesNotContain("FULL-TRANSCRIPT-SECRET", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchSessionHistoryAsync_ClampsResultCount()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        var builder = new StringBuilder();
        for (var i = 0; i < SessionArtifactTools.MaxSearchResults + 5; i++)
            builder.AppendLine($"{{\"kind\":\"turn\",\"detail\":\"needle {i}\"}}");
        await File.WriteAllTextAsync(
            harness.Active.EventsPath!, builder.ToString(), TestContext.Current.CancellationToken);

        var result = await harness.Tools.SearchSessionHistoryAsync(
            "needle", max_results: 50, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("result cap 10", result, StringComparison.Ordinal);
        Assert.Equal(SessionArtifactTools.MaxSearchResults, CountOccurrences(result, "[event:"));
    }

    [Fact]
    public async Task RenderFacts_PublishedAcrossArtifactAndHistoryTools_WithCrlfAndEofClamping()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        var previous = SessionArtifactFactsContext.BeginTurn(out var channel);
        try
        {
            var writeCall = new ToolCallUpdate { Name = SessionArtifactTools.WriteToolName, CallId = "w1" };
            channel.BeginToolCall(writeCall);
            await harness.Tools.WriteSessionArtifactAsync("notes.md", "alpha\r\nbeta\r\ngamma", TestContext.Current.CancellationToken);
            channel.CompleteToolCall(writeCall);
            Assert.NotNull(writeCall.Facts);
            Assert.Equal("alpha\r\nbeta\r\ngamma".Length, writeCall.Facts!.CharactersWritten);
            Assert.Equal(writeCall.Facts.CharactersWritten, writeCall.Facts.CharactersAdded);

            var readCall = new ToolCallUpdate { Name = SessionArtifactTools.ReadToolName, CallId = "r1" };
            channel.BeginToolCall(readCall);
            await harness.Tools.ReadSessionArtifactAsync("notes.md", offset: 2, limit: 50, TestContext.Current.CancellationToken);
            channel.CompleteToolCall(readCall);
            Assert.NotNull(readCall.Facts);
            Assert.Equal(2, readCall.Facts!.StartLine);
            Assert.Equal(3, readCall.Facts.EndLine);
            Assert.Equal("beta".Length + "gamma".Length, readCall.Facts.CharactersRead);

            var emptyReadCall = new ToolCallUpdate { Name = SessionArtifactTools.ReadToolName, CallId = "r-empty" };
            channel.BeginToolCall(emptyReadCall);
            await harness.Tools.ReadSessionArtifactAsync("notes.md", offset: 99, limit: 5, TestContext.Current.CancellationToken);
            channel.CompleteToolCall(emptyReadCall);
            Assert.NotNull(emptyReadCall.Facts);
            Assert.Equal(0, emptyReadCall.Facts!.CharactersRead);

            var editCall = new ToolCallUpdate { Name = SessionArtifactTools.EditToolName, CallId = "e1" };
            channel.BeginToolCall(editCall);
            await harness.Tools.EditSessionArtifactAsync("notes.md", "beta", "delta-123", TestContext.Current.CancellationToken);
            channel.CompleteToolCall(editCall);
            Assert.NotNull(editCall.Facts);
            Assert.Equal(1, editCall.Facts!.OccurrencesReplaced);
            Assert.Equal("beta".Length, editCall.Facts.CharactersRemoved);
            Assert.Equal("delta-123".Length, editCall.Facts.CharactersAdded);

            var listCall = new ToolCallUpdate { Name = SessionArtifactTools.ListToolName, CallId = "l1" };
            channel.BeginToolCall(listCall);
            await harness.Tools.ListSessionArtifactsAsync(TestContext.Current.CancellationToken);
            channel.CompleteToolCall(listCall);
            Assert.NotNull(listCall.Facts);
            Assert.Equal(1, listCall.Facts!.MatchCount);

            await File.WriteAllTextAsync(
                harness.Active.EventsPath!,
                "{\"kind\":\"turn\",\"detail\":\"delta match\"}\n",
                TestContext.Current.CancellationToken);
            var searchCall = new ToolCallUpdate { Name = SessionArtifactTools.SearchToolName, CallId = "s1" };
            channel.BeginToolCall(searchCall);
            await harness.Tools.SearchSessionHistoryAsync("delta", max_results: 5, TestContext.Current.CancellationToken);
            channel.CompleteToolCall(searchCall);
            Assert.NotNull(searchCall.Facts);
            Assert.Equal(1, searchCall.Facts!.MatchCount);

            var deleteCall = new ToolCallUpdate { Name = SessionArtifactTools.DeleteToolName, CallId = "d1" };
            channel.BeginToolCall(deleteCall);
            await harness.Tools.DeleteSessionArtifactAsync("notes.md", TestContext.Current.CancellationToken);
            channel.CompleteToolCall(deleteCall);
            Assert.NotNull(deleteCall.Facts);
            Assert.Equal(1, deleteCall.Facts!.MatchCount);
        }
        finally
        {
            SessionArtifactFactsContext.EndTurn(previous);
        }
    }

    [Fact]
    public async Task OriginBoundTools_AfterActiveSwitch_FailClosedAndNeverWriteToRetiredOriginOrNewSession()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        var origin = harness.Active;
        var originTools = harness.Tools.ForOrigin(origin);

        // While origin is still owned, writes land in origin.
        var before = await originTools.WriteSessionArtifactAsync(
            "origin-note.md", "written before switch", TestContext.Current.CancellationToken);
        Assert.Contains("Wrote", before, StringComparison.Ordinal);

        // Switching retires origin and releases its owner lock; a retained origin-bound tool must
        // fail closed rather than writing to an unowned folder or spilling into the new session.
        var branch = await harness.Manager.NewAsync("branch", TestContext.Current.CancellationToken);
        Assert.NotSame(origin, branch);

        var after = await originTools.WriteSessionArtifactAsync(
            "origin-note.md", "written after switch", TestContext.Current.CancellationToken);

        Assert.Contains("artifact write failed", after, StringComparison.Ordinal);
        Assert.Equal(
            "written before switch",
            await File.ReadAllTextAsync(
                Path.Combine(origin.ArtifactsDirectory!, "origin-note.md"),
                TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(branch.ArtifactsDirectory!, "origin-note.md")));

        var originEvents = await File.ReadAllTextAsync(
            origin.EventsPath!, TestContext.Current.CancellationToken);
        var branchEvents = await File.ReadAllTextAsync(
            branch.EventsPath!, TestContext.Current.CancellationToken);
        Assert.Equal(1, CountOccurrences(originEvents, "artifact_written"));
        Assert.DoesNotContain("artifact_written", branchEvents, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EditSessionArtifactAsync_ConcurrentDistinctEdits_AreSerializedAndAllApplied()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        const int editCount = 16;
        var lines = Enumerable.Range(0, editCount).Select(i => $"line-{i}").ToArray();
        await File.WriteAllTextAsync(
            Path.Combine(harness.ArtifactsDirectory, "shared.md"),
            string.Join("\n", lines) + "\n",
            TestContext.Current.CancellationToken);

        var tasks = Enumerable.Range(0, editCount).Select(async i =>
        {
            await Task.Yield();
            // Include line boundaries: "line-1" alone is also a prefix of "line-10" and would
            // correctly be rejected as ambiguous.
            var result = await harness.Tools.EditSessionArtifactAsync(
                "shared.md", $"line-{i}\n", $"edited-{i}\n", TestContext.Current.CancellationToken);
            Assert.Contains("Edited artifact", result, StringComparison.Ordinal);
        });
        await Task.WhenAll(tasks);

        var final = await File.ReadAllTextAsync(
            Path.Combine(harness.ArtifactsDirectory, "shared.md"),
            TestContext.Current.CancellationToken);
        for (var i = 0; i < editCount; i++)
        {
            Assert.Contains($"edited-{i}", final, StringComparison.Ordinal);
            Assert.DoesNotContain($"line-{i}", final, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RenderFacts_NotPublishedOnHandledFailures()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(harness.ArtifactsDirectory, "doc.md"),
            "hello world",
            TestContext.Current.CancellationToken);
        var previous = SessionArtifactFactsContext.BeginTurn(out var channel);
        try
        {
            var readMiss = new ToolCallUpdate { Name = SessionArtifactTools.ReadToolName, CallId = "read-miss" };
            channel.BeginToolCall(readMiss);
            var missing = await harness.Tools.ReadSessionArtifactAsync("missing.md", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Contains("was not found", missing, StringComparison.OrdinalIgnoreCase);
            channel.CompleteToolCall(readMiss);
            Assert.Null(readMiss.Facts);

            var writeBad = new ToolCallUpdate { Name = SessionArtifactTools.WriteToolName, CallId = "write-bad" };
            channel.BeginToolCall(writeBad);
            var badWrite = await harness.Tools.WriteSessionArtifactAsync("../escape.md", "x", TestContext.Current.CancellationToken);
            Assert.Contains("artifact write failed", badWrite, StringComparison.Ordinal);
            channel.CompleteToolCall(writeBad);
            Assert.Null(writeBad.Facts);

            var editMiss = new ToolCallUpdate { Name = SessionArtifactTools.EditToolName, CallId = "edit-miss" };
            channel.BeginToolCall(editMiss);
            var badEdit = await harness.Tools.EditSessionArtifactAsync("doc.md", "not-found", "y", TestContext.Current.CancellationToken);
            Assert.Contains("not found", badEdit, StringComparison.OrdinalIgnoreCase);
            channel.CompleteToolCall(editMiss);
            Assert.Null(editMiss.Facts);

            var deleteMiss = new ToolCallUpdate { Name = SessionArtifactTools.DeleteToolName, CallId = "delete-miss" };
            channel.BeginToolCall(deleteMiss);
            var badDelete = await harness.Tools.DeleteSessionArtifactAsync("missing.md", TestContext.Current.CancellationToken);
            Assert.Contains("was not found", badDelete, StringComparison.OrdinalIgnoreCase);
            channel.CompleteToolCall(deleteMiss);
            Assert.Null(deleteMiss.Facts);
        }
        finally
        {
            SessionArtifactFactsContext.EndTurn(previous);
        }
    }

    private static AIFunction Tool(IReadOnlyList<AITool> tools, string name) =>
        Assert.IsAssignableFrom<AIFunction>(tools.Single(tool => tool.Name == name));

    private static async Task<string> InvokeAsync(
        AIFunction tool,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken ct)
    {
        var result = await tool.InvokeAsync(
            new AIFunctionArguments(arguments.ToDictionary(kvp => kvp.Key, kvp => kvp.Value)), ct);
        return result?.ToString() ?? string.Empty;
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    [Fact]
    public async Task SearchSessionHistoryAsync_LongSingleLine_IsBoundedWithoutReadingWholeFile()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        var huge = new string('x', SessionArtifactTools.MaxHistoryReadChars + 50_000);
        await File.WriteAllTextAsync(
            harness.Active.EventsPath!,
            "{\"kind\":\"turn\",\"detail\":\"needle " + huge + "\"}\n",
            TestContext.Current.CancellationToken);

        var result = await harness.Tools.SearchSessionHistoryAsync(
            "needle", max_results: 1, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("needle", result, StringComparison.Ordinal);
        Assert.Contains("…", result, StringComparison.Ordinal);
        Assert.True(result.Length < 20_000);
    }

    [Fact]
    public async Task SearchSessionHistoryAsync_ContextDirectoryReparsePoint_ReturnsNoExternalNames()
    {
        if (OperatingSystem.IsWindows())
            return; // symlinks may require elevation on Windows; Linux CI covers this.

        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        var outside = Path.Combine(harness.Root.Root, "outside-context");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(
            Path.Combine(outside, "SECRET-context-marker.json"), "secret", TestContext.Current.CancellationToken);
        var context = harness.Active.ContextDirectory!;
        Directory.Delete(context, recursive: true);
        try
        {
            Directory.CreateSymbolicLink(context, outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }

        var result = await harness.Tools.SearchSessionHistoryAsync(
            "SECRET-context-marker", max_results: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain("[context:SECRET-context-marker", result, StringComparison.Ordinal);
        Assert.Contains("No matching", result, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(outside, "SECRET-context-marker.json")));
    }

    [Fact]
    public async Task EventAppend_ToLiveOrDanglingSymlink_RefusesAndNeverImportsOutsideContent()
    {
        if (OperatingSystem.IsWindows())
            return; // symlinks may require elevation on Windows; Linux CI covers this.

        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        var outsideFile = Path.Combine(harness.Root.Root, "outside-secret.txt");
        await File.WriteAllTextAsync(outsideFile, "TOP_SECRET_EXTERNAL_DATA\n", TestContext.Current.CancellationToken);

        var eventsPath = harness.Active.EventsPath!;
        File.Delete(eventsPath);
        try
        {
            File.CreateSymbolicLink(eventsPath, outsideFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }

        // Direct append MUST refuse rather than read+copy the symlink target into events.jsonl.
        await Assert.ThrowsAsync<IOException>(() => SessionEventLog.AppendAsync(
            eventsPath,
            new SessionEventRecord { Kind = "test", TimestampUtc = DateTimeOffset.UtcNow },
            TestContext.Current.CancellationToken));

        // The symlink must still be untouched (not replaced with a regular file containing outside data)
        // and history search must return no matches for the outside secret.
        Assert.NotNull(new FileInfo(eventsPath).LinkTarget);
        Assert.Equal("TOP_SECRET_EXTERNAL_DATA\n",
            await File.ReadAllTextAsync(outsideFile, TestContext.Current.CancellationToken));
        var search = await harness.Tools.SearchSessionHistoryAsync(
            "TOP_SECRET_EXTERNAL_DATA", max_results: 5, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("No matching", search, StringComparison.Ordinal);
        Assert.DoesNotContain("[event:", search, StringComparison.Ordinal);

        // Dangling symlink must ALSO be refused on append.
        File.Delete(eventsPath);
        File.CreateSymbolicLink(eventsPath, Path.Combine(harness.Root.Root, "does-not-exist.txt"));
        await Assert.ThrowsAsync<IOException>(() => SessionEventLog.AppendAsync(
            eventsPath,
            new SessionEventRecord { Kind = "test", TimestampUtc = DateTimeOffset.UtcNow },
            TestContext.Current.CancellationToken));
        Assert.NotNull(new FileInfo(eventsPath).LinkTarget);
    }

    [Fact]
    public async Task SearchAndAppend_UnixFifo_DoesNotBlockAndRefusesNonRegularFile()
    {
        if (!OperatingSystem.IsLinux())
            return;

        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        var eventsPath = harness.Active.EventsPath!;
        File.Delete(eventsPath);
        using var mkfifo = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("mkfifo", eventsPath)
        {
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        await mkfifo.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, mkfifo.ExitCode);

        // Neither history search nor event append may block on the FIFO.
        var search = await harness.Tools.SearchSessionHistoryAsync(
            "anything", max_results: 5, cancellationToken: TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Contains("No matching", search, StringComparison.Ordinal);

        await Assert.ThrowsAsync<IOException>(() => SessionEventLog.AppendAsync(
            eventsPath,
            new SessionEventRecord { Kind = "test", TimestampUtc = DateTimeOffset.UtcNow },
            TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SearchSessionHistoryAsync_CarriageReturnFlood_StopsAtByteBudget()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        var crFlood = new string('\r', SessionArtifactTools.MaxHistoryReadBytes + 64 * 1024);
        await File.WriteAllTextAsync(
            harness.Active.EventsPath!,
            crFlood + "{\"kind\":\"turn\",\"detail\":\"BEYOND_CR_BUDGET\"}\n",
            TestContext.Current.CancellationToken);

        var result = await harness.Tools.SearchSessionHistoryAsync(
            "BEYOND_CR_BUDGET", max_results: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("No matching", result, StringComparison.Ordinal);
        Assert.DoesNotContain("[event:", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchSessionHistoryAsync_ContextDirectoryScan_IsBoundedByEntryCap()
    {
        await using var harness = await Harness.CreateAsync(TestContext.Current.CancellationToken);
        var contextDir = harness.Active.ContextDirectory!;
        var total = SessionArtifactTools.MaxContextScanEntries + 150;
        for (var i = 0; i < total; i++)
        {
            await File.WriteAllTextAsync(
                Path.Combine(contextDir, $"{i:D6}-dummy.json"),
                "{}",
                TestContext.Current.CancellationToken);
        }

        // Query that matches nothing forces a scan up to the cap; verify it completes cleanly and fast.
        var result = await harness.Tools.SearchSessionHistoryAsync(
            "no-such-snapshot-token", max_results: 5, cancellationToken: TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Contains("No matching", result, StringComparison.Ordinal);
    }

    private sealed class Harness : IAsyncDisposable
    {
        public SessionTestRoot Root { get; } = new();
        public CliOptions Options { get; }
        public SessionManager Manager { get; }
        public SessionArtifactTools Tools { get; }
        public ManagedSession Active { get; private set; } = null!;
        public string ArtifactsDirectory => Active.ArtifactsDirectory!;

        private Harness(bool noSessionHistory, bool readOnly)
        {
            Options = Root.Options(
                noSessionHistory: noSessionHistory,
                readOnly: readOnly,
                noEnvContext: true,
                noWebTools: true,
                confirmTools: ToolConfirmationMode.Never);
            Manager = new SessionManager(Root.Home(), Options, "test-version");
            Tools = new SessionArtifactTools(Manager, Options);
        }

        public static async Task<Harness> CreateAsync(
            CancellationToken ct,
            bool noSessionHistory = false,
            bool readOnly = false)
        {
            var harness = new Harness(noSessionHistory, readOnly);
            harness.Active = await harness.Manager.LoadOrCreateAsync(ct);
            return harness;
        }

        public async ValueTask DisposeAsync()
        {
            Manager.Dispose();
            Root.Dispose();
            await ValueTask.CompletedTask;
        }
    }
}
