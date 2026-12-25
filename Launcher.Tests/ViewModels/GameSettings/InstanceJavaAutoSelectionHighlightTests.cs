/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Reflection;
using Launcher.App.Services;
using Launcher.App.ViewModels.GameSettings;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Infrastructure.Minecraft;
using Launcher.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Tests.ViewModels.GameSettings;

public sealed class InstanceJavaAutoSelectionHighlightTests
{
    private static readonly JavaRuntimeInfo Java25 = new(
        "Java 25",
        "25.0.5.0.3",
        25,
        "x64",
        @"C:\Program Files\Java\jdk-25\bin\java.exe",
        @"C:\Program Files\Java\jdk-25",
        "System");

    private static readonly JavaRuntimeInfo Java21 = new(
        "Java 21",
        "21.0.13.1",
        21,
        "x64",
        @"D:\Games\MC\.minecraft\runtime\windows-x64\java-runtime-delta\bin\java.exe",
        @"D:\Games\MC\.minecraft\runtime\windows-x64\java-runtime-delta",
        "Minecraft");

    private static readonly JavaRuntimeInfo Java17 = new(
        "Java 17",
        "17.0.12",
        17,
        "x64",
        @"C:\Program Files\Java\jdk-17\bin\java.exe",
        @"C:\Program Files\Java\jdk-17",
        "System");

    [Fact]
    public async Task AutoSelectionHighlightsMatchedRuntimeInGlobalAndPerInstanceModesAndClearsInManualMode()
    {
        var runtimes = new[] { Java25, Java21, Java17 };
        var discovery = new FixedJavaRuntimeDiscoveryService(runtimes);
        var selection = new JavaRuntimeSelectionService(discovery);
        var viewModel = CreateViewModel(discovery, selection);

        viewModel.PrimeFromSettings(new LauncherSettings
        {
            JavaSelectionMode = JavaSelectionMode.Auto,
            MinecraftDirectory = @"D:\Games\MC\.minecraft"
        });

        var instance121 = new GameInstance
        {
            Name = "Better MC",
            VersionName = "Better MC",
            MinecraftVersion = "1.21.1",
            Loader = LoaderKind.Fabric,
            LoaderVersion = "0.16.10",
            InstanceDirectory = @"D:\Games\MC\.minecraft\versions\Better MC",
            JavaSettingsMode = LaunchSettingsMode.UseGlobal,
            JavaSelectionMode = JavaSelectionMode.Auto,
            SelectedJavaExecutablePath = Java17.ExecutablePath
        };

        viewModel.SetSelectedInstance(instance121);
        await viewModel.OnSectionActivatedAsync();

        // 跟随全局（全局自动选择）时高亮 Java 21，且不污染手动选中状态
        Assert.Null(viewModel.SelectedInstanceJavaRuntime);
        AssertAutoHighlightedPath(viewModel, Java21.ExecutablePath);

        // 切换为单独设置（自动选择）时依然高亮 Java 21
        viewModel.SelectedInstanceJavaSettingsModeOption = viewModel.LaunchSettingsModeOptions.Single(
            option => option.Mode == LaunchSettingsMode.PerInstance);
        await viewModel.RefreshAutomaticSelectionPreviewAsync();
        Assert.Null(viewModel.SelectedInstanceJavaRuntime);
        AssertAutoHighlightedPath(viewModel, Java21.ExecutablePath);

        // 切换为手动选择时清除自动高亮，并恢复保存的手动 Java 17
        viewModel.SelectedInstanceJavaSelectionOption = viewModel.InstanceJavaSelectionOptions[1];
        await viewModel.RefreshAutomaticSelectionPreviewAsync();
        Assert.True(viewModel.IsInstanceJavaManualSelection);
        Assert.Equal(Java17.ExecutablePath, viewModel.SelectedInstanceJavaRuntime?.ExecutablePath);
        AssertAutoHighlightedPath(viewModel, expectedPath: null);

        // 再切回自动选择时重新高亮 Java 21
        viewModel.SelectedInstanceJavaSelectionOption = viewModel.InstanceJavaSelectionOptions[0];
        await viewModel.RefreshAutomaticSelectionPreviewAsync();
        Assert.False(viewModel.IsInstanceJavaManualSelection);
        Assert.Null(viewModel.SelectedInstanceJavaRuntime);
        AssertAutoHighlightedPath(viewModel, Java21.ExecutablePath);
    }

    [Fact]
    public async Task AutoSelectionUpdatesWhenSwitchingInstancesAndClearsWhenNoCompatibleRuntimeExists()
    {
        var runtimes = new[] { Java25, Java21, Java17 };
        var discovery = new FixedJavaRuntimeDiscoveryService(runtimes);
        var selection = new JavaRuntimeSelectionService(discovery);
        var viewModel = CreateViewModel(discovery, selection);

        viewModel.PrimeFromSettings(new LauncherSettings
        {
            JavaSelectionMode = JavaSelectionMode.Auto
        });

        var instance118 = new GameInstance
        {
            Name = "MC 1.18.2",
            VersionName = "1.18.2",
            MinecraftVersion = "1.18.2",
            Loader = LoaderKind.Vanilla,
            InstanceDirectory = @"D:\Games\MC\.minecraft\versions\1.18.2",
            JavaSettingsMode = LaunchSettingsMode.UseGlobal
        };

        viewModel.SetSelectedInstance(instance118);
        await viewModel.OnSectionActivatedAsync();
        AssertAutoHighlightedPath(viewModel, Java17.ExecutablePath);

        var instance112 = new GameInstance
        {
            Name = "RLCraft",
            VersionName = "RLCraft",
            MinecraftVersion = "1.12.2",
            Loader = LoaderKind.Forge,
            LoaderVersion = "14.23.5.2860",
            InstanceDirectory = @"D:\Games\MC\.minecraft\versions\RLCraft",
            JavaSettingsMode = LaunchSettingsMode.UseGlobal
        };

        // 1.12.2 Forge 需要 Java 8，当前列表只有 17/21/25 时不应误高亮任何项
        viewModel.SetSelectedInstance(instance112);
        await viewModel.RefreshAutomaticSelectionPreviewAsync();
        AssertAutoHighlightedPath(viewModel, expectedPath: null);
    }

    [Fact]
    public async Task PreviewAutomaticSelectionMatchesVersionJsonMajorVersionRequirement()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bhl-java-preview-{Guid.NewGuid():N}");
        try
        {
            var instanceDir = Path.Combine(tempRoot, "versions", "CustomPack");
            Directory.CreateDirectory(instanceDir);
            await File.WriteAllTextAsync(
                Path.Combine(instanceDir, "CustomPack.json"),
                """{"id":"CustomPack","javaVersion":{"majorVersion":25}}""");

            var runtimes = new[] { Java25, Java21, Java17 };
            var discovery = new FixedJavaRuntimeDiscoveryService(runtimes);
            var selection = new JavaRuntimeSelectionService(discovery);
            var instance = new GameInstance
            {
                Name = "CustomPack",
                VersionName = "CustomPack",
                MinecraftVersion = "1.21.1",
                Loader = LoaderKind.Vanilla,
                InstanceDirectory = instanceDir,
                JavaSettingsMode = LaunchSettingsMode.UseGlobal
            };
            var settings = new LauncherSettings
            {
                MinecraftDirectory = tempRoot,
                JavaSelectionMode = JavaSelectionMode.Auto
            };

            var previewed = await selection.PreviewAutomaticSelectionAsync(instance, settings, runtimes);
            var launched = await selection.SelectForLaunchAsync(instance, settings);

            Assert.NotNull(previewed);
            Assert.Equal(Java25.ExecutablePath, previewed!.ExecutablePath);
            Assert.Equal(launched.ExecutablePath, previewed.ExecutablePath);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task UnrecordedManualPortableJavaIsNotHighlightedAfterSwitchingBackToAuto()
    {
        var portableJava21 = new JavaRuntimeInfo(
            "Java 21",
            "21.0.99",
            21,
            "x64",
            @"E:\Portable\jdk-21\bin\java.exe",
            @"E:\Portable\jdk-21",
            "Custom");
        var discovery = new PortableFallbackDiscoveryService([Java17], portableJava21);
        var selection = new JavaRuntimeSelectionService(discovery);
        var viewModel = CreateViewModel(discovery, selection);

        var instance = new GameInstance
        {
            Name = "MC 1.21.1",
            VersionName = "1.21.1",
            MinecraftVersion = "1.21.1",
            Loader = LoaderKind.Fabric,
            LoaderVersion = "0.16.10",
            InstanceDirectory = @"D:\Games\MC\.minecraft\versions\1.21.1",
            JavaSettingsMode = LaunchSettingsMode.PerInstance,
            JavaSelectionMode = JavaSelectionMode.Manual,
            SelectedJavaExecutablePath = portableJava21.ExecutablePath
        };

        viewModel.SetSelectedInstance(instance);
        await viewModel.OnSectionActivatedAsync();

        // 手动模式下应展示探测出的便携 Java 21
        Assert.Equal(portableJava21.ExecutablePath, viewModel.SelectedInstanceJavaRuntime?.ExecutablePath);

        // 切回自动选择时，未入库的便携 Java 21 不应被误高亮（实际启动 DiscoverAsync 不会找到它）
        viewModel.SelectedInstanceJavaSelectionOption = viewModel.InstanceJavaSelectionOptions[0];
        await viewModel.RefreshAutomaticSelectionPreviewAsync();
        AssertAutoHighlightedPath(viewModel, expectedPath: null);
    }

    private sealed class PortableFallbackDiscoveryService(
        IReadOnlyList<JavaRuntimeInfo> discoveredRuntimes,
        JavaRuntimeInfo portableRuntime) : IJavaRuntimeDiscoveryService
    {
        public Task<IReadOnlyList<JavaRuntimeInfo>> DiscoverAsync(
            string? minecraftDirectory,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(discoveredRuntimes);

        public Task<IReadOnlyList<JavaRuntimeInfo>> SearchAllAsync(
            string? minecraftDirectory,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(discoveredRuntimes);

        public Task<JavaRuntimeInfo> DiscoverExecutableAsync(
            string executablePath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(portableRuntime);
    }

    private static InstanceJavaSettingsViewModel CreateViewModel(
        IJavaRuntimeDiscoveryService discoveryService,
        IJavaRuntimeSelectionService selectionService)
    {
        var persistence = new InstanceSettingsPersistenceCoordinator(
            new FakeGameInstanceService(),
            Stub<IStatusService>(),
            new ImmediateUiDispatcher(),
            NullLogger.Instance);
        return new InstanceJavaSettingsViewModel(
            persistence,
            discoveryService,
            Stub<IStatusService>(),
            Stub<IFilePickerService>(),
            Stub<IFloatingMessageService>(),
            selectionService,
            new ImmediateUiDispatcher(),
            NullLogger<InstanceJavaSettingsViewModel>.Instance);
    }

    private static void AssertAutoHighlightedPath(InstanceJavaSettingsViewModel viewModel, string? expectedPath)
    {
        var highlighted = viewModel.InstanceJavaRuntimes.Where(item => item.IsAutoSelected).ToArray();
        if (expectedPath is null)
        {
            Assert.Empty(highlighted);
            return;
        }

        var item = Assert.Single(highlighted);
        Assert.Equal(expectedPath, item.ExecutablePath);
    }

    private static T Stub<T>() where T : class =>
        DispatchProxy.Create<T, DefaultInterfaceProxy>();

    private sealed class FixedJavaRuntimeDiscoveryService(IReadOnlyList<JavaRuntimeInfo> runtimes) : IJavaRuntimeDiscoveryService
    {
        public Task<IReadOnlyList<JavaRuntimeInfo>> DiscoverAsync(
            string? minecraftDirectory,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(runtimes);

        public Task<IReadOnlyList<JavaRuntimeInfo>> SearchAllAsync(
            string? minecraftDirectory,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(runtimes);

        public Task<JavaRuntimeInfo> DiscoverExecutableAsync(
            string executablePath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(runtimes.First(runtime =>
                string.Equals(runtime.ExecutablePath, executablePath, StringComparison.OrdinalIgnoreCase)));
    }

    private sealed class ImmediateUiDispatcher : IUiDispatcher
    {
        public bool HasAccess => true;

        public void Post(Action action) => action();

        public void PostAfterTransition(Action action) => action();

        public Task PostAfterTransitionAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }

        public void Invoke(Action action) => action();

        public Task InvokeAsync(Func<Task> action) => action();
    }

    public class DefaultInterfaceProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var returnType = targetMethod?.ReturnType ?? typeof(void);
            if (returnType == typeof(void))
                return null;
            if (returnType == typeof(Task))
                return Task.CompletedTask;
            if (returnType.IsGenericType
                && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var valueType = returnType.GetGenericArguments()[0];
                var value = valueType.IsValueType ? Activator.CreateInstance(valueType) : null;
                return typeof(Task)
                    .GetMethod(nameof(Task.FromResult))!
                    .MakeGenericMethod(valueType)
                    .Invoke(null, [value]);
            }

            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }
    }
}
