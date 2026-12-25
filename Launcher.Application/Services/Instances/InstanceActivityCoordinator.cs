/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

namespace Launcher.Application.Services;

/// <summary>Coordinates launches, cleanup, exports, and deletion for instances managed by this launcher process.</summary>
public sealed class InstanceActivityCoordinator
{
    private readonly object sync = new();
    private readonly Dictionary<string, int> launches = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> exports = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> cleanups = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> deletions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> renames = new(StringComparer.OrdinalIgnoreCase);

    public bool IsExporting(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return false;

        var key = NormalizeKey(directory);
        lock (sync)
            return exports.ContainsKey(key);
    }

    public IDisposable EnterLaunch(string directory)
    {
        var key = NormalizeKey(directory);
        lock (sync)
        {
            if (cleanups.Contains(key)) throw new InvalidOperationException("Instance cleanup is in progress.");
            if (deletions.Contains(key)) throw new InstanceBusyException(InstanceBusyReason.Deleting);
            if (renames.Contains(key)) throw new InstanceBusyException(InstanceBusyReason.Renaming);
            launches.TryGetValue(key, out var count);
            launches[key] = count + 1;
        }
        return new Lease(() => { lock (sync) { if (launches.TryGetValue(key, out var count) && --count <= 0) launches.Remove(key); else if (count > 0) launches[key] = count; } });
    }

    public IDisposable EnterCleanup(string directory)
    {
        var key = NormalizeKey(directory);
        lock (sync)
        {
            if (launches.ContainsKey(key)
                || exports.ContainsKey(key)
                || deletions.Contains(key)
                || renames.Contains(key)
                || !cleanups.Add(key))
            {
                throw new InstanceCleanupBusyException();
            }
        }
        return new Lease(() => { lock (sync) cleanups.Remove(key); });
    }

    public IDisposable EnterExport(string directory)
    {
        var key = NormalizeKey(directory);
        lock (sync)
        {
            if (deletions.Contains(key))
                throw new InstanceBusyException(InstanceBusyReason.Deleting);
            if (renames.Contains(key))
                throw new InstanceBusyException(InstanceBusyReason.Renaming);

            exports.TryGetValue(key, out var count);
            exports[key] = count + 1;
        }

        return new Lease(() =>
        {
            lock (sync)
            {
                if (exports.TryGetValue(key, out var count) && --count <= 0)
                    exports.Remove(key);
                else if (count > 0)
                    exports[key] = count;
            }
        });
    }

    public IDisposable EnterDelete(string directory)
    {
        var key = NormalizeKey(directory);
        lock (sync)
        {
            if (exports.ContainsKey(key))
                throw new InstanceBusyException(InstanceBusyReason.Exporting);
            if (renames.Contains(key))
                throw new InstanceBusyException(InstanceBusyReason.Renaming);
            if (!deletions.Add(key))
                throw new InstanceBusyException(InstanceBusyReason.Deleting);
        }

        return new Lease(() =>
        {
            lock (sync)
                deletions.Remove(key);
        });
    }

    public IDisposable EnterRename(string directory)
    {
        var key = NormalizeKey(directory);
        lock (sync)
        {
            if (exports.ContainsKey(key))
                throw new InstanceBusyException(InstanceBusyReason.Exporting);
            if (deletions.Contains(key))
                throw new InstanceBusyException(InstanceBusyReason.Deleting);
            if (!renames.Add(key))
                throw new InstanceBusyException(InstanceBusyReason.Renaming);
        }

        return new Lease(() =>
        {
            lock (sync)
                renames.Remove(key);
        });
    }

    private static string NormalizeKey(string directory) =>
        Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? release = release;
        public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
    }
}

public enum InstanceBusyReason
{
    Exporting,
    Deleting,
    Renaming
}

public sealed class InstanceBusyException(InstanceBusyReason reason) : Exception
{
    public InstanceBusyReason Reason { get; } = reason;
}

public sealed class InstanceCleanupBusyException : Exception;
