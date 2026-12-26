using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.IO;
using Launcher.Application;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Updates;

public sealed class RemoteManifestLauncherUpdateService : ILauncherUpdateService
{
    private const int SupportedSchemaVersion = 2;
    private const int MaximumManifestBytes = 1024 * 1024;
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly HttpClient httpClient;
    private readonly ILogger<RemoteManifestLauncherUpdateService>? logger;
    private readonly IReadOnlyList<LauncherUpdateManifestSource> manifestSources;
    private readonly LauncherUpdateRuntimeEnvironment runtimeEnvironment;

    public RemoteManifestLauncherUpdateService(
        HttpClient? httpClient = null,
        ILogger<RemoteManifestLauncherUpdateService>? logger = null)
        : this(httpClient, logger, LauncherUpdateManifestSource.DefaultSources, LauncherUpdateRuntimeEnvironment.Current)
    {
    }

    internal RemoteManifestLauncherUpdateService(
        HttpClient? httpClient,
        ILogger<RemoteManifestLauncherUpdateService>? logger,
        IReadOnlyList<LauncherUpdateManifestSource> manifestSources)
        : this(httpClient, logger, manifestSources, LauncherUpdateRuntimeEnvironment.Current)
    {
    }

    internal RemoteManifestLauncherUpdateService(
        HttpClient? httpClient,
        ILogger<RemoteManifestLauncherUpdateService>? logger,
        IReadOnlyList<LauncherUpdateManifestSource> manifestSources,
        LauncherUpdateRuntimeEnvironment runtimeEnvironment)
    {
        this.httpClient = httpClient ?? OfficialUpdateHttp.CreateClient(DefaultRequestTimeout);
        this.logger = logger;
        this.manifestSources = manifestSources.OrderBy(source => source.Priority).ToArray();
        this.runtimeEnvironment = runtimeEnvironment;
        EnsureDefaultHeaders(this.httpClient);
    }

    public async Task<LauncherUpdateCheckResult> CheckForUpdatesAsync(
        string currentVersion,
        LauncherUpdateChannel channel,
        CancellationToken cancellationToken = default)
    {
        if (!TryCalculateVersionCode(currentVersion, out var currentVersionCode))
            return LauncherUpdateCheckResult.Failed(currentVersion, "The current launcher version is invalid.");

        if (channel is not LauncherUpdateChannel.Beta)
            return await CheckChannelAsync(currentVersion, currentVersionCode, "release", cancellationToken).ConfigureAwait(false);

        var betaTask = CheckChannelAsync(currentVersion, currentVersionCode, "beta", cancellationToken);
        var releaseTask = CheckChannelAsync(currentVersion, currentVersionCode, "release", cancellationToken);
        await Task.WhenAll(betaTask, releaseTask).ConfigureAwait(false);

        var betaResult = await betaTask.ConfigureAwait(false);
        var releaseResult = await releaseTask.ConfigureAwait(false);

        if (betaResult.IsFailed && releaseResult.IsFailed)
            return betaResult;
        if (betaResult.IsFailed)
            return releaseResult;
        if (releaseResult.IsFailed)
            return betaResult;

        if (betaResult.IsUpdateAvailable && betaResult.Update is not null
            && releaseResult.IsUpdateAvailable && releaseResult.Update is not null)
        {
            return betaResult.Update.VersionCode >= releaseResult.Update.VersionCode
                ? betaResult
                : releaseResult;
        }

        if (betaResult.IsUpdateAvailable && betaResult.Update is not null)
            return betaResult;
        if (releaseResult.IsUpdateAvailable && releaseResult.Update is not null)
            return releaseResult;

        return LauncherUpdateCheckResult.Latest(currentVersion);
    }

    private async Task<LauncherUpdateCheckResult> CheckChannelAsync(
        string currentVersion,
        int currentVersionCode,
        string channelText,
        CancellationToken cancellationToken)
    {
        foreach (var source in manifestSources)
        {
            var result = await LoadSourceAsync(source, channelText, cancellationToken).ConfigureAwait(false);
            if (result.Status is not ManifestSourceStatus.Valid)
                continue;
            var manifest = result.Manifest!;
            logger?.LogInformation(
                "Validated launcher update manifest. Source={Source} Channel={Channel} VersionCode={VersionCode}",
                result.Source.Name,
                channelText,
                manifest.VersionCode);
            return CreateResult(currentVersion, currentVersionCode, result.Source.Name, channelText, manifest, result.MatchedAsset, result.DownloadUrls);
        }

        logger?.LogWarning("All launcher update manifest sources failed or were unavailable. Channel={Channel}", channelText);
        return LauncherUpdateCheckResult.Failed(currentVersion, "All update manifest sources failed or were unavailable.");
    }

    private async Task<ManifestSourceResult> LoadSourceAsync(
        LauncherUpdateManifestSource source,
        string expectedChannel,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!Uri.TryCreate(source.CreateManifestUrl(expectedChannel), UriKind.Absolute, out var manifestUri))
                throw SafeExceptionLog.Describe(new UpdateSecurityException("The update manifest URL is invalid."), "ComponentValidation", ("Reason", "The update manifest URL is invalid."));
            var manifestBytes = await DownloadBytesAsync(manifestUri, MaximumManifestBytes, cancellationToken)
                .ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<RemoteUpdateManifestDto>(manifestBytes, JsonOptions)
                ?? throw SafeExceptionLog.Describe(new UpdateSecurityException("The update manifest JSON is empty."), "ComponentValidation", ("Reason", "The update manifest JSON is empty."));
            var (matchedAsset, downloadUrls) = ValidateManifestAndSelectAsset(manifest, expectedChannel, source.Name);
            return ManifestSourceResult.Valid(source, manifest, matchedAsset, downloadUrls);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UpdateSourceUnavailableException exception)
        {
            logger?.LogWarning(exception, "Launcher update manifest source unavailable. Source={Source}", source.Name);
            return ManifestSourceResult.Unavailable(source, exception.Message);
        }
        catch (Exception exception) when (exception is UpdateSecurityException or JsonException or InvalidDataException)
        {
            logger?.LogError(exception, "Launcher update manifest source failed security validation. Source={Source}", source.Name);
            return ManifestSourceResult.Invalid(source, exception.Message);
        }
    }

    private async Task<byte[]> DownloadBytesAsync(Uri uri, int maximumBytes, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DefaultRequestTimeout);
        try
        {
            using var response = await OfficialUpdateHttp.SendAsync(
                httpClient, uri, OfficialUpdateUriKind.Manifest, timeout.Token, logger).ConfigureAwait(false);
            return await OfficialUpdateHttp.ReadLimitedBytesAsync(response, maximumBytes, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UpdateSourceUnavailableException("The update manifest source timed out.", exception);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            throw new UpdateSourceUnavailableException("The update manifest source could not be read.", exception);
        }
    }

    private LauncherUpdateCheckResult CreateResult(
        string currentVersion,
        int currentVersionCode,
        string sourceName,
        string channelText,
        RemoteUpdateManifestDto manifest,
        RemoteUpdateAssetDto? matchedAsset,
        IReadOnlyList<LauncherUpdateDownloadUrl> downloadUrls)
    {
        if (manifest.VersionCode <= currentVersionCode)
            return LauncherUpdateCheckResult.Latest(currentVersion);
        if (matchedAsset is null)
        {
            logger?.LogInformation(
                "No matching launcher update asset found for current environment. Source={Source} Channel={Channel} VersionCode={VersionCode} Platform={Platform} Arch={Arch} Deployment={Deployment} PackageType={PackageType}",
                sourceName,
                channelText,
                manifest.VersionCode,
                runtimeEnvironment.Platform,
                runtimeEnvironment.Arch,
                runtimeEnvironment.Deployment,
                runtimeEnvironment.PackageType);
            return LauncherUpdateCheckResult.Latest(currentVersion);
        }

        var versionName = manifest.VersionName.Trim();
        var releasePageUrl = ResolveReleasePageUrl(manifest.ReleasePageUrl);
        return LauncherUpdateCheckResult.Available(currentVersion, new LauncherUpdateInfo(
            versionName,
            versionName,
            releasePageUrl,
            downloadUrls[0].Url,
            string.IsNullOrWhiteSpace(manifest.ReleaseNotes) ? null : manifest.ReleaseNotes,
            matchedAsset.FileName.Trim(),
            LauncherUpdateAssetKind.WindowsExecutable,
            matchedAsset.Size,
            matchedAsset.Sha256.Trim().ToLowerInvariant(),
            VersionCode: manifest.VersionCode,
            IsMandatory: manifest.Mandatory || currentVersionCode < manifest.MinSupportedVersionCode,
            MinSupportedVersionCode: manifest.MinSupportedVersionCode,
            PublishedAt: manifest.PublishedAt,
            DownloadUrls: downloadUrls));
    }

    private (RemoteUpdateAssetDto? MatchedAsset, IReadOnlyList<LauncherUpdateDownloadUrl> DownloadUrls)
        ValidateManifestAndSelectAsset(
            RemoteUpdateManifestDto manifest,
            string expectedChannel,
            string sourceName)
    {
        if (manifest.SchemaVersion != SupportedSchemaVersion
            || !string.Equals(manifest.AppId?.Trim(), "BlockHelm-Launcher", StringComparison.Ordinal)
            || !string.Equals(manifest.Channel?.Trim(), expectedChannel, StringComparison.OrdinalIgnoreCase)
            || manifest.VersionCode <= 0
            || string.IsNullOrWhiteSpace(manifest.VersionName)
            || manifest.Assets is not { Count: > 0 })
        {
            throw SafeExceptionLog.Describe(
                new UpdateSecurityException("The update manifest metadata is invalid."),
                "ComponentValidation",
                ("Reason", "The update manifest metadata is invalid."));
        }

        var matchedAsset = manifest.Assets.FirstOrDefault(MatchesRuntimeEnvironment);
        if (matchedAsset is null)
            return (null, []);

        var trimmedFileName = matchedAsset.FileName?.Trim();
        if (matchedAsset.Size <= 0
            || !IsHex64(matchedAsset.Sha256)
            || string.IsNullOrWhiteSpace(trimmedFileName)
            || trimmedFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || !string.Equals(Path.GetFileName(trimmedFileName), trimmedFileName, StringComparison.Ordinal)
            || !trimmedFileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmedFileName, ".exe", StringComparison.OrdinalIgnoreCase)
            || matchedAsset.Urls is not { Count: > 0 })
        {
            throw SafeExceptionLog.Describe(
                new UpdateSecurityException("The update executable metadata is invalid."),
                "ComponentValidation",
                ("Reason", "The update executable metadata is invalid."));
        }

        var validUrls = new List<LauncherUpdateDownloadUrl>(matchedAsset.Urls.Count);
        foreach (var url in matchedAsset.Urls)
        {
            if (url is null || string.IsNullOrWhiteSpace(url.Name) || string.IsNullOrWhiteSpace(url.Url))
            {
                logger?.LogWarning(
                    "Skipping invalid launcher update download URL entry. Source={Source} UrlName={UrlName}",
                    sourceName,
                    string.IsNullOrWhiteSpace(url?.Name) ? "<missing>" : url.Name.Trim());
                continue;
            }

            var trimmedUrl = url.Url.Trim();
            if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri))
            {
                logger?.LogWarning(
                    "Skipping malformed launcher update download URL. Source={Source} UrlName={UrlName}",
                    sourceName,
                    url.Name.Trim());
                continue;
            }

            try
            {
                OfficialUpdateHttp.ValidateInitialUri(uri, OfficialUpdateUriKind.Executable);
            }
            catch (UpdateSecurityException)
            {
                logger?.LogWarning(
                    "Skipping non-HTTPS launcher update download URL. Source={Source} UrlName={UrlName} Scheme={Scheme}",
                    sourceName,
                    url.Name.Trim(),
                    uri.Scheme);
                continue;
            }

            validUrls.Add(new LauncherUpdateDownloadUrl(url.Name.Trim(), trimmedUrl, url.Priority));
        }

        if (validUrls.Count == 0)
        {
            throw SafeExceptionLog.Describe(
                new UpdateSecurityException("The update executable does not contain any valid HTTPS download URLs."),
                "ComponentValidation",
                ("Reason", "The update executable does not contain any valid HTTPS download URLs."));
        }

        return (matchedAsset, validUrls.OrderBy(url => url.Priority).ToArray());
    }

    private bool MatchesRuntimeEnvironment(RemoteUpdateAssetDto? asset) =>
        asset is not null
        && string.Equals(asset.Platform?.Trim(), runtimeEnvironment.Platform, StringComparison.OrdinalIgnoreCase)
        && string.Equals(asset.Arch?.Trim(), runtimeEnvironment.Arch, StringComparison.OrdinalIgnoreCase)
        && string.Equals(asset.Deployment?.Trim(), runtimeEnvironment.Deployment, StringComparison.OrdinalIgnoreCase)
        && string.Equals(asset.PackageType?.Trim(), runtimeEnvironment.PackageType, StringComparison.OrdinalIgnoreCase);

    private static string ResolveReleasePageUrl(string? releasePageUrl)
    {
        if (string.IsNullOrWhiteSpace(releasePageUrl))
            return LauncherProjectLinks.GitHubReleasesUrl;
        var trimmed = releasePageUrl.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return trimmed;
        }

        return LauncherProjectLinks.GitHubReleasesUrl;
    }

    private static bool IsHex64(string? value) => value?.Trim() is { Length: 64 } text && text.All(Uri.IsHexDigit);

    private static void EnsureDefaultHeaders(HttpClient client)
    {
        LauncherHttpUserAgent.Apply(client);
        if (!client.DefaultRequestHeaders.Accept.Any(header => header.MediaType == "application/json"))
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public static bool TryCalculateVersionCode(string? value, out int versionCode)
    {
        versionCode = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim();
        if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase)) text = text[1..];
        var metadataIndex = text.IndexOf('+');
        if (metadataIndex >= 0) text = text[..metadataIndex];
        var betaRevision = 99;
        var preReleaseIndex = text.IndexOf('-');
        if (preReleaseIndex >= 0)
        {
            var preRelease = text[(preReleaseIndex + 1)..];
            text = text[..preReleaseIndex];
            if (!preRelease.StartsWith("beta.", StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(preRelease[5..], out betaRevision)
                || betaRevision is <= 0 or > 98) return false;
        }
        var segments = text.Split('.');
        var patch = 0;
        if (segments.Length is < 2 or > 3
            || !int.TryParse(segments[0], out var major)
            || !int.TryParse(segments[1], out var minor)
            || (segments.Length == 3 && !int.TryParse(segments[2], out patch))) return false;
        if (major is < 0 or > 99 || minor is < 0 or > 99 || patch is < 0 or > 99) return false;
        versionCode = major * 1_000_000 + minor * 10_000 + patch * 100 + betaRevision;
        return true;
    }

    internal sealed class RemoteUpdateManifestDto
    {
        [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; }
        [JsonPropertyName("appId")] public string? AppId { get; init; }
        [JsonPropertyName("channel")] public string? Channel { get; init; }
        [JsonPropertyName("versionName")] public string VersionName { get; init; } = string.Empty;
        [JsonPropertyName("versionCode")] public int VersionCode { get; init; }
        [JsonPropertyName("publishedAt")] public DateTimeOffset? PublishedAt { get; init; }
        [JsonPropertyName("mandatory")] public bool Mandatory { get; init; }
        [JsonPropertyName("minSupportedVersionCode")] public int MinSupportedVersionCode { get; init; }
        [JsonPropertyName("releasePageUrl")] public string? ReleasePageUrl { get; init; }
        [JsonPropertyName("releaseNotes")] public string? ReleaseNotes { get; init; }
        [JsonPropertyName("assets")] public List<RemoteUpdateAssetDto> Assets { get; init; } = [];
    }

    internal sealed class RemoteUpdateAssetDto
    {
        [JsonPropertyName("platform")] public string? Platform { get; init; }
        [JsonPropertyName("arch")] public string? Arch { get; init; }
        [JsonPropertyName("deployment")] public string? Deployment { get; init; }
        [JsonPropertyName("packageType")] public string? PackageType { get; init; }
        [JsonPropertyName("fileName")] public string FileName { get; init; } = string.Empty;
        [JsonPropertyName("size")] public long Size { get; init; }
        [JsonPropertyName("sha256")] public string Sha256 { get; init; } = string.Empty;
        [JsonPropertyName("urls")] public List<RemoteUpdateUrlDto> Urls { get; init; } = [];
    }

    internal sealed class RemoteUpdateUrlDto
    {
        [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
        [JsonPropertyName("url")] public string Url { get; init; } = string.Empty;
        [JsonPropertyName("priority")] public int Priority { get; init; }
    }

    private enum ManifestSourceStatus { Valid, Unavailable, Invalid }
    private sealed record ManifestSourceResult(
        LauncherUpdateManifestSource Source,
        ManifestSourceStatus Status,
        RemoteUpdateManifestDto? Manifest,
        RemoteUpdateAssetDto? MatchedAsset,
        IReadOnlyList<LauncherUpdateDownloadUrl> DownloadUrls,
        string? FailureReason)
    {
        public static ManifestSourceResult Valid(
            LauncherUpdateManifestSource source,
            RemoteUpdateManifestDto manifest,
            RemoteUpdateAssetDto? matchedAsset,
            IReadOnlyList<LauncherUpdateDownloadUrl> downloadUrls) =>
            new(source, ManifestSourceStatus.Valid, manifest, matchedAsset, downloadUrls, null);
        public static ManifestSourceResult Unavailable(LauncherUpdateManifestSource source, string reason) =>
            new(source, ManifestSourceStatus.Unavailable, null, null, [], reason);
        public static ManifestSourceResult Invalid(LauncherUpdateManifestSource source, string reason) =>
            new(source, ManifestSourceStatus.Invalid, null, null, [], reason);
    }
}

public sealed record LauncherUpdateRuntimeEnvironment(
    string Platform,
    string Arch,
    string Deployment,
    string PackageType = "exe")
{
    public static LauncherUpdateRuntimeEnvironment Current => Detect(Assembly.GetEntryAssembly());

    public static LauncherUpdateRuntimeEnvironment Detect(Assembly? entryAssembly)
    {
        var platform = OperatingSystem.IsWindows()
            ? "windows"
            : OperatingSystem.IsLinux()
                ? "linux"
                : OperatingSystem.IsMacOS()
                    ? "macos"
                    : "unknown";
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
        };
        var deployment = entryAssembly?
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => string.Equals(attribute.Key, "DeploymentMode", StringComparison.OrdinalIgnoreCase))
            ?.Value
            ?.Trim();
        if (string.IsNullOrWhiteSpace(deployment))
            deployment = "framework-dependent";
        return new LauncherUpdateRuntimeEnvironment(platform, arch, deployment.ToLowerInvariant(), "exe");
    }
}

public sealed record LauncherUpdateManifestSource(string Name, string UrlTemplate, int Priority)
{
    public static IReadOnlyList<LauncherUpdateManifestSource> DefaultSources { get; } =
    [
        new("gitee", LauncherProjectLinks.GiteeUpdateManifestV2UrlTemplate, 1),
        new("github", LauncherProjectLinks.GitHubUpdateManifestV2UrlTemplate, 2)
    ];

    public string CreateManifestUrl(string channel) => string.Format(
        System.Globalization.CultureInfo.InvariantCulture, UrlTemplate, channel);
}
