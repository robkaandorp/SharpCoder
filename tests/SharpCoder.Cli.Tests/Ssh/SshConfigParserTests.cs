namespace SharpCoder.Cli.Tests.Ssh;

public sealed class SshConfigParserTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _sshDir;
    private readonly string _configPath;

    public SshConfigParserTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sc-sshcfg-{Guid.NewGuid():N}");
        _sshDir = Path.Combine(_tempDir, ".ssh");
        Directory.CreateDirectory(_sshDir);
        _configPath = Path.Combine(_sshDir, "config");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void Resolve_FirstMatchWinsAccumulatesIdentityFilesAndExpandsTokens()
    {
        File.WriteAllText(_configPath, """
            Host prod-* !prod-blocked
              HostName %h.internal.example
              User deploy
              Port 2222
              IdentityFile ~/.ssh/id_%r_%h
              IdentitiesOnly yes
              ServerAliveInterval 45
              ConnectTimeout 10

            Host *
              User fallback
              Port 2200
              IdentityFile .ssh/id_relative
              StrictHostKeyChecking accept-new
            """);

        var parser = new SshConfigParser(_configPath, _sshDir, _tempDir, defaultUserName: "localuser");
        var resolved = parser.Resolve(SshTargetParser.Parse("prod-app"));

        Assert.Equal("prod-app.internal.example", resolved.HostName);
        Assert.Equal("deploy", resolved.User);
        Assert.Equal(2222, resolved.Port);
        Assert.True(resolved.IdentitiesOnly);
        Assert.Equal(45, resolved.ServerAliveIntervalSeconds);
        Assert.Equal(10, resolved.ConnectTimeoutSeconds);
        Assert.Equal(SshStrictHostKeyChecking.ClampedFromPermissive, resolved.StrictHostKeyChecking);
        Assert.Single(resolved.Warnings);
        Assert.Equal(2, resolved.IdentityFiles.Count);
        Assert.Equal(Path.Combine(_sshDir, "id_deploy_prod-app.internal.example"), resolved.IdentityFiles[0]);
        // Relative IdentityFile resolves under userHome, NOT process CWD!
        Assert.Equal(Path.GetFullPath(Path.Combine(_tempDir, ".ssh", "id_relative")), resolved.IdentityFiles[1]);
    }

    [Fact]
    public void Resolve_ExplicitCliOverridesConfig()
    {
        File.WriteAllText(_configPath, """
            Host prod
              HostName 10.1.2.3
              User alice
              Port 2222
            """);

        var parser = new SshConfigParser(_configPath, _sshDir, _tempDir, defaultUserName: "bob");
        var target = SshTargetParser.Parse("charlie@prod", portOverride: 2202);
        var resolved = parser.Resolve(target, cliIdentityFiles: ["~/custom_key"]);

        Assert.Equal("10.1.2.3", resolved.HostName);
        Assert.Equal("charlie", resolved.User);
        Assert.Equal(2202, resolved.Port);
        Assert.Equal(Path.GetFullPath(Path.Combine(_tempDir, "custom_key")), resolved.IdentityFiles[0]);
    }

    [Fact]
    public void Resolve_UserKnownHostsFileNoneAndMultiPath()
    {
        File.WriteAllText(_configPath, """
            Host nokh
              HostName 10.0.0.1
              UserKnownHostsFile none

            Host multikh
              HostName 10.0.0.2
              UserKnownHostsFile "~/.ssh/kh one" .ssh/kh_two
            """);

        var parser = new SshConfigParser(_configPath, _sshDir, _tempDir);
        var r1 = parser.Resolve(SshTargetParser.Parse("nokh"));
        Assert.True(r1.KnownHostsDisabled);
        Assert.Empty(r1.KnownHostsPaths);

        var r2 = parser.Resolve(SshTargetParser.Parse("multikh"));
        Assert.False(r2.KnownHostsDisabled);
        Assert.Equal(
            [Path.Combine(_sshDir, "kh one"), Path.Combine(_sshDir, "kh_two")],
            r2.KnownHostsPaths);
    }

    [Fact]
    public void Resolve_InactiveIncludeDoesNotReactivateAndNestedIncludeRestoresParentScope()
    {
        var childA = Path.Combine(_sshDir, "inactive_child.conf");
        File.WriteAllText(childA, """
            Host *
              User hijacked
              Port 9999
            """);

        var childB = Path.Combine(_sshDir, "active_child.conf");
        File.WriteAllText(childB, """
            Host nonmatching
              User other
            """);

        File.WriteAllText(_configPath, """
            Host other-only
              Include inactive_child.conf

            Host app
              HostName 10.0.0.5
              Include active_child.conf
              User parent-user-after-include
            """);

        var parser = new SshConfigParser(_configPath, _sshDir, _tempDir, defaultUserName: "fallback");
        var resolved = parser.Resolve(SshTargetParser.Parse("app"));

        // Neither inactive_child's Host * nor active_child's Host nonmatching broke parent scope!
        Assert.Equal("parent-user-after-include", resolved.User);
        Assert.Equal(22, resolved.Port);
    }

    [Fact]
    public void Resolve_DuplicateGlobalKnownHostsFile_FirstMatchWins()
    {
        File.WriteAllText(_configPath, """
            Host prod
              HostName 10.0.0.8
              GlobalKnownHostsFile /etc/ssh/ssh_known_hosts

            Host *
              GlobalKnownHostsFile none
            """);

        var parser = new SshConfigParser(_configPath, _sshDir, _tempDir);
        var resolved = parser.Resolve(SshTargetParser.Parse("prod"));
        Assert.False(resolved.GlobalKnownHostsDisabled);
    }

    [Theory]
    [InlineData("ProxyJump bastion")]
    [InlineData("ProxyCommand ssh -W %h:%p bastion")]
    [InlineData("CertificateFile ~/.ssh/id-cert.pub")]
    [InlineData("RevokedHostKeys ~/.ssh/revoked")]
    [InlineData("HostKeyAlias canonical.example")]
    [InlineData("CanonicalizeHostname yes")]
    [InlineData("CheckHostIP yes")]
    [InlineData("CheckHostIP no")]
    [InlineData("VerifyHostKeyDNS yes")]
    [InlineData("ForwardAgent yes")]
    [InlineData("HostKeyAlgorithms ssh-ed25519")]
    [InlineData("PubkeyAcceptedAlgorithms ssh-ed25519")]
    [InlineData("PreferredAuthentications publickey")]
    [InlineData("BatchMode yes")]
    [InlineData("IdentityAgent none")]
    [InlineData("PasswordAuthentication no")]
    [InlineData("GlobalKnownHostsFile /tmp/custom_known_hosts")]
    [InlineData("GlobalKnownHostsFile none /etc/ssh/ssh_known_hosts")]
    [InlineData("PermitLocalCommand yes")]
    public void Resolve_UnsupportedSecurityDirectiveOnMatchedHost_FailsClosed(string directiveLine)
    {
        File.WriteAllText(_configPath, $"""
            Host target
              HostName 10.0.0.9
              {directiveLine}
            """);

        var parser = new SshConfigParser(_configPath, _sshDir, _tempDir);
        Assert.Throws<InvalidOperationException>(() => parser.Resolve(SshTargetParser.Parse("target")));
    }

    [Theory]
    [InlineData("Port 22 2222")]
    [InlineData("User \"unterminated")]
    [InlineData("HostName %z.example")]
    [InlineData("HostName trailing%")]
    [InlineData("IdentityFile ~//etc/passwd")]
    public void Resolve_MalformedArityQuotesTokensOrTildeRooted_FailsClosed(string directiveLine)
    {
        File.WriteAllText(_configPath, $"""
            Host target
              {directiveLine}
            """);

        var parser = new SshConfigParser(_configPath, _sshDir, _tempDir);
        Assert.Throws<InvalidOperationException>(() => parser.Resolve(SshTargetParser.Parse("target")));
    }

    [Fact]
    public void Resolve_IncludeEscapingSshDirectory_FailsClosed()
    {
        var outside = Path.Combine(_tempDir, "outside.conf");
        File.WriteAllText(outside, "User evil\n");
        File.WriteAllText(_configPath, "Include ../outside.conf\n");

        var parser = new SshConfigParser(_configPath, _sshDir, _tempDir);
        Assert.Throws<InvalidOperationException>(() => parser.Resolve(SshTargetParser.Parse("any")));
    }

    [Fact]
    public void Resolve_MatchBlockAnywhere_FailsClosed()
    {
        File.WriteAllText(_configPath, """
            Host target
              HostName 10.0.0.9

            Match exec "test -f /tmp/x"
              User root
            """);

        var parser = new SshConfigParser(_configPath, _sshDir, _tempDir);
        Assert.Throws<InvalidOperationException>(() => parser.Resolve(SshTargetParser.Parse("target")));
    }

    [Fact]
    public void Resolve_IncludeCycle_FailsClosed()
    {
        var inc = Path.Combine(_sshDir, "a.conf");
        File.WriteAllText(_configPath, "Include a.conf\n");
        File.WriteAllText(inc, "Include config\n");

        var parser = new SshConfigParser(_configPath, _sshDir, _tempDir);
        Assert.Throws<InvalidOperationException>(() => parser.Resolve(SshTargetParser.Parse("any")));
    }

    [Fact]
    public void ListAliases_ExcludesWildcardsAndSanitizesUnsupportedDirectives()
    {
        File.WriteAllText(_configPath, """
            Host *
              ServerAliveInterval 30

            Host good-vm
              HostName 10.0.0.10
              User ops

            Host jump-vm
              HostName 10.0.0.11
              ProxyJump bastion
            """);

        var parser = new SshConfigParser(_configPath, _sshDir, _tempDir);
        var aliases = parser.ListAliases();
        Assert.Equal(2, aliases.Count);
        Assert.Null(aliases[0].UnsupportedDirective);
        Assert.Equal("ProxyJump", aliases[1].UnsupportedDirective);
    }
}
