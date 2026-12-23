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
using Launcher.Domain.Models;
using Launcher.Infrastructure.Persistence;
using Launcher.Tests.Helpers;

namespace Launcher.Tests.Infrastructure.Persistence;

public sealed class AfterLaunchLauncherActionPersistenceTests : TestTempDirectory
{
    [Theory]
    [InlineData("""{"DownloadSourceSelectionVersion":1,"DefaultMinimizeLauncherAfterLaunch":true}""", AfterLaunchLauncherAction.Minimize)]
    [InlineData("""{"DownloadSourceSelectionVersion":1,"DefaultMinimizeLauncherAfterLaunch":false}""", AfterLaunchLauncherAction.KeepOpen)]
    [InlineData("""{"DownloadSourceSelectionVersion":1,"DefaultMinimizeLauncherAfterLaunch":true,"DefaultAfterLaunchLauncherAction":0}""", AfterLaunchLauncherAction.KeepOpen)]
    [InlineData("""{"DownloadSourceSelectionVersion":1,"DefaultAfterLaunchLauncherAction":2}""", AfterLaunchLauncherAction.Exit)]
    [InlineData("""{"DownloadSourceSelectionVersion":1,"DefaultAfterLaunchLauncherAction":99}""", AfterLaunchLauncherAction.KeepOpen)]
    public async Task GlobalSettingsMigratesLegacyMinimizeFlagAndNormalizesInvalidAction(
        string json,
        AfterLaunchLauncherAction expected)
    {
        Directory.CreateDirectory(TempRoot);
        await File.WriteAllTextAsync(Path.Combine(TempRoot, "settings.json"), json);

        var loaded = await new JsonSettingsService(TempRoot).LoadAsync();

        Assert.Equal(expected, loaded.DefaultAfterLaunchLauncherAction);
    }

    [Theory]
    [InlineData("""{"Name":"demo","VersionName":"demo","MinecraftVersion":"1.20.1","MinimizeLauncherAfterLaunch":true}""", AfterLaunchLauncherAction.Minimize)]
    [InlineData("""{"Name":"demo","VersionName":"demo","MinecraftVersion":"1.20.1","MinimizeLauncherAfterLaunch":true,"AfterLaunchLauncherAction":0}""", AfterLaunchLauncherAction.KeepOpen)]
    [InlineData("""{"Name":"demo","VersionName":"demo","MinecraftVersion":"1.20.1","AfterLaunchLauncherAction":2}""", AfterLaunchLauncherAction.Exit)]
    [InlineData("""{"Name":"demo","VersionName":"demo","MinecraftVersion":"1.20.1","AfterLaunchLauncherAction":99}""", AfterLaunchLauncherAction.KeepOpen)]
    public async Task InstanceSettingsMigratesLegacyMinimizeFlagAndNormalizesInvalidAction(
        string json,
        AfterLaunchLauncherAction expected)
    {
        var settings = new LauncherSettings
        {
            DataDirectory = TempRoot,
            MinecraftDirectory = Path.Combine(TempRoot, ".minecraft")
        };
        var repository = new JsonGameInstanceRepository(new TestSettingsService(settings));
        var versionDirectory = Path.Combine(settings.MinecraftDirectory, "versions", "demo");
        repository.CreateInstanceDirectories(versionDirectory);
        var settingsPath = Path.Combine(versionDirectory, LauncherApplicationIdentity.StorageDirectoryName, "instance-settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        await File.WriteAllTextAsync(settingsPath, json);

        var loaded = Assert.Single(await repository.GetAllAsync());

        Assert.Equal(expected, loaded.AfterLaunchLauncherAction);
    }
}
