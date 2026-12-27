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
using System.IO.Enumeration;
using Launcher.Application.Services;
using Launcher.Infrastructure.Minecraft;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Infrastructure.FileSystem;

internal sealed class InstanceFileTreeService(ILogger<InstanceFileTreeService>? logger = null)
    : IInstanceFileTreeService
{
    private static readonly EnumerationOptions DirectoryEnumerationOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        // 不按默认跳过 Hidden|System，也不过滤云同步占位重解析点；在遍历中单独按 LinkTarget 跳过符号链接/目录联接。
        AttributesToSkip = 0
    };

    private readonly ILogger<InstanceFileTreeService> logger = logger ?? NullLogger<InstanceFileTreeService>.Instance;

    public Task<IReadOnlyList<InstanceFileTreeEntry>> GetFileTreeAsync(
        string instanceDirectory,
        CancellationToken cancellationToken = default) =>
        GetFileTreeAsync(instanceDirectory, options: null, cancellationToken);

    public Task<IReadOnlyList<InstanceFileTreeEntry>> GetFileTreeAsync(
        string instanceDirectory,
        InstanceFileTreeOptions? options,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(instanceDirectory))
            return Task.FromResult<IReadOnlyList<InstanceFileTreeEntry>>([]);

        var resolvedOptions = options ?? new InstanceFileTreeOptions();
        return Task.Run(() => BuildTreeCore(instanceDirectory, resolvedOptions, cancellationToken), cancellationToken);
    }

    private IReadOnlyList<InstanceFileTreeEntry> BuildTreeCore(
        string rootPath,
        InstanceFileTreeOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var fullRootPath = Path.GetFullPath(rootPath);
        if (!Directory.Exists(fullRootPath))
            return [];

        try
        {
            // 仅跳过真正的符号链接/目录联接根目录，放行 OneDrive 云同步占位目录。
            if (MinecraftPathGuard.IsLinkReparsePoint(fullRootPath, File.GetAttributes(fullRootPath)))
                return [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            logger.LogDebug(
                exception,
                "Failed to inspect root directory while building instance file tree. Directory={Directory}",
                fullRootPath);
            return [];
        }

        var excludedRootStems = options.ApplyExportExclusions
            ? BuildExcludedRootVersionStems(fullRootPath, options.ExcludedRootVersionStems)
            : null;

        var rootEntries = new List<InstanceFileTreeEntry>();
        var pending = new Stack<DirectoryBuildFrame>();
        pending.Push(new DirectoryBuildFrame(fullRootPath, string.Empty, rootEntries));

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frame = pending.Pop();

            List<string> directoryNames = [];
            List<string> fileNames = [];
            try
            {
                var enumerable = new FileSystemEnumerable<RawFileSystemEntry>(
                    frame.FullPath,
                    static (ref FileSystemEntry entry) => new RawFileSystemEntry(
                        entry.FileName.ToString(),
                        entry.IsDirectory,
                        entry.Attributes),
                    DirectoryEnumerationOptions);

                foreach (var entry in enumerable)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0
                        && ShouldSkipReparsePointEntry(Path.Combine(frame.FullPath, entry.Name), entry.Attributes))
                    {
                        continue;
                    }

                    if (options.ApplyExportExclusions)
                    {
                        var relativePath = CombineRelativePath(frame.RelativePath, entry.Name);
                        if (InstanceExportExclusionPolicy.ShouldExclude(
                                relativePath,
                                entry.Name,
                                entry.IsDirectory,
                                excludedRootStems))
                        {
                            continue;
                        }
                    }

                    if (entry.IsDirectory)
                        directoryNames.Add(entry.Name);
                    else
                        fileNames.Add(entry.Name);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                logger.LogDebug(
                    exception,
                    "Skipped unreadable directory while building instance file tree. Directory={Directory}",
                    frame.FullPath);
                continue;
            }

            if (directoryNames.Count == 0 && fileNames.Count == 0)
                continue;

            directoryNames.Sort(CompareEntryNames);
            fileNames.Sort(CompareEntryNames);
            frame.Children.EnsureCapacity(directoryNames.Count + fileNames.Count);

            for (var index = 0; index < directoryNames.Count; index++)
            {
                var directoryName = directoryNames[index];
                var relativePath = CombineRelativePath(frame.RelativePath, directoryName);
                var children = new List<InstanceFileTreeEntry>();
                frame.Children.Add(new InstanceFileTreeEntry(
                    directoryName,
                    relativePath,
                    IsDirectory: true,
                    children));
                pending.Push(new DirectoryBuildFrame(
                    Path.Combine(frame.FullPath, directoryName),
                    relativePath,
                    children));
            }

            for (var index = 0; index < fileNames.Count; index++)
            {
                var fileName = fileNames[index];
                var relativePath = CombineRelativePath(frame.RelativePath, fileName);
                frame.Children.Add(new InstanceFileTreeEntry(
                    fileName,
                    relativePath,
                    IsDirectory: false,
                    []));
            }
        }

        return rootEntries;
    }

    private static HashSet<string> BuildExcludedRootVersionStems(
        string fullRootPath,
        IReadOnlyCollection<string>? additionalStems)
    {
        var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var trimmedRoot = Path.TrimEndingDirectorySeparator(fullRootPath);
        var folderName = Path.GetFileName(trimmedRoot);
        if (!string.IsNullOrWhiteSpace(folderName))
            stems.Add(folderName);

        if (additionalStems is not null)
        {
            foreach (var stem in additionalStems)
            {
                if (!string.IsNullOrWhiteSpace(stem))
                    stems.Add(stem.Trim());
            }
        }

        return stems;
    }

    private static int CompareEntryNames(string left, string right)
    {
        var caseInsensitive = StringComparer.OrdinalIgnoreCase.Compare(left, right);
        return caseInsensitive != 0
            ? caseInsensitive
            : StringComparer.Ordinal.Compare(left, right);
    }

    private static string CombineRelativePath(string parentRelativePath, string name) =>
        string.IsNullOrEmpty(parentRelativePath)
            ? name
            : $"{parentRelativePath}/{name}";

    private bool ShouldSkipReparsePointEntry(string fullPath, FileAttributes attributes)
    {
        try
        {
            return MinecraftPathGuard.IsLinkReparsePoint(fullPath, attributes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            logger.LogDebug(
                exception,
                "Skipped unreadable reparse point entry while building instance file tree. Path={Path}",
                fullPath);
            return true;
        }
    }

    private readonly record struct RawFileSystemEntry(string Name, bool IsDirectory, FileAttributes Attributes);

    private readonly record struct DirectoryBuildFrame(
        string FullPath,
        string RelativePath,
        List<InstanceFileTreeEntry> Children);
}
