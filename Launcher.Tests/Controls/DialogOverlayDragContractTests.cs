/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Xml.Linq;

namespace Launcher.Tests.Controls;

/// <summary>
/// 弹窗遮罩铺满整个窗口，会盖住自绘标题栏的拖动区。
/// 这里锁定“遮罩可拖动窗口、且不吞掉对话框内部的点击”这一行为，避免 #185 回归。
/// </summary>
public sealed class DialogOverlayDragContractTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void OverlayRootHandlesTitleBarDrag()
    {
        var document = LoadDialogHostXaml();
        var overlayRoot = Assert.Single(document.Descendants(Presentation + "Grid")
            .Where(element => (string?)element.Attribute(Xaml + "Name") == "RootOverlay"));

        Assert.Equal("RootOverlay_OnMouseLeftButtonDown", (string?)overlayRoot.Attribute("MouseLeftButtonDown"));
    }

    [Fact]
    public void OverlayDragOnlyRunsOutsideDialogSurface()
    {
        var code = File.ReadAllText(Path.Combine(
            FindRepositoryRoot().FullName,
            "Launcher.App",
            "Controls",
            "Dialogs",
            "DialogHost.xaml.cs"));

        Assert.Contains("private void RootOverlay_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)", code, StringComparison.Ordinal);
        Assert.Contains("window.DragMove();", code, StringComparison.Ordinal);
        Assert.Contains("IsWithinDialogSurface(e.OriginalSource as DependencyObject)", code, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(current, Surface)", code, StringComparison.Ordinal);
        Assert.Contains("e.ClickCount > 1", code, StringComparison.Ordinal);
    }

    private static XDocument LoadDialogHostXaml() => XDocument.Load(Path.Combine(
        FindRepositoryRoot().FullName,
        "Launcher.App",
        "Controls",
        "Dialogs",
        "DialogHost.xaml"));

    private static DirectoryInfo FindRepositoryRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root.GetFiles("Launcher.sln").Length == 0)
            root = root.Parent ?? throw new DirectoryNotFoundException("Could not locate repository root.");
        return root;
    }
}
