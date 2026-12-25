/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.IO.Compression;
using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Collections.Concurrent;
using Launcher.Application.Services;
using Launcher.Infrastructure;
using Launcher.Infrastructure.CurseForge;
using Launcher.Infrastructure.Minecraft;
using Launcher.Infrastructure.Modpacks;
using Microsoft.Extensions.Logging;

namespace Launcher.Tests.Infrastructure.Modpacks;

public sealed class LocalModpackPackageServiceTests : TestTempDirectory
{
    [Theory]
    [InlineData("pack.mrpack", "modrinth.index.json", ModpackPackageKind.Modrinth, LoaderKind.Fabric)]
    [InlineData("pack.zip", "manifest.json", ModpackPackageKind.CurseForge, LoaderKind.NeoForge)]
    public async Task PrepareParsesSupportedPackage(
        string archiveFileName,
        string manifestName,
        ModpackPackageKind kind,
        LoaderKind loader)
    {
        var path = Path.Combine(TempRoot, archiveFileName);
        CreateArchive(path, archive => AddEntry(archive, manifestName, kind == ModpackPackageKind.Modrinth
            ? """{"name":"Demo","dependencies":{"minecraft":"1.20.1","fabric-loader":"0.16.10"},"files":[{"path":"mods/demo.jar","downloads":["https://download.test/demo.jar"],"hashes":{"sha1":"0000000000000000000000000000000000000000"},"fileSize":2048}]}"""
            : """{"name":"Demo","minecraft":{"version":"1.20.4","modLoaders":[{"id":"neoforge-20.4.237","primary":true}]},"files":[]}"""));

        var prepared = await CreateService().PrepareAsync(path);

        Assert.Equal(kind, prepared.PackageKind);
        Assert.Equal(loader, prepared.Loader);
        if (kind == ModpackPackageKind.Modrinth)
            Assert.Equal(2048L, Assert.Single(prepared.Files).FileSize);
        Assert.Equal("Demo", prepared.PackageName);
    }

    [Theory]
    [InlineData("pack.mrpack", "modrinth.index.json", true, "My Modpack")]
    [InlineData("fallback-pack.mrpack", "modrinth.index.json", true, "fallback-pack")]
    [InlineData("pack.zip", "manifest.json", false, "My CF Pack")]
    [InlineData("fallback-cf.zip", "manifest.json", false, "fallback-cf")]
    public async Task RecognizeReturnsManifestPackageNameOrArchiveStem(
        string archiveFileName,
        string manifestName,
        bool isModrinth,
        string expectedName)
    {
        var usesFallback = expectedName.StartsWith("fallback-", StringComparison.Ordinal);
        var manifestNameJson = usesFallback ? "\"\"" : $"\"{expectedName}\"";
        var path = Path.Combine(TempRoot, archiveFileName);
        CreateArchive(path, archive => AddEntry(archive, manifestName, isModrinth
            ? $$"""{"name":{{manifestNameJson}},"dependencies":{"minecraft":"1.20.1","fabric-loader":"0.16.10"},"files":[]}"""
            : $$"""{"name":{{manifestNameJson}},"minecraft":{"version":"1.20.4","modLoaders":[{"id":"neoforge-20.4.237","primary":true}]},"files":[]}"""));

        var result = await CreateService().RecognizeAsync(path);

        Assert.True(result.IsSuccess);
        Assert.Equal(expectedName, result.PackageName);
    }

    [Fact]
    public async Task PrepareRejectsPathTraversal()
    {
        var path = Path.Combine(TempRoot, "unsafe.mrpack");
        CreateArchive(path, archive =>
        {
            AddEntry(archive, "modrinth.index.json", """{"name":"Unsafe","dependencies":{"minecraft":"1.20.1"},"files":[]}""");
            AddEntry(archive, "overrides/../evil.txt", "bad");
        });

        var exception = await Assert.ThrowsAsync<ModpackImportException>(() => CreateService().PrepareAsync(path));

        Assert.Equal(ModpackImportFailureReason.InvalidManifest, exception.FailureReason);
        Assert.False(File.Exists(Path.Combine(TempRoot, "evil.txt")));
    }

    [Fact]
    public async Task PrepareRejectsCaseInsensitiveDuplicateOverrideTargets()
    {
        var path = Path.Combine(TempRoot, "duplicates.mrpack");
        CreateArchive(path, archive =>
        {
            AddEntry(archive, "modrinth.index.json", """{"name":"Duplicates","dependencies":{"minecraft":"1.20.1"},"files":[]}""");
            AddEntry(archive, "overrides/config/Settings.txt", "first");
            AddEntry(archive, "overrides/CONFIG/settings.txt", "second");
        });

        var exception = await Assert.ThrowsAsync<ModpackImportException>(() => CreateService().PrepareAsync(path));

        Assert.Equal(ModpackImportFailureReason.InvalidManifest, exception.FailureReason);
    }

    [Fact]
    public void OverrideExtractionBudgetRejectsMoreThanTwentyGiBWithSpecificReason()
    {
        Assert.Equal(20L * 1024 * 1024 * 1024, ModpackArchiveUtility.MaxOverrideTotalBytes);
        var budget = new ZipExtractionBudget(ModpackArchiveUtility.MaxOverrideTotalBytes);
        budget.Reserve(ModpackArchiveUtility.MaxOverrideTotalBytes);

        var exception = Assert.Throws<ModpackImportException>(() => budget.Reserve(1));

        Assert.Equal(ModpackImportFailureReason.ArchiveTooLarge, exception.FailureReason);
        Assert.Contains(
            $"LimitBytes={ModpackArchiveUtility.MaxOverrideTotalBytes}",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void OverrideExtractionBudgetRejectsOverflowingDeclaredSize()
    {
        var budget = new ZipExtractionBudget(ModpackArchiveUtility.MaxOverrideTotalBytes);
        budget.Reserve(1);
        var exception = Assert.Throws<ModpackImportException>(() => budget.Reserve(long.MaxValue));
        Assert.Equal(ModpackImportFailureReason.ArchiveTooLarge, exception.FailureReason);
        Assert.Equal(1, budget.ReservedBytes);
    }

    [Fact]
    public async Task PrepareAcceptsOverrideEntryLargerThanPreviousPerFileLimit()
    {
        var path = Path.Combine(TempRoot, "large-entry.mrpack");
        CreateArchive(path, archive =>
        {
            AddEntry(archive, "modrinth.index.json", """{"name":"Large","dependencies":{"minecraft":"1.20.1"},"files":[]}""");
            AddEntry(archive, "overrides/large.dat", "small test payload");
        });

        // Set the declared uncompressed length in the central directory without allocating a large file.
        var data = await File.ReadAllBytesAsync(path);
        var eocd = data.Length - 22;
        Assert.Equal(0x06054b50u, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(eocd, 4)));
        var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(eocd + 16, 4));
        var patched = false;
        while (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4)) == 0x02014b50u)
        {
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 28, 2));
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 30, 2));
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 32, 2));
            if (Encoding.UTF8.GetString(data, offset + 46, nameLength) == "overrides/large.dat")
            {
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 24, 4), 256u * 1024 * 1024 + 1);
                patched = true;
                break;
            }
            offset += 46 + nameLength + extraLength + commentLength;
        }
        Assert.True(patched);
        await File.WriteAllBytesAsync(path, data);

        using (var archive = ZipFile.OpenRead(path))
            Assert.Equal(256L * 1024 * 1024 + 1, archive.GetEntry("overrides/large.dat")!.Length);

        var prepared = await CreateService().PrepareAsync(path);
        Assert.True(prepared.HasOverrides);
    }

    [Fact]
    public async Task ActualExtractedBytesCannotExceedTotalBudget()
    {
        var path = Path.Combine(TempRoot, "budget.zip");
        CreateArchive(path, archive => AddEntry(archive, "overrides/data.txt", "123456"));
        using var archive = ZipFile.OpenRead(path);
        var budget = new ZipExtractionBudget(5);
        var exception = await Assert.ThrowsAsync<ModpackImportException>(() =>
            ModpackArchiveUtility.ExtractZipEntryAsync(archive.GetEntry("overrides/data.txt")!,
                Path.Combine(TempRoot, "target"), "data.txt", budget, CancellationToken.None));
        Assert.Equal(ModpackImportFailureReason.ArchiveTooLarge, exception.FailureReason);
        Assert.True(new FileInfo(Path.Combine(TempRoot, "target", "data.txt")).Length <= 5);
    }

    [Fact]
    public async Task PrepareRejectsDeclaredOverridesAboveTwentyGiBBeforeExtraction()
    {
        var path = Path.Combine(TempRoot, "oversized.mrpack");
        CreateArchive(path, archive =>
        {
            AddEntry(archive, "modrinth.index.json", """{"name":"Large","dependencies":{"minecraft":"1.20.1"},"files":[]}""");
            for (var index = 0; index < 80; index++)
                AddEntry(archive, $"overrides/{index}.dat", "x");
        });

        var data = await File.ReadAllBytesAsync(path);
        var eocd = data.Length - 22;
        Assert.Equal(0x06054b50u, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(eocd, 4)));
        var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(eocd + 16, 4));
        var patched = 0;
        while (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4)) == 0x02014b50u)
        {
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 28, 2));
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 30, 2));
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 32, 2));
            if (Encoding.UTF8.GetString(data, offset + 46, nameLength).StartsWith("overrides/", StringComparison.Ordinal))
            {
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 24, 4), 256u * 1024 * 1024 + 1);
                patched++;
            }
            offset += 46 + nameLength + extraLength + commentLength;
        }
        Assert.Equal(80, patched);
        await File.WriteAllBytesAsync(path, data);

        var exception = await Assert.ThrowsAsync<ModpackImportException>(() => CreateService().PrepareAsync(path));
        Assert.Equal(ModpackImportFailureReason.ArchiveTooLarge, exception.FailureReason);
    }

    [Fact]
    public async Task CopyOverridesValidatesCapacityBeforeExtractingContent()
    {
        var path = Path.Combine(TempRoot, "overrides.zip");
        CreateArchive(path, archive =>
        {
            AddEntry(
                archive,
                "manifest.json",
                """{"name":"Overrides","minecraft":{"version":"1.20.4","modLoaders":[]},"files":[]}""");
            AddEntry(archive, "overrides/config/example.txt", "content");
        });
        var service = CreateService();
        var prepared = await service.PrepareAsync(path);
        var instance = new GameInstance
        {
            Name = "Overrides",
            InstanceDirectory = Path.Combine(TempRoot, "instance")
        };

        await service.CopyOverridesAsync(prepared, instance, progress: null);

        Assert.Equal(
            "content",
            await File.ReadAllTextAsync(Path.Combine(instance.InstanceDirectory, "config", "example.txt")));
    }

    [Fact]
    public async Task InstallRejectsHashMismatchAndRemovesPartialFile()
    {
        var service = CreateService(new HttpClient(new FixedHandler("actual-bytes")));
        var instance = new GameInstance { Name = "Pack", InstanceDirectory = Path.Combine(TempRoot, "instance") };
        Directory.CreateDirectory(instance.InstanceDirectory);
        var prepared = new PreparedModpack
        {
            PackageKind = ModpackPackageKind.Modrinth,
            SourceArchivePath = Path.Combine(TempRoot, "pack.mrpack"),
            WorkingDirectory = Path.Combine(TempRoot, "work"),
            PackageName = "Pack",
            MinecraftVersion = "1.20.1",
            Loader = LoaderKind.Vanilla,
            Files = [new PreparedModpackDownload
            {
                FileName = "mod.jar",
                RelativePath = "mods/mod.jar",
                SourceUrl = "https://download.test/mod.jar",
                Sha1 = new string('0', 40)
            }]
        };
        Directory.CreateDirectory(prepared.WorkingDirectory);

        var progress = new ThreadSafeProgress();
        var exception = await Assert.ThrowsAsync<ModpackImportException>(() =>
            service.InstallContentAsync(prepared, instance, progress));

        Assert.Equal(ModpackImportFailureReason.HashMismatch, exception.FailureReason);
        Assert.Empty(Directory.EnumerateFiles(instance.InstanceDirectory, "*.download", SearchOption.AllDirectories));
        Assert.DoesNotContain(progress.Snapshot(), report => report.Percent == 100
            && report.Stage is ImportProgressStages.DownloadingPackFiles or ImportProgressStages.ProcessingPackFiles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReportsByteWeightedProgressBeforeAFileCompletes(bool hasDeclaredSize)
    {
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var http = new HttpClient(new ProgressDownloadHandler(uri => uri.AbsolutePath == "/large.jar"
            ? CreateDownloadResponse(new BodyGateStream(new byte[8], release.Task, bytesBeforeGate: 4, paused: paused), hasDeclaredSize ? null : 8)
            : CreateDownloadResponse(new BodyGateStream(new byte[2], release.Task), 2)));
        var prepared = new PreparedModpack
        {
            PackageKind = ModpackPackageKind.Modrinth,
            Files =
            [
                new PreparedModpackDownload { RelativePath = "mods/large.jar", SourceUrl = "https://download.test/large.jar", FileSize = hasDeclaredSize ? 8 : null },
                new PreparedModpackDownload { RelativePath = "mods/small.jar", SourceUrl = "https://download.test/small.jar", FileSize = 2 }
            ]
        };
        var progress = new ThreadSafeProgress();
        var instance = new GameInstance { InstanceDirectory = Path.Combine(TempRoot, "instance") };
        var download = CreateService(http).DownloadFilesAsync(prepared, instance, progress, timeout.Token);
        try
        {
            await paused.Task.WaitAsync(timeout.Token);

            Assert.Contains(progress.Snapshot(), report => report.Stage == ImportProgressStages.DownloadingPackFiles && report.Percent == 40);
            Assert.False(File.Exists(Path.Combine(instance.InstanceDirectory, "mods", "large.jar")));
        }
        finally
        {
            release.TrySetResult();
            await download;
        }

        Assert.Equal(100, progress.Snapshot().Last().Percent);
    }

    [Fact]
    public async Task RestartedTransferDoesNotCountBytesFromTheDiscardedAttempt()
    {
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startParallelFile = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parallelFilePaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var requests = 0;
        using var http = new HttpClient(new ProgressDownloadHandler(uri => CreateDownloadResponse(
            uri.AbsolutePath == "/parallel.jar"
                ? new BodyGateStream(new byte[8], release.Task, bytesBeforeGate: 4, paused: parallelFilePaused, start: startParallelFile.Task)
                : Interlocked.Increment(ref requests) == 1
                ? new MemoryStream(new byte[4])
                : new BodyGateStream(new byte[8], release.Task, bytesBeforeGate: 2, paused: paused), 8)));
        var prepared = new PreparedModpack
        {
            PackageKind = ModpackPackageKind.Modrinth,
            Files =
            [
                new PreparedModpackDownload { RelativePath = "mods/retry.jar", SourceUrl = "https://retry.test/mod.jar", FileSize = 8 },
                new PreparedModpackDownload { RelativePath = "mods/parallel.jar", SourceUrl = "https://download.test/parallel.jar", FileSize = 8 }
            ]
        };
        var progress = new ThreadSafeProgress();
        var instance = new GameInstance { InstanceDirectory = Path.Combine(TempRoot, "instance") };
        var download = CreateService(http).DownloadFilesAsync(prepared, instance, progress, timeout.Token);
        try
        {
            await paused.Task.WaitAsync(timeout.Token);

            Assert.Equal(25, progress.Snapshot().Last(report => report.Stage == ImportProgressStages.DownloadingPackFiles).Percent);

            startParallelFile.TrySetResult();
            await parallelFilePaused.Task.WaitAsync(timeout.Token);

            var transfers = progress.Snapshot().Where(report => report.Stage == ImportProgressStages.DownloadingPackFiles);
            Assert.Equal(37, transfers.Max(report => report.Percent));
            Assert.Equal(37, transfers.Last().Percent);
        }
        finally
        {
            startParallelFile.TrySetResult();
            release.TrySetResult();
            await download;
        }

        Assert.Equal(100, progress.Snapshot().Last().Percent);
    }

    [Fact]
    public async Task CurseForgeMetadataFailureStopsInstallationInsteadOfCreatingManualDownloads()
    {
        var service = CreateService(new HttpClient(new FailingCurseForgeResolutionHandler()), apiKey: "test-key");
        var instance = new GameInstance { Name = "Pack", InstanceDirectory = Path.Combine(TempRoot, "instance") };
        var prepared = CreateCurseForgePreparedModpack();
        var progress = new ThreadSafeProgress();

        await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            service.DownloadFilesAsync(prepared, instance, progress));

        Assert.DoesNotContain(
            progress.Snapshot(),
            report => report.Stage == ImportProgressStages.DownloadingPackFiles);
        Assert.False(File.Exists(Path.Combine(instance.InstanceDirectory, "mods", "first.jar")));
    }

    [Fact]
    public async Task CurseForgeImportRoutesModsResourcePacksAndShaderPacksToTargetDirectories()
    {
        var projectLookupCount = 0;
        var handler = new DelegateHttpMessageHandler(request =>
        {
            var uri = request.RequestUri!;
            if (string.Equals(uri.Host, "api.curseforge.com", StringComparison.OrdinalIgnoreCase))
            {
                var path = uri.AbsolutePath;
                if (path.EndsWith("/download-url", StringComparison.Ordinal))
                {
                    var fileName = path switch
                    {
                        "/v1/mods/1/files/101/download-url" => "example.jar",
                        "/v1/mods/2/files/202/download-url" => "textures.zip",
                        "/v1/mods/3/files/303/download-url" => "complementary.zip",
                        "/v1/mods/4/files/404/download-url" => "fallback-shader.zip",
                        "/v1/mods/5/files/505/download-url" => "fallback-pack.zip",
                        _ => "unknown.jar"
                    };
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$"""{"data":"https://download.example/{{fileName}}"}""", Encoding.UTF8, "application/json")
                    };
                }

                if (path.Contains("/files/", StringComparison.Ordinal))
                {
                    var json = path switch
                    {
                        "/v1/mods/1/files/101" => """{"data":{"displayName":"Example Mod","fileName":"example.jar","hashes":[],"modules":[{"name":"META-INF"}]}}""",
                        "/v1/mods/2/files/202" => """{"data":{"displayName":"Textures","fileName":"textures.zip","hashes":[],"modules":[{"name":"pack.mcmeta"},{"name":"assets"}]}}""",
                        "/v1/mods/3/files/303" => """{"data":{"displayName":"Complementary","fileName":"complementary.zip","hashes":[],"modules":[{"name":"shaders"}]}}""",
                        "/v1/mods/4/files/404" => """{"data":{"displayName":"Fallback Shader","fileName":"fallback-shader.zip","hashes":[],"modules":[]}}""",
                        "/v1/mods/5/files/505" => """{"data":{"displayName":"Fallback Pack","fileName":"fallback-pack.zip","hashes":[],"modules":[]}}""",
                        _ => """{"data":{"displayName":"Unknown","fileName":"unknown.jar","hashes":[]}}"""
                    };
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json")
                    };
                }

                Interlocked.Increment(ref projectLookupCount);
                var classId = path switch
                {
                    "/v1/mods/4" => 6552,
                    "/v1/mods/5" => 12,
                    _ => 6
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$$"""{"data":{"classId":{{{classId}}}}}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes($"payload:{uri.AbsolutePath}"))
            };
        });

        var prepared = new PreparedModpack
        {
            PackageKind = ModpackPackageKind.CurseForge,
            PackageName = "MixedPack",
            MinecraftVersion = "1.21.1",
            Files =
            [
                new PreparedModpackDownload { ProjectId = 1, FileId = 101, TargetDirectory = "mods" },
                new PreparedModpackDownload { ProjectId = 2, FileId = 202, TargetDirectory = "mods" },
                new PreparedModpackDownload { ProjectId = 3, FileId = 303, TargetDirectory = "mods" },
                new PreparedModpackDownload { ProjectId = 4, FileId = 404, TargetDirectory = "mods" },
                new PreparedModpackDownload { ProjectId = 5, FileId = 505, TargetDirectory = "mods" }
            ]
        };

        var instance = new GameInstance { Name = "MixedPack", InstanceDirectory = Path.Combine(TempRoot, "mixed-instance") };
        var manualDownloads = await CreateService(new HttpClient(handler), apiKey: "test-key")
            .DownloadFilesAsync(prepared, instance, progress: null);

        Assert.Empty(manualDownloads);
        Assert.Equal(2, projectLookupCount); // 仅 modules 无法判定的 2 个 zip 回退查询了 /v1/mods/{projectId}
        Assert.True(File.Exists(Path.Combine(instance.InstanceDirectory, "mods", "example.jar")));
        Assert.True(File.Exists(Path.Combine(instance.InstanceDirectory, "resourcepacks", "textures.zip")));
        Assert.True(File.Exists(Path.Combine(instance.InstanceDirectory, "shaderpacks", "complementary.zip")));
        Assert.True(File.Exists(Path.Combine(instance.InstanceDirectory, "shaderpacks", "fallback-shader.zip")));
        Assert.True(File.Exists(Path.Combine(instance.InstanceDirectory, "resourcepacks", "fallback-pack.zip")));
    }

    private LocalModpackPackageService CreateService(
        HttpClient? client = null,
        string? apiKey = null,
        ILogger<LocalModpackPackageService>? logger = null)
    {
        var paths = new LauncherPathProvider(TempRoot);
        return new LocalModpackPackageService(paths, httpClient: client,
            logger: logger,
            curseForgeApiKeyResolver: new CurseForgeApiKeyResolver(
                paths,
                embeddedApiKeyProvider: _ => Task.FromResult(apiKey)));
    }

    private static PreparedModpack CreateCurseForgePreparedModpack() => new()
    {
        PackageKind = ModpackPackageKind.CurseForge,
        PackageName = "Pack",
        MinecraftVersion = "1.20.1",
        Files =
        [
            new PreparedModpackDownload { ProjectId = 1, FileId = 101, TargetDirectory = "mods" },
            new PreparedModpackDownload { ProjectId = 2, FileId = 202, TargetDirectory = "mods" }
        ]
    };

    private static PreparedModpack CreateSingleCurseForgePreparedModpack() => new()
    {
        PackageKind = ModpackPackageKind.CurseForge,
        PackageName = "Pack",
        MinecraftVersion = "1.20.1",
        Files = [new PreparedModpackDownload { ProjectId = 1, FileId = 101, TargetDirectory = "mods" }]
    };

    private static void CreateArchive(string path, Action<ZipArchive> configure)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        configure(archive);
    }

    private static void AddEntry(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), Encoding.UTF8);
        writer.Write(content);
    }

    private sealed class FixedHandler(string content) : HttpMessageHandler
    {
        private int requestCount;

        public int RequestCount => Volatile.Read(ref requestCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(CreateResponse());

        private HttpResponseMessage CreateResponse()
        {
            Interlocked.Increment(ref requestCount);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) };
        }
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class FailingCurseForgeResolutionHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        }
    }

    private sealed class DirectCurseForgeFallbackHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> downloadHosts = [];

        public string[] DownloadHosts => downloadHosts.ToArray();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (string.Equals(uri.Host, "api.curseforge.com", StringComparison.OrdinalIgnoreCase))
            {
                var json = uri.AbsolutePath.EndsWith("/download-url", StringComparison.Ordinal)
                    ? """{"data":"https://download.example/direct.jar"}"""
                    : """{"data":{"displayName":"Direct","fileName":"direct.jar","downloadUrl":"https://download.example/direct.jar","hashes":[]}}""";
                return Task.FromResult(JsonResponse(json));
            }

            downloadHosts.Enqueue(uri.Host);
            return Task.FromResult(string.Equals(uri.Host, "edge.forgecdn.net", StringComparison.OrdinalIgnoreCase)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("downloaded") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class ProgressDownloadHandler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request.RequestUri!));
    }

    private static HttpResponseMessage CreateDownloadResponse(Stream stream, long? size)
    {
        var content = new StreamContent(stream);
        content.Headers.ContentLength = size;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class BodyGateStream(
        byte[] content,
        Task release,
        int bytesBeforeGate = 0,
        TaskCompletionSource? paused = null,
        Task? start = null) : Stream
    {
        private readonly MemoryStream inner = new(content, writable: false);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (start is not null)
                await start.WaitAsync(cancellationToken);

            var remainingBeforeGate = bytesBeforeGate - inner.Position;
            if (remainingBeforeGate > 0)
                return await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, remainingBeforeGate)], cancellationToken);

            paused?.TrySetResult();
            await release.WaitAsync(cancellationToken);
            return await inner.ReadAsync(buffer, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class ThreadSafeProgress : IProgress<LauncherProgress>
    {
        private readonly object syncRoot = new();
        private readonly List<LauncherProgress> reports = [];

        public void Report(LauncherProgress value)
        {
            lock (syncRoot)
                reports.Add(value);
        }

        public LauncherProgress[] Snapshot()
        {
            lock (syncRoot)
                return reports.ToArray();
        }
    }

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };
}
