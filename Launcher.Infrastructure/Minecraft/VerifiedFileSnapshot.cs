/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.IO;

namespace Launcher.Infrastructure.Minecraft;

internal readonly record struct MinecraftFileVerificationSnapshot(
    long Length,
    long LastWriteTimeUtcTicks);

internal sealed class MinecraftVerifiedFileLease : IDisposable
{
    private FileStream? stream;

    internal MinecraftVerifiedFileLease(FileStream stream, MinecraftFileVerificationSnapshot snapshot)
    {
        this.stream = stream;
        Snapshot = snapshot;
    }

    public MinecraftFileVerificationSnapshot Snapshot { get; }

    public void Dispose() => Interlocked.Exchange(ref stream, null)?.Dispose();
}

internal static class VerifiedFileSnapshot
{
    public static bool TryCapture(string path, out MinecraftFileVerificationSnapshot snapshot)
    {
        using var lease = TryAcquire(path);
        if (lease is null)
        {
            snapshot = default;
            return false;
        }

        snapshot = lease.Snapshot;
        return true;
    }

    public static MinecraftVerifiedFileLease? TryAcquire(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var attributes = File.GetAttributes(fullPath);
            if ((attributes & FileAttributes.Directory) != 0
                || MinecraftPathGuard.IsLinkReparsePoint(fullPath, attributes))
                return null;

            var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 1,
                FileOptions.SequentialScan);
            try
            {
                var info = new FileInfo(fullPath);
                if (!info.Exists
                    || (info.Attributes & FileAttributes.Directory) != 0
                    || MinecraftPathGuard.IsLinkReparsePoint(info))
                {
                    stream.Dispose();
                    return null;
                }

                var snapshot = new MinecraftFileVerificationSnapshot(
                    stream.Length,
                    info.LastWriteTimeUtc.Ticks);
                return new MinecraftVerifiedFileLease(stream, snapshot);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
