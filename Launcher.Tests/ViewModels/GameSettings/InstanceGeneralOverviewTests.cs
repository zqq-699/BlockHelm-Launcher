/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Reflection;
using Launcher.App.Resources;
using Launcher.App.Services;
using Launcher.App.ViewModels.GameSettings;
using Launcher.Application.Accounts;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Infrastructure.FileSystem;
using Launcher.Infrastructure.Minecraft;
using Launcher.Infrastructure.Persistence;
using Launcher.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Tests.ViewModels.GameSettings;

public sealed class InstanceGeneralOverviewTests
{
    [Fact]
    public void FormatPlayTimeCoversZeroSubMinuteMinutesAndHours()
    {
        Assert.Equal(string.Format(Strings.GameSettings_GeneralPlayTimeMinutesFormat, 0), InstanceGeneralSettingsViewModel.FormatPlayTime(0));
        Assert.Equal(Strings.GameSettings_GeneralPlayTimeLessThanMinute, InstanceGeneralSettingsViewModel.FormatPlayTime(35));
        Assert.Equal(string.Format(Strings.GameSettings_GeneralPlayTimeMinutesFormat, 45), InstanceGeneralSettingsViewModel.FormatPlayTime(45 * 60 + 20));
        Assert.Equal(string.Format(Strings.GameSettings_GeneralPlayTimeHoursFormat, 2), InstanceGeneralSettingsViewModel.FormatPlayTime(2 * 3600));
        Assert.Equal(string.Format(Strings.GameSettings_GeneralPlayTimeHoursMinutesFormat, 1, 23), InstanceGeneralSettingsViewModel.FormatPlayTime(3600 + 23 * 60));
    }

    [Theory]
    [InlineData(-10, "0 B")]
    [InlineData(0, "0 B")]
    [InlineData(512, "512 B")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(1024 * 1024 * 12 + 1024 * 512, "12.5 MB")]
    [InlineData(1024L * 1024 * 1024 * 2 + 1024L * 1024 * 512, "2.5 GB")]
    public void FormatDiskUsageProducesReadableUnits(long bytes, string expected)
    {
        Assert.Equal(expected, InstanceGeneralSettingsViewModel.FormatDiskUsage(bytes));
    }

    [Fact]
    public async Task DiskUsageServiceSumsNestedFilesAndHandlesMissingDirectory()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bhl-disk-usage-{Guid.NewGuid():N}");
        try
        {
            var service = new InstanceDiskUsageService();
            Assert.Equal(0L, await service.CalculateDirectorySizeBytesAsync(tempRoot));

            var modsDir = Path.Combine(tempRoot, "mods");
            Directory.CreateDirectory(modsDir);
            await File.WriteAllBytesAsync(Path.Combine(tempRoot, "options.txt"), new byte[120]);
            await File.WriteAllBytesAsync(Path.Combine(modsDir, "example.jar"), new byte[2048]);

            var totalBytes = await service.CalculateDirectorySizeBytesAsync(tempRoot);
            Assert.Equal(2168L, totalBytes);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task CoordinatedLaunchIncrementsAndPersistsLaunchCountOnlyOnSuccess()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bhl-launch-count-{Guid.NewGuid():N}");
        try
        {
            var dataDir = Path.Combine(tempRoot, "data");
            var mcDir = Path.Combine(tempRoot, ".minecraft");
            var instanceDir = Path.Combine(mcDir, "versions", "RLCraft");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(instanceDir);
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "RLCraft.json"), "{\"id\":\"RLCraft\"}");

            var settingsService = new JsonSettingsService(dataDir);
            await settingsService.UpdateAsync(settings => settings.MinecraftDirectory = mcDir);
            var repository = new JsonGameInstanceRepository(settingsService);
            var instanceService = new GameInstanceService(settingsService, repository, []);
            var instance = new GameInstance
            {
                Name = "RLCraft",
                VersionName = "RLCraft",
                MinecraftVersion = "1.12.2",
                Loader = LoaderKind.Forge,
                LoaderVersion = "14.23.5.2860",
                InstanceDirectory = instanceDir
            };
            await instanceService.SaveInstanceAsync(instance);

            var activity = new InstanceActivityCoordinator();
            var account = new LauncherAccount { Id = "offline-player", DisplayName = "Player" };
            var settings = await settingsService.LoadAsync();

            var failingLaunch = new CoordinatedLaunchService(
                new StubLaunchService(shouldFail: true),
                activity,
                instanceService);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                failingLaunch.LaunchAsync(instance, account, settings, progress: null));
            Assert.Equal(0, instance.LaunchCount);

            var succeedingLaunch = new CoordinatedLaunchService(
                new StubLaunchService(shouldFail: false, runtime: TimeSpan.FromMinutes(12) + TimeSpan.FromSeconds(34)),
                activity,
                instanceService);
            var session = await succeedingLaunch.LaunchAsync(instance, account, settings, progress: null);
            await session.ExitTask;

            Assert.Equal(1, instance.LaunchCount);
            Assert.Equal(754L, instance.TotalPlayTimeSeconds);
            var reloaded = await repository.GetAllAsync(mcDir);
            var saved = Assert.Single(reloaded);
            Assert.Equal(1, saved.LaunchCount);
            Assert.Equal(754L, saved.TotalPlayTimeSeconds);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task OverviewPropertiesHideLoaderVersionForVanillaAndLoadDiskUsageAsync()
    {
        var diskUsage = new StubDiskUsageService(bytes: 3L * 1024 * 1024);
        var statusService = Stub<IStatusService>();
        var persistence = new InstanceSettingsPersistenceCoordinator(
            new FakeGameInstanceService(),
            statusService,
            ImmediateUiDispatcher.Instance,
            NullLogger.Instance);
        using var viewModel = new InstanceGeneralSettingsViewModel(
            editDialog: null!,
            Stub<IInstanceFolderService>(),
            statusService,
            persistence,
            cleanupService: null,
            diskUsage,
            ImmediateUiDispatcher.Instance,
            Stub<IFloatingMessageService>(),
            logger: null);

        var vanilla = new GameInstance
        {
            Name = "Vanilla 1.21.4",
            VersionName = "Vanilla 1.21.4",
            MinecraftVersion = "1.21.4",
            Loader = LoaderKind.Vanilla,
            LaunchCount = 0,
            InstanceDirectory = @"C:\mc\versions\Vanilla 1.21.4"
        };
        viewModel.SetSelectedInstance(new GameSettingsInstanceItem(vanilla, "release"));
        await diskUsage.LastTask;

        Assert.Equal("1.21.4", viewModel.InstanceMinecraftVersionText);
        Assert.Equal(Strings.Download_VanillaLoaderTitle, viewModel.InstanceLoaderText);
        Assert.False(viewModel.HasLoaderVersion);
        Assert.Equal(string.Format(Strings.GameSettings_GeneralLaunchCountFormat, 0), viewModel.InstanceLaunchCountText);
        Assert.Equal("3 MB", viewModel.InstanceDiskUsageText);

        var forge = new GameInstance
        {
            Name = "RLCraft 1",
            VersionName = "RLCraft 1",
            MinecraftVersion = "1.12.2",
            Loader = LoaderKind.Forge,
            LoaderVersion = "14.23.5.2860",
            LaunchCount = 5,
            InstanceDirectory = @"C:\mc\versions\RLCraft 1"
        };
        viewModel.SetSelectedInstance(new GameSettingsInstanceItem(forge, "release"));
        await diskUsage.LastTask;

        Assert.True(viewModel.HasLoaderVersion);
        Assert.Equal("14.23.5.2860", viewModel.InstanceLoaderVersionText);
        Assert.Equal(string.Format(Strings.GameSettings_GeneralLaunchCountFormat, 5), viewModel.InstanceLaunchCountText);
    }

    [Fact]
    public async Task PlayTimePersistsToLaunchDirectoryEvenAfterActiveMinecraftDirectoryChanges()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bhl-playtime-switch-{Guid.NewGuid():N}");
        try
        {
            var dataDir = Path.Combine(tempRoot, "data");
            var mcDirA = Path.Combine(tempRoot, "mc-a");
            var mcDirB = Path.Combine(tempRoot, "mc-b");
            var instanceDir = Path.Combine(mcDirA, "versions", "PackA");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(instanceDir);
            Directory.CreateDirectory(mcDirB);
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "PackA.json"), "{\"id\":\"PackA\"}");

            var settingsService = new JsonSettingsService(dataDir);
            await settingsService.UpdateAsync(settings => settings.MinecraftDirectory = mcDirA);
            var repository = new JsonGameInstanceRepository(settingsService);
            var instanceService = new GameInstanceService(settingsService, repository, []);
            var instance = new GameInstance
            {
                Name = "PackA",
                VersionName = "PackA",
                MinecraftVersion = "1.21.1",
                InstanceDirectory = instanceDir
            };
            await instanceService.SaveInstanceAsync(instance);

            var exitTcs = new TaskCompletionSource<LaunchExitResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var launch = new CoordinatedLaunchService(
                new DeferredExitLaunchService(exitTcs.Task),
                new InstanceActivityCoordinator(),
                instanceService);
            var session = await launch.LaunchAsync(
                instance,
                new LauncherAccount { Id = "test", DisplayName = "test" },
                new LauncherSettings { MinecraftDirectory = mcDirA },
                null);

            // 游戏运行期间切换活动 .minecraft 目录
            await settingsService.UpdateAsync(settings => settings.MinecraftDirectory = mcDirB);

            exitTcs.SetResult(new LaunchExitResult(FailureReport: null, ExitCode: 0, Runtime: TimeSpan.FromMinutes(12)));
            await session.ExitTask;

            var stored = await repository.GetAllAsync(mcDirA);
            var saved = Assert.Single(stored);
            Assert.Equal(1, saved.LaunchCount);
            Assert.Equal(720L, saved.TotalPlayTimeSeconds);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task DiskUsageStillUpdatesWhenInstanceItemIsRefreshedInPlaceDuringScan()
    {
        var scanTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var diskUsage = new DeferredDiskUsageService(scanTcs.Task);
        var statusService = Stub<IStatusService>();
        var persistence = new InstanceSettingsPersistenceCoordinator(
            new FakeGameInstanceService(),
            statusService,
            ImmediateUiDispatcher.Instance,
            NullLogger.Instance);
        using var viewModel = new InstanceGeneralSettingsViewModel(
            editDialog: null!,
            Stub<IInstanceFolderService>(),
            statusService,
            persistence,
            cleanupService: null,
            diskUsageService: diskUsage,
            uiDispatcher: ImmediateUiDispatcher.Instance,
            floatingMessageService: Stub<IFloatingMessageService>(),
            logger: null);

        var firstSnapshot = new GameInstance
        {
            Name = "PackA",
            VersionName = "PackA",
            MinecraftVersion = "1.21.1",
            InstanceDirectory = @"C:\mc\versions\PackA"
        };
        var item = new GameSettingsInstanceItem(firstSnapshot, "release");
        viewModel.SetSelectedInstance(item);
        Assert.Equal(Strings.GameSettings_GeneralDiskUsageCalculating, viewModel.InstanceDiskUsageText);

        // 模拟目录刷新原地替换 GameSettingsInstanceItem.Instance 引用
        var refreshedSnapshot = new GameInstance
        {
            Name = "PackA",
            VersionName = "PackA",
            MinecraftVersion = "1.21.1",
            LaunchCount = 2,
            InstanceDirectory = @"C:\mc\versions\PackA"
        };
        item.Update(refreshedSnapshot, "release");
        viewModel.SetSelectedInstance(item, refreshedSnapshot);

        scanTcs.SetResult(1024L * 1024 * 64);
        await scanTcs.Task;
        await Task.Delay(20);

        Assert.Equal("64 MB", viewModel.InstanceDiskUsageText);
    }

    [Fact]
    public async Task InstanceCanStillBeSavedAfterLaunchAndPlayTimeStatisticsAreRecorded()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bhl-stats-fp-{Guid.NewGuid():N}");
        var dataDir = Path.Combine(tempRoot, "data");
        var mcDir = Path.Combine(tempRoot, ".minecraft");
        var versionDir = Path.Combine(mcDir, "versions", "StatsPack");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(versionDir);
        await File.WriteAllTextAsync(Path.Combine(versionDir, "StatsPack.json"), """{"id":"StatsPack","type":"release"}""");
        try
        {
            var settingsService = new JsonSettingsService(dataDir);
            await settingsService.UpdateAsync(settings => settings.MinecraftDirectory = mcDir);
            var repository = new JsonGameInstanceRepository(settingsService);
            var instanceService = new GameInstanceService(settingsService, repository, []);

            var initial = new GameInstance
            {
                Name = "StatsPack",
                VersionName = "StatsPack",
                InstanceDirectory = versionDir,
                MinecraftVersion = "1.21.1",
                Loader = LoaderKind.Fabric,
                LoaderVersion = "0.16.10"
            };
            await instanceService.SaveInstanceAsync(initial);

            var loaded = Assert.Single(await repository.GetAllAsync(mcDir));
            var exitTcs = new TaskCompletionSource<LaunchExitResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var coordinator = new CoordinatedLaunchService(
                new DeferredExitLaunchService(exitTcs.Task),
                new InstanceActivityCoordinator(),
                instanceService);

            var session = await coordinator.LaunchAsync(
                loaded,
                new LauncherAccount { Id = "p1", DisplayName = "Steve" },
                new LauncherSettings { MinecraftDirectory = mcDir },
                progress: null);

            exitTcs.SetResult(new LaunchExitResult(FailureReport: null, ExitCode: 0, Runtime: TimeSpan.FromMinutes(3)));
            await session.ExitTask;

            // 统计落盘后紧接着使用同一实例引用保存编辑，不应触发乐观锁冲突。
            loaded.Description = "Updated right after exit";
            await instanceService.SaveInstanceAsync(loaded);

            var reloaded = Assert.Single(await repository.GetAllAsync(mcDir));
            Assert.Equal("Updated right after exit", reloaded.Description);
            Assert.Equal(1, reloaded.LaunchCount);
            Assert.Equal(180L, reloaded.TotalPlayTimeSeconds);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task RecordingStatisticsForExternalInstanceWithoutSettingsFilePreservesVersionMetadata()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bhl-stats-meta-{Guid.NewGuid():N}");
        var dataDir = Path.Combine(tempRoot, "data");
        var mcDir = Path.Combine(tempRoot, ".minecraft");
        var versionDir = Path.Combine(mcDir, "versions", "ExternalFabric");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(versionDir);
        File.WriteAllText(Path.Combine(versionDir, "ExternalFabric.json"), """{"id":"ExternalFabric","type":"release"}""");
        try
        {
            var settingsService = new JsonSettingsService(dataDir);
            await settingsService.UpdateAsync(settings => settings.MinecraftDirectory = mcDir);
            var repository = new JsonGameInstanceRepository(settingsService);
            var instanceService = new GameInstanceService(settingsService, repository, []);

            var discovered = new GameInstance
            {
                Name = "ExternalFabric",
                VersionName = "ExternalFabric",
                InstanceDirectory = versionDir,
                MinecraftVersion = "1.21.4",
                Loader = LoaderKind.Fabric,
                LoaderVersion = "0.16.10",
                VersionType = "release"
            };

            await instanceService.RecordInstanceLaunchAsync(discovered, CancellationToken.None, mcDir);

            var stored = Assert.Single(await repository.GetAllAsync(mcDir));
            Assert.Equal(1, stored.LaunchCount);
            Assert.Equal("1.21.4", stored.MinecraftVersion);
            Assert.Equal(LoaderKind.Fabric, stored.Loader);
            Assert.Equal("0.16.10", stored.LoaderVersion);
            Assert.Equal("release", stored.VersionType);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task DiskUsageServiceSkipsReparsePointJunctions()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bhl-disk-junction-{Guid.NewGuid():N}");
        var instanceDir = Path.Combine(tempRoot, "instance");
        var outsideDir = Path.Combine(tempRoot, "outside");
        Directory.CreateDirectory(instanceDir);
        Directory.CreateDirectory(outsideDir);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(instanceDir, "local.bin"), new byte[128]);
            await File.WriteAllBytesAsync(Path.Combine(outsideDir, "huge.bin"), new byte[8192]);

            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "/c", "mklink", "/J", Path.Combine(instanceDir, "linked"), outsideDir }
            })!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);

            var service = new InstanceDiskUsageService();
            var bytes = await service.CalculateDirectorySizeBytesAsync(instanceDir);
            Assert.Equal(128L, bytes);
        }
        finally
        {
            var junctionPath = Path.Combine(instanceDir, "linked");
            if (Directory.Exists(junctionPath))
                Directory.Delete(junctionPath, recursive: false);
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class DeferredExitLaunchService(Task<LaunchExitResult> exitTask) : ILaunchService
    {
        public Task<GameLaunchSession> LaunchAsync(
            GameInstance instance,
            LauncherAccount account,
            LauncherSettings settings,
            IProgress<LauncherProgress>? progress,
            LaunchRequestOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new GameLaunchSession(instance.InstanceDirectory, instance.Name, exitTask));
    }

    private sealed class DeferredDiskUsageService(Task<long> task) : IInstanceDiskUsageService
    {
        public Task<long> CalculateDirectorySizeBytesAsync(
            string instanceDirectory,
            CancellationToken cancellationToken = default) => task;
    }

    private static T Stub<T>() where T : class => DispatchProxy.Create<T, NoOpProxy>();

    private class NoOpProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null || targetMethod.ReturnType == typeof(void))
                return null;
            return targetMethod.ReturnType.IsValueType
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }

    private sealed class StubLaunchService(bool shouldFail, TimeSpan? runtime = null) : ILaunchService
    {
        public Task<GameLaunchSession> LaunchAsync(
            GameInstance instance,
            LauncherAccount account,
            LauncherSettings settings,
            IProgress<LauncherProgress>? progress,
            LaunchRequestOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (shouldFail)
                throw new InvalidOperationException("Simulated launch failure.");

            return Task.FromResult(new GameLaunchSession(
                instance.InstanceDirectory,
                instance.Name,
                Task.FromResult(new LaunchExitResult(FailureReport: null, ExitCode: 0, Runtime: runtime))));
        }
    }

    private sealed class StubDiskUsageService(long bytes) : IInstanceDiskUsageService
    {
        public Task LastTask { get; private set; } = Task.CompletedTask;

        public Task<long> CalculateDirectorySizeBytesAsync(
            string instanceDirectory,
            CancellationToken cancellationToken = default)
        {
            var task = Task.FromResult(bytes);
            LastTask = task;
            return task;
        }
    }
}
