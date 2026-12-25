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

namespace Launcher.Application.Services;

public sealed record InstanceFileTreeEntry(
    string Name,
    string RelativePath,
    bool IsDirectory,
    IReadOnlyList<InstanceFileTreeEntry> Children);

public sealed record InstanceFileTreeOptions(
    bool ApplyExportExclusions = true,
    IReadOnlyCollection<string>? ExcludedRootVersionStems = null);

public interface IInstanceFileTreeService
{
    Task<IReadOnlyList<InstanceFileTreeEntry>> GetFileTreeAsync(
        string instanceDirectory,
        CancellationToken cancellationToken = default) =>
        GetFileTreeAsync(instanceDirectory, options: null, cancellationToken);

    Task<IReadOnlyList<InstanceFileTreeEntry>> GetFileTreeAsync(
        string instanceDirectory,
        InstanceFileTreeOptions? options,
        CancellationToken cancellationToken = default);
}
