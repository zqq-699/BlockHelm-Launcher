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

public sealed record LauncherUpdateDownloadProgress(
    long DownloadedBytes,
    long? TotalBytes)
{
    public double Percent => TotalBytes is > 0
        ? Math.Clamp(DownloadedBytes * 100d / TotalBytes.Value, 0d, 100d)
        : 0d;
}

public interface ILauncherSelfUpdateService
{
    bool IsUpdateStaged(LauncherUpdateInfo update);

    Task<bool> VerifyStagedUpdateAsync(
        LauncherUpdateInfo update,
        CancellationToken cancellationToken = default);

    Task<LauncherSelfUpdateStartResult> StageUpdateAsync(
        LauncherUpdateInfo update,
        IProgress<LauncherUpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<LauncherSelfUpdateStartResult> StartUpdateAsync(
        LauncherUpdateInfo update,
        IProgress<LauncherUpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);

    void CancelStagedUpdate();

    bool TryApplyStagedUpdateOnExit(string currentVersion, bool restart = false);
}
