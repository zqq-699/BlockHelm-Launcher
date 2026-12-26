/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Xml.Linq;

namespace Launcher.Tests.Views;

public sealed class LauncherUpdateDialogContractTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void UpdateReleaseNotesUseThemedScrollableMarkdownView()
    {
        var document = XDocument.Load(Path.Combine(
            FindRepositoryRoot(), "Launcher.App", "Views", "Shell", "MainWindow.xaml"));
        var dialog = Assert.Single(document.Descendants().Where(element =>
            (string?)element.Attribute(Xaml + "Name") == "LauncherUpdateDialogHost"));
        var markdownView = Assert.Single(dialog.Descendants().Where(element =>
            element.Name.LocalName == "MarkdownView"));
        var scrollViewer = markdownView.Ancestors().First(element => element.Name.LocalName == "ScrollViewer");

        Assert.Equal("{Binding UpdateReleaseNotesMarkdown}", (string?)markdownView.Attribute("Markdown"));
        Assert.Equal("{Binding OpenUpdateReleaseNotesLinkCommand}", (string?)markdownView.Attribute("LinkCommand"));
        Assert.Equal("{StaticResource MainContentScrollViewerStyle}", (string?)scrollViewer.Attribute("Style"));
        Assert.Equal("Auto", (string?)scrollViewer.Attribute("VerticalScrollBarVisibility"));
        Assert.Equal("0,0,12,0", (string?)scrollViewer.Attribute("Padding"));
    }

    [Fact]
    public void DebugPreviewEntryIsBoundToItsGuardedViewModelState()
    {
        var document = XDocument.Load(Path.Combine(
            FindRepositoryRoot(), "Launcher.App", "Views", "Settings", "InfoSettingsView.xaml"));
        var button = Assert.Single(document.Descendants().Where(element =>
            (string?)element.Attribute("Command") == "{Binding PreviewUpdateDialogCommand}"));

        Assert.Equal(
            "{Binding IsUpdateDialogPreviewAvailable, Converter={StaticResource BooleanToMenuTextVisibilityConverter}}",
            (string?)button.Attribute("Visibility"));
        Assert.Equal(
            "{x:Static res:Strings.Settings_PreviewUpdateDialogButton}",
            (string?)button.Attribute("Content"));
    }

    [Fact]
    public void InfoPageExposesAutoUpdateSwitchAndUpdateDialogExposesBackgroundDownloadPage()
    {
        var infoDocument = XDocument.Load(Path.Combine(
            FindRepositoryRoot(), "Launcher.App", "Views", "Settings", "InfoSettingsView.xaml"));
        var toggle = Assert.Single(infoDocument.Descendants().Where(element =>
            element.Name.LocalName == "CheckBox"
            && (string?)element.Attribute("IsChecked") == "{Binding AutoUpdateEnabled, Mode=TwoWay}"));
        Assert.Equal("{StaticResource LauncherSwitchToggleButtonStyle}", (string?)toggle.Attribute("Style"));
        Assert.DoesNotContain(infoDocument.Descendants(), element =>
            (string?)element.Attribute("Text") == "{x:Static res:Strings.Settings_AutoUpdateDescription}");

        var restartButton = Assert.Single(infoDocument.Descendants().Where(element =>
            element.Name.LocalName == "Button"
            && (string?)element.Attribute("Command") == "{Binding RestartToApplyStagedUpdateCommand}"));
        Assert.Equal("{x:Static res:Strings.Settings_RestartToApplyUpdateButton}", (string?)restartButton.Attribute("Content"));
        var stagedPanel = restartButton.Ancestors().First(element =>
            element.Name.LocalName == "StackPanel"
            && (string?)element.Attribute("Visibility") == "{Binding IsStagedUpdateReady, Converter={StaticResource BooleanToMenuTextVisibilityConverter}}");
        Assert.Contains(stagedPanel.Descendants(), element =>
            element.Name.LocalName == "TextBlock"
            && (string?)element.Attribute("Text") == "{x:Static res:Strings.Settings_StagedUpdateReadyLabel}");

        var mainDocument = XDocument.Load(Path.Combine(
            FindRepositoryRoot(), "Launcher.App", "Views", "Shell", "MainWindow.xaml"));
        var dialog = Assert.Single(mainDocument.Descendants().Where(element =>
            (string?)element.Attribute(Xaml + "Name") == "LauncherUpdateDialogHost"));
        var laterButton = Assert.Single(dialog.Descendants().Where(element =>
            element.Name.LocalName == "Button"
            && (string?)element.Attribute("Command") == "{Binding CancelUpdateDialogCommand}"));
        Assert.Equal("{x:Static res:Strings.Dialog_UpdateLaterButton}", (string?)laterButton.Attribute("Content"));

        var backgroundButton = Assert.Single(dialog.Descendants().Where(element =>
            element.Name.LocalName == "Button"
            && (string?)element.Attribute("Command") == "{Binding MoveUpdateDownloadToBackgroundCommand}"));
        Assert.Equal("{x:Static res:Strings.Dialog_UpdateBackgroundDownloadButton}", (string?)backgroundButton.Attribute("Content"));
        Assert.Equal("{StaticResource LauncherDialogButtonStyle}", (string?)backgroundButton.Attribute("Style"));
        var downloadFooter = backgroundButton.Parent!;
        Assert.Single(downloadFooter.Elements().Where(element => element.Name.LocalName == "Button"));
        var progressBar = Assert.Single(dialog.Descendants().Where(element =>
            element.Name.LocalName == "ProgressBar"));
        Assert.Equal("{StaticResource LauncherProgressBarStyle}", (string?)progressBar.Attribute("Style"));

        var closeConfirmDialog = Assert.Single(mainDocument.Descendants().Where(element =>
            (string?)element.Attribute(Xaml + "Name") == "DownloadCloseConfirmationDialogHost"));
        var closeZIndex = int.Parse((string?)closeConfirmDialog.Attribute("Panel.ZIndex") ?? "0");
        var updateZIndex = int.Parse((string?)dialog.Attribute("Panel.ZIndex") ?? "0");
        Assert.True(closeZIndex > updateZIndex);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Launcher.sln")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root.");
    }
}
