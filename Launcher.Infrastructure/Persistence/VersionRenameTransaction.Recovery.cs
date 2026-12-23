/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 *
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Launcher.Application;
using Launcher.Application.Services;
using Launcher.Infrastructure.FileSystem;
using Launcher.Domain.Models;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Persistence;

internal sealed partial class VersionRenameTransaction
{
    public async Task RecoverAllAsync(string minecraftDirectory, CancellationToken cancellationToken)
    {
        var versionsDirectory = Path.GetFullPath(Path.Combine(minecraftDirectory, "versions"));
        if (!Directory.Exists(versionsDirectory))
            return;

        foreach (var directory in EnumerateDirectories(versionsDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                {
                    logger.LogWarning(
                        "Pending instance rename recovery skipped a reparse point directory. Directory={Directory}",
                        directory);
                    continue;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(
                    exception,
                    "Pending instance rename recovery could not inspect directory attributes. Directory={Directory}",
                    directory);
                continue;
            }

            var isPendingStagingDirectory = PendingInstanceRenameDirectory.IsPending(directory);
            if (!isPendingStagingDirectory)
                TryDeleteAbortedMarker(directory);

            var markerResult = await PendingInstanceRenameMarkerFile.ReadAsync(directory, cancellationToken)
                .ConfigureAwait(false);
            if (markerResult.Status == PendingInstanceRenameMarkerStatus.Missing && isPendingStagingDirectory)
            {
                var abortedResult = await PendingInstanceRenameMarkerFile.ReadAsync(
                        directory,
                        cancellationToken,
                        readAbortedMarker: true)
                    .ConfigureAwait(false);
                if (abortedResult.Status == PendingInstanceRenameMarkerStatus.Valid)
                {
                    var abortedPath = Path.Combine(directory, PendingInstanceRenameDirectory.AbortedMarkerFileName);
                    var activePath = PendingInstanceRenameDirectory.GetMarkerPath(directory);
                    try
                    {
                        File.Move(abortedPath, activePath, overwrite: true);
                        logger.LogInformation(
                            "Resuming legacy aborted instance rename from staging. Directory={Directory}",
                            directory);
                        markerResult = abortedResult;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(
                            exception,
                            "Failed to resume legacy aborted instance rename from staging. Directory={Directory}",
                            directory);
                        continue;
                    }
                }
                else if (abortedResult.Status == PendingInstanceRenameMarkerStatus.Invalid)
                {
                    logger.LogWarning(
                        abortedResult.Exception,
                        "Invalid legacy aborted rename marker was preserved in a staging directory. Directory={Directory}",
                        directory);
                    continue;
                }
                else if (abortedResult.Status == PendingInstanceRenameMarkerStatus.Unreadable)
                {
                    logger.LogWarning(
                        abortedResult.Exception,
                        "Legacy aborted rename marker could not be read and remains for a later retry. Directory={Directory}",
                        directory);
                    continue;
                }
            }
            if (markerResult.Status == PendingInstanceRenameMarkerStatus.Missing)
                continue;
            if (markerResult.Status == PendingInstanceRenameMarkerStatus.Invalid)
            {
                HandleInvalidMarker(directory, markerResult.Exception);
                continue;
            }
            if (markerResult.Status == PendingInstanceRenameMarkerStatus.Unreadable)
            {
                logger.LogWarning(
                    markerResult.Exception,
                    "Pending instance rename marker could not be read and remains for a later retry. MarkerPath={MarkerPath}",
                    PendingInstanceRenameDirectory.GetMarkerPath(directory));
                continue;
            }

            var marker = markerResult.Marker!;

            try
            {
                if (PendingInstanceRenameDirectory.IsPending(directory))
                {
                    await CompleteCommittedRenameAsync(directory, marker, CancellationToken.None).ConfigureAwait(false);
                    continue;
                }

                var directoryName = Path.GetFileName(directory);
                if (string.Equals(directoryName, marker.NewName, StringComparison.Ordinal))
                {
                    await CompleteCommittedRenameAsync(directory, marker, CancellationToken.None).ConfigureAwait(false);
                    continue;
                }

                if (!string.Equals(directoryName, marker.OldName, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Pending rename marker does not match its directory.");

                var destinationDirectory = GetDestinationDirectory(directory, marker.NewName);
                if (!MinecraftDirectoryPath.Equals(directory, destinationDirectory) && IsPathOccupied(destinationDirectory))
                {
                    await RollbackRenameAsync(directory, marker, CancellationToken.None).ConfigureAwait(false);
                    continue;
                }

                var staging = await MoveSourceToStagingAsync(
                    directory, marker, CancellationToken.None, rollbackMarkerOnFailure: false).ConfigureAwait(false);
                await CompleteCommittedRenameAsync(staging.Directory, staging.Marker, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception,
                    "Pending instance rename remains for a later retry. Directory={Directory} OldName={OldName} NewName={NewName}",
                    directory,
                    marker.OldName,
                    marker.NewName);
            }
        }
    }

    private static void ValidateNewTransaction(string sourceDirectory, string destinationDirectory, string oldVersionName)
    {
        if (!Directory.Exists(sourceDirectory))
            throw new DirectoryNotFoundException($"Version directory not found: {sourceDirectory}");
        if ((File.GetAttributes(sourceDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Version directory must not be a reparse point: {sourceDirectory}");
        _ = InstanceVersionFiles.GetJsonPath(sourceDirectory, oldVersionName);
        if (!MinecraftDirectoryPath.Equals(sourceDirectory, destinationDirectory) && IsPathOccupied(destinationDirectory))
            throw new InstanceInstallNameConflictException(Path.GetFileName(destinationDirectory));
        if (PendingInstanceInstallDirectory.IsLogicalNameReserved(
                Path.GetDirectoryName(destinationDirectory)!,
                Path.GetFileName(destinationDirectory)))
        {
            throw new InstanceInstallNameConflictException(Path.GetFileName(destinationDirectory));
        }
        if (File.Exists(PendingInstanceRenameDirectory.GetMarkerPath(sourceDirectory)))
            throw new IOException($"Version directory already has a pending rename marker: {sourceDirectory}");
    }

    private PendingInstanceRenameMarker CreateMarker(
        string oldName,
        string newName,
        string? newIconSource,
        DateTimeOffset updatedAt) => new()
    {
        TransactionId = guidFactory().ToString("N"),
        OldName = oldName,
        NewName = newName,
        NewIconSource = newIconSource,
        UpdatedAtUtc = updatedAt
    };
}
