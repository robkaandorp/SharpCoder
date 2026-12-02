using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

public sealed class SandboxNuGetProxyTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _workDir;

    public SandboxNuGetProxyTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), $"sharpcoder-nuget-tests-{Guid.NewGuid():N}");
        _workDir = Path.Combine(_rootDir, "repo");
        Directory.CreateDirectory(_workDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir))
                Directory.Delete(_rootDir, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    // ------------------------------------------------------------------
    // CliOptions & ConfigFile & ConfigManager
    // ------------------------------------------------------------------

    [Fact]
    public void CliOptions_ParsesSandboxNuGetFlagsAndNegations()
    {
        var on = CliOptions.Parse(["--sandbox-nuget-auth", "--sandbox-nuget-cache", "chat"], ollamaApiKey: null)!;
        Assert.True(on.SandboxNuGetAuth);
        Assert.True(on.SandboxNuGetCache);

        var off = CliOptions.Parse([
            "--sandbox-nuget-auth", "--no-sandbox-nuget-auth",
            "--sandbox-nuget-cache", "--no-sandbox-nuget-cache",
            "chat",
        ], ollamaApiKey: null)!;
        Assert.False(off.SandboxNuGetAuth);
        Assert.False(off.SandboxNuGetCache);
    }

    [Fact]
    public void ConfigFile_RoundTripsSandboxNuGetSettings()
    {
        var yaml = """
            bash: true
            sandbox: container
            sandbox-nuget-auth: true
            sandbox-nuget-cache: true
            """;

        var parsed = ConfigFile.Deserialize(yaml);
        Assert.NotNull(parsed);
        var keys = parsed!.GetSpecifiedKeys();
        Assert.Contains("sandbox-nuget-auth", keys);
        Assert.Contains("sandbox-nuget-cache", keys);

        var configResult = new ConfigLoadResult(Path.Combine(_rootDir, "config.yaml"), _rootDir, parsed);
        var combinedArgs = parsed.ToCliArgs().Concat(["chat"]).ToArray();
        var options = CliOptions.Parse(combinedArgs, ollamaApiKey: null, envFile: null, config: configResult)!;

        Assert.True(options.SandboxNuGetAuth);
        Assert.True(options.SandboxNuGetCache);
    }

    // ------------------------------------------------------------------
    // NuGetConfigMerger
    // ------------------------------------------------------------------

    [Fact]
    public void NuGetConfigMerger_MergesHierarchy_ClassifiesFeeds_FiltersHostPaths_AndPreservesMappings()
    {
        var hostConfig = Path.Combine(_rootDir, "HostUserNuGet.Config");
        File.WriteAllText(hostConfig, """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
                <add key="Microsoft Visual Studio Offline Packages" value="C:\Program Files (x86)\Microsoft SDKs\NuGetPackages\" />
                <add key="CompanyFeed" value="https://pkgs.dev.azure.com/contoso/proj/_packaging/internal/nuget/v3/index.json" />
                <add key="DisabledFeed" value="https://pkgs.dev.azure.com/contoso/proj/_packaging/old/nuget/v3/index.json" />
              </packageSources>
              <disabledPackageSources>
                <add key="DisabledFeed" value="true" />
              </disabledPackageSources>
            </configuration>
            """);

        var localDir = Path.Combine(_workDir, "local-pkgs");
        Directory.CreateDirectory(localDir);

        File.WriteAllText(Path.Combine(_workDir, "nuget.config"), """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <add key="GitHubContoso" value="https://nuget.pkg.github.com/contoso/index.json" />
                <add key="LocalRepoPkgs" value="./local-pkgs" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="nuget.org">
                  <package pattern="*" />
                </packageSource>
                <packageSource key="CompanyFeed">
                  <package pattern="Contoso.*" />
                </packageSource>
                <packageSource key="GitHubContoso">
                  <package pattern="Contoso.GitHub.*" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """);

        var merged = NuGetConfigMerger.LoadAndMerge(_workDir, "/workspace", hostConfig);

        Assert.Equal(4, merged.Sources.Count);
        Assert.Contains(merged.Sources, s => s.Key == "nuget.org" && s.Kind == NuGetFeedKind.Public);
        Assert.Contains(merged.Sources, s => s.Key == "CompanyFeed" && s.Kind == NuGetFeedKind.AzureDevOps);
        Assert.Contains(merged.Sources, s => s.Key == "GitHubContoso" && s.Kind == NuGetFeedKind.GitHubPackages);
        Assert.Contains(merged.Sources, s => s.Key == "LocalRepoPkgs" && s.Kind == NuGetFeedKind.LocalWorkspace && s.Value == "/workspace/local-pkgs");
        Assert.DoesNotContain(merged.Sources, s => s.Key == "DisabledFeed");
        Assert.DoesNotContain(merged.Sources, s => s.Key == "Microsoft Visual Studio Offline Packages");
        Assert.Equal(3, merged.PackageSourceMappings.Count);

        var xml = NuGetConfigMerger.GenerateContainerNuGetConfig(
            merged,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["CompanyFeed"] = "http://host.docker.internal:55555/feed/0/u/contoso/proj/_packaging/internal/nuget/v3/index.json",
                ["GitHubContoso"] = "http://host.docker.internal:55555/feed/1/u/contoso/index.json",
            },
            NuGetAuthProxy.ProxyUsername,
            "ephemeral-secret",
            "/tmp/sharpcoder-nuget-cache");

        Assert.Contains("allowInsecureConnections=\"true\"", xml);
        Assert.Contains("ephemeral-secret", xml);
        Assert.Contains("packageSourceMapping", xml);
        Assert.Contains("Contoso.*", xml);
        Assert.Contains("/tmp/sharpcoder-nuget-cache", xml);
        Assert.Contains("https://api.nuget.org/v3/index.json", xml);
    }

    [Fact]
    public void NuGetConfigMerger_IgnoresRepoPackageSourceCredentials_AndReadsHostCredentialsOnly()
    {
        var hostConfig = Path.Combine(_rootDir, "HostUserNuGet.Config");
        File.WriteAllText(hostConfig, """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <add key="Private Artifactory" value="https://packages.example.com/nuget/v3/index.json" />
              </packageSources>
              <packageSourceCredentials>
                <Private_x0020_Artifactory>
                  <add key="Username" value="host-user" />
                  <add key="ClearTextPassword" value="host-secret-token" />
                </Private_x0020_Artifactory>
              </packageSourceCredentials>
            </configuration>
            """);

        var merged = NuGetConfigMerger.LoadAndMerge(_workDir, "/workspace", hostConfig);

        var src = Assert.Single(merged.Sources);
        Assert.Equal("Private Artifactory", src.Key);
        Assert.Equal(NuGetFeedKind.HostCredential, src.Kind);
        Assert.Equal("host-user", src.HostUsername);
        Assert.Equal("host-secret-token", src.HostClearTextPassword);

        // Ensure real host password is NEVER written into the generated container NuGet.Config.
        var xml = NuGetConfigMerger.GenerateContainerNuGetConfig(
            merged,
            new Dictionary<string, string> { ["Private Artifactory"] = "http://host.docker.internal:12345/feed/0/u/nuget/v3/index.json" },
            NuGetAuthProxy.ProxyUsername,
            "proxy-only-secret");
        Assert.DoesNotContain("host-secret-token", xml);
        Assert.Contains("proxy-only-secret", xml);
    }

    // ------------------------------------------------------------------
    // NuGetCredentialResolver
    // ------------------------------------------------------------------

    [Fact]
    public async Task NuGetCredentialResolver_AzureDevOps_UsesMicrosoftCredentialProviderAndCachesResult()
    {
        var calls = 0;
        var fakeRunner = new FakeProcessRunner((exe, args) =>
        {
            calls++;
            return new ContainerProcessResult(
                0,
                "{\"Username\":\"VssSessionToken\",\"Password\":\"ado-token-" + calls + "\"}\n",
                "",
                false);
        });

        var resolver = new NuGetCredentialResolver(
            fakeRunner,
            getEnv: _ => null,
            discoverMicrosoftCredProvider: () => "/fake/CredentialProvider.Microsoft.dll");

        var feed = new NuGetFeedSource(
            "CompanyFeed",
            "https://pkgs.dev.azure.com/contoso/_packaging/feed/nuget/v3/index.json",
            NuGetFeedKind.AzureDevOps);

        var first = await resolver.GetCredentialAsync(feed, isRetry: false, TestContext.Current.CancellationToken);
        var cached = await resolver.GetCredentialAsync(feed, isRetry: false, TestContext.Current.CancellationToken);
        var refreshed = await resolver.GetCredentialAsync(feed, isRetry: true, TestContext.Current.CancellationToken);

        Assert.NotNull(first);
        Assert.Equal("ado-token-1", first!.Password);
        Assert.Equal("ado-token-1", cached!.Password);
        Assert.Equal(1, fakeRunner.Invocations.Count(i => !i.Arguments.Contains("-IsRetry")));
        Assert.Equal("ado-token-2", refreshed!.Password);
        Assert.Equal(2, calls);
        Assert.Contains("-IsRetry", fakeRunner.Invocations[1].Arguments);
    }

    [Fact]
    public async Task NuGetCredentialResolver_GitHubPackages_UsesGhTokenAndNeverLeaksToNonGitHubFeeds()
    {
        var fakeRunner = new FakeProcessRunner((_, _) => new ContainerProcessResult(1, "", "not found", false, ExecutableNotFound: true));
        var resolver = new NuGetCredentialResolver(
            fakeRunner,
            getEnv: name => name == "GH_TOKEN" ? "ghp_super_secret_token" : null,
            discoverMicrosoftCredProvider: () => null);

        var ghFeed = new NuGetFeedSource(
            "GitHub",
            "https://nuget.pkg.github.com/robkaandorp/index.json",
            NuGetFeedKind.GitHubPackages);

        var ghCred = await resolver.GetCredentialAsync(ghFeed, isRetry: false, TestContext.Current.CancellationToken);
        Assert.NotNull(ghCred);
        Assert.Equal("robkaandorp", ghCred!.Username);
        Assert.Equal("ghp_super_secret_token", ghCred.Password);

        // Azure DevOps feed must NEVER receive GH_TOKEN.
        var adoFeed = new NuGetFeedSource(
            "DevOps",
            "https://pkgs.dev.azure.com/org/_packaging/feed/nuget/v3/index.json",
            NuGetFeedKind.AzureDevOps);
        var adoCred = await resolver.GetCredentialAsync(adoFeed, isRetry: false, TestContext.Current.CancellationToken);
        Assert.Null(adoCred);
    }

    // ------------------------------------------------------------------
    // NuGetAuthProxy live loopback tests
    // ------------------------------------------------------------------

    [Fact]
    public async Task NuGetAuthProxy_RewritesJsonUrls_EnforcesAuth_BlocksWrites_StripsRedirectAuth_AndRefreshes401()
    {
        var ct = TestContext.Current.CancellationToken;
        var seenUpstreamRequests = new List<(Uri Uri, string? AuthHeader)>();
        var firstServiceIndexAttempt = true;

        var handler = new StubHttpHandler(req =>
        {
            seenUpstreamRequests.Add((req.RequestUri!, req.Headers.Authorization?.ToString()));

            // Simulate 401 on first attempt to verify automatic credential refresh.
            if (req.RequestUri!.AbsolutePath.EndsWith("/index.json", StringComparison.Ordinal))
            {
                if (firstServiceIndexAttempt)
                {
                    firstServiceIndexAttempt = false;
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                var json = """
                    {
                      "version": "3.0.0",
                      "resources": [
                        { "@id": "https://pkgs.dev.azure.com/org/_packaging/feed/nuget/v3/flat2/", "@type": "PackageBaseAddress/3.0.0" }
                      ]
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            // Simulate redirect to external Azure Blob Storage CDN URL for .nupkg download.
            if (req.RequestUri.Host == "pkgs.dev.azure.com" && req.RequestUri.AbsolutePath.EndsWith(".nupkg", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://blob.storage.example.net/packages/demo.1.0.0.nupkg?sig=sas");
                return redirect;
            }

            if (req.RequestUri.Host == "blob.storage.example.net")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent("FAKE-NUPKG-BYTES"u8.ToArray()),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var credCalls = 0;
        var credProvider = new StubCredentialProvider((_, isRetry) =>
        {
            credCalls++;
            return new NuGetFeedCredential("VssSessionToken", isRetry ? "refreshed-token" : "initial-token");
        });

        var feed = new NuGetFeedSource(
            "CompanyFeed",
            "https://pkgs.dev.azure.com/org/_packaging/feed/nuget/v3/index.json",
            NuGetFeedKind.AzureDevOps);

        await using var proxy = NuGetAuthProxy.Start([feed], credProvider, bindAllInterfaces: false, upstreamHandler: handler);

        using var client = new HttpClient();
        var proxyBaseUrl = proxy.GetContainerFeedUrl(proxy.Feeds[0], "127.0.0.1");
        var proxyAuth = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{NuGetAuthProxy.ProxyUsername}:{proxy.ProxySecret}")));

        // 1. Missing auth -> 401
        using (var unauthResp = await client.GetAsync(proxyBaseUrl, ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);
        }

        // 2. Write verb (PUT / nuget push) -> 405 Method Not Allowed
        using (var putReq = new HttpRequestMessage(HttpMethod.Put, proxyBaseUrl))
        {
            putReq.Headers.Authorization = proxyAuth;
            putReq.Content = new StringContent("malicious-package");
            using var putResp = await client.SendAsync(putReq, ct);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, putResp.StatusCode);
        }

        // 3. GET service index -> triggers 401 refresh, returns JSON with rewritten proxy URLs (zero real tokens!)
        using (var getReq = new HttpRequestMessage(HttpMethod.Get, proxyBaseUrl))
        {
            getReq.Headers.Authorization = proxyAuth;
            using var getResp = await client.SendAsync(getReq, ct);
            Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
            var body = await getResp.Content.ReadAsStringAsync(ct);
            Assert.Contains($"http://127.0.0.1:{proxy.Port}/feed/0/u/org/_packaging/feed/nuget/v3/flat2/", body);
            Assert.DoesNotContain("https://pkgs.dev.azure.com/", body);
            Assert.DoesNotContain("refreshed-token", body);
        }

        Assert.Equal(2, credCalls);

        // 4. Follow-up .nupkg download follows redirect to CDN and STRIPS Authorization header on cross-origin host.
        var nupkgUrl = $"http://127.0.0.1:{proxy.Port}/feed/0/u/org/_packaging/feed/nuget/v3/flat2/demo/1.0.0/demo.1.0.0.nupkg";
        using (var pkgReq = new HttpRequestMessage(HttpMethod.Get, nupkgUrl))
        {
            pkgReq.Headers.Authorization = proxyAuth;
            using var pkgResp = await client.SendAsync(pkgReq, ct);
            Assert.Equal(HttpStatusCode.OK, pkgResp.StatusCode);
            var pkgText = await pkgResp.Content.ReadAsStringAsync(ct);
            Assert.Equal("FAKE-NUPKG-BYTES", pkgText);
        }

        var blobReq = Assert.Single(seenUpstreamRequests, r => r.Uri.Host == "blob.storage.example.net");
        Assert.Null(blobReq.AuthHeader);
    }

    // ------------------------------------------------------------------
    // ContainerSandbox args & UI / EnvironmentDigest
    // ------------------------------------------------------------------

    [Fact]
    public void ContainerSandbox_BuildRunArguments_MountsNuGetConfigAndCacheReadOnlyAndAddsHostGatewayOnLinuxDocker()
    {
        var nugetConfigPath = Path.Combine(_rootDir, "NuGet.Config");
        File.WriteAllText(nugetConfigPath, "<configuration />");
        var nugetCacheDir = Path.Combine(_rootDir, "packages");
        Directory.CreateDirectory(nugetCacheDir);

        var linuxDocker = new ContainerRuntimeProfile("docker", "docker", IsPodman: false, IsRootlessPodmanOnLinux: false, HostLinuxUidGid: "1000:1000", IsLinuxHost: true);
        var args = ContainerSandbox.BuildRunArguments(
            linuxDocker,
            _workDir,
            "/workspace",
            "mcr.microsoft.com/dotnet/sdk:11.0",
            "4g",
            readOnly: false,
            devContainer: null,
            nugetConfigHostPath: nugetConfigPath,
            nugetCacheHostDir: nugetCacheDir,
            enableHostGateway: true);

        Assert.Contains("--add-host=host.docker.internal:host-gateway", args);
        Assert.Contains($"type=bind,source={nugetConfigPath},target={ContainerSandbox.ContainerNuGetConfigPath},readonly", args);
        Assert.Contains($"RestoreConfigFile={ContainerSandbox.ContainerNuGetConfigPath}", args);
        Assert.Contains($"type=bind,source={nugetCacheDir},target={ContainerSandbox.ContainerNuGetCachePath},readonly", args);
        Assert.Contains($"RestoreAdditionalProjectFallbackFolders={ContainerSandbox.ContainerNuGetCachePath}", args);
    }

    [Fact]
    public void EnvironmentDigest_AndConsoleUi_ReportActiveNuGetProxyAndCache()
    {
        var sandboxInfo = new ContainerSandboxInfo(
            RuntimeName: "docker",
            Image: "mcr.microsoft.com/dotnet/sdk:11.0",
            ContainerId: "abc123def456",
            WorkspaceFolder: "/workspace",
            ResolvedShell: "/bin/bash",
            DevContainerName: null,
            ReadOnlyWorkspace: false,
            MemoryLimit: "4g",
            NuGetAuthProxyFeedCount: 2,
            NuGetCacheMounted: true);

        var digest = new EnvironmentDigest((_, _, _, _) => null);
        var opts = CliOptions.Parse(["--bash", "--sandbox", "docker", "--workdir", _workDir, "chat"], ollamaApiKey: null)!;
        var envText = digest.Build(opts, "/bin/bash", sandboxInfo, ct: TestContext.Current.CancellationToken);

        Assert.Contains("read-only host auth proxy active for 2 private feed(s)", envText);
        Assert.Contains("host NuGet cache mounted read-only as fallback folder", envText);

        var console = TestConsoleFactory.Create();
        var ui = new ConsoleUi { RenderConsole = console };
        ui.Configuration(
            model: "copilot/gpt-4o",
            workDirectory: _workDir,
            maxSteps: 25,
            enableBash: true,
            readOnly: false,
            noEnvContext: false,
            confirmTools: ToolConfirmationMode.Auto,
            shell: SharpCoder.ShellPreference.Auto,
            reasoning: null,
            contextTokens: null,
            sandbox: sandboxInfo);

        Assert.Contains("nuget-auth proxy (2 feeds, ro)", console.Output);
        Assert.Contains("nuget-cache:ro", console.Output);
    }

    // ------------------------------------------------------------------
    // Test fakes
    // ------------------------------------------------------------------

    private sealed class FakeProcessRunner(Func<string, IReadOnlyList<string>, ContainerProcessResult> handler) : IContainerProcessRunner
    {
        public List<(string FileName, IReadOnlyList<string> Arguments)> Invocations { get; } = [];

        public Task<ContainerProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            int timeoutMs,
            CancellationToken ct = default)
        {
            Invocations.Add((fileName, arguments.ToArray()));
            return Task.FromResult(handler(fileName, arguments));
        }

        public void TryRunSync(string fileName, IReadOnlyList<string> arguments, int timeoutMs)
        {
        }
    }

    private sealed class StubCredentialProvider(Func<NuGetFeedSource, bool, NuGetFeedCredential?> resolve) : INuGetCredentialProvider
    {
        public Task<NuGetFeedCredential?> GetCredentialAsync(NuGetFeedSource source, bool isRetry, CancellationToken ct = default) =>
            Task.FromResult(resolve(source, isRetry));
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
