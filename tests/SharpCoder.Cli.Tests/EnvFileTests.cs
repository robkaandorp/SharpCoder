namespace SharpCoder.Cli.Tests;

public class EnvFileTests
{
    [Fact]
    public void Parse_StandardDotEnvLines_ReturnsEntriesWithoutExpansion()
    {
        var entries = EnvFile.Parse(
        [
            "# whole-line comment",
            string.Empty,
            "; another comment",
            "export GH_TOKEN=abc123",
            "OLLAMA_API_KEY='key with spaces'",
            "OLLAMA_URL=\"https://example.test/v1?x=1#frag\" # trailing comment",
            "EMPTY=",
            "LITERAL=$NOT_EXPANDED",
            "WITH_HASH=abc#def",
            "ESCAPED=\"line\\nnext\"",
        ]);

        Assert.Equal(7, entries.Count);
        Assert.Equal(new EnvFileEntry("GH_TOKEN", "abc123"), entries[0]);
        Assert.Equal(new EnvFileEntry("OLLAMA_API_KEY", "key with spaces"), entries[1]);
        Assert.Equal(new EnvFileEntry("OLLAMA_URL", "https://example.test/v1?x=1#frag"), entries[2]);
        Assert.Equal(new EnvFileEntry("EMPTY", string.Empty), entries[3]);
        Assert.Equal(new EnvFileEntry("LITERAL", "$NOT_EXPANDED"), entries[4]);
        Assert.Equal(new EnvFileEntry("WITH_HASH", "abc#def"), entries[5]);
        Assert.Equal(new EnvFileEntry("ESCAPED", "line\nnext"), entries[6]);
    }

    [Theory]
    [InlineData("NO_EQUALS")]
    [InlineData("=missing-key")]
    [InlineData("1BAD=value")]
    [InlineData("BAD-KEY=value")]
    public void Parse_InvalidEntry_ThrowsWithLineNumber(string line)
    {
        var ex = Assert.Throws<ArgumentException>(() => EnvFile.Parse(["GOOD=value", line]));

        Assert.Contains("line 2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_InvalidEntry_DoesNotEchoFileValue()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            EnvFile.Parse(["SECRET=super-secret", "NO_EQUALS"]));

        Assert.DoesNotContain("super-secret", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_DuplicateKey_ThrowsWithLineNumber()
    {
        var ex = Assert.Throws<ArgumentException>(() => EnvFile.Parse(["TOKEN=one", "TOKEN=two"]));

        Assert.Contains("line 2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_UnclosedOrUnsupportedQuotedValue_ThrowsWithLineNumber()
    {
        Assert.Contains("line 1", Assert.Throws<ArgumentException>(
            () => EnvFile.Parse(["TOKEN=\"unclosed"])).Message, StringComparison.Ordinal);
        Assert.Contains("line 1", Assert.Throws<ArgumentException>(
            () => EnvFile.Parse(["TOKEN=\"bad\\q\""])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Apply_ExistingNonBlankProcessValuesWin_WhitespaceIsTreatedAsAbsent()
    {
        var state = new Dictionary<string, string?>
        {
            ["EXISTING"] = "process",
            ["WHITESPACE"] = "   ",
        };
        var entries = EnvFile.Parse(
        [
            "EXISTING=file",
            "WHITESPACE=file",
            "MISSING=file",
        ]);

        var result = EnvFile.Apply(
            "/resolved/.env",
            entries,
            key => state.TryGetValue(key, out var value) ? value : null,
            (key, value) => state[key] = value);

        Assert.Equal("/resolved/.env", result.Path);
        Assert.Equal(2, result.AppliedCount);
        Assert.Equal(1, result.SkippedExistingCount);
        Assert.Equal("process", state["EXISTING"]);
        Assert.Equal("file", state["WHITESPACE"]);
        Assert.Equal("file", state["MISSING"]);
    }

    [Theory]
    [InlineData("--env")]
    [InlineData("-e")]
    public void LoadFromCommandLine_SeparateOption_AppliesFileValues(string option)
    {
        var key = UniqueKey();
        var path = WriteTempFile($"{key}=from-file\n");
        var original = Environment.GetEnvironmentVariable(key);
        try
        {
            var result = EnvFile.LoadFromCommandLine(["run", option, path, "task"]);

            Assert.NotNull(result);
            Assert.Equal(Path.GetFullPath(path), result!.Path);
            Assert.Equal(1, result.AppliedCount);
            Assert.Equal(0, result.SkippedExistingCount);
            Assert.Equal("from-file", Environment.GetEnvironmentVariable(key));
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, original);
            File.Delete(path);
        }
    }

    [Fact]
    public void LoadFromCommandLine_AssignmentForm_AppliesFileValues()
    {
        var key = UniqueKey();
        var path = WriteTempFile($"{key}=assigned\n# comment\n");
        var original = Environment.GetEnvironmentVariable(key);
        try
        {
            var result = EnvFile.LoadFromCommandLine([$"--env={path}", "run", "task"]);

            Assert.NotNull(result);
            Assert.Equal("assigned", Environment.GetEnvironmentVariable(key));
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, original);
            File.Delete(path);
        }
    }

    [Fact]
    public void LoadFromCommandLine_DuplicateOption_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            EnvFile.LoadFromCommandLine(["--env", "one.env", "--env=two.env"]));
    }

    [Fact]
    public void LoadFromCommandLine_MissingOrEmptyPath_Throws()
    {
        Assert.Contains("Missing value", Assert.Throws<ArgumentException>(
            () => EnvFile.LoadFromCommandLine(["run", "--env"])).Message, StringComparison.Ordinal);
        Assert.Contains("non-empty", Assert.Throws<ArgumentException>(
            () => EnvFile.LoadFromCommandLine(["--env=", "run", "task"])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadFromCommandLine_MissingFile_ThrowsActionableError()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.env");

        var ex = Assert.Throws<ArgumentException>(() =>
            EnvFile.LoadFromCommandLine(["--env", missing, "run", "task"]));

        Assert.Contains("--env file", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Could not read", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("--version")]
    [InlineData("-v")]
    public void LoadFromCommandLine_HelpOrVersion_SkipsFile(string flag)
    {
        var missing = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.env");

        Assert.Null(EnvFile.LoadFromCommandLine(["--env", missing, flag]));
    }

    private static string UniqueKey() =>
        "SHARPCODER_ENV_FILE_" + Guid.NewGuid().ToString("N").ToUpperInvariant();

    private static string WriteTempFile(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"sharpcoder-env-{Guid.NewGuid():N}.env");
        File.WriteAllText(path, content);
        return path;
    }
}
