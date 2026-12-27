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
using Launcher.Infrastructure.Minecraft;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Infrastructure.FileSystem;

internal sealed class InstanceDiskUsageService(ILogger<InstanceDiskUsageService>? logger = null)
    : IInstanceDiskUsageService
{
    private readonly ILogger<InstanceDiskUsageService> logger = logger ?? NullLogger<InstanceDiskUsageService>.Instance;

    public Task<long> CalculateDirectorySizeBytesAsync(
        string instanceDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(instanceDirectory))
            return Task.FromResult(0L);

        return Task.Run(() => CalculateCore(instanceDirectory, cancellationToken), cancellationToken);
    }

    private long CalculateCore(string rootPath, CancellationToken cancellationToken)
    {
        var fullRootPath = Path.GetFullPath(rootPath);
        if (!Directory.Exists(fullRootPath))
            return 0L;

        var totalBytes = 0L;
        var pendingDirectories = new Stack<DirectoryInfo>();
        pendingDirectories.Push(new DirectoryInfo(fullRootPath));

        while (pendingDirectories.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = pendingDirectories.Pop();

            try
            {
                if (!current.Exists)
                    continue;

                // 仅跳过真正的符号链接/目录联接（含根目录本身），避免目录环或跨目录遍历，同时放行 OneDrive 云同步占位目录。
                if (MinecraftPathGuard.IsLinkReparsePoint(current))
                    continue;

                foreach (var entry in current.EnumerateFileSystemInfos())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 && ShouldSkipReparsePointEntry(entry))
                        continue;

                    if (entry is DirectoryInfo subDirectory)
                    {
                        pendingDirectories.Push(subDirectory);
                        continue;
                    }

                    if (entry is FileInfo file)
                    {
                        try
                        {
                            totalBytes += file.Length;
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                        {
                            logger.LogDebug(
                                exception,
                                "Skipped unreadable file while calculating instance disk usage. FilePath={FilePath}",
                                file.FullName);
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                logger.LogDebug(
                    exception,
                    "Skipped unreadable directory while calculating instance disk usage. Directory={Directory}",
                    current.FullName);
            }
        }

        return totalBytes;
    }

    private bool ShouldSkipReparsePointEntry(FileSystemInfo entry)
    {
        try
        {
            return MinecraftPathGuard.IsLinkReparsePoint(entry);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            logger.LogDebug(
                exception,
                "Skipped unreadable reparse point entry while calculating instance disk usage. Path={Path}",
                entry.FullName);
            return true;
        }
    }
}
