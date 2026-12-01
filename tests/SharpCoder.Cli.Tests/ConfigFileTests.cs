namespace SharpCoder.Cli.Tests;

public class ConfigFileTests
{
    [Fact]
    public void Deserialize_NestedModelAndFlags_ProducesExpectedCliArgs()
    {
        var yaml = """
            env: .env
            model:
              name: copilot/test-model
              reasoning: high
              max-steps: 12
              context-tokens: 200000
              retain-tokens: 8000
            markdown: raw
            verbose: true
            bash: true
            read-only: true
            shell: pwsh
            bash-timeout: 45000
            no-env-context: true
            no-web-tools: true
            confirm-tools: never
            show-cursor: true
            """;

        var file = ConfigFile.Deserialize(yaml)!;

        Assert.Equal(
        [
            "--model", "copilot/test-model",
            "--reasoning", "high",
            "--max-steps", "12",
            "--context-tokens", "200000",
            "--retain-tokens", "8000",
            "--markdown", "raw",
            "--verbose",
            "--bash",
            "--read-only",
            "--shell", "pwsh",
            "--bash-timeout", "45000",
            "--no-env-context",
            "--no-web-tools",
            "--confirm-tools", "never",
            "--show-cursor",
        ], file.ToCliArgs());
        Assert.Contains("env", file.GetSpecifiedKeys());
        Assert.Contains("model.name", file.GetSpecifiedKeys());
        Assert.Contains("model.max-steps", file.GetSpecifiedKeys());
        Assert.Contains("show-cursor", file.GetSpecifiedKeys());
    }

    [Fact]
    public void Deserialize_WorkdirKey_IsRejected()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "config.yaml");
        File.WriteAllText(path, "workdir: /tmp\nmodel:\n  name: copilot/test\n");

        var ex = Assert.Throws<ArgumentException>(() =>
            ConfigFile.LoadFromCommandLine(["--config", path], _ => path));

        Assert.Contains("--config file", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Deserialize_UnknownModelChild_IsRejected()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "config.yaml");
        File.WriteAllText(path, "model:\n  name: copilot/test\n  temperature: 0.5\n");

        var ex = Assert.Throws<ArgumentException>(() =>
            ConfigFile.LoadFromCommandLine(["--config", path], _ => path));

        Assert.Contains("--config file", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Deserialize_DuplicateKey_IsRejected()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "config.yaml");
        File.WriteAllText(path, "model:\n  name: first\n  name: second\n");

        var ex = Assert.Throws<ArgumentException>(() =>
            ConfigFile.LoadFromCommandLine(["--config", path], _ => path));

        Assert.Contains("--config file", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadFromCommandLine_TokenSuffixes_AreValidatedThroughCliParser()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "config.yaml");
        File.WriteAllText(path, "model:\n  context-tokens: 1m\n  retain-tokens: 8k\n");

        var result = ConfigFile.LoadFromCommandLine(["--config", path], _ => path);

        Assert.NotNull(result?.File);
        Assert.Equal(["--context-tokens", "1m", "--retain-tokens", "8k"], result!.File!.ToCliArgs());
    }

    [Fact]
    public void LoadFromCommandLine_InvalidValue_ThrowsActionableError()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "config.yaml");
        File.WriteAllText(path, "markdown: fancy\n");

        var ex = Assert.Throws<ArgumentException>(() =>
            ConfigFile.LoadFromCommandLine(["--config", path], _ => path));

        Assert.Contains("Invalid --config file", ex.Message, StringComparison.Ordinal);
        Assert.Contains("markdown", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadFromCommandLine_ExplicitMissingFile_Throws()
    {
        using var dir = new TempDir();
        var missing = Path.Combine(dir.Path, "missing.yaml");

        var ex = Assert.Throws<ArgumentException>(() =>
            ConfigFile.LoadFromCommandLine(["--config", missing], _ => missing));

        Assert.Contains("not found", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadFromCommandLine_DefaultMissingFile_ReturnsPathWithoutFile()
    {
        using var dir = new TempDir();
        var missing = Path.Combine(dir.Path, "config.yaml");

        var result = ConfigFile.LoadFromCommandLine(["run", "task"], _ => missing);

        Assert.NotNull(result);
        Assert.Equal(missing, result!.Path);
        Assert.Null(result.File);
    }

    [Fact]
    public void LoadFromCommandLine_AssignmentAndDuplicate_AreHandled()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "config.yaml");
        File.WriteAllText(path, "model:\n  name: copilot/test\n");

        var result = ConfigFile.LoadFromCommandLine([$"--config={path}", "run", "task"], _ => path);
        Assert.NotNull(result?.File);

        Assert.Throws<ArgumentException>(() =>
            ConfigFile.LoadFromCommandLine(["--config", path, "--config=other.yaml"], _ => path));
    }

    [Fact]
    public void LoadFromCommandLine_HelpOrVersion_SkipsResolver()
    {
        Assert.Null(ConfigFile.LoadFromCommandLine(
            ["--config", "missing.yaml", "--help"],
            _ => throw new InvalidOperationException("resolver should not run")));
        Assert.Null(ConfigFile.LoadFromCommandLine(
            ["--version"],
            _ => throw new InvalidOperationException("resolver should not run")));
    }

    [Fact]
    public void LoadEnvironment_ConfigEnvPath_IsRelativeToConfigDirectory()
    {
        using var dir = new TempDir();
        var configPath = Path.Combine(dir.Path, "config.yaml");
        var envPath = Path.Combine(dir.Path, ".env");
        var key = UniqueKey();
        File.WriteAllText(configPath, "env: .env\n");
        File.WriteAllText(envPath, $"{key}=config-value\n");
        var original = Environment.GetEnvironmentVariable(key);
        try
        {
            var config = ConfigFile.LoadFromCommandLine(["run", "task"], _ => configPath);
            var result = ConfigFile.LoadEnvironment(["run", "task"], config);

            Assert.NotNull(result);
            Assert.Equal(Path.GetFullPath(envPath), result!.Path);
            Assert.Equal("config-value", Environment.GetEnvironmentVariable(key));
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, original);
        }
    }

    [Fact]
    public void LoadEnvironment_CommandLineEnvWinsOverConfigEnv()
    {
        using var dir = new TempDir();
        var configPath = Path.Combine(dir.Path, "config.yaml");
        var configEnvPath = Path.Combine(dir.Path, "config.env");
        var cliEnvPath = Path.Combine(dir.Path, "cli.env");
        var configKey = UniqueKey();
        var cliKey = UniqueKey();
        File.WriteAllText(configPath, "env: config.env\n");
        File.WriteAllText(configEnvPath, $"{configKey}=config-value\n");
        File.WriteAllText(cliEnvPath, $"{cliKey}=cli-value\n");
        var originalConfig = Environment.GetEnvironmentVariable(configKey);
        var originalCli = Environment.GetEnvironmentVariable(cliKey);
        try
        {
            var config = ConfigFile.LoadFromCommandLine(["run", "task"], _ => configPath);
            var result = ConfigFile.LoadEnvironment(["--env", cliEnvPath, "run", "task"], config);

            Assert.NotNull(result);
            Assert.Equal(Path.GetFullPath(cliEnvPath), result!.Path);
            Assert.Equal("cli-value", Environment.GetEnvironmentVariable(cliKey));
            Assert.Null(Environment.GetEnvironmentVariable(configKey));
        }
        finally
        {
            Environment.SetEnvironmentVariable(configKey, originalConfig);
            Environment.SetEnvironmentVariable(cliKey, originalCli);
        }
    }

    [Fact]
    public void ResolveConfigPath_BareFilename_GoesUnderDefaultDirectory()
    {
        Assert.Equal(
            Path.GetFullPath(Path.Combine(ConfigFile.DefaultDirectory, "work.yaml")),
            ConfigFile.ResolveConfigPath("work.yaml"));
        Assert.Equal(
            Path.GetFullPath(Path.Combine("nested", "work.yaml")),
            ConfigFile.ResolveConfigPath(Path.Combine("nested", "work.yaml")));
        Assert.Equal(
            EnvFile.ResolvePath("~/custom.yaml"),
            ConfigFile.ResolveConfigPath("~/custom.yaml"));
        Assert.Equal(
            Path.GetFullPath(Path.Combine("nested", "work.yaml")),
            ConfigFile.ResolveConfigPath(Path.GetFullPath(Path.Combine("nested", "work.yaml"))));
    }

    [Fact]
    public void ResolveConfigRelativePath_RelativeValue_UsesConfigDirectory()
    {
        using var dir = new TempDir();
        Assert.Equal(
            Path.GetFullPath(Path.Combine(dir.Path, ".env")),
            ConfigFile.ResolveConfigRelativePath(".env", dir.Path));
        Assert.Equal(
            Path.GetFullPath(Path.Combine(dir.Path, "nested", ".env")),
            ConfigFile.ResolveConfigRelativePath(Path.Combine("nested", ".env"), dir.Path));
        Assert.Equal(
            EnvFile.ResolvePath("~/shared.env"),
            ConfigFile.ResolveConfigRelativePath("~/shared.env", dir.Path));
        Assert.Equal(
            Path.GetFullPath(Path.Combine(dir.Path, ".env")),
            ConfigFile.ResolveConfigRelativePath(Path.Combine(dir.Path, ".env"), dir.Path));
    }

    [Fact]
    public void Serialize_OmitsDefaultsAndKeepsNestedShape()
    {
        var file = new ConfigFile
        {
            Env = ".env",
            Model = new ModelConfig { Name = "copilot/test", MaxSteps = 12 },
            Bash = true,
        };

        var yaml = ConfigFile.Serialize(file);

        Assert.Contains("env: .env", yaml, StringComparison.Ordinal);
        Assert.Contains("model:", yaml, StringComparison.Ordinal);
        Assert.Contains("name: copilot/test", yaml, StringComparison.Ordinal);
        Assert.Contains("max-steps: 12", yaml, StringComparison.Ordinal);
        Assert.Contains("bash: true", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("workdir", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("verbose:", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("markdown:", yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Serialize_KeepsDeclaredKeyOrder()
    {
        var file = new ConfigFile
        {
            Env = ".env",
            Model = new ModelConfig { Name = "copilot/test" },
            Markdown = "raw",
            Bash = true,
        };

        var yaml = ConfigFile.Serialize(file);
        var env = yaml.IndexOf("env: .env", StringComparison.Ordinal);
        var model = yaml.IndexOf("model:", StringComparison.Ordinal);
        var markdown = yaml.IndexOf("markdown: raw", StringComparison.Ordinal);
        var bash = yaml.IndexOf("bash: true", StringComparison.Ordinal);

        Assert.True(env >= 0 && model > env && markdown > model && bash > markdown, yaml);
    }

    [Fact]
    public void Deserialize_SystemWideRetentionKeys_AreAcceptedAndSpecified()
    {
        var file = ConfigFile.Deserialize(
            """
            session-retention-days: 30
            session-max-checkpoints: 7
            """)!;

        Assert.Equal(30, file.SessionRetentionDays);
        Assert.Equal(7, file.SessionMaxCheckpoints);
        Assert.Contains("session-retention-days", file.GetSpecifiedKeys(), StringComparer.Ordinal);
        Assert.Contains("session-max-checkpoints", file.GetSpecifiedKeys(), StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("session-retention-days: -1")]
    [InlineData("session-max-checkpoints: -1")]
    public void LoadFromCommandLine_NegativeRetentionValue_IsRejected(string yaml)
    {
        using var dir = new TempDir();
        var path = System.IO.Path.Combine(dir.Path, "config.yaml");
        File.WriteAllText(path, yaml + "\n");

        var ex = Assert.Throws<ArgumentException>(() =>
            ConfigFile.LoadFromCommandLine(["--config", path], _ => path));

        Assert.Contains("0 or greater", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Serialize_SystemWideRetentionKeys_RoundTrip()
    {
        var file = new ConfigFile
        {
            SessionRetentionDays = 14,
            SessionMaxCheckpoints = 3,
        };

        var yaml = ConfigFile.Serialize(file);
        var roundTripped = ConfigFile.Deserialize(yaml)!;

        Assert.Contains("session-retention-days: 14", yaml, StringComparison.Ordinal);
        Assert.Contains("session-max-checkpoints: 3", yaml, StringComparison.Ordinal);
        Assert.Equal(14, roundTripped.SessionRetentionDays);
        Assert.Equal(3, roundTripped.SessionMaxCheckpoints);
    }

    private static string UniqueKey() =>
        "SHARPCODER_CONFIG_FILE_" + Guid.NewGuid().ToString("N").ToUpperInvariant();

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "sharpcoder-config-file-" + Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
