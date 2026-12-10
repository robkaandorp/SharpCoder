namespace SharpCoder.Cli.Tests.Ssh;

public sealed class SshTargetParserTests
{
    [Theory]
    [InlineData("prod", "prod", null, null, true, "prod")]
    [InlineData("rob@prod.example.com", "prod.example.com", "rob", null, false, "rob@prod.example.com")]
    [InlineData("prod:2222", "prod", null, 2222, false, "prod:2222")]
    [InlineData("rob@10.0.0.5:2200", "10.0.0.5", "rob", 2200, false, "rob@10.0.0.5:2200")]
    [InlineData("[::1]:2222", "::1", null, 2222, false, "[::1]:2222")]
    [InlineData("rob@[2001:db8::1]:2222", "2001:db8::1", "rob", 2222, false, "rob@[2001:db8::1]:2222")]
    [InlineData("ssh://rob@my-host:2222", "my-host", "rob", 2222, false, "rob@my-host:2222")]
    [InlineData("ssh://my-host/", "my-host", null, null, false, "my-host")]
    public void Parse_ValidTargets_ExtractsComponents(
        string raw, string expectedHost, string? expectedUser, int? expectedPort, bool expectedAlias, string expectedDisplay)
    {
        var parsed = SshTargetParser.Parse(raw);
        Assert.Equal(expectedHost, parsed.Host);
        Assert.Equal(expectedUser, parsed.User);
        Assert.Equal(expectedPort, parsed.Port);
        Assert.Equal(expectedAlias, parsed.IsAliasCandidate);
        Assert.Equal(expectedDisplay, parsed.DisplayTarget);
    }

    [Fact]
    public void Parse_InlinePasswordInUri_RejectsWithoutEchoingUserInfo()
    {
        var ex = Assert.Throws<ArgumentException>(() => SshTargetParser.Parse("ssh://rob:super-secret-pw@prod.internal:22"));
        Assert.Equal(SshTargetParser.InlinePasswordError, ex.Message);
        Assert.DoesNotContain("super-secret-pw", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("rob", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\tprod")]
    [InlineData("prod\n")]
    [InlineData("prod\r")]
    [InlineData("\u202Eprod")]
    [InlineData("-oProxyCommand=evil")]
    [InlineData("-rob@host")]
    [InlineData("host\x1b[31m")]
    [InlineData("host\u202E")]
    [InlineData("host*wild")]
    [InlineData("host?wild")]
    [InlineData("!negated")]
    [InlineData("host,other")]
    [InlineData("host#comment")]
    [InlineData("|1|hashed")]
    [InlineData("host:0")]
    [InlineData("host:65536")]
    [InlineData("host:abc")]
    [InlineData("ssh://host/path")]
    [InlineData("ssh://host?q=1")]
    [InlineData("ssh://host#frag")]
    [InlineData("ssh://rob%40evil@host")]
    [InlineData("http://host")]
    [InlineData("rob@bob@host")]
    [InlineData("host with space")]
    public void Parse_InvalidTargets_ThrowsArgumentException(string raw)
    {
        Assert.Throws<ArgumentException>(() => SshTargetParser.Parse(raw));
    }

    [Fact]
    public void Parse_InlinePortAndPortOverride_ThrowsConflict()
    {
        Assert.Throws<ArgumentException>(() => SshTargetParser.Parse("rob@prod:2222", portOverride: 22));
    }
}
