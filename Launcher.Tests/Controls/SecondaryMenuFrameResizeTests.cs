/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Xml.Linq;
using Launcher.App.Controls;
using Launcher.Domain.Models;
using Launcher.Infrastructure.Persistence;

namespace Launcher.Tests.Controls;

public sealed class SecondaryMenuFrameResizeTests
{
    [Theory]
    [InlineData(double.NaN, 224)]
    [InlineData(double.PositiveInfinity, 224)]
    [InlineData(0, 224)]
    [InlineData(-120, 224)]
    [InlineData(120, 180)]
    [InlineData(224, 224)]
    [InlineData(267.6, 268)]
    [InlineData(280, 280)]
    [InlineData(520, 280)]
    public void NormalizeRequestedPanelWidthClampsToSupportedRange(double requested, double expected)
    {
        Assert.Equal(expected, SecondaryMenuFrame.NormalizeRequestedPanelWidth(requested));
    }

    [Theory]
    [InlineData(1000, 280)]
    [InlineData(832, 280)]
    [InlineData(750, 238)]
    [InlineData(650, 180)]
    [InlineData(double.NaN, 280)]
    public void CalculateMaxPanelWidthReservesMinimumRightContentSpace(double hostWidth, double expectedMax)
    {
        Assert.Equal(expectedMax, SecondaryMenuFrame.CalculateMaxPanelWidth(hostWidth));
    }

    [Fact]
    public void CalculateEffectivePanelWidthPreservesPreferenceWhenHostExpandsAgain()
    {
        // 用户在宽窗口下拖到 270；窗口缩小到 750 时临时收窄到 238，再放宽后恢复 270。
        Assert.Equal(238d, SecondaryMenuFrame.CalculateEffectivePanelWidth(270d, hostWidth: 750d));
        Assert.Equal(270d, SecondaryMenuFrame.CalculateEffectivePanelWidth(270d, hostWidth: 1000d));
    }

    [Theory]
    [InlineData(224, 40, 1000, 264)]
    [InlineData(224, -100, 1000, 180)]
    [InlineData(224, 300, 1000, 280)]
    [InlineData(224, 300, 750, 238)]
    public void CalculateDraggedPanelWidthRespectsMinMaxAndHostBounds(
        double startWidth,
        double deltaX,
        double hostWidth,
        double expected)
    {
        Assert.Equal(expected, SecondaryMenuFrame.CalculateDraggedPanelWidth(startWidth, deltaX, hostWidth));
    }

    [Fact]
    public void SharedPanelWidthInheritsAcrossSiblingSubtrees()
    {
        RunOnStaThread(() =>
        {
            var root = new Grid();
            var pageA = new Border();
            var pageB = new Border();
            root.Children.Add(pageA);
            root.Children.Add(pageB);

            Assert.Equal(LauncherDefaults.DefaultSecondaryMenuWidth, SecondaryMenuFrame.GetSharedPanelWidth(pageA));
            Assert.Equal(LauncherDefaults.DefaultSecondaryMenuWidth, SecondaryMenuFrame.GetSharedPanelWidth(pageB));

            SecondaryMenuFrame.SetSharedPanelWidth(root, 296d);

            Assert.Equal(296d, SecondaryMenuFrame.GetSharedPanelWidth(pageA));
            Assert.Equal(296d, SecondaryMenuFrame.GetSharedPanelWidth(pageB));
        });
    }

    [Fact]
    public async Task SettingsServicePersistsAndNormalizesSecondaryMenuWidth()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bhl-menu-width-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var service = new JsonSettingsService(tempRoot);

            await service.UpdateAsync(settings => settings.SecondaryMenuWidth = 266.4d);
            var loaded = await service.LoadAsync();
            Assert.Equal(266d, loaded.SecondaryMenuWidth);

            await service.UpdateAsync(settings => settings.SecondaryMenuWidth = 999d);
            var clampedHigh = await service.LoadAsync();
            Assert.Equal(LauncherDefaults.MaximumSecondaryMenuWidth, clampedHigh.SecondaryMenuWidth);

            await service.UpdateAsync(settings => settings.SecondaryMenuWidth = -20d);
            var fallbackDefault = await service.LoadAsync();
            Assert.Equal(LauncherDefaults.DefaultSecondaryMenuWidth, fallbackDefault.SecondaryMenuWidth);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void SecondaryMenuPagesUseTwoColumnLayoutAndTransparentResizeThumb()
    {
        var repoRoot = FindRepoRoot();
        var frameDoc = XDocument.Load(Path.Combine(
            repoRoot, "Launcher.App", "Controls", "Navigation", "SecondaryMenuFrame.xaml"));
        var thumb = Assert.Single(frameDoc.Descendants().Where(element =>
            element.Name.LocalName == "Thumb"
            && element.Attributes().Any(attribute => attribute.Name.LocalName == "Name"
                && attribute.Value == "PART_ResizeThumb")));
        Assert.Equal("SizeWE", (string?)thumb.Attribute("Cursor"));
        var thumbBorder = Assert.Single(thumb.Descendants().Where(element => element.Name.LocalName == "Border"));
        Assert.Equal("Transparent", (string?)thumbBorder.Attribute("Background"));

        string[] pagePaths =
        [
            Path.Combine(repoRoot, "Launcher.App", "Views", "Account", "AccountPageView.xaml"),
            Path.Combine(repoRoot, "Launcher.App", "Views", "Download", "DownloadPageView.xaml"),
            Path.Combine(repoRoot, "Launcher.App", "Views", "GameSettings", "GameSettingsPageView.xaml"),
            Path.Combine(repoRoot, "Launcher.App", "Views", "Multiplayer", "MultiplayerPageView.xaml"),
            Path.Combine(repoRoot, "Launcher.App", "Views", "Resources", "ResourcesPageView.xaml"),
            Path.Combine(repoRoot, "Launcher.App", "Views", "Settings", "SettingsPageView.xaml")
        ];

        foreach (var path in pagePaths)
        {
            var text = File.ReadAllText(path);
            Assert.DoesNotContain("Margin=\"272,36,24,8\"", text, StringComparison.Ordinal);
            Assert.Contains("Grid.Column=\"1\"", text, StringComparison.Ordinal);
        }

        var homeListDoc = XDocument.Load(Path.Combine(
            repoRoot, "Launcher.App", "Views", "Home", "HomeLaunchGameListView.xaml"));
        var homeThumb = Assert.Single(homeListDoc.Descendants().Where(element =>
            element.Name.LocalName == "Thumb"
            && element.Attributes().Any(attribute => attribute.Name.LocalName == "Name"
                && attribute.Value == "HomeLaunchMenuResizeThumb")));
        Assert.Equal("SizeWE", (string?)homeThumb.Attribute("Cursor"));
        var homeThumbBorder = Assert.Single(homeThumb.Descendants().Where(element => element.Name.LocalName == "Border"));
        Assert.Equal("Transparent", (string?)homeThumbBorder.Attribute("Background"));
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Launcher.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return directory.FullName;
    }

    private static void RunOnStaThread(Action action)
    {
        ExceptionDispatchInfo? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                captured = ExceptionDispatchInfo.Capture(exception);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        captured?.Throw();
    }
}
