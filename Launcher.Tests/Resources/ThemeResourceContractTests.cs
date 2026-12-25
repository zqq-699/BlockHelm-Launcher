/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;
using Launcher.App.Services;

namespace Launcher.Tests.Resources;

public sealed class ThemeResourceContractTests
{
    [Fact]
    public void DarkAndLightThemesExposeTheSameCoreResources()
    {
        var dark = LoadKeys("Dark.xaml");
        var light = LoadKeys("Light.xaml");

        Assert.Equal(dark.Order(), light.Order());
        Assert.Contains("Brush.Text.Primary", dark);
        Assert.Contains("Brush.Surface.Window", dark);
        Assert.Contains("Brush.Control.Border", dark);
        Assert.Contains("Color.Surface.Popup", dark);
        Assert.Contains("Color.Page.Background", dark);
    }

    [Fact]
    public void LightThemeUsesRequiredPageAndCardBackgroundColors()
    {
        var document = Load("Light.xaml");
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var pageBackground = Assert.Single(document.Descendants()
            .Where(element => element.Attribute(xaml + "Key")?.Value == "Color.Page.Background"));
        var cardSurface = Assert.Single(document.Descendants()
            .Where(element => element.Attribute(xaml + "Key")?.Value == "Color.Card.Surface"));

        Assert.Equal("#EEEEF0", pageBackground.Value);
        Assert.Equal("#B3FFFFFF", cardSurface.Value);
    }

    [Theory]
    [InlineData("Dark.xaml", "0.08")]
    [InlineData("Light.xaml", "0.05")]
    public void ThemeDefinesSharedCardSurfaceShadow(string fileName, string expectedOpacity)
    {
        var document = Load(fileName);
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var shadow = Assert.Single(document.Descendants()
            .Where(element => element.Name.LocalName == "DropShadowEffect"
                && element.Attribute(xaml + "Key")?.Value == "Effect.Card.Surface"));

        Assert.Equal("17", shadow.Attribute("BlurRadius")?.Value);
        Assert.Equal("270", shadow.Attribute("Direction")?.Value);
        Assert.Equal(expectedOpacity, shadow.Attribute("Opacity")?.Value);
        Assert.Equal("0", shadow.Attribute("ShadowDepth")?.Value);
    }

    [Theory]
    [InlineData("Dark.xaml")]
    [InlineData("Light.xaml")]
    public void ThemeDefinesSecondaryMenuShadowPalette(string fileName)
    {
        var keys = LoadKeys(fileName);

        Assert.Contains("Color.SecondaryMenu.Shadow.Transparent", keys);
        Assert.Contains("Color.SecondaryMenu.Shadow.Faint", keys);
        Assert.Contains("Color.SecondaryMenu.Shadow.Interior", keys);
        Assert.Contains("Color.SecondaryMenu.Shadow.Soft", keys);
        Assert.Contains("Color.SecondaryMenu.Shadow.Medium", keys);
        Assert.Contains("Color.SecondaryMenu.Shadow.Strong", keys);
        Assert.Contains("Brush.SecondaryMenu.Shadow.Interior", keys);
        Assert.Contains("ComboBoxPopupShadowTopBrush", keys);
        Assert.Contains("ComboBoxPopupShadowBottomBrush", keys);
        Assert.Contains("ComboBoxPopupShadowLeftBrush", keys);
        Assert.Contains("ComboBoxPopupShadowRightBrush", keys);
        Assert.Contains("ComboBoxPopupShadowCornerTopLeftBrush", keys);
        Assert.Contains("ComboBoxPopupShadowCornerTopRightBrush", keys);
        Assert.Contains("ComboBoxPopupShadowCornerBottomLeftBrush", keys);
        Assert.Contains("ComboBoxPopupShadowCornerBottomRightBrush", keys);
    }

    [Fact]
    public void AllPresetAccentsAndCustomAccentExposeIdenticalKeys()
    {
        var accentsDirectory = Path.Combine(
            FindRepositoryRoot().FullName,
            "Launcher.App",
            "Resources",
            "Themes",
            "Accents");
        var presetFiles = Directory.GetFiles(accentsDirectory, "*.xaml")
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Assert.NotEmpty(presetFiles);

        var customPalette = CustomAccentResourceFactory.Create("#2196F3");
        var customKeys = customPalette.Keys
            .OfType<string>()
            .Order(StringComparer.Ordinal)
            .ToArray();

        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        foreach (var presetFile in presetFiles)
        {
            var presetKeys = XDocument.Load(presetFile)
                .Descendants()
                .Select(element => element.Attribute(xaml + "Key")?.Value)
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Cast<string>()
                .Order(StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(customKeys, presetKeys);
        }
    }

    [Fact]
    public void AdaptiveSectionCardSurfaceScalesInLightModeAndClearsOtherwise()
    {
        var resources = new ResourceDictionary();

        ThemeResourceLayerManager.ApplyAdaptiveSurfaceResources(resources, EffectiveTheme.Light, false, 0);
        var lowOpacityBrush = Assert.IsType<SolidColorBrush>(resources[ThemeResourceLayerManager.SectionCardSurfaceBrushResourceKey]);
        var lowMenuBrush = Assert.IsType<SolidColorBrush>(resources[ThemeResourceLayerManager.SecondaryMenuPanelBrushResourceKey]);
        Assert.True(lowOpacityBrush.IsFrozen);
        Assert.True(lowMenuBrush.IsFrozen);

        ThemeResourceLayerManager.ApplyAdaptiveSurfaceResources(resources, EffectiveTheme.Light, false, 100);
        var highOpacityBrush = Assert.IsType<SolidColorBrush>(resources[ThemeResourceLayerManager.SectionCardSurfaceBrushResourceKey]);
        var highMenuBrush = Assert.IsType<SolidColorBrush>(resources[ThemeResourceLayerManager.SecondaryMenuPanelBrushResourceKey]);
        Assert.True(highOpacityBrush.IsFrozen);
        Assert.True(highMenuBrush.IsFrozen);
        Assert.True(highOpacityBrush.Color.A > lowOpacityBrush.Color.A);
        Assert.True(highMenuBrush.Color.A > lowMenuBrush.Color.A);

        ThemeResourceLayerManager.ApplyAdaptiveSurfaceResources(resources, EffectiveTheme.Light, true, 50);
        Assert.False(resources.Contains(ThemeResourceLayerManager.SectionCardSurfaceBrushResourceKey));
        Assert.False(resources.Contains(ThemeResourceLayerManager.SecondaryMenuPanelBrushResourceKey));

        ThemeResourceLayerManager.ApplyAdaptiveSurfaceResources(resources, EffectiveTheme.Light, false, 50);
        Assert.True(resources.Contains(ThemeResourceLayerManager.SectionCardSurfaceBrushResourceKey));
        Assert.True(resources.Contains(ThemeResourceLayerManager.SecondaryMenuPanelBrushResourceKey));

        ThemeResourceLayerManager.ApplyAdaptiveSurfaceResources(resources, EffectiveTheme.Dark, false, 50);
        Assert.False(resources.Contains(ThemeResourceLayerManager.SectionCardSurfaceBrushResourceKey));
        Assert.False(resources.Contains(ThemeResourceLayerManager.SecondaryMenuPanelBrushResourceKey));
    }

    private static HashSet<string> LoadKeys(string fileName)
    {
        var document = Load(fileName);
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        return document.Descendants()
            .Select(element => element.Attribute(xaml + "Key")?.Value)
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Cast<string>()
            .ToHashSet(StringComparer.Ordinal);
    }

    private static XDocument Load(string fileName) =>
        XDocument.Load(Path.Combine(
            FindRepositoryRoot().FullName,
            "Launcher.App",
            "Resources",
            "Themes",
            fileName));

    private static DirectoryInfo FindRepositoryRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root.GetFiles("Launcher.sln").Length == 0)
            root = root.Parent ?? throw new DirectoryNotFoundException("Could not locate repository root.");
        return root;
    }
}
