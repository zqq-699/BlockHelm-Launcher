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

using Launcher.Infrastructure.FileSystem;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using Launcher.Application;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Persistence;

internal sealed class GameInstanceSettingsStore(ILogger logger)
{
    private const string LauncherDirectoryName = LauncherApplicationIdentity.StorageDirectoryName;
    private const string InstanceSettingsFileName = "instance-settings.json";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public async Task<IReadOnlyList<GameInstance>> LoadAsync(
        string minecraftDirectory,
        int defaultMemoryMb,
        CancellationToken cancellationToken,
        ISet<string>? unavailableDirectories = null)
    {
        var versionsDirectory = Path.Combine(minecraftDirectory, "versions");
        var storedInstances = new List<GameInstance>();
        foreach (var versionDirectory in EnumerateDirectories(versionsDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (ShouldIgnoreDirectory(versionDirectory))
                    continue;

                var settingsPath = GetSettingsPath(versionDirectory);
                var versionName = Path.GetFileName(versionDirectory);
                if (!File.Exists(settingsPath) && InstanceVersionFiles.TryResolveVersionJsonPath(versionDirectory, versionName) is null)
                    continue;
                var digest = InstanceSettingsFingerprint.Digest(versionDirectory);
                var instance = File.Exists(settingsPath)
                    ? await TryLoadAsync(settingsPath, cancellationToken).ConfigureAwait(false)
                    : null;
                if (instance is null)
                {
                    var createdAt = new DateTimeOffset(Directory.GetCreationTimeUtc(versionDirectory));
                    instance = new GameInstance { CreatedAt = createdAt, UpdatedAt = createdAt, MemoryMb = defaultMemoryMb };
                }
                instance.IconSource = InstanceIconPaths.Resolve(instance.IconSource, instance.InstanceDirectory, versionDirectory);
                instance.Name = versionName;
                instance.VersionName = versionName;
                instance.InstanceDirectory = MinecraftDirectoryPath.Normalize(versionDirectory);
                instance.LaunchCount = Math.Max(0, instance.LaunchCount);
                instance.TotalPlayTimeSeconds = Math.Max(0L, instance.TotalPlayTimeSeconds);
                if (digest != InstanceSettingsFingerprint.Digest(versionDirectory))
                    throw new GameInstanceMutationConflictException(versionDirectory, versionName);
                InstanceSettingsFingerprint.Observe(instance, digest);
                storedInstances.Add(instance);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or GameInstanceMutationConflictException)
            {
                unavailableDirectories?.Add(MinecraftDirectoryPath.Normalize(versionDirectory));
                logger.LogWarning(exception, "Unable to read instance directory. InstanceDirectory={InstanceDirectory}", versionDirectory);
            }
        }

        return storedInstances;
    }

    public async Task<int> SaveAsync(
        IReadOnlyCollection<GameInstance> instances,
        string minecraftDirectory,
        CancellationToken cancellationToken)
    {
        var persistedCount = 0;
        var persistedVersionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var instance in instances)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var versionName = GetVersionName(instance);
            if (string.IsNullOrWhiteSpace(versionName) || !persistedVersionNames.Add(versionName))
                continue;

            var versionDirectory = new VersionDirectoryManager(logger).GetVersionDirectory(minecraftDirectory, versionName);
            if (!MinecraftDirectoryPath.Equals(versionDirectory, instance.InstanceDirectory))
                throw new GameInstanceMutationConflictException(instance.InstanceDirectory, versionName);
            if (!Directory.Exists(versionDirectory))
                continue;

            var snapshot = CreateStorageSnapshot(instance, versionDirectory, versionName);
            await SaveSnapshotAsync(instance, versionDirectory, snapshot, cancellationToken)
                .ConfigureAwait(false);
            persistedCount++;
        }

        return persistedCount;
    }

    public async Task UpdateAsync(
        GameInstance instance,
        string minecraftDirectory,
        CancellationToken cancellationToken)
    {
        var versionName = GetVersionName(instance);
        var versionDirectory = new VersionDirectoryManager(logger).GetVersionDirectory(minecraftDirectory, versionName);
        if (!MinecraftDirectoryPath.Equals(versionDirectory, instance.InstanceDirectory))
            throw new GameInstanceMutationConflictException(instance.InstanceDirectory, versionName);
        if (!Directory.Exists(versionDirectory))
            throw new DirectoryNotFoundException($"Instance directory not found: {versionDirectory}");
        if (InstanceSettingsFingerprint.IsObserved(instance))
            InstanceSettingsFingerprint.EnsureCurrent(instance);
        var snapshot = CreateStorageSnapshot(instance, versionDirectory, versionName);
        await SaveSnapshotAsync(instance, versionDirectory, snapshot, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task SaveSnapshotAsync(
        GameInstance instance,
        string directory,
        GameInstance snapshot,
        CancellationToken cancellationToken)
    {
        var previousDigest = InstanceSettingsFingerprint.Digest(directory);
        if (InstanceSettingsFingerprint.IsObserved(instance))
            InstanceSettingsFingerprint.EnsureCurrent(instance);
        else if (previousDigest != "missing")
            throw new GameInstanceMutationConflictException(directory, snapshot.VersionName);
        var storage = JsonSerializer.SerializeToNode(snapshot, JsonOptions)!.AsObject();
        var settingsPath = GetSettingsPath(directory);
        if (previousDigest != "missing")
        {
            try
            {
                var original = JsonNode.Parse(await File.ReadAllTextAsync(settingsPath, cancellationToken)) as JsonObject;
                if (original is not null)
                {
                    var legacyId = original.FirstOrDefault(property => property.Key.Equals("Id", StringComparison.OrdinalIgnoreCase));
                    var versionsDirectory = Path.GetDirectoryName(directory)!;
                    if (legacyId.Key is not null && legacyId.Value is not null
                        && InstanceDirectoryClassifier.HasPendingTransactions(Directory.EnumerateDirectories(versionsDirectory)))
                        storage[legacyId.Key] = legacyId.Value.DeepClone();
                }
            }
            catch (JsonException) { /* Damaged settings can be replaced by an explicit user save. */ }
        }
        var writtenDigest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(storage, JsonOptions)));
        await AtomicJsonFileWriter.WriteAsync(settingsPath, storage, JsonOptions, cancellationToken,
            validateDestination: () =>
            {
                if (!Directory.Exists(directory) || previousDigest != InstanceSettingsFingerprint.Digest(directory))
                    throw new GameInstanceMutationConflictException(directory, snapshot.VersionName);
            }).ConfigureAwait(false);
        if (writtenDigest != InstanceSettingsFingerprint.Digest(directory))
            throw new GameInstanceMutationConflictException(directory, snapshot.VersionName);
        // Keep the digest of our own bytes, never adopt an external writer's later contents.
        InstanceSettingsFingerprint.Observe(instance, writtenDigest);
    }

    public async Task CompleteRenameAsync(
        string versionDirectory,
        string newVersionName,
        string? newIconSource,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken)
    {
        var settingsPath = GetSettingsPath(versionDirectory);
        if (!File.Exists(settingsPath))
            throw new FileNotFoundException("Instance settings were not found while completing rename.", settingsPath);

        var digest = InstanceSettingsFingerprint.Digest(versionDirectory);
        var instance = await TryLoadAsync(settingsPath, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("Instance settings could not be read while completing rename.");

        instance.Name = newVersionName;
        instance.VersionName = newVersionName;
        instance.InstanceDirectory = versionDirectory;
        instance.IconSource = newIconSource;
        instance.UpdatedAt = updatedAt;
        var snapshot = CreateStorageSnapshot(instance, versionDirectory, newVersionName);
        // A legacy default may still refer to this ID. Keep that existing evidence
        // through crash recovery until selection migration has committed.
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(settingsPath, cancellationToken)) as System.Text.Json.Nodes.JsonObject;
        var stored = JsonSerializer.SerializeToNode(snapshot, JsonOptions)!.AsObject();
        var oldId = legacy?.FirstOrDefault(property => property.Key.Equals("Id", StringComparison.OrdinalIgnoreCase));
        if (oldId?.Value is { } legacyId)
            stored["Id"] = legacyId.DeepClone();
        await AtomicJsonFileWriter.WriteAsync(settingsPath, stored, JsonOptions, cancellationToken,
                validateDestination: () =>
                {
                    if (!Directory.Exists(versionDirectory) || digest != InstanceSettingsFingerprint.Digest(versionDirectory))
                        throw new GameInstanceMutationConflictException(versionDirectory, newVersionName);
                })
            .ConfigureAwait(false);
    }

    public async Task PrepareInstallAsync(
        string pendingDirectory,
        string finalDirectory,
        string logicalVersionName,
        GameInstance instance,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(pendingDirectory))
            throw new DirectoryNotFoundException($"Install staging directory not found: {pendingDirectory}");
        var settingsPath = GetSettingsPath(pendingDirectory);
        var snapshot = CreateStorageSnapshot(instance, finalDirectory, logicalVersionName);
        await AtomicJsonFileWriter.WriteAsync(settingsPath, snapshot, JsonOptions, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<GameInstance?> TryLoadAsync(string settingsPath, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = File.OpenRead(settingsPath);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var instance = document.RootElement.Deserialize<GameInstance>(JsonOptions);
            if (instance is not null)
            {
                if (!HasJsonProperty(document.RootElement, nameof(GameInstance.AfterLaunchLauncherAction))
                    && TryGetJsonProperty(document.RootElement, "MinimizeLauncherAfterLaunch", out var legacyMinimize)
                    && legacyMinimize.ValueKind == JsonValueKind.True)
                {
                    instance.AfterLaunchLauncherAction = AfterLaunchLauncherAction.Minimize;
                }

                Normalize(instance);
            }
            return instance;
        }
        catch (JsonException exception)
        {
            logger.LogWarning(exception, "Ignored invalid game instance settings. SettingsPath={SettingsPath}", settingsPath);
            return null;
        }
    }

    private static void Normalize(GameInstance instance)
    {
        if (!Enum.IsDefined(instance.MemorySettingsMode))
            instance.MemorySettingsMode = MemorySettingsMode.Manual;
        if (!Enum.IsDefined(instance.AfterLaunchLauncherAction))
            instance.AfterLaunchLauncherAction = AfterLaunchLauncherAction.KeepOpen;
        if (instance.MemoryMb <= 0)
            instance.MemoryMb = LauncherDefaults.DefaultMemoryMb;
    }

    private static bool HasJsonProperty(JsonElement element, string propertyName)
        => TryGetJsonProperty(element, propertyName, out _);

    private static bool TryGetJsonProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static GameInstance CreateStorageSnapshot(GameInstance instance, string versionDirectory, string versionName)
    {
        return new GameInstance
        {
            Name = versionName,
            MinecraftVersion = instance.MinecraftVersion,
            Loader = instance.Loader,
            LoaderVersion = instance.LoaderVersion,
            VersionName = versionName,
            VersionType = instance.VersionType,
            Description = instance.Description,
            IconSource = InstanceIconPaths.ToStorage(instance.IconSource, versionDirectory),
            InstanceDirectory = versionDirectory,
            BackupDirectory = instance.BackupDirectory,
            MemorySettingsMode = instance.MemorySettingsMode,
            MemoryMb = instance.MemoryMb,
            WindowWidth = instance.WindowWidth,
            WindowHeight = instance.WindowHeight,
            PreLaunchCommand = instance.PreLaunchCommand,
            WaitForPreLaunchCommand = instance.WaitForPreLaunchCommand,
            PostExitCommand = instance.PostExitCommand,
            JvmArguments = instance.JvmArguments,
            GameArguments = instance.GameArguments,
            LaunchSettingsMode = instance.LaunchSettingsMode,
            JavaSettingsMode = instance.JavaSettingsMode,
            JavaSelectionMode = instance.JavaSelectionMode,
            SelectedJavaExecutablePath = instance.SelectedJavaExecutablePath,
            CheckFilesBeforeLaunch = instance.CheckFilesBeforeLaunch,
            AutoRepairMissingFiles = instance.AutoRepairMissingFiles,
            AfterLaunchLauncherAction = instance.AfterLaunchLauncherAction,
            LaunchFullScreen = instance.LaunchFullScreen,
            AutoJoinServerAddress = instance.AutoJoinServerAddress,
            LaunchCount = Math.Max(0, instance.LaunchCount),
            TotalPlayTimeSeconds = Math.Max(0L, instance.TotalPlayTimeSeconds),
            CreatedAt = instance.CreatedAt,
            UpdatedAt = instance.UpdatedAt
        };
    }

    private static string GetSettingsPath(string versionDirectory)
        => Path.Combine(versionDirectory, LauncherDirectoryName, InstanceSettingsFileName);

    private static bool ShouldIgnoreDirectory(string versionDirectory)
    {
        if (!InstanceDirectoryClassifier.IsInstanceDirectory(versionDirectory))
        {
            return true;
        }

        var markerStatus = PendingInstanceRenameMarkerFile.Read(versionDirectory).Status;
        return markerStatus is PendingInstanceRenameMarkerStatus.Valid
            or PendingInstanceRenameMarkerStatus.Unreadable;
    }

    private static string GetVersionName(GameInstance instance)
        => string.IsNullOrWhiteSpace(instance.VersionName) ? instance.MinecraftVersion : instance.VersionName;

    private static IEnumerable<string> EnumerateDirectories(string directory)
    {
        try { return Directory.EnumerateDirectories(directory).ToArray(); }
        catch (DirectoryNotFoundException) { return []; }
    }
}
