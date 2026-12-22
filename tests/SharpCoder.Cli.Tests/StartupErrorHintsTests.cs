namespace SharpCoder.Cli.Tests;

public class StartupErrorHintsTests
{
    [Theory]
    [InlineData("OLLAMA_API_KEY is required for ollama-cloud provider", "OLLAMA_API_KEY")]
    [InlineData("GH_TOKEN or GITHUB_TOKEN is required for copilot provider", "GH_TOKEN")]
    [InlineData("MISTRAL_API_KEY is required for mistral provider", "MISTRAL_API_KEY")]
    [InlineData("MISTRAL_API_URL is invalid (host is not an allowed official Mistral API endpoint).", "https://api.eu.mistral.ai")]
    [InlineData("PowerShell 7+ (pwsh) was requested but was not found on PATH.", "--shell auto")]
    [InlineData("ShellPreference.Bash was requested but no bash was found on PATH.", "--shell auto")]
    [InlineData("ShellPreference.Auto could not find a usable shell: no 'bash' on PATH", "--shell auto")]
    [InlineData("Unknown LLM provider: 'nope'", "LLM_PROVIDER")]
    [InlineData("WorkDirectory does not exist: /no/such/dir", "--workdir")]
    [InlineData("Invalid --config file '/x/config.yaml': Unknown --markdown mode", "--config")]
    public void For_KnownFailure_ReturnsActionableHint(string message, string expectedFragment)
    {
        var hint = StartupErrorHints.For(message);

        Assert.NotNull(hint);
        Assert.Contains(expectedFragment, hint, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("connection reset by peer")]
    [InlineData("HTTP 500 from provider")]
    [InlineData("bash: line 1: dotnet: command not found")]
    [InlineData("The path /tmp/foo does not exist")]
    public void For_UnknownOrEmptyMessage_ReturnsNull(string message)
    {
        Assert.Null(StartupErrorHints.For(message));
    }

    [Fact]
    public void For_IsCaseInsensitive()
    {
        Assert.Contains("--shell auto", StartupErrorHints.For("PWSh was not found")!);
        Assert.Contains("OLLAMA_API_KEY", StartupErrorHints.For("ollama_api_key is missing")!);
    }

    [Theory]
    [InlineData("OLLAMA_API_KEY is required for ollama-cloud provider")]
    [InlineData("GH_TOKEN or GITHUB_TOKEN is required for copilot provider")]
    [InlineData("MISTRAL_API_KEY is required for mistral provider")]
    [InlineData("Unknown LLM provider: 'nope'")]
    public void For_MissingConfiguration_MentionsEnvFile(string message)
    {
        Assert.Contains("--env", StartupErrorHints.For(message)!, StringComparison.Ordinal);
    }

    [Fact]
    public void For_ConfigFailure_MentionsYamlHelpAndSaveCommand()
    {
        var hint = StartupErrorHints.For("Could not read --config file '/x/config.yaml': duplicate key")!;

        Assert.Contains("--config", hint, StringComparison.Ordinal);
        Assert.Contains("YAML", hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--help", hint, StringComparison.Ordinal);
        Assert.Contains("/config save", hint, StringComparison.Ordinal);
    }

    [Fact]
    public void For_SshHints_RespectPrecedenceDistinguishHostKeyFailuresAndAvoidFalsePositives()
    {
        // --ssh-sandbox + container conflict does NOT fall into generic docker runtime hint
        var sandboxConflict = StartupErrorHints.For("Cannot combine container --sandbox with --ssh-sandbox.")!;
        Assert.Contains("--ssh-sandbox", sandboxConflict, StringComparison.Ordinal);
        Assert.DoesNotContain("Ensure Docker", sandboxConflict, StringComparison.Ordinal);

        // SSH host key error on host named 'pwsh.example' does NOT match generic shell hint
        var pwshHost = StartupErrorHints.For("SSH host key mismatch for pwsh.example")!;
        Assert.Contains("out of band", pwshHost, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--shell auto", pwshHost, StringComparison.Ordinal);

        // StrictHostKeyChecking=yes does NOT recommend interactive TOFU
        var strict = StartupErrorHints.For("StrictHostKeyChecking=yes rejected unknown key")!;
        Assert.Contains("StrictHostKeyChecking=yes", strict, StringComparison.Ordinal);
        Assert.DoesNotContain("TOFU", strict, StringComparison.OrdinalIgnoreCase);

        // No usable SSH tools covers read-only, confirm, and explicit CLI -y for full
        var noTools = StartupErrorHints.For("SSH connection succeeded, but no usable SSH tools can run")!;
        Assert.Contains("--ssh-mode read-only", noTools, StringComparison.Ordinal);
        Assert.Contains("--ssh-mode confirm", noTools, StringComparison.Ordinal);
        Assert.Contains("-y", noTools, StringComparison.Ordinal);

        // Startup SSH hint names --ssh-key (not REPL-only -i)
        var sshConn = StartupErrorHints.For("SSH connection failed: connection refused")!;
        Assert.Contains("--ssh-key", sshConn, StringComparison.Ordinal);
        Assert.DoesNotContain("-i /", sshConn, StringComparison.Ordinal);

        // Unrelated file path mentioning 'ssh' or 'host key' does NOT falsely trigger SSH hints
        Assert.Null(StartupErrorHints.For("Could not open /tmp/my-ssh-notes.txt"));
        Assert.Null(StartupErrorHints.For("Invalid host key column in CSV"));
    }
}
