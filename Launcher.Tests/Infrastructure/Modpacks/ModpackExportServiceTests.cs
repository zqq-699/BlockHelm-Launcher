/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Infrastructure.CurseForge;
using Launcher.Infrastructure.Modpacks;

namespace Launcher.Tests.Infrastructure.Modpacks;

public sealed class ModpackExportServiceTests : IDisposable
{
    private readonly string tempRoot = Path.Combine(Path.GetTempPath(), $"bhl-export-e2e-{Guid.NewGuid():N}");

    [Fact]
    public async Task ModrinthSelectedPathsExportMatchesHostedModsWritesSelectedOverridesBlocksCredentialsAndSkipsMissing()
    {
        var instanceDir = Path.Combine(tempRoot, "BetterMC");
        var outputDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(Path.Combine(instanceDir, "mods"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "config", "aether"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "config", "accountsx"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "kubejs", "server_scripts"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "shaderpacks"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "essential"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "BHL"));
        Directory.CreateDirectory(outputDir);

        var hostedModBytes = Encoding.UTF8.GetBytes("hosted-mod-jar-binary");
        var hostedSha1 = Convert.ToHexString(SHA1.HashData(hostedModBytes)).ToLowerInvariant();
        var hostedSha512 = Convert.ToHexString(SHA512.HashData(hostedModBytes)).ToLowerInvariant();

        await File.WriteAllBytesAsync(Path.Combine(instanceDir, "mods", "hosted.jar"), hostedModBytes);
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "mods", "custom.jar"), "local-only-mod");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "mods", "off.jar.disabled"), "disabled-mod");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "aether", "client.toml"), "enabled=true");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "unselected.toml"), "do-not-export");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "kubejs", "server_scripts", "recipes.js"), "// recipe");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "shaderpacks", "pack.zip.txt"), "shadow=high");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "options.txt"), "fov:70");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "launcher_accounts.json"), "secret-token");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "essential", "microsoft_accounts.json"), "secret-ms");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "accountsx", "token.json"), "secret-ax");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "BHL", "instance-settings.json"), "{}");

        var modrinthHandler = new StubHttpMessageHandler(_ =>
        {
            var payload = new Dictionary<string, object>
            {
                [hostedSha1] = new
                {
                    files = new[]
                    {
                        new
                        {
                            url = "https://cdn.modrinth.com/data/abc/versions/1/hosted.jar",
                            primary = true,
                            size = hostedModBytes.Length,
                            hashes = new { sha1 = hostedSha1, sha512 = hostedSha512 }
                        }
                    }
                }
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
        });

        var exporter = CreateExporter(modrinthHandler: modrinthHandler);
        var outputPath = Path.Combine(outputDir, "BetterMC.mrpack");
        var instance = CreateInstance(instanceDir, "BetterMC");

        var result = await exporter.ExportAsync(new ModpackExportRequest(
            instance,
            ModpackExportKind.Modrinth,
            "BetterMC Pack",
            "Author",
            "1.2.0",
            outputPath,
            IncludeMods: false,
            IncludeDisabledMods: false,
            IncludeResourcePacks: false,
            IncludeShaderPacks: false,
            IncludeConfig: false,
            SelectedRelativePaths:
            [
                "mods/hosted.jar",
                "mods/custom.jar",
                "mods/off.jar.disabled",
                "config/aether/client.toml",
                "kubejs/server_scripts/recipes.js",
                "shaderpacks/pack.zip.txt",
                "options.txt",
                "config/deleted-before-export.toml",
                "launcher_accounts.json",
                "essential/microsoft_accounts.json",
                "config/accountsx/token.json",
                "BHL/instance-settings.json",
                "../outside.txt"
            ],
            Description: "  Custom Modrinth pack summary  "));

        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.ManifestFileCount);
        Assert.Equal(6, result.OverrideFileCount);
        Assert.Equal(1, result.SkippedMissingFileCount);
        Assert.True(File.Exists(outputPath));

        using var archive = ZipFile.OpenRead(outputPath);
        var entryNames = archive.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(
            [
                "modrinth.index.json",
                "overrides/config/aether/client.toml",
                "overrides/kubejs/server_scripts/recipes.js",
                "overrides/mods/custom.jar",
                "overrides/mods/off.jar.disabled",
                "overrides/options.txt",
                "overrides/shaderpacks/pack.zip.txt"
            ],
            entryNames);

        using var manifestDoc = JsonDocument.Parse(archive.GetEntry("modrinth.index.json")!.Open());
        Assert.Equal("Custom Modrinth pack summary", manifestDoc.RootElement.GetProperty("summary").GetString());
        var files = manifestDoc.RootElement.GetProperty("files");
        Assert.Equal(1, files.GetArrayLength());
        Assert.Equal("mods/hosted.jar", files[0].GetProperty("path").GetString());
        Assert.Equal(hostedSha1, files[0].GetProperty("hashes").GetProperty("sha1").GetString());
        Assert.False(files[0].TryGetProperty("env", out _));
    }

    [Fact]
    public async Task CurseForgeSelectedPathsExportMatchesFingerprintsAndAllowsOverrideOnlyWithoutApiKey()
    {
        var instanceDir = Path.Combine(tempRoot, "ForgePack");
        var outputDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(Path.Combine(instanceDir, "mods"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "config"));
        Directory.CreateDirectory(outputDir);

        var hostedPath = Path.Combine(instanceDir, "mods", "hosted.jar");
        await File.WriteAllTextAsync(hostedPath, "curseforge-hosted-mod-content");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "mods", "disabled.jar.disabled"), "disabled");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "selected.toml"), "ok=true");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "unselected.toml"), "skip=true");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "options.txt"), "lang:zh_cn");

        var expectedFingerprint = await CurseForgeFingerprintUtility.ComputeFileFingerprintAsync(hostedPath);
        var cfHandler = new StubHttpMessageHandler(_ =>
        {
            var payload = new
            {
                data = new
                {
                    exactMatches = new[]
                    {
                        new
                        {
                            id = 123456L,
                            file = new
                            {
                                id = 654321L,
                                modId = 123456L,
                                fileFingerprint = expectedFingerprint
                            }
                        }
                    }
                }
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
        });

        var exporter = CreateExporter(curseForgeHandler: cfHandler, apiKey: "test-api-key");
        var outputPath = Path.Combine(outputDir, "ForgePack.zip");
        var instance = CreateInstance(instanceDir, "ForgePack", LoaderKind.NeoForge, "21.1.77");

        var result = await exporter.ExportAsync(new ModpackExportRequest(
            instance,
            ModpackExportKind.CurseForge,
            "ForgePack",
            "Quan",
            "1.0.0",
            outputPath,
            false, false, false, false, false,
            SelectedRelativePaths:
            [
                "mods/hosted.jar",
                "mods/disabled.jar.disabled",
                "config/selected.toml",
                "options.txt"
            ]));

        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.ManifestFileCount);
        Assert.Equal(3, result.OverrideFileCount);
        Assert.Equal(0, result.SkippedMissingFileCount);

        using (var archive = ZipFile.OpenRead(outputPath))
        {
            var entryNames = archive.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(
                [
                    "manifest.json",
                    "overrides/config/selected.toml",
                    "overrides/mods/disabled.jar.disabled",
                    "overrides/options.txt"
                ],
                entryNames);

            using var manifestDoc = JsonDocument.Parse(archive.GetEntry("manifest.json")!.Open());
            var files = manifestDoc.RootElement.GetProperty("files");
            Assert.Equal(1, files.GetArrayLength());
            Assert.Equal(123456L, files[0].GetProperty("projectID").GetInt64());
            Assert.Equal(654321L, files[0].GetProperty("fileID").GetInt64());
        }

        // 仅导出配置文件（无平台可哈希资源）时，即便缺少 CurseForge API Key 也应成功导出。
        var overrideOnlyExporter = CreateExporter(apiKey: null);
        var overrideOnlyPath = Path.Combine(outputDir, "OverrideOnly.zip");
        var overrideOnlyResult = await overrideOnlyExporter.ExportAsync(new ModpackExportRequest(
            instance,
            ModpackExportKind.CurseForge,
            "OverrideOnly",
            "Quan",
            "1.0.0",
            overrideOnlyPath,
            false, false, false, false, false,
            SelectedRelativePaths: ["config/selected.toml", "options.txt"]));

        Assert.True(overrideOnlyResult.IsSuccess);
        Assert.Equal(0, overrideOnlyResult.ManifestFileCount);
        Assert.Equal(2, overrideOnlyResult.OverrideFileCount);
    }

    [Fact]
    public async Task ExportFailsWithNoSelectedFilesWhenAllSelectedFilesAreMissingOrEmpty()
    {
        var instanceDir = Path.Combine(tempRoot, "EmptySelected");
        var outputDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(instanceDir);
        Directory.CreateDirectory(outputDir);

        var exporter = CreateExporter();
        var instance = CreateInstance(instanceDir, "EmptySelected");
        var outputPath = Path.Combine(outputDir, "empty.mrpack");

        var emptyResult = await exporter.ExportAsync(new ModpackExportRequest(
            instance,
            ModpackExportKind.Modrinth,
            "Empty",
            "Quan",
            "1.0.0",
            outputPath,
            false, false, false, false, false,
            SelectedRelativePaths: []));

        Assert.False(emptyResult.IsSuccess);
        Assert.Equal(ModpackExportFailureReason.NoSelectedFiles, emptyResult.FailureReason);
        Assert.False(File.Exists(outputPath));

        var missingOnlyResult = await exporter.ExportAsync(new ModpackExportRequest(
            instance,
            ModpackExportKind.Modrinth,
            "MissingOnly",
            "Quan",
            "1.0.0",
            outputPath,
            false, false, false, false, false,
            SelectedRelativePaths: ["config/gone.toml"]));

        Assert.False(missingOnlyResult.IsSuccess);
        Assert.Equal(ModpackExportFailureReason.NoSelectedFiles, missingOnlyResult.FailureReason);
        Assert.Equal(1, missingOnlyResult.SkippedMissingFileCount);
        Assert.False(File.Exists(outputPath));
    }

    [Fact]
    public async Task ExportReportsOrderedStagesAndCleansUpTempArchiveWhenCanceled()
    {
        var instanceDir = Path.Combine(tempRoot, "ProgressPack");
        var outputDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(Path.Combine(instanceDir, "mods"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "config"));
        Directory.CreateDirectory(outputDir);

        var modBytes = Encoding.UTF8.GetBytes("progress-mod-jar");
        var modSha1 = Convert.ToHexString(SHA1.HashData(modBytes)).ToLowerInvariant();
        var modSha512 = Convert.ToHexString(SHA512.HashData(modBytes)).ToLowerInvariant();
        await File.WriteAllBytesAsync(Path.Combine(instanceDir, "mods", "demo.jar"), modBytes);
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "demo.toml"), "enabled=true");

        var modrinthHandler = new StubHttpMessageHandler(_ =>
        {
            var payload = new Dictionary<string, object>
            {
                [modSha1] = new
                {
                    files = new[]
                    {
                        new
                        {
                            url = "https://cdn.modrinth.com/data/demo/versions/1/demo.jar",
                            primary = true,
                            size = modBytes.Length,
                            hashes = new { sha1 = modSha1, sha512 = modSha512 }
                        }
                    }
                }
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
        });

        var exporter = CreateExporter(modrinthHandler: modrinthHandler);
        var instance = CreateInstance(instanceDir, "ProgressPack");
        var outputPath = Path.Combine(outputDir, "ProgressPack.mrpack");
        var reports = new List<LauncherProgress>();
        var progress = new SyncProgress(reports.Add);

        var result = await exporter.ExportAsync(
            new ModpackExportRequest(
                instance,
                ModpackExportKind.Modrinth,
                "ProgressPack",
                "Quan",
                "1.0.0",
                outputPath,
                false, false, false, false, false,
                SelectedRelativePaths: ["mods/demo.jar", "config/demo.toml"]),
            progress);

        Assert.True(result.IsSuccess);
        var distinctStages = reports.Select(report => report.Stage).Distinct().ToArray();
        Assert.Equal(
            [
                ExportProgressStages.Preparing,
                ExportProgressStages.CollectingFiles,
                ExportProgressStages.HashingFiles,
                ExportProgressStages.ResolvingOnlineFiles,
                ExportProgressStages.WritingArchive,
                ExportProgressStages.FinalizingArchive
            ],
            distinctStages);

        double previousPercent = -1;
        foreach (var report in reports)
        {
            Assert.NotNull(report.Percent);
            Assert.InRange(report.Percent!.Value, 0, 99);
            Assert.True(report.Percent.Value >= previousPercent);
            previousPercent = report.Percent.Value;
        }

        // 在写入归档阶段取消导出时，应立即中止且不留下最终文件或 .tmp 临时文件。
        var canceledOutputPath = Path.Combine(outputDir, "Canceled.mrpack");
        using var cancellation = new CancellationTokenSource();
        var cancelingProgress = new SyncProgress(report =>
        {
            if (report.Stage == ExportProgressStages.WritingArchive)
                cancellation.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exporter.ExportAsync(
            new ModpackExportRequest(
                instance,
                ModpackExportKind.Modrinth,
                "Canceled",
                "Quan",
                "1.0.0",
                canceledOutputPath,
                false, false, false, false, false,
                SelectedRelativePaths: ["mods/demo.jar", "config/demo.toml"]),
            cancelingProgress,
            cancellation.Token));

        Assert.False(File.Exists(canceledOutputPath));
        Assert.Empty(Directory.EnumerateFiles(outputDir, "*.tmp"));
    }

    [Fact]
    public async Task ExportHoldsActivityLeaseThatBlocksConcurrentDeleteUntilFinished()
    {
        var instanceDir = Path.Combine(tempRoot, "LockedPack");
        var outputDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(Path.Combine(instanceDir, "config"));
        Directory.CreateDirectory(outputDir);
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "demo.toml"), "enabled=true");

        var activityCoordinator = new InstanceActivityCoordinator();
        var exporter = CreateExporter(activityCoordinator: activityCoordinator);
        var instance = CreateInstance(instanceDir, "LockedPack");
        var outputPath = Path.Combine(outputDir, "LockedPack.mrpack");

        var enteredExport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseExport = new ManualResetEventSlim(false);
        var progress = new SyncProgress(report =>
        {
            if (report.Stage == ExportProgressStages.CollectingFiles)
            {
                enteredExport.TrySetResult();
                releaseExport.Wait(TimeSpan.FromSeconds(5));
            }
        });

        var exportTask = exporter.ExportAsync(
            new ModpackExportRequest(
                instance,
                ModpackExportKind.Modrinth,
                "LockedPack",
                "Quan",
                "1.0.0",
                outputPath,
                false, false, false, false, false,
                SelectedRelativePaths: ["config/demo.toml"]),
            progress);

        await enteredExport.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(activityCoordinator.IsExporting(instanceDir));
        var busyException = Assert.Throws<InstanceBusyException>(() => activityCoordinator.EnterDelete(instanceDir));
        Assert.Equal(InstanceBusyReason.Exporting, busyException.Reason);

        releaseExport.Set();
        var result = await exportTask;

        Assert.True(result.IsSuccess);
        Assert.False(activityCoordinator.IsExporting(instanceDir));
        using var deleteLease = activityCoordinator.EnterDelete(instanceDir);
    }

    [Theory]
    [InlineData(ModpackExportKind.Modrinth, "modrinth.index.json", "offline.mrpack")]
    [InlineData(ModpackExportKind.CurseForge, "manifest.json", "offline.zip")]
    public async Task BundleAllFilesLocallySkipsOnlineLookupsAndPacksAllSelectedFilesIntoOverrides(
        ModpackExportKind kind,
        string manifestEntryName,
        string archiveFileName)
    {
        var instanceDir = Path.Combine(tempRoot, $"Offline-{kind}");
        var outputDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(Path.Combine(instanceDir, "mods"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "resourcepacks"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "config"));
        Directory.CreateDirectory(outputDir);

        await File.WriteAllTextAsync(Path.Combine(instanceDir, "mods", "example.jar"), "mod-binary");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "resourcepacks", "pack.zip"), "rp-binary");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "demo.toml"), "ok=true");

        var networkRequests = 0;
        var failingHandler = new StubHttpMessageHandler(_ =>
        {
            networkRequests++;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        // 无 CurseForge API Key 且任何网络请求都会失败，全部本地打包应完全离线成功。
        var exporter = CreateExporter(
            curseForgeHandler: failingHandler,
            modrinthHandler: failingHandler,
            apiKey: null);
        var instance = CreateInstance(instanceDir, $"Offline-{kind}");
        var outputPath = Path.Combine(outputDir, archiveFileName);

        var result = await exporter.ExportAsync(new ModpackExportRequest(
            instance,
            kind,
            "Offline Pack",
            "Quan",
            "1.0.0",
            outputPath,
            false, false, false, false, false,
            SelectedRelativePaths:
            [
                "mods/example.jar",
                "resourcepacks/pack.zip",
                "config/demo.toml"
            ],
            BundleAllFilesLocally: true));

        Assert.True(result.IsSuccess);
        Assert.Equal(0, networkRequests);
        Assert.Equal(0, result.ManifestFileCount);
        Assert.Equal(3, result.OverrideFileCount);

        using var archive = ZipFile.OpenRead(outputPath);
        var entryNames = archive.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(
            [
                manifestEntryName,
                "overrides/config/demo.toml",
                "overrides/mods/example.jar",
                "overrides/resourcepacks/pack.zip"
            ],
            entryNames);

        using var manifestDoc = JsonDocument.Parse(archive.GetEntry(manifestEntryName)!.Open());
        Assert.Equal(0, manifestDoc.RootElement.GetProperty("files").GetArrayLength());
    }

    [Theory]
    [InlineData(ModpackExportKind.Modrinth, "vanished.mrpack", "{}")]
    [InlineData(ModpackExportKind.CurseForge, "vanished.zip", "{\"data\":{\"exactMatches\":[]}}")]
    public async Task SelectedPathsExportReturnsNoSelectedFilesAndWritesNoArchiveWhenAllFilesVanishMidExport(
        ModpackExportKind kind,
        string archiveFileName,
        string emptyApiResponseJson)
    {
        var instanceDir = Path.Combine(tempRoot, $"Vanish-{kind}");
        var outputDir = Path.Combine(tempRoot, $"out-vanish-{kind}");
        Directory.CreateDirectory(Path.Combine(instanceDir, "mods"));
        Directory.CreateDirectory(outputDir);

        var modPath = Path.Combine(instanceDir, "mods", "ephemeral.jar");
        await File.WriteAllTextAsync(modPath, "vanishing-mod-content");

        var deleteDuringLookupHandler = new StubHttpMessageHandler(_ =>
        {
            // 模拟文件在收集与哈希之后、写入归档之前被删除。
            if (File.Exists(modPath))
                File.Delete(modPath);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(emptyApiResponseJson, Encoding.UTF8, "application/json")
            };
        });

        var exporter = CreateExporter(
            curseForgeHandler: deleteDuringLookupHandler,
            modrinthHandler: deleteDuringLookupHandler,
            apiKey: "test-api-key");
        var instance = CreateInstance(instanceDir, $"Vanish-{kind}");
        var outputPath = Path.Combine(outputDir, archiveFileName);

        var result = await exporter.ExportAsync(new ModpackExportRequest(
            instance,
            kind,
            "Vanish Pack",
            "Quan",
            "1.0.0",
            outputPath,
            false, false, false, false, false,
            SelectedRelativePaths: ["mods/ephemeral.jar"]));

        Assert.False(result.IsSuccess);
        Assert.Equal(ModpackExportFailureReason.NoSelectedFiles, result.FailureReason);
        Assert.Equal(1, result.SkippedMissingFileCount);
        Assert.False(File.Exists(outputPath));
        Assert.Empty(Directory.GetFiles(outputDir));
    }

    [Theory]
    [InlineData(ModpackExportKind.Modrinth, ModpackExportFailureReason.ModrinthApiFailed, "timeout.mrpack")]
    [InlineData(ModpackExportKind.CurseForge, ModpackExportFailureReason.CurseForgeApiFailed, "timeout.zip")]
    public async Task ExportMapsNonCallerHttpTimeoutToPlatformApiFailure(
        ModpackExportKind kind,
        ModpackExportFailureReason expectedFailure,
        string archiveFileName)
    {
        var instanceDir = Path.Combine(tempRoot, $"instance-timeout-{kind}");
        var outputDir = Path.Combine(tempRoot, $"output-timeout-{kind}");
        Directory.CreateDirectory(Path.Combine(instanceDir, "mods"));
        Directory.CreateDirectory(outputDir);
        await File.WriteAllBytesAsync(Path.Combine(instanceDir, "mods", "alpha.jar"), [1, 2, 3, 4]);

        var timeoutHandler = new StubHttpMessageHandler(_ => throw new TaskCanceledException("Simulated HTTP client timeout."));
        var cfClient = new CurseForgeApiClient(
            new HttpClient(timeoutHandler),
            limiter: null,
            logger: null,
            hostConcurrencyController: new Launcher.Infrastructure.Minecraft.DownloadHostConcurrencyController(),
            metadataDelayAsync: (_, _) => Task.CompletedTask);
        var mrClient = new ModrinthApiClient(new HttpClient(timeoutHandler));
        var exporter = new ModpackExportService(
            Stub<IModService>(),
            Stub<ILocalResourcePackService>(),
            Stub<ILocalShaderPackService>(),
            new StaticKeyResolver("test-api-key"),
            cfClient,
            mrClient);

        var result = await exporter.ExportAsync(new ModpackExportRequest(
            CreateInstance(instanceDir, $"Timeout-{kind}"),
            kind,
            "Timeout Pack",
            "Quan",
            "1.0.0",
            Path.Combine(outputDir, archiveFileName),
            false, false, false, false, false,
            SelectedRelativePaths: ["mods/alpha.jar"]));

        Assert.False(result.IsSuccess);
        Assert.Equal(expectedFailure, result.FailureReason);
    }

    private sealed class SyncProgress(Action<LauncherProgress> onReport) : IProgress<LauncherProgress>
    {
        public void Report(LauncherProgress value) => onReport(value);
    }

    public void Dispose()
    {
        if (Directory.Exists(tempRoot))
            Directory.Delete(tempRoot, recursive: true);
    }

    private static ModpackExportService CreateExporter(
        HttpMessageHandler? curseForgeHandler = null,
        HttpMessageHandler? modrinthHandler = null,
        string? apiKey = null,
        InstanceActivityCoordinator? activityCoordinator = null)
    {
        var cfClient = curseForgeHandler is null
            ? new CurseForgeApiClient(new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))))
            : new CurseForgeApiClient(new HttpClient(curseForgeHandler));
        var mrClient = modrinthHandler is null
            ? new ModrinthApiClient(new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))))
            : new ModrinthApiClient(new HttpClient(modrinthHandler));

        return new ModpackExportService(
            Stub<IModService>(),
            Stub<ILocalResourcePackService>(),
            Stub<ILocalShaderPackService>(),
            new StaticKeyResolver(apiKey),
            cfClient,
            mrClient,
            activityCoordinator: activityCoordinator);
    }

    private static GameInstance CreateInstance(
        string instanceDir,
        string name,
        LoaderKind loader = LoaderKind.Fabric,
        string loaderVersion = "0.16.10") => new()
    {
        Name = name,
        VersionName = name,
        MinecraftVersion = "1.21.1",
        Loader = loader,
        LoaderVersion = loaderVersion,
        InstanceDirectory = instanceDir
    };

    private static T Stub<T>() where T : class => DispatchProxy.Create<T, DefaultValueProxy>();

    private sealed class StaticKeyResolver(string? apiKey) : ICurseForgeApiKeyResolver
    {
        public Task<string?> TryResolveAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(apiKey);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private class DefaultValueProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null || targetMethod.ReturnType == typeof(void))
                return null;
            if (targetMethod.ReturnType == typeof(Task))
                return Task.CompletedTask;
            if (targetMethod.ReturnType.IsGenericType
                && targetMethod.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var resultType = targetMethod.ReturnType.GetGenericArguments()[0];
                var defaultResult = resultType.IsValueType ? Activator.CreateInstance(resultType) : null;
                return typeof(Task)
                    .GetMethod(nameof(Task.FromResult))!
                    .MakeGenericMethod(resultType)
                    .Invoke(null, [defaultResult]);
            }

            return targetMethod.ReturnType.IsValueType
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }
}
