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
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Infrastructure.CurseForge;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Infrastructure.Modpacks;

public sealed class ModpackExportService : IModpackExportService
{
    private readonly CurseForgeModpackExporter curseForgeExporter;
    private readonly ModrinthModpackExporter modrinthExporter;
    private readonly InstanceActivityCoordinator? activityCoordinator;
    private readonly ILogger logger;

    public ModpackExportService(
        IModService modService,
        ILocalResourcePackService resourcePackService,
        ILocalShaderPackService shaderPackService,
        ICurseForgeApiKeyResolver curseForgeApiKeyResolver,
        CurseForgeApiClient? curseForgeApiClient = null,
        ModrinthApiClient? modrinthApiClient = null,
        ILogger<ModpackExportService>? logger = null,
        InstanceActivityCoordinator? activityCoordinator = null)
    {
        var effectiveLogger = logger ?? NullLogger<ModpackExportService>.Instance;
        this.logger = effectiveLogger;
        this.activityCoordinator = activityCoordinator;
        var candidateCollector = new ModpackExportCandidateCollector(
            modService,
            resourcePackService,
            shaderPackService,
            effectiveLogger);
        var archiveWriter = new ModpackExportArchiveWriter();

        curseForgeExporter = new CurseForgeModpackExporter(
            candidateCollector,
            archiveWriter,
            curseForgeApiKeyResolver,
            curseForgeApiClient ?? new CurseForgeApiClient(),
            effectiveLogger);
        modrinthExporter = new ModrinthModpackExporter(
            candidateCollector,
            archiveWriter,
            modrinthApiClient ?? new ModrinthApiClient(),
            effectiveLogger);
    }

    public Task<ModpackExportResult> ExportAsync(
        ModpackExportRequest request,
        IProgress<LauncherProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var validationFailure = ValidateRequest(request);
        if (validationFailure is not null)
            return Task.FromResult(validationFailure);

        cancellationToken.ThrowIfCancellationRequested();
        IDisposable? exportLease = null;
        try
        {
            exportLease = activityCoordinator?.EnterExport(request.Instance.InstanceDirectory);
        }
        catch (InstanceBusyException exception)
        {
            logger.LogWarning(
                exception,
                "Modpack export blocked because instance is busy. InstanceDirectory={InstanceDirectory} Reason={Reason}",
                request.Instance.InstanceDirectory,
                exception.Reason);
            return Task.FromResult(Failure(ModpackExportFailureReason.FileSystemError));
        }

        // 将准备进度上报、文件收集、哈希与压缩写入统一置于租约作用域内，确保异常时始终释放租约且不阻塞调用方 UI 线程。
        return RunExportWithLeaseAsync(request, progress, exportLease, cancellationToken);
    }

    private async Task<ModpackExportResult> RunExportWithLeaseAsync(
        ModpackExportRequest request,
        IProgress<LauncherProgress>? progress,
        IDisposable? exportLease,
        CancellationToken cancellationToken)
    {
        using (exportLease)
        {
            progress?.Report(new LauncherProgress(ExportProgressStages.Preparing, string.Empty, 0));
            return await Task.Run(
                    () => ExportCoreAsync(request, progress, cancellationToken),
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<ModpackExportResult> ExportCoreAsync(
        ModpackExportRequest request,
        IProgress<LauncherProgress>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            var root = Path.GetFullPath(request.Instance.InstanceDirectory);
            Minecraft.MinecraftPathGuard.EnsureNoReparsePoints(root, root, "Instance directory");
            return request.Kind switch
            {
                ModpackExportKind.CurseForge => await curseForgeExporter
                    .ExportAsync(request, progress, cancellationToken)
                    .ConfigureAwait(false),
                ModpackExportKind.Modrinth => await modrinthExporter
                    .ExportAsync(request, progress, cancellationToken)
                    .ConfigureAwait(false),
                _ => Failure(ModpackExportFailureReason.UnsupportedType)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is GameInstanceMutationConflictException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Instance export target is unavailable or changed. InstanceDirectory={InstanceDirectory}", request.Instance.InstanceDirectory);
            return Failure(ModpackExportFailureReason.FileSystemError);
        }
    }

    private static ModpackExportResult? ValidateRequest(ModpackExportRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name)
            || string.IsNullOrWhiteSpace(request.Version)
            || string.IsNullOrWhiteSpace(request.OutputArchivePath)
            || string.IsNullOrWhiteSpace(request.Instance.MinecraftVersion)
            || string.IsNullOrWhiteSpace(request.Instance.InstanceDirectory)
            || !Directory.Exists(request.Instance.InstanceDirectory))
        {
            return Failure(ModpackExportFailureReason.InvalidRequest);
        }

        if (request.Instance.Loader is not LoaderKind.Vanilla
            && string.IsNullOrWhiteSpace(request.Instance.LoaderVersion))
        {
            return Failure(ModpackExportFailureReason.MissingLoaderVersion);
        }

        if (request.SelectedRelativePaths is { Count: 0 })
            return Failure(ModpackExportFailureReason.NoSelectedFiles);

        return null;
    }

    private static ModpackExportResult Failure(ModpackExportFailureReason reason)
    {
        return new ModpackExportResult(false, reason);
    }
}
