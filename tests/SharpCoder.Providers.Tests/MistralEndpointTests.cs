using SharpCoder.Providers;

namespace SharpCoder.Providers.Tests;

[Collection("EnvVarMutation")]
public sealed class MistralEndpointTests : IDisposable
{
    private readonly string? _savedUrl = Environment.GetEnvironmentVariable(MistralEndpoint.EnvironmentVariable);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(MistralEndpoint.EnvironmentVariable, _savedUrl);
    }

    [Theory]
    [InlineData(null, "https://api.mistral.ai")]
    [InlineData("", "https://api.mistral.ai")]
    [InlineData("   \t  ", "https://api.mistral.ai")]
    [InlineData("https://api.mistral.ai", "https://api.mistral.ai")]
    [InlineData("https://api.mistral.ai/", "https://api.mistral.ai")]
    [InlineData("https://api.mistral.ai/v1", "https://api.mistral.ai")]
    [InlineData("https://api.mistral.ai/v1/", "https://api.mistral.ai")]
    [InlineData("https://api.eu.mistral.ai", "https://api.eu.mistral.ai")]
    [InlineData("https://api.eu.mistral.ai/v1/", "https://api.eu.mistral.ai")]
    [InlineData("https://api.us.mistral.ai", "https://api.us.mistral.ai")]
    [InlineData("https://api.us.mistral.ai/v1", "https://api.us.mistral.ai")]
    [InlineData("HTTPS://API.EU.MISTRAL.AI/v1", "https://api.eu.mistral.ai")]
    [InlineData("https://api.mistral.ai:443/v1", "https://api.mistral.ai")]
    public void ResolveValue_ValidEndpoints_NormalizeOriginAndPaths(string? raw, string expectedOrigin)
    {
        var resolved = MistralEndpoint.ResolveValue(raw);

        Assert.Equal(expectedOrigin, resolved.NormalizedOrigin);
        Assert.Equal(new Uri($"{expectedOrigin}/v1"), resolved.ResponsesApiBaseUri);
        Assert.Equal(new Uri($"{expectedOrigin}/v1/models"), resolved.ModelsListUri);
        Assert.Equal(expectedOrigin, MistralEndpoint.TryDescribeValue(raw));
    }

    [Theory]
    [InlineData("http://api.mistral.ai")]
    [InlineData("http://api.mistral.ai/v1")]
    [InlineData("api.mistral.ai")]
    [InlineData("https://evil.example")]
    [InlineData("https://api.mistral.ai.evil.com")]
    [InlineData("https://notapi.mistral.ai")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://[::1]")]
    [InlineData("https://api.mistral.ai:8443")]
    [InlineData("https://api.mistral.ai:8443/v1")]
    [InlineData("https://user:pass@api.mistral.ai")]
    [InlineData("https://@api.mistral.ai")]
    [InlineData("https://api.mistral.ai?foo=bar")]
    [InlineData("https://api.mistral.ai?")]
    [InlineData("https://api.mistral.ai#frag")]
    [InlineData("https://api.mistral.ai#")]
    [InlineData("https://api.mistral.ai/v2")]
    [InlineData("https://api.mistral.ai/v1/responses")]
    [InlineData("https://api.mistral.ai//v1")]
    [InlineData("https://api.mistral.ai/v1/%2e%2e")]
    [InlineData("https:\\\\api.mistral.ai")]
    [InlineData("https://api.mistral.ai\\v1")]
    [InlineData("https://api.mistral.ai\n")]
    [InlineData("https://api.mistral.ai/v1\u001b[31m")]
    [InlineData("https://api\u200d.mistral.ai")]
    [InlineData("https://api.\u200bmistral.ai")]
    [InlineData("https://ap\u00ed.mistral.ai")]
    public void ResolveValue_InvalidEndpoints_FailClosed(string raw)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => MistralEndpoint.ResolveValue(raw));
        Assert.Contains("MISTRAL_API_URL", ex.Message, StringComparison.Ordinal);
        Assert.Contains("api.mistral.ai", ex.Message, StringComparison.Ordinal);
        Assert.Contains("api.eu.mistral.ai", ex.Message, StringComparison.Ordinal);
        Assert.Contains("api.us.mistral.ai", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("user:pass", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b", ex.Message, StringComparison.Ordinal);
        Assert.Null(MistralEndpoint.TryDescribeValue(raw));
    }

    [Fact]
    public void TryDescribeBase_InvalidEnvVar_DoesNotThrowAndReturnsNull()
    {
        Environment.SetEnvironmentVariable(MistralEndpoint.EnvironmentVariable, "http://evil.example");

        Assert.Null(MistralEndpoint.TryDescribeBase());
        Assert.Throws<InvalidOperationException>(() => MistralEndpoint.Resolve());
    }

    [Fact]
    public void TryDescribeBase_RegionalEnvVar_ReturnsNormalizedOrigin()
    {
        Environment.SetEnvironmentVariable(MistralEndpoint.EnvironmentVariable, "https://api.eu.mistral.ai/v1/");

        Assert.Equal("https://api.eu.mistral.ai", MistralEndpoint.TryDescribeBase());
        var resolved = MistralEndpoint.Resolve();
        Assert.Equal("https://api.eu.mistral.ai", resolved.NormalizedOrigin);
    }
}
