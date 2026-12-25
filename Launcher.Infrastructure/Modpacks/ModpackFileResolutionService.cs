/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, version 3.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 *
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Threading.Channels;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Infrastructure.CurseForge;
using Launcher.Infrastructure.Minecraft;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Modpacks;

/// <summary>
/// 并行解析整合包文件来源，校验下载内容，并把无法自动获取的 CurseForge 文件转为手动清单。
/// </summary>
internal sealed class ModpackFileResolutionService
{
    // Resolution may call provider APIs, so retain a conservative cap there.
    // Downloading already resolved artifacts is governed by the shared global budget.
    private const int MaxResolutionConcurrency = 16;
    private const int MaxDownloadConcurrency = ImportConcurrencyLimiter.MaximumDownloadConcurrency;
    private readonly CurseForgeApiClient curseForgeApiClient;
    private readonly ICurseForgeApiKeyResolver curseForgeApiKeyResolver;
    private readonly ModpackFileDownloader fileDownloader;
    private readonly ILogger logger;

    public ModpackFileResolutionService(
        CurseForgeApiClient curseForgeApiClient,
        ICurseForgeApiKeyResolver curseForgeApiKeyResolver,
        ModpackFileDownloader fileDownloader,
        ILogger logger)
    {
        this.curseForgeApiClient = curseForgeApiClient;
        this.curseForgeApiKeyResolver = curseForgeApiKeyResolver;
        this.fileDownloader = fileDownloader;
        this.logger = logger;
    }

    /// <summary>
    /// 限制并发地解析和下载整合包全部文件，并按原顺序返回需要手动处理的项目。
    /// </summary>
    public async Task<IReadOnlyList<ManualModpackDownload>> DownloadFilesAsync(
        PreparedModpack preparedModpack,
        GameInstance instance,
        IProgress<LauncherProgress>? progress,
        DownloadSourcePreference downloadSourcePreference,
        int downloadSpeedLimitMbPerSecond,
        CancellationToken cancellationToken)
    {
        var apiKey = preparedModpack.PackageKind is ModpackPackageKind.CurseForge
            ? await GetCurseForgeApiKeyAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var context = new DownloadBatchContext(
            preparedModpack,
            instance,
            apiKey,
            downloadSourcePreference,
            downloadSpeedLimitMbPerSecond,
            progress);
        if (context.TotalCount == 0)
            return [];

        PrevalidateKnownDownloadTargets(context);
        context.ReportStarted();
        try
        {
            await RunDownloadPipelineAsync(context, cancellationToken).ConfigureAwait(false);
            context.ReportProcessing();
            PublishPendingDownloads(context, cancellationToken);
            context.ReportProcessing(completed: true);
            logger.LogInformation(
                "Modpack file batch completed. PackageKind={PackageKind} Total={Total} Downloaded={Downloaded} Reused={Reused} Manual={Manual} TransferredBytes={TransferredBytes} DurationMs={DurationMs}",
                preparedModpack.PackageKind,
                context.TotalCount,
                context.DownloadedCount,
                context.ReusedCount,
                context.ManualCount,
                context.TransferredBytes,
                context.ElapsedMilliseconds);
            return context.ManualDownloads
                .Where(download => download is not null)
                .Cast<ManualModpackDownload>()
                .ToArray();
        }
        finally
        {
            context.CleanupPendingDownloads();
        }
    }

    /// <summary>
    /// 让解析生产者与下载消费者通过有界通道并行工作；任一分支失败都会取消另一分支。
    /// </summary>
    private async Task RunDownloadPipelineAsync(
        DownloadBatchContext context,
        CancellationToken cancellationToken)
    {
        var channel = Channel.CreateBounded<ResolvedPackFileWorkItem>(new BoundedChannelOptions(MaxDownloadConcurrency)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false
        });
        using var pipelineCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pipelineToken = pipelineCancellation.Token;
        var producerTask = ProduceResolvedPackFilesAsync(
            context,
            channel.Writer,
            pipelineCancellation,
            pipelineToken);
        var consumerTask = ConsumeResolvedPackFilesAsync(
            context,
            channel.Reader,
            pipelineCancellation,
            pipelineToken);

        try
        {
            await Task.WhenAll(producerTask, consumerTask).ConfigureAwait(false);
        }
        catch
        {
            SafeCancel(pipelineCancellation);
            if (producerTask.IsFaulted)
                await producerTask.ConfigureAwait(false);
            if (consumerTask.IsFaulted)
                await consumerTask.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    private async Task ProduceResolvedPackFilesAsync(
        DownloadBatchContext context,
        ChannelWriter<ResolvedPackFileWorkItem> writer,
        CancellationTokenSource pipelineCancellation,
        CancellationToken cancellationToken)
    {
        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, context.TotalCount),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = MaxResolutionConcurrency,
                    CancellationToken = cancellationToken
                },
                async (index, token) =>
                {
                    var file = context.Package.Files[index];
                    var logScope = CreateDownloadLogScope(context, file, index);
                    try
                    {
                        var resolution = await ResolvePackFileAsync(context, file, token).ConfigureAwait(false);
                        if (resolution.ManualDownload is not null)
                        {
                            context.ManualDownloads[index] = resolution.ManualDownload;
                            logScope.Defer(
                                resolution.Failure ?? new InvalidOperationException("Automatic download is unavailable."),
                                "ManualRequired",
                                file.SourceUrl);
                            context.RecordManual();
                            context.ReportFileFinished(index, completed: true);
                            return;
                        }
                        if (resolution.Download is null)
                            throw SafeExceptionLog.Describe(new InvalidOperationException("Resolved modpack download was unexpectedly missing."), "DownloadValidation", ("Reason", "Resolved modpack download was unexpectedly missing."));

                        context.ReserveDownloadTarget(index, resolution.Download.RelativePath);
                        context.SetFileSizeHint(index, resolution.Download.FileSize);
                        await writer.WriteAsync(
                            new ResolvedPackFileWorkItem(index, resolution.Download, logScope),
                            token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        logScope.CompleteWithoutDownload("Canceled", file.SourceUrl);
                        throw;
                    }
                    catch (Exception exception)
                    {
                        logScope.Fail(exception, file.SourceUrl);
                        throw;
                    }
                }).ConfigureAwait(false);
        }
        catch
        {
            SafeCancel(pipelineCancellation);
            throw;
        }
        finally
        {
            writer.TryComplete();
        }
    }

    private async Task ConsumeResolvedPackFilesAsync(
        DownloadBatchContext context,
        ChannelReader<ResolvedPackFileWorkItem> reader,
        CancellationTokenSource pipelineCancellation,
        CancellationToken cancellationToken)
    {
        try
        {
            await Parallel.ForEachAsync(
                reader.ReadAllAsync(cancellationToken),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = MaxDownloadConcurrency,
                    CancellationToken = cancellationToken
                },
                (workItem, token) => DownloadPackFileAsync(context, workItem, token)).ConfigureAwait(false);
        }
        catch
        {
            SafeCancel(pipelineCancellation);
            throw;
        }
    }

    /// <summary>
    /// 下载单个已解析文件到临时路径，并确保无论结果如何都会推进下载进度。
    /// </summary>
    private async ValueTask DownloadPackFileAsync(
        DownloadBatchContext context,
        ResolvedPackFileWorkItem workItem,
        CancellationToken cancellationToken)
    {
        using var diagnosticContext = workItem.LogScope.RestoreContext();
        var completed = false;
        try
        {
            var result = await DownloadResolvedPackFileToTemporaryAsync(
                context,
                workItem.Download,
                workItem.LogScope,
                (attempt, bytes, totalBytes) => context.ReportDownloadProgress(
                    workItem.FileIndex, workItem.Download.FileName, attempt, bytes, totalBytes),
                cancellationToken).ConfigureAwait(false);
            context.ManualDownloads[workItem.FileIndex] = result.ManualDownload;
            context.PendingDownloads[workItem.FileIndex] = result.PendingDownload;
            if (result.Resolution is not null)
            {
                workItem.LogScope.Complete(result.Resolution);
                context.RecordCompleted(workItem.LogScope.TransferredBytes);
                completed = true;
            }
            else if (result.ManualDownload is not null)
            {
                workItem.LogScope.Defer(
                    result.Failure ?? new InvalidOperationException("Automatic download is unavailable."),
                    "ManualRequired",
                    workItem.Download.PrimaryUrl);
                context.RecordManual();
                completed = true;
            }
        }
        catch (OperationCanceledException)
        {
            workItem.LogScope.CompleteWithoutDownload("Canceled", workItem.Download.PrimaryUrl);
            throw;
        }
        catch (Exception exception)
        {
            workItem.LogScope.Fail(exception, workItem.Download.PrimaryUrl);
            throw;
        }
        finally
        {
            context.ReportFileFinished(workItem.FileIndex, completed);
        }
    }

    private static void PrevalidateKnownDownloadTargets(DownloadBatchContext context)
    {
        for (var index = 0; index < context.TotalCount; index++)
        {
            var file = context.Package.Files[index];
            if (context.Package.PackageKind is ModpackPackageKind.CurseForge
                && string.IsNullOrWhiteSpace(file.RelativePath))
            {
                continue;
            }

            context.ReserveDownloadTarget(index, file.RelativePath);
        }
    }

    private void PublishPendingDownloads(DownloadBatchContext context, CancellationToken cancellationToken)
    {
        foreach (var pendingDownload in context.PendingDownloads)
        {
            if (pendingDownload is null)
                continue;
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(pendingDownload.TemporaryPath, pendingDownload.TargetPath, overwrite: true);
            LogDownloaded(context.Package.PackageKind, pendingDownload.Download, pendingDownload.SourceUrl);
        }
    }

    /// <summary>
    /// 将清单文件转换为可下载描述；CurseForge 无法解析时生成手动下载项。
    /// </summary>
    private async Task<PackFileResolution> ResolvePackFileAsync(
        DownloadBatchContext context,
        PreparedModpackDownload file,
        CancellationToken cancellationToken)
    {
        try
        {
            if (context.Package.PackageKind is not ModpackPackageKind.CurseForge)
                return new PackFileResolution(CreateDirectDownload(file), null, null);
            if (string.IsNullOrWhiteSpace(context.CurseForgeApiKey))
            {
                throw new ModpackImportException(
                    ModpackImportFailureReason.MissingCurseForgeApiKey,
                    "CurseForge API key was not configured.");
            }
            var projectId = file.ProjectId
                ?? throw new ModpackImportException(ModpackImportFailureReason.InvalidManifest, "CurseForge project id is missing.");
            var fileId = file.FileId
                ?? throw new ModpackImportException(ModpackImportFailureReason.InvalidManifest, "CurseForge file id is missing.");
            var resolved = await curseForgeApiClient
                .GetFileDownloadAsync(projectId, fileId, context.CurseForgeApiKey, cancellationToken)
                .ConfigureAwait(false);
            var targetDirectory = !string.IsNullOrWhiteSpace(resolved.TargetDirectory)
                ? resolved.TargetDirectory
                : string.IsNullOrWhiteSpace(file.TargetDirectory) ? "mods" : file.TargetDirectory;
            var relativePath = string.IsNullOrWhiteSpace(file.RelativePath)
                ? Path.Combine(targetDirectory, resolved.FileName)
                : file.RelativePath;
            logger.LogDebug(
                "Resolved CurseForge modpack file. ProjectId={ProjectId} FileId={FileId} FileName={FileName} FallbackUrlCount={FallbackUrlCount}",
                projectId,
                fileId,
                resolved.FileName,
                resolved.FallbackUrls.Count);
            return new PackFileResolution(
                new ResolvedPackDownload(
                    resolved.FileName,
                    resolved.DisplayName,
                    relativePath,
                    resolved.PrimaryUrl,
                    resolved.FallbackUrls,
                    resolved.ProjectId,
                    resolved.FileId,
                    resolved.FileSize,
                    resolved.Sha1,
                    resolved.Sha512,
                    resolved.IsDistributionRestricted),
                null,
                null);
        }
        finally
        {
            context.ReportResolutionCompleted();
        }
    }

    /// <summary>
    /// 依次尝试主地址和回退地址，验证临时文件后提交，全部失败时按包类型决定降级或抛出。
    /// </summary>
    private async Task<PackFileDownloadResult> DownloadResolvedPackFileToTemporaryAsync(
        DownloadBatchContext context,
        ResolvedPackDownload file,
        ForegroundDownloadLogScope logScope,
        Action<int, long, long?> reportAttemptProgress,
        CancellationToken cancellationToken)
    {
        var targetPath = ModpackArchiveUtility.GetValidatedTargetPath(
            context.Instance.InstanceDirectory,
            file.RelativePath);
        var targetDirectory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(targetDirectory))
            Directory.CreateDirectory(targetDirectory);
        // 每个候选 URL 都写入临时文件并完成哈希校验，成功后才覆盖实例中的目标文件。
        var tempPath = Path.Combine(
            targetDirectory ?? context.Instance.InstanceDirectory,
            $"{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.download");
        var sourceUrls = BuildSourceUrls(file);
        foreach (var sourceUrl in sourceUrls)
            ValidateSourceUrl(sourceUrl);

        var retainTemporaryFile = false;
        try
        {
            ModpackFileDownloader.DeleteFileIfExists(tempPath);
            try
            {
                var resolution = await DownloadAndVerifyAsync(
                        context,
                        file,
                        sourceUrls,
                        tempPath,
                        logScope.BeginSource(reportAttemptProgress),
                        logScope.ReportTransferredBytes,
                        cancellationToken)
                    .ConfigureAwait(false);
                var completedSourceUrl = resolution.OriginalUrl;
                retainTemporaryFile = true;
                return new PackFileDownloadResult(
                    new PendingPackFileDownload(file, completedSourceUrl, tempPath, targetPath),
                    null,
                    resolution,
                    null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (context.Package.PackageKind is ModpackPackageKind.CurseForge)
            {
                logger.LogDebug(
                    exception,
                    "Failed to download CurseForge modpack file from all candidates. ProjectId={ProjectId} FileId={FileId} FileName={FileName} CandidateCount={CandidateCount} PrimarySourceUrl={PrimarySourceUrl}",
                    file.ProjectId,
                    file.FileId,
                    file.FileName,
                    sourceUrls.Count,
                    DownloadUriLogSanitizer.Sanitize(sourceUrls[0]));
                if (!file.IsCurseForgeDistributionRestricted
                    || !IsConfirmedUnavailableDownload(exception))
                {
                    throw;
                }

                return new PackFileDownloadResult(
                    null,
                    new ManualModpackDownload
                    {
                        ProjectId = file.ProjectId,
                        FileId = file.FileId,
                        FileName = file.FileName,
                        DisplayName = string.IsNullOrWhiteSpace(file.DisplayName) ? file.FileName : file.DisplayName,
                        SuggestedUrl = sourceUrls[0],
                        FailureSummary = BuildFailureSummary(exception)
                    },
                    null,
                    exception);
            }
        }
        finally
        {
            if (!retainTemporaryFile)
                ModpackFileDownloader.DeleteFileIfExists(tempPath);
        }
    }

    /// <summary>
    /// 下载到临时文件并优先使用 SHA-512、其次 SHA-1 验证内容完整性。
    /// </summary>
    private async Task<ResolvedDownloadRequest> DownloadAndVerifyAsync(
        DownloadBatchContext context,
        ResolvedPackDownload file,
        IReadOnlyList<string> sourceUrls,
        string tempPath,
        Action<int, long, long?> reportAttemptProgress,
        Action<long> reportTransferredBytes,
        CancellationToken cancellationToken)
    {
        return await fileDownloader.DownloadToTemporaryFileAsync(
            sourceUrls,
            tempPath,
            context.CurseForgeApiKey,
            context.DownloadSourcePreference,
            file.Sha1,
            file.Sha512,
            context.DownloadSpeedLimitMbPerSecond,
            context.SpeedMeter,
            reportAttemptProgress,
            reportTransferredBytes,
            cancellationToken).ConfigureAwait(false);
    }

    private ForegroundDownloadLogScope CreateDownloadLogScope(
        DownloadBatchContext context,
        PreparedModpackDownload file,
        int index)
    {
        var fileName = string.IsNullOrWhiteSpace(file.FileName)
            ? $"project-{file.ProjectId}-file-{file.FileId}"
            : file.FileName;
        var relativePath = string.IsNullOrWhiteSpace(file.RelativePath)
            ? Path.Combine(string.IsNullOrWhiteSpace(file.TargetDirectory) ? "mods" : file.TargetDirectory, fileName)
            : file.RelativePath;
        var destinationPath = ModpackArchiveUtility.GetValidatedTargetPath(
            context.Instance.InstanceDirectory,
            relativePath);
        return new ForegroundDownloadLogScope(
            logger,
            "ModpackImport",
            fileName,
            destinationPath,
            file.SourceUrl,
            position: index + 1,
            total: context.TotalCount);
    }

    private void LogDownloaded(ModpackPackageKind packageKind, ResolvedPackDownload file, string sourceUrl)
    {
        logger.LogDebug(
            "Downloaded modpack file. PackageKind={PackageKind} FileName={FileName} ProjectId={ProjectId} FileId={FileId} SourceUrl={SourceUrl} UsedFallback={UsedFallback}",
            packageKind,
            file.FileName,
            file.ProjectId,
            file.FileId,
            DownloadUriLogSanitizer.Sanitize(sourceUrl),
            !string.Equals(sourceUrl, file.PrimaryUrl, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<string> GetCurseForgeApiKeyAsync(CancellationToken cancellationToken)
    {
        var key = await curseForgeApiKeyResolver.TryResolveAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(key))
            return key;
        throw new ModpackImportException(
            ModpackImportFailureReason.MissingCurseForgeApiKey,
            "CurseForge API key was not configured.");
    }

    private static ResolvedPackDownload CreateDirectDownload(PreparedModpackDownload file) => new(
        string.IsNullOrWhiteSpace(file.FileName) ? Path.GetFileName(file.RelativePath) : file.FileName,
        string.IsNullOrWhiteSpace(file.DisplayName) ? file.FileName : file.DisplayName,
        file.RelativePath,
        file.SourceUrl,
        [],
        file.ProjectId,
        file.FileId,
        file.FileSize,
        file.Sha1,
        file.Sha512,
        false);

    private static List<string> BuildSourceUrls(ResolvedPackDownload file)
    {
        var urls = new List<string> { file.PrimaryUrl };
        foreach (var fallback in file.FallbackSourceUrls)
        {
            if (!string.Equals(file.PrimaryUrl, fallback, StringComparison.OrdinalIgnoreCase)
                && !urls.Contains(fallback, StringComparer.OrdinalIgnoreCase))
            {
                urls.Add(fallback);
            }
        }
        return urls;
    }

    private static void ValidateSourceUrl(string sourceUrl)
    {
        if (!ModpackArchiveUtility.IsSupportedHttpUrl(sourceUrl))
        {
            throw new ModpackImportException(
                ModpackImportFailureReason.InvalidManifest,
                $"Unsupported download URL: {sourceUrl}");
        }
    }

    private static string BuildFailureSummary(Exception exception)
    {
        if (exception is ModpackImportException { FailureReason: ModpackImportFailureReason.HashMismatch })
            return "hash_mismatch";
        if (exception is HttpRequestException { StatusCode: { } statusCode })
            return $"http_{(int)statusCode}";
        return exception.GetType().Name;
    }

    private static bool IsConfirmedUnavailableDownload(Exception exception)
    {
        if (exception is MinecraftDownloadRequestExecutor.DownloadSourceRequestException sourceException)
        {
            return sourceException.Failures.Count > 0
                && sourceException.Failures.All(IsConfirmedUnavailableDownload);
        }

        if (exception is DownloadAttemptException
            {
                Reason: DownloadFailureReason.HttpStatus,
                StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone
            })
        {
            return true;
        }

        return exception is HttpRequestException
        {
            StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone
        };
    }

    private sealed class DownloadBatchContext
    {
        private readonly object targetSyncRoot = new();
        private readonly Dictionary<string, int> reservedTargets = new(StringComparer.OrdinalIgnoreCase);
        private readonly object progressSyncRoot = new();
        private readonly FileProgress[] files;
        private int filesWithKnownSize;
        private int completedFilesWithUnknownSize;
        private double knownSizeBytes;
        private double availableBytes;
        private int lastDownloadPercent;
        private int resolvedCount;
        private int activeDownloadCount;
        private int downloadedCount;
        private int reusedCount;
        private int manualCount;
        private long transferredBytes;
        private readonly Stopwatch stopwatch = Stopwatch.StartNew();
        private readonly IProgress<LauncherProgress>? progress;

        public DownloadBatchContext(
            PreparedModpack package,
            GameInstance instance,
            string? curseForgeApiKey,
            DownloadSourcePreference downloadSourcePreference,
            int downloadSpeedLimitMbPerSecond,
            IProgress<LauncherProgress>? progress)
        {
            Package = package;
            Instance = instance;
            CurseForgeApiKey = curseForgeApiKey;
            DownloadSourcePreference = downloadSourcePreference;
            DownloadSpeedLimitMbPerSecond = downloadSpeedLimitMbPerSecond;
            this.progress = progress;
            SpeedMeter = SpeedMeterProgress.TryGet(progress);
            ManualDownloads = new ManualModpackDownload?[package.Files.Count];
            PendingDownloads = new PendingPackFileDownload?[package.Files.Count];
            files = progress is null ? [] : new FileProgress[package.Files.Count];
            for (var index = 0; index < files.Length; index++)
            {
                var file = new FileProgress();
                files[index] = file;
                UpdateFilePosition(file, 0, package.Files[index].FileSize);
            }
        }

        public PreparedModpack Package { get; }
        public GameInstance Instance { get; }
        public string? CurseForgeApiKey { get; }
        public DownloadSourcePreference DownloadSourcePreference { get; }
        public int DownloadSpeedLimitMbPerSecond { get; }
        public int TotalCount => Package.Files.Count;
        public ManualModpackDownload?[] ManualDownloads { get; }
        public PendingPackFileDownload?[] PendingDownloads { get; }
        public SpeedMeter? SpeedMeter { get; }
        public int DownloadedCount => Volatile.Read(ref downloadedCount);
        public int ReusedCount => Volatile.Read(ref reusedCount);
        public int ManualCount => Volatile.Read(ref manualCount);
        public long TransferredBytes => Interlocked.Read(ref transferredBytes);
        public long ElapsedMilliseconds => stopwatch.ElapsedMilliseconds;

        public void RecordCompleted(long bytes)
        {
            if (bytes == 0)
                Interlocked.Increment(ref reusedCount);
            else
                Interlocked.Increment(ref downloadedCount);
            Interlocked.Add(ref transferredBytes, bytes);
        }

        public void RecordManual() => Interlocked.Increment(ref manualCount);

        public void ReserveDownloadTarget(int fileIndex, string relativePath)
        {
            var targetPath = ModpackArchiveUtility.GetValidatedTargetPath(
                Instance.InstanceDirectory,
                relativePath);
            var normalizedTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
            lock (targetSyncRoot)
            {
                if (reservedTargets.TryGetValue(normalizedTarget, out var existingIndex)
                    && existingIndex != fileIndex)
                {
                    throw new ModpackImportException(
                        ModpackImportFailureReason.InvalidManifest,
                        $"Multiple modpack files resolve to the same target path: {relativePath}");
                }

                reservedTargets[normalizedTarget] = fileIndex;
            }
        }

        public void ReportStarted()
        {
            progress?.Report(new LauncherProgress(ImportProgressStages.ResolvingPackFiles, $"0/{TotalCount}", 0));
        }

        public void SetFileSizeHint(int index, long? size)
        {
            if (progress is null || size is not > 0)
                return;

            lock (progressSyncRoot)
                UpdateFilePosition(files[index], 0, size);
        }

        public void ReportResolutionCompleted()
        {
            if (progress is null)
                return;

            lock (progressSyncRoot)
            {
                resolvedCount++;
                ReportResolution();
                if (activeDownloadCount > 0)
                    ReportActiveDownloads(force: true);
            }
        }

        public void ReportDownloadProgress(int index, string fileName, int attempt, long bytes, long? totalBytes)
        {
            if (progress is null)
                return;

            lock (progressSyncRoot)
            {
                var file = files[index];
                if (file.Finished || attempt < file.Attempt)
                    return;

                var started = !file.Active;
                if (started)
                {
                    file.Active = true;
                    activeDownloadCount++;
                }

                // A retry can restart at a lower position. Replace that file's contribution.
                var position = attempt == file.Attempt ? Math.Max(file.Position, bytes) : Math.Max(0, bytes);
                file.Attempt = attempt;
                UpdateFilePosition(file, position, totalBytes);
                ReportActiveDownloads(started ? fileName : null);
            }
        }

        public void ReportFileFinished(int index, bool completed)
        {
            if (progress is null)
                return;

            lock (progressSyncRoot)
            {
                var file = files[index];
                file.Finished = true;
                if (file.Active)
                    activeDownloadCount--;

                if (!completed)
                    return;

                if (file.Size > 0)
                    UpdateFilePosition(file, file.Size, null);
                else
                    completedFilesWithUnknownSize++;

                if (activeDownloadCount > 0)
                    ReportActiveDownloads();
                else if (resolvedCount < TotalCount)
                    ReportResolution();
                else
                    ReportProcessingProgress(GetDownloadPercent());
            }
        }

        public void ReportProcessing(bool completed = false)
        {
            if (progress is null)
                return;

            lock (progressSyncRoot)
                ReportProcessingProgress(completed ? 100 : GetDownloadPercent());
        }

        private void ReportResolution() =>
            progress!.Report(new LauncherProgress(
                ImportProgressStages.ResolvingPackFiles,
                $"{resolvedCount}/{TotalCount}",
                resolvedCount * 100d / TotalCount));

        private void ReportProcessingProgress(int percent)
        {
            lastDownloadPercent = Math.Min(percent, 99);
            progress!.Report(new LauncherProgress(
                ImportProgressStages.ProcessingPackFiles,
                string.Empty,
                percent));
        }

        private void ReportActiveDownloads(string? fileName = null, bool force = false)
        {
            var percent = GetDownloadPercent();
            if (!force && fileName is null && percent <= lastDownloadPercent)
                return;

            lastDownloadPercent = percent;
            progress!.Report(new LauncherProgress(ImportProgressStages.DownloadingPackFiles, fileName ?? string.Empty, percent));
        }

        private void UpdateFilePosition(FileProgress file, long position, long? size)
        {
            var nextSize = size is > 0 ? size.Value : file.Size;
            if (file.Size == 0 && nextSize > 0)
                filesWithKnownSize++;

            knownSizeBytes += (double)nextSize - file.Size;
            availableBytes += (double)Math.Min(position, nextSize) - Math.Min(file.Position, file.Size);
            file.Size = nextSize;
            file.Position = position;
        }

        private int GetDownloadPercent()
        {
            // Give unknown-size files the mean known size until their actual size is reported.
            var unknownWeight = filesWithKnownSize > 0 ? knownSizeBytes / filesWithKnownSize : 1d;
            var totalWeight = knownSizeBytes + (TotalCount - filesWithKnownSize) * unknownWeight;
            var completedWeight = availableBytes + completedFilesWithUnknownSize * unknownWeight;
            return Math.Clamp((int)(completedWeight * 100d / totalWeight), lastDownloadPercent, 99);
        }

        private sealed class FileProgress
        {
            public long Size { get; set; }
            public long Position { get; set; }
            public int Attempt { get; set; }
            public bool Active { get; set; }
            public bool Finished { get; set; }
        }

        public void CleanupPendingDownloads()
        {
            foreach (var pendingDownload in PendingDownloads)
            {
                if (pendingDownload is not null)
                    ModpackFileDownloader.DeleteFileIfExists(pendingDownload.TemporaryPath);
            }
        }

    }

    private static void SafeCancel(CancellationTokenSource cancellation)
    {
        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private sealed record PackFileResolution(
        ResolvedPackDownload? Download,
        ManualModpackDownload? ManualDownload,
        Exception? Failure);

    private sealed record ResolvedPackFileWorkItem(
        int FileIndex,
        ResolvedPackDownload Download,
        ForegroundDownloadLogScope LogScope);

    private sealed record PackFileDownloadResult(
        PendingPackFileDownload? PendingDownload,
        ManualModpackDownload? ManualDownload,
        ResolvedDownloadRequest? Resolution,
        Exception? Failure);

    private sealed record PendingPackFileDownload(
        ResolvedPackDownload Download,
        string SourceUrl,
        string TemporaryPath,
        string TargetPath);

    private sealed record ResolvedPackDownload(
        string FileName,
        string DisplayName,
        string RelativePath,
        string PrimaryUrl,
        IReadOnlyList<string> FallbackSourceUrls,
        long? ProjectId,
        long? FileId,
        long? FileSize,
        string? Sha1,
        string? Sha512,
        bool IsCurseForgeDistributionRestricted);
}
