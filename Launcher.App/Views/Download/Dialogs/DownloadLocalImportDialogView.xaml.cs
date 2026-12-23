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

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Launcher.App.Controls;
using Launcher.App.ViewModels.Download;

namespace Launcher.App.Views.Download.Dialogs;

public partial class DownloadLocalImportDialogView : UserControl
{
    private DownloadLocalImportDialogViewModel? subscribedDialog;
    private DialogHost? dialogHost;
    private bool isSizeAnimationQueued;

    public DownloadLocalImportDialogView()
    {
        InitializeComponent();
        Loaded += DownloadLocalImportDialogView_Loaded;
        Unloaded += DownloadLocalImportDialogView_Unloaded;
        DataContextChanged += DownloadLocalImportDialogView_DataContextChanged;
    }

    private void DownloadLocalImportDialogView_Loaded(object sender, RoutedEventArgs e)
    {
        dialogHost = FindAncestorDialogHost(this);
        AttachDialogSubscription();
    }

    private void DownloadLocalImportDialogView_Unloaded(object sender, RoutedEventArgs e)
    {
        DetachDialogSubscription();
        dialogHost = null;
        isSizeAnimationQueued = false;
    }

    private void DownloadLocalImportDialogView_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsLoaded)
            AttachDialogSubscription();
    }

    private void AttachDialogSubscription()
    {
        var nextDialog = (DataContext as DownloadPageViewModel)?.LocalImportDialog;
        if (ReferenceEquals(subscribedDialog, nextDialog))
            return;

        DetachDialogSubscription();
        subscribedDialog = nextDialog;
        if (subscribedDialog is not null)
            subscribedDialog.PropertyChanged += LocalImportDialog_PropertyChanged;
    }

    private void DetachDialogSubscription()
    {
        if (subscribedDialog is null)
            return;

        subscribedDialog.PropertyChanged -= LocalImportDialog_PropertyChanged;
        subscribedDialog = null;
    }

    private void LocalImportDialog_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DownloadLocalImportDialogViewModel.DialogState))
            return;

        var host = dialogHost;
        var dialog = subscribedDialog;
        if (host is null || dialog is null || !host.IsOpen || !dialog.IsOpen)
            return;

        var previousHeight = host.SurfaceBorder.ActualHeight;
        if (previousHeight <= 0 || isSizeAnimationQueued)
            return;

        // 复用 DialogHost.AnimateSizeChange，在 DataBind 完成后、Render 布局前无缝衔接高度过渡。
        isSizeAnimationQueued = true;
        Dispatcher.BeginInvoke(
            DispatcherPriority.DataBind,
            () =>
            {
                isSizeAnimationQueued = false;
                if (!IsLoaded || !host.IsOpen || !dialog.IsOpen)
                    return;

                host.AnimateSizeChange(previousHeight);
            });
    }

    private static DialogHost? FindAncestorDialogHost(DependencyObject element)
    {
        var current = VisualTreeHelper.GetParent(element);
        while (current is not null)
        {
            if (current is DialogHost host)
                return host;

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }
}
