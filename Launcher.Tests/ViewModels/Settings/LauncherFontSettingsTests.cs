/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Windows;
using System.Windows.Media;
using Launcher.App.Services;
using Launcher.App.ViewModels.Settings;
using Launcher.Domain.Models;
using Launcher.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Tests.ViewModels.Settings;

public sealed class LauncherFontSettingsTests
{
    [Theory]
    [InlineData(null, "", "Microsoft YaHei UI")]
    [InlineData("   ", "", "Microsoft YaHei UI")]
    [InlineData("  Noto Sans SC  ", "Noto Sans SC", "Noto Sans SC, Microsoft YaHei UI")]
    [InlineData("Microsoft YaHei UI", "Microsoft YaHei UI", "Microsoft YaHei UI")]
    [InlineData("Bad,Font", "", "Microsoft YaHei UI")]
    [InlineData("Bad;Font", "", "Microsoft YaHei UI")]
    [InlineData("Bad#Font", "", "Microsoft YaHei UI")]
    [InlineData("Bad\nFont", "", "Microsoft YaHei UI")]
    public void NormalizeAndResolveFontFamilyHandleValidAndInvalidValues(
        string? input,
        string expectedNormalized,
        string expectedResolved)
    {
        Assert.Equal(expectedNormalized, LauncherFontFamilies.Normalize(input));
        Assert.Equal(expectedResolved, LauncherFontFamilies.ResolveEffectiveFontFamilySource(input));
    }

    [Fact]
    public async Task SelectingFontAppliesImmediatelyPersistsAndRestoresFallback()
    {
        var settings = new LauncherSettings { LauncherFontFamily = "Noto Sans SC" };
        var service = new TestSettingsService(settings);
        using var persistence = new SettingsPersistenceCoordinator(service, new Status(), NullLogger.Instance);
        persistence.Prime(settings);
        var theme = new FakeThemeService();
        var catalog = new FakeFontCatalog(
            new LauncherFontDescriptor("Noto Sans SC", "思源黑体"),
            new LauncherFontDescriptor("Segoe UI", "Segoe UI"));

        var viewModel = new ThemeSettingsViewModel(persistence, theme, null, catalog);
        viewModel.Load(settings);

        Assert.Equal("Noto Sans SC", viewModel.SelectedFontOption?.Id);
        Assert.Null(theme.FontFamily);

        viewModel.SelectedFontOption = viewModel.FontOptions.Single(option => option.Id == "Segoe UI");
        Assert.Equal("Segoe UI", theme.FontFamily);
        await persistence.FlushAsync();
        Assert.Equal("Segoe UI", (await service.LoadAsync()).LauncherFontFamily);

        viewModel.SelectedFontOption = viewModel.FontOptions[0];
        Assert.Equal(LauncherFontFamilies.Default, theme.FontFamily);
        await persistence.FlushAsync();
        Assert.Equal(LauncherFontFamilies.Default, (await service.LoadAsync()).LauncherFontFamily);

        var missingFontSettings = new LauncherSettings { LauncherFontFamily = "Uninstalled Font" };
        viewModel.Load(missingFontSettings);
        Assert.Equal(LauncherFontFamilies.Default, viewModel.SelectedFontOption?.Id);
    }

    [Fact]
    public void ApplyingFontFamilyUpdatesDynamicResourceWithFallback()
    {
        var resources = new ResourceDictionary();
        ThemeResourceLayerManager.ApplyFontFamily(resources, "Noto Sans SC");
        var customFont = Assert.IsType<FontFamily>(resources[ThemeResourceLayerManager.LauncherFontFamilyResourceKey]);
        Assert.Equal("Noto Sans SC, Microsoft YaHei UI", customFont.Source);

        ThemeResourceLayerManager.ApplyFontFamily(resources, LauncherFontFamilies.Default);
        var defaultFont = Assert.IsType<FontFamily>(resources[ThemeResourceLayerManager.LauncherFontFamilyResourceKey]);
        Assert.Equal("Microsoft YaHei UI", defaultFont.Source);

        var customOption = new SettingsFontOption("Noto Sans SC", "思源黑体");
        Assert.Equal("Noto Sans SC, Microsoft YaHei UI", customOption.PreviewFontFamily.Source);
        Assert.Same(customOption.PreviewFontFamily, customOption.PreviewFontFamily);

        var defaultOption = new SettingsFontOption(LauncherFontFamilies.Default, "默认");
        Assert.Equal("Microsoft YaHei UI", defaultOption.PreviewFontFamily.Source);
    }

    private sealed class Status : IStatusService
    {
        public event Action<string>? MessageReported { add { } remove { } }
        public void Report(string message) { }
    }

    private sealed class FakeFontCatalog(params LauncherFontDescriptor[] fonts) : ILauncherFontCatalog
    {
        public IReadOnlyList<LauncherFontDescriptor> GetAvailableFonts() => fonts;
    }

    private sealed class FakeThemeService : IThemeService
    {
        public string? FontFamily { get; private set; }
        public EffectiveTheme EffectiveTheme => EffectiveTheme.Dark;
        public string BackgroundEffect => string.Empty;
        public event EventHandler<EffectiveThemeChangedEventArgs>? EffectiveThemeChanged { add { } remove { } }
        public event EventHandler<BackgroundEffectChangedEventArgs>? BackgroundEffectChanged { add { } remove { } }
        public void ApplyAccent(string? accentColor) { }
        public void ApplyPreference(string? theme, bool followSystem, int backgroundOpacityPercent) { }
        public void ApplyBackgroundOpacity(int opacityPercent) { }
        public void ApplyBackgroundEffect(string? backgroundEffect, bool enableImageControlBlur) { }
        public void ApplyFontFamily(string? fontFamily) => FontFamily = fontFamily;
    }
}
