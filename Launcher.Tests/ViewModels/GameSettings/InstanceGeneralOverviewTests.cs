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
