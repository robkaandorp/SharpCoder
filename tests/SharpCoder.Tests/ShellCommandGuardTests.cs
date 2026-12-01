using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder;
using SharpCoder.Tools;
using Xunit;

namespace SharpCoder.Tests;

public class ShellCommandGuardTests
{
    // ========================================================================
    // Rule 1: never assign / redeclare / remove a home-directory variable
    // ========================================================================

    [Theory]
    // The exact shape of the accident: a failed $HOME assignment followed by a recursive delete.
    [InlineData(@"$HOME = 'C:\Temp\scratch'")]
    [InlineData(@"$home = 'C:\Temp\scratch'; Remove-Item -Recurse -Force $home")]
    [InlineData(@"$HOME += '\tmp'")]
    [InlineData(@"$env:USERPROFILE = 'C:\Temp'")]
    [InlineData(@"$env:HOMEPATH = '\Temp'")]
    [InlineData(@"${env:HOME} = '/tmp/scratch'")]
    [InlineData(@"$HOMEDRIVE = 'Z:'")]
    [InlineData(@"Set-Variable -Name HOME -Value 'C:\Temp'")]
    [InlineData(@"Set-Variable -Name 'USERPROFILE' -Value C:\Temp")]
    [InlineData(@"sv home C:\Temp")]
    [InlineData(@"Remove-Variable -Name 'HOME'")]
    [InlineData(@"Clear-Variable HOME")]
    [InlineData(@"Set-Item -Path Variable:HOME -Value 'C:\Temp'")]
    [InlineData(@"New-Item -Path Env:HOME -Value x")]
    [InlineData(@"Remove-Item Env:USERPROFILE")]
    [InlineData(@"[Environment]::SetEnvironmentVariable('USERPROFILE', 'C:\Temp')")]
    [InlineData(@"[System.Environment]::SetEnvironmentVariable(""HOME"", '/tmp/x')")]
    [InlineData(@"(Get-Variable HOME).Value = 'C:\Temp'")]
    [InlineData(@"export HOME=/tmp/scratch")]
    [InlineData(@"declare -x HOME=/tmp/scratch")]
    [InlineData(@"HOME=/tmp/scratch rm -rf ""$HOME""")]
    [InlineData(@"unset HOME")]
    [InlineData(@"set HOME=C:\Temp")]
    [InlineData(@"set ""USERPROFILE=C:\Temp""")]
    [InlineData(@"setx HOME C:\Temp")]
    public void Inspect_HomeVariableAssignment_IsRefused(string command)
    {
        var violation = ShellCommandGuard.Inspect(command);

        Assert.NotNull(violation);
        Assert.Equal(ShellGuardRule.HomeVariableAssignment, violation!.Value.Rule);
        Assert.Contains("$HOME", violation.Value.Reason, StringComparison.Ordinal);
    }

    // ========================================================================
    // Rule 2: never combine a destructive verb with a home-directory path
    // ========================================================================

    [Theory]
    [InlineData(@"Remove-Item -Recurse -Force $HOME")]
    [InlineData(@"Remove-Item -Recurse ""$env:USERPROFILE\Documents""")]
    [InlineData(@"Get-ChildItem $HOME | Remove-Item -Recurse -Force")]
    [InlineData(@"rm -rf ""$HOME/temp""")]
    [InlineData(@"rm -rf ~/.cache")]
    [InlineData(@"del /s /q %USERPROFILE%")]
    [InlineData(@"rd /s /q ~")]
    [InlineData(@"Remove-Item -Recurse ~/Downloads")]
    [InlineData(@"find $HOME -name '*.tmp' -delete")]
    [InlineData(@"git clean -fdx $HOME")]
    [InlineData(@"Remove-Item -Recurse -Force $PSHOME")]
    public void Inspect_DestructiveHomePath_IsRefused(string command)
    {
        var violation = ShellCommandGuard.Inspect(command);

        Assert.NotNull(violation);
        Assert.Equal(ShellGuardRule.DestructiveHomePath, violation!.Value.Rule);
        Assert.Contains("work directory", violation.Value.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Inspect_LiteralHomePath_AndItsParent_AreRefusedForDestructiveCommands()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(home);
        Assert.False(string.IsNullOrWhiteSpace(home));

        var own = ShellCommandGuard.Inspect($"Remove-Item -Recurse -Force '{home}'");
        Assert.Equal(ShellGuardRule.DestructiveHomePath, own?.Rule);

        // Forward slashes are another spelling of the same path.
        var slashed = ShellCommandGuard.Inspect($"rm -rf {home.Replace('\\', '/')}/scratch");
        Assert.Equal(ShellGuardRule.DestructiveHomePath, slashed?.Rule);

        if (!string.IsNullOrWhiteSpace(parent) && parent.Length >= 4)
        {
            var parentViolation = ShellCommandGuard.Inspect($"rd /s /q {parent}");
            Assert.Equal(ShellGuardRule.DestructiveHomePath, parentViolation?.Rule);
        }
    }

    // ========================================================================
    // Ordinary commands, quoted literals and comments stay allowed
    // ========================================================================

    [Theory]
    [InlineData(@"Write-Output $HOME")]
    [InlineData(@"echo ""$HOME""")]
    [InlineData(@"Set-Location $HOME")]
    [InlineData(@"Get-Content ""$HOME/.gitconfig""")]
    [InlineData(@"$x = $HOME; Write-Output $x")]
    [InlineData(@"if ($HOME -eq 'C:\Users') { Write-Output 'ok' }")]
    [InlineData(@"[[ $HOME =~ ^/home/ ]] && echo ok")]
    [InlineData(@"grep -rn '$HOME =' .")]
    [InlineData(@"echo 'export HOME=/tmp'")]
    [InlineData(@"# $HOME = 'C:\Temp\scratch'")]
    [InlineData(@"# Remove-Item -Recurse -Force $HOME")]
    [InlineData(@"<# Remove-Item -Recurse -Force $HOME #>")]
    [InlineData(@"Write-Output 'C:\Temp\'")]
    [InlineData(@"Set-Variable -Name scratch -Value (Join-Path $env:TEMP 'work')")]
    [InlineData(@"$scratch = Join-Path $env:TEMP 'sharpcoder'; Remove-Item -Recurse -Force $scratch")]
    [InlineData(@"Remove-Item -Recurse -Force ./build")]
    [InlineData(@"dotnet build SharpCoder.slnx --nologo")]
    [InlineData(@"git status --short")]
    public void Inspect_OrdinaryCommands_AreAllowed(string command)
    {
        Assert.Null(ShellCommandGuard.Inspect(command));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Inspect_BlankCommand_IsIgnored(string? command)
    {
        Assert.Null(ShellCommandGuard.Inspect(command));
    }

    [Fact]
    public void Inspect_QuotedLiteralWithDestructiveText_IsConservativelyRefused()
    {
        // Quoted paths are real paths, so quoted text is kept for the destructive rule. This is a
        // deliberate false positive: refusing one harmless command is better than missing a delete.
        Assert.Equal(ShellGuardRule.DestructiveHomePath,
            ShellCommandGuard.Inspect(@"echo 'Remove-Item $HOME'")?.Rule);
    }

    // ========================================================================
    // BashTools integration: refuse BEFORE a process exists
    // ========================================================================

    [Fact]
    public async Task BashTools_RefusesHomeAssignment_BeforeStartingAProcess()
    {
        var started = 0;
        var tools = new BashTools(Environment.CurrentDirectory)
        {
            ProcessStarted = _ => started++
        };

        var result = await tools.execute_bash_command(
            @"$home = 'C:\Temp\scratch'; Remove-Item -Recurse -Force $home",
            TestContext.Current.CancellationToken);

        Assert.Contains("COMMAND REFUSED BEFORE EXECUTION", result, StringComparison.Ordinal);
        Assert.Contains("no shell process was started", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--- EXIT CODE: not observed ---", result, StringComparison.Ordinal);
        Assert.Equal(0, started);
        Assert.True(tools.ProtectHomeDirectory);
    }

    [Fact]
    public async Task BashTools_Refusal_PublishesStructuredRefusedFact()
    {
        var tools = new BashTools(Environment.CurrentDirectory);

        ToolCallFacts? facts = await ToolCallMetrics.CaptureAsync(async () =>
        {
            var result = await tools.execute_bash_command(
                "$HOME = 'C:\\Temp\\scratch'", TestContext.Current.CancellationToken);
            Assert.Contains("COMMAND REFUSED BEFORE EXECUTION", result, StringComparison.Ordinal);
        });

        Assert.NotNull(facts);
        Assert.True(facts!.Refused);
        Assert.Null(facts.ExitCode);
        Assert.False(facts.TimedOut);
    }

    [Fact]
    public async Task BashTools_RefusesDestructiveHomePath_BeforeStartingAProcess()
    {
        var started = 0;
        var tools = new BashTools(Environment.CurrentDirectory)
        {
            ProcessStarted = _ => started++
        };

        var result = await tools.execute_bash_command(
            "Remove-Item -Recurse -Force $HOME", TestContext.Current.CancellationToken);

        Assert.Contains("COMMAND REFUSED BEFORE EXECUTION", result, StringComparison.Ordinal);
        Assert.Equal(0, started);
    }

    [Fact]
    public async Task BashTools_OptOut_RunsTheCommand()
    {
        // A harmless command that the guard refuses conservatively (both tokens are quoted text).
        const string command = "echo 'Remove-Item $HOME'";
        var ct = TestContext.Current.CancellationToken;

        var guarded = new BashTools(Environment.CurrentDirectory);
        var refusal = await guarded.execute_bash_command(command, ct);
        Assert.Contains("COMMAND REFUSED BEFORE EXECUTION", refusal, StringComparison.Ordinal);

        var started = 0;
        var unguarded = new BashTools(Environment.CurrentDirectory, protectHomeDirectory: false)
        {
            ProcessStarted = _ => started++
        };
        var result = await unguarded.execute_bash_command(command, ct);

        Assert.False(unguarded.ProtectHomeDirectory);
        Assert.Equal(1, started);
        Assert.Contains("Remove-Item $HOME", result, StringComparison.Ordinal);
        Assert.DoesNotContain("COMMAND REFUSED", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BashTools_OrdinaryCommand_StillRunsWithTheGuardOn()
    {
        var tools = new BashTools(Environment.CurrentDirectory);

        var result = await tools.execute_bash_command("echo home-guard-ok", TestContext.Current.CancellationToken);

        Assert.Contains("home-guard-ok", result, StringComparison.Ordinal);
        Assert.Contains("--- EXIT CODE: 0 ---", result, StringComparison.Ordinal);
    }

    // ========================================================================
    // CodingAgent wiring: options, system prompt, tool description, diagnostics
    // ========================================================================

    private sealed class CapturingClient : IChatClient
    {
        public IList<ChatMessage>? ReceivedMessages { get; private set; }
        public ChatOptions? LastOptions { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ReceivedMessages = messages.ToList();
            LastOptions = options;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))
            {
                FinishReason = ChatFinishReason.Stop
            });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static AgentOptions BashAgentOptions(bool guard = true) => new()
    {
        WorkDirectory = Environment.CurrentDirectory,
        EnableBash = true,
        EnableFileOps = false,
        EnableSkills = false,
        AutoLoadWorkspaceInstructions = false,
        SystemPrompt = "You are a test agent.",
        BashHomeGuard = guard,
    };

    [Fact]
    public void AgentOptions_BashHomeGuard_DefaultsToTrue()
    {
        Assert.True(new AgentOptions().BashHomeGuard);
    }

    [Fact]
    public async Task CodingAgent_SystemPrompt_ContainsShellSafetyRulesWhenBashIsEnabled()
    {
        var client = new CapturingClient();
        var agent = new CodingAgent(client, BashAgentOptions());

        var result = await agent.ExecuteAsync("hi", TestContext.Current.CancellationToken);
        var prompt = client.ReceivedMessages![0].Text!;

        Assert.Contains("# Shell safety", prompt, StringComparison.Ordinal);
        Assert.Contains("NEVER assign to $HOME", prompt, StringComparison.Ordinal);
        Assert.Contains("non-terminating error", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ShellCommandGuard.EnforcementNote, prompt, StringComparison.Ordinal);
        Assert.True(result.Diagnostics!.BashHomeGuard);
    }

    [Fact]
    public async Task CodingAgent_SystemPrompt_OmitsShellSafetyRulesWhenBashIsDisabled()
    {
        var client = new CapturingClient();
        var options = BashAgentOptions();
        options.EnableBash = false;
        var agent = new CodingAgent(client, options);

        var result = await agent.ExecuteAsync("hi", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("# Shell safety", client.ReceivedMessages![0].Text!, StringComparison.Ordinal);
        Assert.False(result.Diagnostics!.EnableBash);
    }

    [Fact]
    public async Task CodingAgent_SystemPrompt_KeepsRulesButDropsEnforcementClaimWhenGuardIsOff()
    {
        var client = new CapturingClient();
        var agent = new CodingAgent(client, BashAgentOptions(guard: false));

        var result = await agent.ExecuteAsync("hi", TestContext.Current.CancellationToken);
        var prompt = client.ReceivedMessages![0].Text!;

        Assert.Contains("NEVER assign to $HOME", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(ShellCommandGuard.EnforcementNote, prompt, StringComparison.Ordinal);
        Assert.False(result.Diagnostics!.BashHomeGuard);
    }

    private static async Task<AIFunction> RegisteredBashToolAsync(bool guard)
    {
        var client = new CapturingClient();
        var agent = new CodingAgent(client, BashAgentOptions(guard));
        await agent.ExecuteAsync("hi", TestContext.Current.CancellationToken);
        return client.LastOptions!.Tools!.OfType<AIFunction>().Single(f => f.Name == "execute_bash_command");
    }

    private static async Task<string> InvokeAsync(AIFunction tool, string command)
    {
        var result = await tool.InvokeAsync(
            new AIFunctionArguments(new Dictionary<string, object?> { ["command"] = command }),
            TestContext.Current.CancellationToken);
        return result?.ToString() ?? string.Empty;
    }

    [Fact]
    public async Task CodingAgent_RegisteredBashTool_RefusesHomeAssignmentByDefault()
    {
        var tool = await RegisteredBashToolAsync(guard: true);

        var result = await InvokeAsync(tool, @"$HOME = 'C:\Temp\scratch'");

        Assert.Contains("COMMAND REFUSED BEFORE EXECUTION", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CodingAgent_RegisteredBashTool_HonoursHostOptOut()
    {
        var tool = await RegisteredBashToolAsync(guard: false);

        var result = await InvokeAsync(tool, "echo 'Remove-Item $HOME'");

        Assert.Contains("Remove-Item $HOME", result, StringComparison.Ordinal);
        Assert.DoesNotContain("COMMAND REFUSED", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CodingAgent_RegisteredBashTool_DescriptionWarnsAboutHome()
    {
        var tool = await RegisteredBashToolAsync(guard: true);

        Assert.Contains("$HOME", tool.Description, StringComparison.Ordinal);
        Assert.Contains("refused before the shell starts", tool.Description, StringComparison.OrdinalIgnoreCase);
    }
}
