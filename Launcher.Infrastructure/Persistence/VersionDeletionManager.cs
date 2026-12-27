/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 *
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.ComponentModel;
using System.IO;
using System.Security;
using Launcher.Application.Services;
using Launcher.Infrastructure.FileSystem;
using Launcher.Infrastructure.Minecraft;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Persistence;

internal sealed class VersionDeletionManager
{
    private const int MaxStageAttempts = 3;
    private const int MaxMoveAttempts = 5;
    private static readonly TimeSpan MoveRetryDelay = TimeSpan.FromMilliseconds(150);
    private readonly VersionDirectoryManager directoryManager;
    private readonly ILogger logger;
    private readonly Func<Guid> guidFactory;
    private readonly Action<string, string> moveDirectory;
    private readonly Action<string, string>? beforeMove;
    private readonly Action<string> recycleDirectory;
    private readonly Action<string, bool> deleteDirectory;

    public VersionDeletionManager(
        VersionDirectoryManager directoryManager,
        ILogger logger,
        Func<Guid>? guidFactory = null,
        Action<string, string>? moveDirectory = null,
        Action<string, bool>? deleteDirectory = null,
        Action<string>? recycleDirectory = null,
        Action<string, string>? beforeMove = null)
    {
        this.directoryManager = directoryManager;
        this.logger = logger;
        this.guidFactory = guidFactory ?? Guid.NewGuid;
        this.moveDirectory = moveDirectory ?? Directory.Move;
        this.beforeMove = beforeMove;
        this.recycleDirectory = recycleDirectory ?? WindowsRecycleBin.MoveDirectory;
        this.deleteDirectory = deleteDirectory ?? DeleteDirectorySafely;
    }

    public async Task<string> StageAsync(
        string minecraftDirectory,
        string versionName,
        CancellationToken cancellationToken)
    {
        var sourceDirectory = directoryManager.GetVersionDirectory(minecraftDirectory, versionName);
        if (!Directory.Exists(sourceDirectory))
            throw new DirectoryNotFoundException($"Version directory not found: {sourceDirectory}");

        var versionsDirectory = GetVersionsDirectory(minecraftDirectory);
        var markerPath = PendingInstanceDeletionDirectory.GetMarkerPath(sourceDirectory);
        var context = new StageContext(
            sourceDirectory,
            versionsDirectory,
            markerPath,
            versionName);
        for (var attempt = 1; attempt <= MaxStageAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var transactionId = guidFactory().ToString("N");
            var stagedDirectory = GetStagedDirectory(context, transactionId);

            if (PathExists(stagedDirectory))
            {
                LogCollision(versionName, stagedDirectory, attempt);
                continue;
            }

            var stagedResult = await TryStageAsync(
                context,
                transactionId,
                stagedDirectory,
                attempt,
                cancellationToken).ConfigureAwait(false);
            if (stagedResult is not null)
                return stagedResult;
        }

        TryDeletePreparationMarkerIfOrdinary(sourceDirectory, markerPath);
        throw new IOException(
            $"Unable to stage version directory for deletion after {MaxStageAttempts} destination collisions: {sourceDirectory}");
    }

    private async Task<string?> TryStageAsync(
        StageContext context,
        string transactionId,
        string stagedDirectory,
        int attempt,
        CancellationToken cancellationToken)
    {
        try
        {
            if (MinecraftPathGuard.IsLinkReparsePoint(context.SourceDirectory))
            {
                await MoveToStagedDirectoryAsync(context, stagedDirectory, cancellationToken).ConfigureAwait(false);
                return stagedDirectory;
            }

            await WritePreparationMarkerAsync(context, transactionId, cancellationToken).ConfigureAwait(false);
            await MoveToStagedDirectoryAsync(context, stagedDirectory, cancellationToken).ConfigureAwait(false);
            logger.LogDebug(
                "Version directory staged for deletion. VersionName={VersionName} StagedDirectory={StagedDirectory}",
                context.VersionName,
                stagedDirectory);
            return stagedDirectory;
        }
        catch (IOException) when (Directory.Exists(context.SourceDirectory) && PathExists(stagedDirectory))
        {
            LogCollision(context.VersionName, stagedDirectory, attempt);
            TryDeletePreparationMarkerIfOrdinary(context.SourceDirectory, context.MarkerPath);
            return null;
        }
        catch
        {
            TryDeletePreparationMarkerIfOrdinary(context.SourceDirectory, context.MarkerPath);
            throw;
        }
    }

    private static async Task WritePreparationMarkerAsync(
        StageContext context,
        string transactionId,
        CancellationToken cancellationToken)
    {
        await AtomicJsonFileWriter.WriteAsync(
            context.MarkerPath,
            new PendingInstanceDeletionMarker(
                4,
                transactionId,
                context.VersionName,
                DateTimeOffset.UtcNow),
            PendingInstanceDeletionDirectory.MarkerJsonOptions,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task MoveToStagedDirectoryAsync(
        StageContext context,
        string stagedDirectory,
        CancellationToken cancellationToken)
    {
        beforeMove?.Invoke(context.SourceDirectory, stagedDirectory);
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                moveDirectory(context.SourceDirectory, stagedDirectory);
                return;
            }
            catch (Exception exception) when (
                attempt < MaxMoveAttempts
                && exception is IOException or UnauthorizedAccessException
                && !PathExists(stagedDirectory))
            {
                logger.LogWarning(
                    exception,
                    "Version deletion staging move will be retried. Attempt={Attempt} MaxAttempts={MaxAttempts}",
                    attempt,
                    MaxMoveAttempts);
                await Task.Delay(MoveRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static string GetStagedDirectory(StageContext context, string transactionId)
    {
        var suffix = transactionId[..8].ToLowerInvariant();
        var stagedDirectory = Path.GetFullPath(Path.Combine(
            context.VersionsDirectory,
            $"{PendingInstanceDeletionDirectory.Prefix}{context.VersionName}-{suffix}"));
        EnsureDirectChild(context.VersionsDirectory, stagedDirectory);
        return stagedDirectory;
    }

    public bool TryDelete(string minecraftDirectory, string stagedDirectory)
    {
        var versionsDirectory = GetVersionsDirectory(minecraftDirectory);
        var normalizedStagedDirectory = Path.GetFullPath(stagedDirectory);
        EnsureDirectChild(versionsDirectory, normalizedStagedDirectory);
        if (!PendingInstanceDeletionDirectory.IsPending(normalizedStagedDirectory))
            throw new ArgumentException("The directory is not a pending instance deletion directory.", nameof(stagedDirectory));

        if (!Directory.Exists(normalizedStagedDirectory))
            return true;
        if (MinecraftPathGuard.IsLinkReparsePoint(normalizedStagedDirectory))
        {
            try
            {
                Directory.Delete(normalizedStagedDirectory, recursive: false);
                return true;
            }
            catch (Exception exception) when (IsFileSystemFailure(exception))
            {
                logger.LogWarning(exception, "Failed to delete staged reparse point. StagedDirectory={StagedDirectory}", normalizedStagedDirectory);
                return false;
            }
        }
        var abortedMarkerPath = Path.Combine(normalizedStagedDirectory, PendingInstanceDeletionDirectory.AbortedMarkerFileName);
        if (File.Exists(abortedMarkerPath))
        {
            if (!PendingInstanceDeletionDirectory.TryReadValidMarker(normalizedStagedDirectory, out _, readAbortedMarker: true))
            {
                logger.LogWarning(
                    "Pending deletion directory was preserved because its aborted transaction marker is invalid. StagedDirectory={StagedDirectory}",
                    normalizedStagedDirectory);
                return false;
            }
            try
            {
                File.Move(abortedMarkerPath, PendingInstanceDeletionDirectory.GetMarkerPath(normalizedStagedDirectory), overwrite: true);
                logger.LogInformation("Resuming legacy aborted staged deletion. StagedDirectory={StagedDirectory}", normalizedStagedDirectory);
            }
            catch (Exception exception) when (IsFileSystemFailure(exception))
            {
                logger.LogWarning(exception, "Failed to resume legacy staged deletion. StagedDirectory={StagedDirectory}", normalizedStagedDirectory);
                return false;
            }
        }
        if (!PendingInstanceDeletionDirectory.TryReadValidMarker(normalizedStagedDirectory, out _))
        {
            logger.LogWarning(
                "Pending deletion directory was preserved because its transaction marker is missing or invalid. StagedDirectory={StagedDirectory}",
                normalizedStagedDirectory);
            return false;
        }

        try
        {
            recycleDirectory(normalizedStagedDirectory);
            logger.LogDebug(
                "Staged version directory moved to recycle bin. StagedDirectory={StagedDirectory}",
                normalizedStagedDirectory);
            return true;
        }
        catch (Exception exception) when (IsFileSystemFailure(exception))
        {
            logger.LogWarning(
                exception,
                "Failed to move staged version directory to recycle bin; permanent deletion will be attempted. StagedDirectory={StagedDirectory}",
                normalizedStagedDirectory);
        }

        if (!CanDeleteStagedDirectory(normalizedStagedDirectory))
            return false;

        try
        {
            deleteDirectory(normalizedStagedDirectory, true);
            logger.LogDebug(
                "Staged version directory permanently deleted. StagedDirectory={StagedDirectory}",
                normalizedStagedDirectory);
            return true;
        }
        catch (Exception exception) when (IsFileSystemFailure(exception))
        {
            logger.LogWarning(
                exception,
                "Failed to delete staged version directory; it will be retried on startup. StagedDirectory={StagedDirectory}",
                normalizedStagedDirectory);
            return false;
        }
    }

    // The caller holds the version mutation lock. A marker still in a regular directory
    // cannot represent a staged deletion; preserve the record without blocking migration.
    public void CleanupOrphanPreparationMarkers(string minecraftDirectory, CancellationToken cancellationToken)
    {
        var versionsDirectory = GetVersionsDirectory(minecraftDirectory);
        if (!Directory.Exists(versionsDirectory)) return;
        foreach (var directory in Directory.EnumerateDirectories(versionsDirectory).Where(InstanceDirectoryClassifier.IsInstanceDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var markerPath = PendingInstanceDeletionDirectory.GetMarkerPath(directory);
            if (!File.Exists(markerPath)) continue;
            try
            {
                if (MinecraftPathGuard.IsLinkReparsePoint(directory)) continue;
                var preservedPath = markerPath + $".{Guid.NewGuid():N}.orphaned";
                File.Move(markerPath, preservedPath);
                logger.LogWarning("Preserved orphaned deletion preparation marker. MarkerPath={MarkerPath} PreservedPath={PreservedPath}", markerPath, preservedPath);
            }
            catch (Exception exception) when (IsFileSystemFailure(exception))
            {
                logger.LogWarning(exception, "Failed to preserve orphaned deletion preparation marker. MarkerPath={MarkerPath}", markerPath);
            }
        }
    }

    public void CleanupPending(string minecraftDirectory, CancellationToken cancellationToken)
    {
        var versionsDirectory = GetVersionsDirectory(minecraftDirectory);
        if (!Directory.Exists(versionsDirectory))
            return;

        string[] directories;
        try
        {
            directories = Directory.GetDirectories(versionsDirectory, "*", SearchOption.TopDirectoryOnly)
                .Where(PendingInstanceDeletionDirectory.IsPending)
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            logger.LogWarning(
                exception,
                "Failed to enumerate pending instance deletion directories. VersionsDirectory={VersionsDirectory}",
                versionsDirectory);
            return;
        }

        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TryDelete(minecraftDirectory, directory);
        }
    }

    private void LogCollision(string versionName, string stagedDirectory, int attempt)
    {
        logger.LogWarning(
            "Pending deletion directory collision. VersionName={VersionName} StagedDirectory={StagedDirectory} Attempt={Attempt} MaxAttempts={MaxAttempts}",
            versionName,
            stagedDirectory,
            attempt,
            MaxStageAttempts);
    }

    private void TryDeletePreparationMarker(string markerPath)
    {
        try
        {
            File.Delete(markerPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            logger.LogWarning(
                exception,
                "Failed to remove pending deletion preparation marker after staging failed. MarkerPath={MarkerPath}",
                markerPath);
        }
    }

    private void TryDeletePreparationMarkerIfOrdinary(
        string sourceDirectory,
        string markerPath)
    {
        try
        {
            if (Directory.Exists(sourceDirectory)
                && !MinecraftPathGuard.IsLinkReparsePoint(sourceDirectory))
            {
                TryDeletePreparationMarker(markerPath);
            }
        }
        catch (Exception exception) when (IsFileSystemFailure(exception))
        {
            logger.LogWarning(exception, "Deletion preparation marker could not be removed. MarkerPath={MarkerPath}", markerPath);
        }
    }

    private static void DeleteDirectorySafely(string path, bool recursive)
    {
        if (!Directory.Exists(path))
            return;
        if (!recursive || MinecraftPathGuard.IsLinkReparsePoint(path))
        {
            Directory.Delete(path, recursive: false);
            return;
        }

        foreach (var childDirectory in Directory.EnumerateDirectories(path))
            DeleteDirectorySafely(childDirectory, recursive: true);
        foreach (var file in Directory.EnumerateFiles(path))
        {
            TryClearReadOnly(file);
            File.Delete(file);
        }

        TryClearReadOnly(path);
        Directory.Delete(path, recursive: false);
    }

    private static void TryClearReadOnly(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }
        catch (Exception exception) when (IsFileSystemFailure(exception))
        {
        }
    }

    private bool CanDeleteStagedDirectory(string stagedDirectory)
    {
        if (!Directory.Exists(stagedDirectory))
            return false;
        if (MinecraftPathGuard.IsLinkReparsePoint(stagedDirectory))
            return true;
        if (File.Exists(Path.Combine(stagedDirectory, PendingInstanceDeletionDirectory.AbortedMarkerFileName)))
            return false;
        return PendingInstanceDeletionDirectory.TryReadValidMarker(stagedDirectory, out _);
    }

    private static bool PathExists(string path) => Directory.Exists(path) || File.Exists(path);

    private static bool IsFileSystemFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException or Win32Exception or PlatformNotSupportedException;

    private static string GetVersionsDirectory(string minecraftDirectory) =>
        Path.GetFullPath(Path.Combine(minecraftDirectory, "versions"));

    private static void EnsureDirectChild(string parentDirectory, string childDirectory)
    {
        if (!string.Equals(Path.GetDirectoryName(childDirectory), parentDirectory, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Pending deletion directory must be a direct child of the versions directory.", nameof(childDirectory));
    }

    private sealed record StageContext(
        string SourceDirectory,
        string VersionsDirectory,
        string MarkerPath,
        string VersionName);
}
