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

using Launcher.Application;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace Launcher.Infrastructure.FileSystem;

public sealed partial class InstanceBackupService
{
    public async Task RecoverPendingRestoresAsync(
        string minecraftDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(minecraftDirectory);
        var versionsDirectory = Path.GetFullPath(Path.Combine(minecraftDirectory, "versions"));
        if (!Directory.Exists(versionsDirectory))
            return;
        foreach (var stagingDirectory in Directory.EnumerateDirectories(
                     versionsDirectory,
                     $"{RestoreDirectoryPrefix}*",
                     SearchOption.TopDirectoryOnly).ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await RecoverRestoreDirectoryAsync(minecraftDirectory, stagingDirectory, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException
                                               or UnauthorizedAccessException
                                               or JsonException
                                               or ArgumentException
                                               or InvalidDataException)
            {
                logger.LogWarning(
                    exception,
                    "Failed to recover one pending instance restore; remaining transactions will continue. Directory={Directory}",
                    stagingDirectory);
            }
        }
    }

    private async Task RecoverRestoreDirectoryAsync(
        string minecraftDirectory,
        string stagingDirectory,
        CancellationToken cancellationToken)
    {
        var versionsDirectory = Path.GetFullPath(Path.Combine(minecraftDirectory, "versions"));
        var normalizedStagingDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingDirectory));
        cancellationToken.ThrowIfCancellationRequested();
        // A refresh must not queue behind an active restore and then act on its old marker.
        using var mutationLock = CrossProcessVersionLock.TryAcquire(
            CrossProcessVersionLock.GetMutationPath(minecraftDirectory));
        if (mutationLock is null || !Directory.Exists(normalizedStagingDirectory))
            return;

        if (!string.Equals(
                Path.GetDirectoryName(normalizedStagingDirectory),
                versionsDirectory,
                StringComparison.OrdinalIgnoreCase)
            || (File.GetAttributes(normalizedStagingDirectory) & FileAttributes.ReparsePoint) != 0)
        {
            logger.LogWarning(
                "Restore staging was preserved because its path is unsafe. Directory={Directory}",
                normalizedStagingDirectory);
            return;
        }

        if (File.Exists(Path.Combine(normalizedStagingDirectory, RestoreConflictMarkerFileName)))
            return;
        if (!TryReadValidRestoreMarker(normalizedStagingDirectory, out var marker))
        {
            if (!File.Exists(Path.Combine(normalizedStagingDirectory, RestoreMarkerFileName)))
            {
                var suffix = Path.GetFileName(normalizedStagingDirectory)[RestoreDirectoryPrefix.Length..];
                if (Guid.TryParseExact(suffix, "N", out _))
                {
                    using var activeLock = TryAcquireRestoreActiveLock(minecraftDirectory, suffix);
                    if (activeLock is null) return;
                    if (TryRemoveLegacyRestoreExtraction(normalizedStagingDirectory, versionsDirectory)) return;
                }
            }
            logger.LogWarning(
                "Restore staging was preserved because its transaction marker is missing or invalid. Directory={Directory}",
                normalizedStagingDirectory);
            return;
        }

        var currentDirectory = Path.Combine(versionsDirectory, marker.VersionName);
        var previousDirectory = Path.Combine(normalizedStagingDirectory, "previous");
        var restoredDirectory = Path.Combine(normalizedStagingDirectory, "restored");
        var markerPath = Path.Combine(normalizedStagingDirectory, RestoreMarkerFileName);

        if (string.Equals(marker.State, RestoreStateExtracting, StringComparison.Ordinal))
        {
            using var activeLock = TryAcquireRestoreActiveLock(minecraftDirectory, marker.TransactionId);
            if (activeLock is null) return;
            if (Directory.Exists(previousDirectory) || File.Exists(previousDirectory))
            {
                logger.LogWarning("Interrupted restore extraction was preserved because previous instance data exists. Directory={Directory}", normalizedStagingDirectory);
                return;
            }
            DeleteLocallyOwnedRestoreStaging(normalizedStagingDirectory, versionsDirectory, marker.TransactionId);
            logger.LogInformation("Removed interrupted restore extraction. Directory={Directory}", normalizedStagingDirectory);
            return;
        }

        if (string.Equals(marker.State, RestoreStatePrepared, StringComparison.Ordinal))
        {
            if (Directory.Exists(previousDirectory))
            {
                if (!Directory.Exists(currentDirectory) && !File.Exists(currentDirectory))
                {
                    Directory.Move(previousDirectory, currentDirectory);
                    DeleteRestoreSubdirectory(restoredDirectory);
                    File.Delete(markerPath);
                    TryDeleteLegacyRestoreOwner(currentDirectory);
                    TryDeleteEmptyDirectory(normalizedStagingDirectory);
                    logger.LogWarning(
                        "Rolled back interrupted instance restore. Directory={Directory}",
                        currentDirectory);
                    return;
                }

                if (Directory.Exists(restoredDirectory))
                {
                    QuarantineRestoreMarker(
                        normalizedStagingDirectory,
                        "current directory already exists while restored directory was not moved");
                    return;
                }

                marker = marker with { State = RestoreStateCommitted };
                await AtomicJsonFileWriter.WriteAsync(markerPath, marker, JsonOptions, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            else
            {
                DeleteRestoreSubdirectory(restoredDirectory);
                File.Delete(markerPath);
                TryDeleteEmptyDirectory(normalizedStagingDirectory);
                return;
            }
        }

        if (!string.Equals(marker.State, RestoreStateCommitted, StringComparison.Ordinal))
        {
            QuarantineRestoreMarker(normalizedStagingDirectory, "unknown restore state");
            return;
        }
        if (!Directory.Exists(currentDirectory))
        {
            if (File.Exists(currentDirectory) || !Directory.Exists(previousDirectory))
            {
                QuarantineRestoreMarker(normalizedStagingDirectory, "committed instance is missing and rollback data is unavailable");
                return;
            }

            Directory.Move(previousDirectory, currentDirectory);
            DeleteRestoreSubdirectory(restoredDirectory);
            File.Delete(markerPath);
            TryDeleteLegacyRestoreOwner(currentDirectory);
            TryDeleteEmptyDirectory(normalizedStagingDirectory);
            logger.LogWarning(
                "Rolled back committed restore because the published instance was missing. Directory={Directory}",
                currentDirectory);
            return;
        }

        DeleteRestoreSubdirectory(previousDirectory);
        DeleteRestoreSubdirectory(restoredDirectory);
        File.Delete(markerPath);
        TryDeleteLegacyRestoreOwner(currentDirectory);
        TryDeleteEmptyDirectory(normalizedStagingDirectory);
        logger.LogInformation(
            "Completed interrupted instance restore cleanup. Directory={Directory}",
            currentDirectory);
    }
}
