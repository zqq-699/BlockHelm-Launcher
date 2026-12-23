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

using Launcher.Domain.Models;

namespace Launcher.Application.Services;

public interface ILocalSaveService
{
    Task<IReadOnlyList<LocalSave>> GetSavesAsync(GameInstance instance, CancellationToken cancellationToken = default);
    Task<LocalSaveImportResult> ImportFromArchiveAsync(
        GameInstance instance,
        string archivePath,
        CancellationToken cancellationToken = default);
    Task<LocalSaveImportResult> ImportFromArchiveAsync(
        GameInstance instance,
        string archivePath,
        string? preferredDirectoryName,
        CancellationToken cancellationToken = default) =>
        ImportFromArchiveAsync(instance, archivePath, cancellationToken);
    Task DeleteAsync(LocalSave save, CancellationToken cancellationToken = default);
    Task DeleteAsync(IEnumerable<LocalSave> saves, CancellationToken cancellationToken = default);
}
