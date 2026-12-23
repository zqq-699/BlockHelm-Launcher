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
    private static async Task ValidateAndPrepareRestoredInstanceAsync(
        string restoredDirectory,
        string expectedVersionName,
        string finalInstanceDirectory,
        CancellationToken cancellationToken)
    {
        EnsureNoReparsePoints(restoredDirectory);
        var settingsPath = GetInstanceSettingsPath(restoredDirectory);
        var restoredInstance = File.Exists(settingsPath)
            ? JsonSerializer.Deserialize<GameInstance>(await File.ReadAllTextAsync(settingsPath, cancellationToken), JsonOptions)
            : new GameInstance();
        restoredInstance ??= new GameInstance();
        var versionJsonPath = InstanceVersionFiles.TryResolveVersionJsonPath(restoredDirectory, Path.GetFileName(restoredDirectory))
            ?? throw new InvalidDataException("Backup does not contain an unambiguous version JSON.");
        var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(versionJsonPath, cancellationToken))!.AsObject();
        var oldId = json["id"]?.GetValue<string>();
        if (json["jar"]?.GetValue<string>() is { } jar && string.Equals(jar, oldId, StringComparison.OrdinalIgnoreCase))
            json["jar"] = expectedVersionName;
        var targetJson = Path.Combine(restoredDirectory, $"{expectedVersionName}.json");
        var sourceJar = Path.ChangeExtension(versionJsonPath, ".jar");
        var targetJar = Path.Combine(restoredDirectory, $"{expectedVersionName}.jar");
        if (!string.Equals(sourceJar, targetJar, StringComparison.OrdinalIgnoreCase) && File.Exists(sourceJar))
            File.Move(sourceJar, targetJar, overwrite: true);
        json["id"] = expectedVersionName;
        await AtomicJsonFileWriter.WriteAsync(targetJson, json, JsonOptions, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(versionJsonPath, targetJson, StringComparison.OrdinalIgnoreCase)) File.Delete(versionJsonPath);
        restoredInstance.IconSource = InstanceIconPaths.ToStorage(restoredInstance.IconSource, restoredInstance.InstanceDirectory);
        restoredInstance.Name = expectedVersionName;
        restoredInstance.VersionName = expectedVersionName;
        restoredInstance.InstanceDirectory = finalInstanceDirectory;
        await AtomicJsonFileWriter.WriteAsync(settingsPath, restoredInstance, JsonOptions, cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool TryReadValidRestoreMarker(
        string stagingDirectory,
        out RestoreTransactionMarker marker)
    {
        marker = default!;
        try
        {
            var markerPath = Path.Combine(stagingDirectory, RestoreMarkerFileName);
            if (!File.Exists(markerPath)
                || (File.GetAttributes(markerPath) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
            var parsed = JsonSerializer.Deserialize<RestoreTransactionMarker>(File.ReadAllText(markerPath), JsonOptions);
            if (parsed is null
                || parsed.SchemaVersion is not (1 or 2 or 3)
                || !Guid.TryParseExact(parsed.TransactionId, "N", out _)
                || !VersionDirectoryName.IsSafeDirectoryName(parsed.VersionName)
                || parsed.State is not (RestoreStateExtracting or RestoreStatePrepared or RestoreStateCommitted))
            {
                return false;
            }
            if (!string.Equals(
                    Path.GetFileName(stagingDirectory),
                    $"{RestoreDirectoryPrefix}{parsed.TransactionId}",
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            marker = parsed;
            return true;
        }
        catch (Exception exception) when (exception is IOException
                                           or UnauthorizedAccessException
                                           or JsonException
                                           or ArgumentException)
        {
            return false;
        }
    }

    private static void TryDeleteLegacyRestoreOwner(string directory)
    {
        if (!Directory.Exists(directory)
            || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            return;
        var ownerPath = GetRestoreOwnerPath(directory);
        try
        {
            if (File.Exists(ownerPath)
                && (File.GetAttributes(ownerPath) & FileAttributes.ReparsePoint) == 0)
                File.Delete(ownerPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void DeleteRestoreSubdirectory(string directory)
    {
        if (!Directory.Exists(directory))
            return;
        DeleteTreeWithoutFollowingReparsePoints(directory);
    }

    private void QuarantineRestoreMarker(string stagingDirectory, string reason)
    {
        var markerPath = Path.Combine(stagingDirectory, RestoreMarkerFileName);
        var conflictPath = Path.Combine(stagingDirectory, RestoreConflictMarkerFileName);
        try
        {
            if (File.Exists(markerPath))
                File.Move(markerPath, conflictPath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError(exception, "Failed to quarantine conflicted restore marker. Directory={Directory}", stagingDirectory);
        }
        logger.LogError(
            "Restore recovery stopped to preserve data because recovery state was ambiguous. Directory={Directory} Reason={Reason}",
            stagingDirectory,
            reason);
    }
}
