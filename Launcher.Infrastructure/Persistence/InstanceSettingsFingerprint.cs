/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Launcher.Application;
using Launcher.Application.Services;
using Launcher.Domain.Models;

namespace Launcher.Infrastructure.Persistence;

/// <summary>
/// Tracks the last observed settings file digest for loaded <see cref="GameInstance"/> objects
/// using pure managed file I/O so UI editor refreshes can distinguish unchanged reads from external edits.
/// </summary>
internal static class InstanceSettingsFingerprint
{
    private sealed record Snapshot(string Directory, string SettingsDigest);

    private static readonly ConditionalWeakTable<GameInstance, Snapshot> Snapshots = new();

    internal static string SettingsPath(string directory) =>
        Path.Combine(directory, LauncherApplicationIdentity.StorageDirectoryName, "instance-settings.json");

    internal static string Digest(string directory)
    {
        var path = SettingsPath(directory);
        return File.Exists(path)
            ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))
            : "missing";
    }

    internal static void Observe(GameInstance instance)
    {
        Observe(instance, Digest(instance.InstanceDirectory));
    }

    internal static void Observe(GameInstance instance, string digest)
    {
        var snapshot = new Snapshot(MinecraftDirectoryPath.Normalize(instance.InstanceDirectory), digest);
        lock (Snapshots)
        {
            Snapshots.Remove(instance);
            Snapshots.Add(instance, snapshot);
        }
    }

    internal static bool IsObserved(GameInstance instance) => Snapshots.TryGetValue(instance, out _);

    internal static void AdoptObservation(GameInstance target, GameInstance source)
    {
        if (!Snapshots.TryGetValue(source, out var snapshot)
            || !MinecraftDirectoryPath.Equals(snapshot.Directory, target.InstanceDirectory))
        {
            return;
        }

        Observe(target, snapshot.SettingsDigest);
    }

    internal static void EnsureCurrent(GameInstance instance)
    {
        if (!Snapshots.TryGetValue(instance, out var snapshot)
            || !MinecraftDirectoryPath.Equals(snapshot.Directory, instance.InstanceDirectory)
            || !Directory.Exists(instance.InstanceDirectory)
            || snapshot.SettingsDigest != Digest(instance.InstanceDirectory))
        {
            throw new GameInstanceMutationConflictException(instance.InstanceDirectory, instance.VersionName);
        }
    }

    internal static bool CanReuseSnapshot(GameInstance previous, GameInstance current, bool allowOlderRead = false)
    {
        if (!Snapshots.TryGetValue(previous, out var oldSnapshot)
            || !Snapshots.TryGetValue(current, out var newSnapshot)
            || !MinecraftDirectoryPath.Equals(oldSnapshot.Directory, previous.InstanceDirectory)
            || !MinecraftDirectoryPath.Equals(newSnapshot.Directory, current.InstanceDirectory)
            || !MinecraftDirectoryPath.Equals(oldSnapshot.Directory, newSnapshot.Directory))
        {
            return false;
        }

        if (oldSnapshot.SettingsDigest == newSnapshot.SettingsDigest)
            return true;

        if (!allowOlderRead)
            return false;

        // A scan can finish after a newer local save. Keep its still-current editor
        // rather than replacing it with the older read result.
        try
        {
            return Directory.Exists(previous.InstanceDirectory)
                   && Digest(previous.InstanceDirectory) == oldSnapshot.SettingsDigest;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
