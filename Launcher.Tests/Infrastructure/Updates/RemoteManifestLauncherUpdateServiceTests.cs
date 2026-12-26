using System.Net;
using System.Reflection;
using System.Text;
using Launcher.App.ViewModels.Settings;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Infrastructure;
using Launcher.Infrastructure.Updates;

namespace Launcher.Tests.Infrastructure.Updates;

public sealed class RemoteManifestLauncherUpdateServiceTests
{
    private const string Sha256 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string GiteeManifest = "https://gitee.com/zqq-699/BlockHelm-Launcher/raw/update-manifests/update/release/latest.v2.json";
    private const string GitHubManifest = "https://raw.githubusercontent.com/zqq-699/BlockHelm-Launcher/update-manifests/update/release/latest.v2.json";
    private static readonly LauncherUpdateRuntimeEnvironment WindowsX64Fdd = new("windows", "x64", "framework-dependent");

    [Fact]
    public async Task ValidV2ManifestIsAcceptedWithoutSignatureSidecar()
    {
        const string releasePageUrl = "https://github.com/zqq-699/BlockHelm-Launcher/releases/tag/v1.1.0";
        const string customMirrorUrl = "https://cdn.example.test/releases/v1.1.0/BlockHelm_Launcher_x64.exe";
        var service = CreateService(
            (GiteeManifest, HttpStatusCode.OK, CreateManifest(downloadUrl: customMirrorUrl, releasePageUrl: releasePageUrl)));

        var result = await service.CheckForUpdatesAsync("1.0.0", LauncherUpdateChannel.Release);

        Assert.False(result.IsFailed);
        Assert.True(result.IsUpdateAvailable);
        Assert.NotNull(result.Update);
        Assert.True(result.Update.CanAutoInstall);
        Assert.Equal(LauncherUpdateAssetKind.WindowsExecutable, result.Update.AssetKind);
        Assert.Equal(12, result.Update.SizeBytes);
        Assert.Equal(Sha256, result.Update.Sha256);
        Assert.Equal(releasePageUrl, result.Update.ReleasePageUrl);
        Assert.Equal(customMirrorUrl, result.Update.DownloadUrl);
    }

    [Fact]
    public async Task ReleaseNotesMarkdownIsPreserved()
    {
        const string releaseNotes = "# 正式版 1.1.0\n\n## 新功能\n- 弹窗内显示更新日志。\n\n## 问题修复\n- 修复更新提示。";
        var service = CreateService((GiteeManifest, HttpStatusCode.OK, CreateManifest(releaseNotes: releaseNotes)));

        var result = await service.CheckForUpdatesAsync("1.0.0", LauncherUpdateChannel.Release);

        Assert.Equal(releaseNotes, result.Update?.ReleaseNotesMarkdown);
    }

    [Fact]
    public async Task ManifestRequestsUseUnifiedUserAgent()
    {
        var handler = new ResponseHandler([(GiteeManifest, HttpStatusCode.OK, CreateManifest())]);
        var httpClient = new HttpClient(handler);
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Legacy/1.0");
        var service = new RemoteManifestLauncherUpdateService(
            httpClient,
            logger: null,
            [DefaultSources[0]],
            WindowsX64Fdd);

        await service.CheckForUpdatesAsync("1.0.0", LauncherUpdateChannel.Release);

        var expected = LauncherHttpUserAgent.BuildValue(Assembly.GetEntryAssembly());
        Assert.NotEmpty(handler.UserAgents);
        Assert.All(handler.UserAgents, values => Assert.Equal([expected], values));
    }

    [Fact]
    public async Task SelectsMatchingAssetByArchitectureAndDeploymentAndIgnoresOtherAssetsAndUnknownFields()
    {
        const string manifest = $$"""
        {
          "schemaVersion": 2,
          "appId": "BlockHelm-Launcher",
          "channel": "release",
          "versionName": "1.2.0",
          "versionCode": 1020099,
          "publishedAt": "2026-12-26T00:00:00Z",
          "mandatory": false,
          "minSupportedVersionCode": 0,
          "futureField": { "enabled": true },
          "releaseNotes": "multi-arch release",
          "assets": [
            {
              "platform": "linux",
              "arch": "arm64",
              "deployment": "self-contained",
              "packageType": "tar.gz",
              "fileName": "bad/ignored.tar.gz",
              "size": 0,
              "sha256": "ignored",
              "urls": []
            },
            {
              "platform": "windows",
              "arch": "x64",
              "deployment": "framework-dependent",
              "packageType": "exe",
              "fileName": "BlockHelm_Launcher_x64.exe",
              "size": 12,
              "sha256": "{{Sha256}}",
              "urls": [{ "name": "github", "url": "https://github.com/zqq-699/BlockHelm-Launcher/releases/download/v1.2.0/BlockHelm_Launcher_x64.exe", "priority": 1 }]
            },
            {
              "platform": "windows",
              "arch": "arm64",
              "deployment": "self-contained",
              "packageType": "zip",
              "fileName": "BlockHelm_Launcher_arm64.zip",
              "size": 99,
              "sha256": "{{Sha256}}",
              "urls": [{ "name": "cdn", "url": "https://cdn.example.test/BlockHelm_Launcher_arm64.zip", "priority": 1 }]
            },
            {
              "platform": "windows",
              "arch": "arm64",
              "deployment": "self-contained",
              "packageType": "exe",
              "fileName": "BlockHelm_Launcher_arm64_sc.exe",
              "size": 42,
              "sha256": "{{Sha256}}",
              "extraAssetFlag": true,
              "urls": [
                { "name": "github", "url": "https://github.com/zqq-699/BlockHelm-Launcher/releases/download/v1.2.0/BlockHelm_Launcher_arm64_sc.exe", "priority": 2 },
                { "name": "cdn", "url": "https://cdn.example.test/releases/v1.2.0/BlockHelm_Launcher_arm64_sc.exe", "priority": 1 }
              ]
            }
          ]
        }
        """;

        var arm64SelfContained = new LauncherUpdateRuntimeEnvironment("windows", "arm64", "self-contained");
        var service = CreateService([DefaultSources[0]], arm64SelfContained, (GiteeManifest, HttpStatusCode.OK, manifest));

        var result = await service.CheckForUpdatesAsync("1.0.0", LauncherUpdateChannel.Release);

        Assert.False(result.IsFailed);
        Assert.True(result.IsUpdateAvailable);
        Assert.NotNull(result.Update);
        Assert.Equal("BlockHelm_Launcher_arm64_sc.exe", result.Update.DownloadFileName);
        Assert.Equal(42, result.Update.SizeBytes);
        Assert.Equal(
            [
                "https://cdn.example.test/releases/v1.2.0/BlockHelm_Launcher_arm64_sc.exe",
                "https://github.com/zqq-699/BlockHelm-Launcher/releases/download/v1.2.0/BlockHelm_Launcher_arm64_sc.exe"
            ],
            result.Update.EffectiveDownloadUrls.Select(url => url.Url).ToArray());
    }

    [Theory]
    [InlineData("arm64", "framework-dependent")]
    [InlineData("x64", "self-contained")]
    public async Task ReturnsLatestWhenNoAssetMatchesCurrentEnvironment(string arch, string deployment)
    {
        var environment = new LauncherUpdateRuntimeEnvironment("windows", arch, deployment);
        var service = CreateService([DefaultSources[0]], environment, (GiteeManifest, HttpStatusCode.OK, CreateManifest()));

        var result = await service.CheckForUpdatesAsync("1.0.0", LauncherUpdateChannel.Release);

        Assert.False(result.IsFailed);
        Assert.False(result.IsUpdateAvailable);
        Assert.Null(result.Update);
    }

    [Fact]
    public async Task SkipsInvalidAndNonHttpsDownloadUrlsWhenValidHttpsMirrorRemains()
    {
        const string manifest = $$"""
        {
          "schemaVersion": 2,
          "appId": "BlockHelm-Launcher",
          "channel": "release",
          "versionName": "1.1.0",
          "versionCode": 1010099,
          "publishedAt": "2026-12-26T00:00:00Z",
          "mandatory": false,
          "minSupportedVersionCode": 0,
          "releaseNotes": "test",
          "assets": [{
            "platform": "windows",
            "arch": "x64",
            "deployment": "framework-dependent",
            "packageType": "exe",
            "fileName": "BlockHelm_Launcher_x64.exe",
            "size": 12,
            "sha256": "{{Sha256}}",
            "urls": [
              { "name": "http-mirror", "url": "http://insecure.example.test/BlockHelm_Launcher_x64.exe", "priority": 1 },
              { "name": "broken", "url": "not-a-valid-url", "priority": 2 },
              { "name": "cdn", "url": "https://cdn.example.test/BlockHelm_Launcher_x64.exe", "priority": 3 }
            ]
          }]
        }
        """;
        var service = CreateService((GiteeManifest, HttpStatusCode.OK, manifest));

        var result = await service.CheckForUpdatesAsync("1.0.0", LauncherUpdateChannel.Release);

        Assert.False(result.IsFailed);
        Assert.True(result.IsUpdateAvailable);
        var url = Assert.Single(result.Update!.EffectiveDownloadUrls);
        Assert.Equal("cdn", url.Name);
        Assert.Equal("https://cdn.example.test/BlockHelm_Launcher_x64.exe", url.Url);
    }

    [Theory]
    [InlineData(0, Sha256, "https://cdn.example.test/BlockHelm_Launcher_x64.exe")]
    [InlineData(12, "abcd", "https://cdn.example.test/BlockHelm_Launcher_x64.exe")]
    [InlineData(12, Sha256, "http://insecure.example.test/BlockHelm_Launcher_x64.exe")]
    public async Task InvalidMatchedAssetFallsBackToNextManifestSource(long size, string sha256, string badUrl)
    {
        var service = CreateService(
            DefaultSources,
            WindowsX64Fdd,
            (GiteeManifest, HttpStatusCode.OK, CreateManifest(size: size, sha256: sha256, downloadUrl: badUrl)),
            (GitHubManifest, HttpStatusCode.OK, CreateManifest()));

        var result = await service.CheckForUpdatesAsync("1.0.0", LauncherUpdateChannel.Release);

        Assert.False(result.IsFailed);
        Assert.True(result.IsUpdateAvailable);
        Assert.Equal(12, result.Update?.SizeBytes);
        Assert.Equal(Sha256, result.Update?.Sha256);
    }

    [Theory]
    [InlineData(0, Sha256)]
    [InlineData(12, "abcd")]
    public async Task MissingRequiredExecutableIntegrityMetadataIsRejected(long size, string sha256)
    {
        var service = CreateService((GiteeManifest, HttpStatusCode.OK, CreateManifest(size: size, sha256: sha256)));

        var result = await service.CheckForUpdatesAsync("1.0.0", LauncherUpdateChannel.Release);

        Assert.True(result.IsFailed);
    }

    [Fact]
    public async Task ZeroVersionCodeOrMalformedFileNameFallsBackToNextManifestSource()
    {
        var zeroVersionManifest = CreateManifest().Replace("\"versionCode\": 1010099", "\"versionCode\": 0");
        var zeroFallbackService = CreateService(
            DefaultSources,
            WindowsX64Fdd,
            (GiteeManifest, HttpStatusCode.OK, zeroVersionManifest),
            (GitHubManifest, HttpStatusCode.OK, CreateManifest()));
        var zeroResult = await zeroFallbackService.CheckForUpdatesAsync("1.0.0", LauncherUpdateChannel.Release);
        Assert.False(zeroResult.IsFailed);
        Assert.True(zeroResult.IsUpdateAvailable);

        var bareExeManifest = CreateManifest().Replace("BlockHelm_Launcher_x64.exe", ".exe");
        var bareExeService = CreateService((GiteeManifest, HttpStatusCode.OK, bareExeManifest));
        var bareExeResult = await bareExeService.CheckForUpdatesAsync("1.0.0", LauncherUpdateChannel.Release);
        Assert.True(bareExeResult.IsFailed);
    }

    [Fact]
    public async Task BetaChannelSelectsHigherVersionBetweenBetaAndReleaseAndFallsBackWhenBetaMissing()
    {
        const string giteeBeta = "https://gitee.com/zqq-699/BlockHelm-Launcher/raw/update-manifests/update/beta/latest.v2.json";
        var release110 = CreateManifest(version: "1.1.0");
        var beta110 = CreateManifest(version: "1.1.0-beta.2")
            .Replace("\"channel\": \"release\"", "\"channel\": \"beta\"")
            .Replace("\"versionCode\": 1010099", "\"versionCode\": 1010002");
        var beta120 = CreateManifest(version: "1.2.0-beta.1")
            .Replace("\"channel\": \"release\"", "\"channel\": \"beta\"")
            .Replace("\"versionCode\": 1010099", "\"versionCode\": 1020001");

        // 1. Beta 404, Release has newer version -> returns Release update without failing.
        var missingBetaUpdate = await CreateService((GiteeManifest, HttpStatusCode.OK, release110))
            .CheckForUpdatesAsync("1.0.0", LauncherUpdateChannel.Beta);
        Assert.False(missingBetaUpdate.IsFailed);
        Assert.True(missingBetaUpdate.IsUpdateAvailable);
        Assert.Equal("1.1.0", missingBetaUpdate.Update?.Version);

        // 2. Beta 404, Release already latest -> returns Latest (not Failed).
        var missingBetaLatest = await CreateService((GiteeManifest, HttpStatusCode.OK, release110))
            .CheckForUpdatesAsync("1.1.0", LauncherUpdateChannel.Beta);
        Assert.False(missingBetaLatest.IsFailed);
        Assert.False(missingBetaLatest.IsUpdateAvailable);

        // 3. Release (1.1.0) > Beta (1.1.0-beta.2) -> picks Release.
        var releaseWins = await CreateService(
                (giteeBeta, HttpStatusCode.OK, beta110),
                (GiteeManifest, HttpStatusCode.OK, release110))
            .CheckForUpdatesAsync("1.1.0-beta.1", LauncherUpdateChannel.Beta);
        Assert.False(releaseWins.IsFailed);
        Assert.True(releaseWins.IsUpdateAvailable);
        Assert.Equal("1.1.0", releaseWins.Update?.Version);

        // 4. Beta (1.2.0-beta.1) > Release (1.1.0) -> picks Beta.
        var betaWins = await CreateService(
                (giteeBeta, HttpStatusCode.OK, beta120),
                (GiteeManifest, HttpStatusCode.OK, release110))
            .CheckForUpdatesAsync("1.1.0", LauncherUpdateChannel.Beta);
        Assert.False(betaWins.IsFailed);
        Assert.True(betaWins.IsUpdateAvailable);
        Assert.Equal("1.2.0-beta.1", betaWins.Update?.Version);
    }

    [Fact]
    public void DefaultSourcesAndAppDeploymentMetadataUseV2Convention()
    {
        Assert.Equal(2, LauncherUpdateManifestSource.DefaultSources.Count);
        Assert.Equal("gitee", LauncherUpdateManifestSource.DefaultSources[0].Name);
        Assert.EndsWith("/update/{0}/latest.v2.json", LauncherUpdateManifestSource.DefaultSources[0].UrlTemplate, StringComparison.Ordinal);
        Assert.Equal("github", LauncherUpdateManifestSource.DefaultSources[1].Name);
        Assert.EndsWith("/update/{0}/latest.v2.json", LauncherUpdateManifestSource.DefaultSources[1].UrlTemplate, StringComparison.Ordinal);

        var appAssembly = typeof(InfoSettingsViewModel).Assembly;
        var deploymentAttribute = appAssembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => string.Equals(attribute.Key, "DeploymentMode", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(deploymentAttribute);
        Assert.Equal("framework-dependent", deploymentAttribute.Value);

        var detected = LauncherUpdateRuntimeEnvironment.Detect(appAssembly);
        Assert.Equal("framework-dependent", detected.Deployment);
    }

    private static IReadOnlyList<LauncherUpdateManifestSource> DefaultSources =>
    [
        new("gitee", GiteeManifest.Replace("/release/latest.v2.json", "/{0}/latest.v2.json"), 1),
        new("github", GitHubManifest.Replace("/release/latest.v2.json", "/{0}/latest.v2.json"), 2)
    ];

    private static RemoteManifestLauncherUpdateService CreateService(
        params (string Url, HttpStatusCode Status, string Content)[] responses) =>
        CreateService([DefaultSources[0]], WindowsX64Fdd, responses);

    private static RemoteManifestLauncherUpdateService CreateService(
        IReadOnlyList<LauncherUpdateManifestSource> sources,
        LauncherUpdateRuntimeEnvironment runtimeEnvironment,
        params (string Url, HttpStatusCode Status, string Content)[] responses)
    {
        var handler = new ResponseHandler(responses);
        return new RemoteManifestLauncherUpdateService(new HttpClient(handler), null, sources, runtimeEnvironment);
    }

    private static string CreateManifest(
        string version = "1.1.0",
        long size = 12,
        string sha256 = Sha256,
        string downloadUrl = "https://github.com/zqq-699/BlockHelm-Launcher/releases/download/v1.1.0/BlockHelm_Launcher_x64.exe",
        string releaseNotes = "test",
        string? releasePageUrl = null) => $$"""
    {
      "schemaVersion": 2,
      "appId": "BlockHelm-Launcher",
      "channel": "release",
      "versionName": "{{version}}",
      "versionCode": 1010099,
      "publishedAt": "2026-07-12T00:00:00Z",
      "mandatory": false,
      "minSupportedVersionCode": 0,
      "releasePageUrl": {{System.Text.Json.JsonSerializer.Serialize(releasePageUrl ?? string.Empty)}},
      "releaseNotes": {{System.Text.Json.JsonSerializer.Serialize(releaseNotes)}},
      "assets": [{
        "platform": "windows",
        "arch": "x64",
        "deployment": "framework-dependent",
        "packageType": "exe",
        "fileName": "BlockHelm_Launcher_x64.exe",
        "size": {{size}},
        "sha256": "{{sha256}}",
        "urls": [{ "name": "github", "url": "{{downloadUrl}}", "priority": 1 }]
      }]
    }
    """;

    private sealed class ResponseHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, string Content)> responses;
        public List<IReadOnlyList<string>> UserAgents { get; } = [];

        public ResponseHandler(IEnumerable<(string Url, HttpStatusCode Status, string Content)> values) =>
            responses = values.ToDictionary(
                value => value.Url,
                value => (value.Status, value.Content),
                StringComparer.OrdinalIgnoreCase);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            UserAgents.Add(request.Headers.UserAgent.Select(value => value.ToString()).ToArray());
            var value = responses.TryGetValue(request.RequestUri!.AbsoluteUri, out var configured)
                ? configured
                : (Status: HttpStatusCode.NotFound, Content: string.Empty);
            return Task.FromResult(new HttpResponseMessage(value.Status)
            {
                RequestMessage = request,
                Content = new StringContent(value.Content, Encoding.UTF8)
            });
        }
    }
}
