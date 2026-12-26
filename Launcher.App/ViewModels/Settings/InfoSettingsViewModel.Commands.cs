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

using System.Reflection;
using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.App.Models;
using Launcher.App.Resources;
using Launcher.App.Services;
using Launcher.Application;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.ViewModels.Settings;

public sealed partial class InfoSettingsViewModel
{
[RelayCommand]
    private void OpenGithubRepository()
    {
        try
        {
            if (!externalLinkService.TryOpen(LauncherProjectLinks.GitHubRepositoryUrl))
                statusService.Report(Strings.Status_OpenGithubRepositoryFailed);
        }
        catch (Exception)
        {
            statusService.Report(Strings.Status_OpenGithubRepositoryFailed);
        }
    }

    [RelayCommand]
    private void OpenReferenceProject(InfoReferenceProjectItem? project)
    {
        // 外部链接统一交给服务校验和打开，ViewModel 不直接启动进程。
        if (project is null)
            return;

        try
        {
            if (!externalLinkService.TryOpen(project.ProjectUrl))
                ReportVisibleStatus(Strings.Status_OpenReferenceProjectFailed);
        }
        catch (Exception)
        {
            ReportVisibleStatus(Strings.Status_OpenReferenceProjectFailed);
        }
    }

    [RelayCommand]
    private void OpenCopyrightNotice()
    {
        OpenLegalDocument(LauncherProjectLinks.GitHubRepositoryUrl);
    }

    [RelayCommand]
    private void OpenOpenSourceLicense()
    {
        OpenLegalDocument(LauncherProjectLinks.GitHubLicenseUrl);
    }

    [RelayCommand]
    private void OpenUserAgreement()
    {
        OpenLegalDocument(LauncherProjectLinks.UserAgreementUrl);
    }

    private void OpenLegalDocument(string url)
    {
        try
        {
            if (externalLinkService.TryOpen(url))
                return;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to open a legal document link.");
            ReportVisibleStatus(Strings.Status_OpenLegalDocumentFailed);
            return;
        }

        logger.LogWarning("Failed to open a legal document link.");
        ReportVisibleStatus(Strings.Status_OpenLegalDocumentFailed);
    }

    [RelayCommand(CanExecute = nameof(CanCheckUpdates), AllowConcurrentExecutions = true)]
    private async Task CheckUpdatesAsync()
    {
        await CheckUpdatesCoreAsync(UpdateCheckPresentation.Manual);
    }

    public Task CheckUpdatesOnStartupAsync()
    {
        // 启动检查使用静默展示策略：无更新不打扰用户，有更新才打开对话框。
        return CheckUpdatesCoreAsync(UpdateCheckPresentation.StartupSilent);
    }

    [RelayCommand]
    private void OpenUpdateChangelog()
    {
        if (!TryOpenUpdateUrl(updateDialogReleasePageUrl))
            ReportVisibleStatus(Strings.Status_OpenUpdatePageFailed);
    }

    [RelayCommand]
    private void PreviewUpdateDialog()
    {
#if DEBUG
        if (IsStartingUpdate)
            return;

        CancelPreviewDownload();
        isPreviewUpdateStaged = false;
        var markdown = new StringBuilder()
            .AppendLine("# 1.0.0-preview")
            .AppendLine()
            .AppendLine($"## {Strings.Dialog_UpdatePreviewNewFeaturesTitle}")
            .AppendLine()
            .AppendLine($"- {Strings.Dialog_UpdatePreviewNewFeatureOne}")
            .AppendLine($"- {Strings.Dialog_UpdatePreviewNewFeatureTwo}");
        for (var index = 1; index <= 5; index++)
        {
            markdown.AppendLine($"- {string.Format(Strings.Dialog_UpdatePreviewAdditionalItemFormat, index)}");
        }
        markdown
            .AppendLine()
            .AppendLine($"## {Strings.Dialog_UpdatePreviewFixesTitle}")
            .AppendLine()
            .AppendLine($"- {Strings.Dialog_UpdatePreviewFixOne}")
            .AppendLine($"- {Strings.Dialog_UpdatePreviewFixTwo}");
        for (var index = 6; index <= 12; index++)
        {
            markdown.AppendLine($"- {string.Format(Strings.Dialog_UpdatePreviewAdditionalItemFormat, index)}");
        }
        var update = new LauncherUpdateInfo(
            "preview",
            "1.0.0-preview",
            LauncherProjectLinks.GitHubReleasesUrl,
            null,
            markdown.ToString(),
            null,
            LauncherUpdateAssetKind.None,
            0,
            string.Empty);
        ShowUpdateAvailableDialog(update, isPreview: true);
#endif
    }

    [RelayCommand]
    private void OpenUpdateReleaseNotesLink(string? url)
    {
        if (!TryOpenUpdateUrl(url))
            ReportVisibleStatus(Strings.Status_OpenUpdatePageFailed);
    }

    [RelayCommand]
    private void CancelUpdateDialog()
    {
#if DEBUG
        if (isUpdateDialogPreview)
        {
            var wasDownloading = IsStartingUpdate;
            if (wasDownloading)
            {
                updateCanceledFromDialog = true;
                IsUpdateAvailableDialogOpen = false;
                CancelActiveUpdateWait();
                if (!AutoUpdateEnabled && !isPreviewUpdateStaged)
                {
                    CancelPreviewDownload();
                    RestoreRealStagedReadyState();
                }
                return;
            }

            IsUpdateAvailableDialogOpen = false;
            if (AutoUpdateEnabled && !isPreviewUpdateStaged)
            {
                _ = EnsurePreviewDownloadRunningAsync();
            }
            else if (!isPreviewUpdateStaged)
            {
                RestoreRealStagedReadyState();
            }
            return;
        }
#endif
        if (IsStartingUpdate)
        {
            updateCanceledFromDialog = true;
            IsUpdateAvailableDialogOpen = false;
            CancelActiveUpdateWait();
            if (availableUpdate is { CanAutoInstall: true } update && !isUpdateDialogPreview)
            {
                if (launcherSelfUpdateService.IsUpdateStaged(update))
                {
                    IsStagedUpdateReady = true;
                }
                else if (AutoUpdateEnabled || userRequestedBackgroundDownload)
                {
                    StartBackgroundStaging(update);
                }
                else
                {
                    IsStagedUpdateReady = false;
                    launcherSelfUpdateService.CancelStagedUpdate();
                }
            }
            return;
        }

        IsUpdateAvailableDialogOpen = false;
    }

    [RelayCommand]
    private void MoveUpdateDownloadToBackground()
    {
        updateMovedToBackground = true;
        IsUpdateAvailableDialogOpen = false;
        CancelActiveUpdateWait();
#if DEBUG
        if (isUpdateDialogPreview)
            return;
#endif
        userRequestedBackgroundDownload = true;
        if (availableUpdate is { CanAutoInstall: true } update && !isUpdateDialogPreview)
            StartBackgroundStaging(update);
    }

    [RelayCommand(CanExecute = nameof(CanRestartToApplyStagedUpdate))]
    private async Task RestartToApplyStagedUpdateAsync()
    {
#if DEBUG
        if (isPreviewUpdateStaged)
        {
            isPreviewUpdateStaged = false;
            previewUpdate = null;
            isUpdateDialogPreview = false;
            IsUpdateAvailableDialogOpen = false;
            RestoreRealStagedReadyState();
            ReportVisibleStatus(Strings.Status_LauncherUpdateRestarting);
            return;
        }
#endif
        if (IsStartingUpdate || availableUpdate is not { CanAutoInstall: true } update)
            return;

        using var waitCts = new CancellationTokenSource();
        activeUpdateWaitCts = waitCts;
        IsStartingUpdate = true;
        try
        {
            if (!await launcherSelfUpdateService.VerifyStagedUpdateAsync(update, waitCts.Token))
            {
                if (ReferenceEquals(availableUpdate, update))
                    IsStagedUpdateReady = false;
                ReportVisibleStatus(Strings.Status_LauncherUpdateStartFailed);
                return;
            }

            if (waitCts.IsCancellationRequested
                || !ReferenceEquals(availableUpdate, update)
                || !launcherSelfUpdateService.IsUpdateStaged(update))
            {
                return;
            }

            pendingRestartForUpdate = true;
            IsUpdateAvailableDialogOpen = false;
            ReportStatus(Strings.Status_LauncherUpdateRestarting);
            applicationExitService.RequestGracefulExit();
        }
        catch (OperationCanceledException) when (waitCts.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (ReferenceEquals(availableUpdate, update))
                IsStagedUpdateReady = false;
            ReportVisibleStatus(Strings.Status_LauncherUpdateStartFailed);
        }
        finally
        {
            if (ReferenceEquals(activeUpdateWaitCts, waitCts))
                activeUpdateWaitCts = null;
            IsStartingUpdate = false;
        }
    }

    public void CancelPendingRestartForUpdate()
    {
        pendingRestartForUpdate = false;
    }

    public void OnWindowClosingForExit()
    {
        if (IsStartingUpdate)
        {
            updateCanceledFromDialog = true;
            CancelActiveUpdateWait();
        }
    }

    public bool TryApplyStagedUpdateOnExit()
    {
        if (pendingRestartForUpdate)
        {
            pendingRestartForUpdate = false;
            return launcherSelfUpdateService.TryApplyStagedUpdateOnExit(LauncherVersionText, restart: true);
        }

        if (AutoUpdateEnabled || userRequestedBackgroundDownload)
            return launcherSelfUpdateService.TryApplyStagedUpdateOnExit(LauncherVersionText, restart: false);

        launcherSelfUpdateService.CancelStagedUpdate();
        return false;
    }

    [RelayCommand(CanExecute = nameof(CanConfirmUpdate))]
    private async Task ConfirmUpdateAsync()
    {
        // 自更新开始后不再允许重复确认；下载、校验由服务负责，退出重启统一走窗口优雅关闭保护。
        if (IsStartingUpdate)
            return;

#if DEBUG
        if (isUpdateDialogPreview)
        {
            if (previewUpdate is not null)
                await RunPreviewUpdateConfirmAsync(previewUpdate);
            return;
        }
#endif

        if (availableUpdate is null)
        {
            ReportVisibleStatus(Strings.Status_OpenUpdatePageFailed);
            return;
        }

        if (!availableUpdate.CanAutoInstall)
        {
            ReportVisibleStatus(Strings.Status_UpdateAutoInstallPackageNotFound);
            return;
        }

        var update = availableUpdate;
        using var waitCts = new CancellationTokenSource();
        activeUpdateWaitCts = waitCts;
        updateMovedToBackground = false;
        updateCanceledFromDialog = false;
        IsStartingUpdate = true;

        ReportStatus(Strings.Status_DownloadingLauncherUpdate);
        var progress = new Progress<LauncherUpdateDownloadProgress>(value =>
        {
            if (!waitCts.IsCancellationRequested && ReferenceEquals(activeUpdateWaitCts, waitCts))
                ApplyUpdateDownloadProgress(value);
        });
        try
        {
            var alreadyStaged = launcherSelfUpdateService.IsUpdateStaged(update)
                && await launcherSelfUpdateService.VerifyStagedUpdateAsync(update, waitCts.Token);
            if (waitCts.IsCancellationRequested || updateMovedToBackground || updateCanceledFromDialog)
                return;

            if (!alreadyStaged)
            {
                IsStagedUpdateReady = false;
                UpdateDownloadingMessage = string.Format(Strings.Dialog_UpdateDownloadingMessageFormat, update.DisplayVersion);
                UpdateDownloadProgressPercent = 0;
                UpdateDownloadProgressText = FormatUpdateDownloadProgress(new LauncherUpdateDownloadProgress(0, update.SizeBytes));
                IsUpdateDownloadingDialogPageVisible = true;
            }

            var result = await launcherSelfUpdateService.StageUpdateAsync(update, progress, waitCts.Token);
            if (waitCts.IsCancellationRequested || updateMovedToBackground || updateCanceledFromDialog)
            {
                if (result.Succeeded
                    && ReferenceEquals(availableUpdate, update)
                    && launcherSelfUpdateService.IsUpdateStaged(update))
                {
                    IsStagedUpdateReady = true;
                }
                return;
            }

            if (!result.Succeeded)
            {
                IsUpdateDownloadingDialogPageVisible = false;
                ReportVisibleStatus(Strings.Status_LauncherUpdateStartFailed);
                return;
            }

            if (!ReferenceEquals(availableUpdate, update))
                return;

            if (!launcherSelfUpdateService.IsUpdateStaged(update))
            {
                IsUpdateDownloadingDialogPageVisible = false;
                IsStagedUpdateReady = false;
                ReportVisibleStatus(Strings.Status_LauncherUpdateStartFailed);
                return;
            }

            IsStagedUpdateReady = true;
            pendingRestartForUpdate = true;
            IsUpdateAvailableDialogOpen = false;
            ReportStatus(Strings.Status_LauncherUpdateRestarting);
            applicationExitService.RequestGracefulExit();
        }
        catch (OperationCanceledException) when (waitCts.IsCancellationRequested)
        {
            if (updateMovedToBackground)
            {
                logger.LogInformation("Launcher update download moved to background. Version={Version}", update.Version);
            }
            else if (updateCanceledFromDialog)
            {
                logger.LogInformation("Foreground launcher update confirmation canceled by user. Version={Version}", update.Version);
            }
        }
        catch (Exception)
        {
            IsUpdateDownloadingDialogPageVisible = false;
            ReportVisibleStatus(Strings.Status_LauncherUpdateStartFailed);
        }
        finally
        {
            if (ReferenceEquals(activeUpdateWaitCts, waitCts))
                activeUpdateWaitCts = null;
            IsStartingUpdate = false;
        }
    }

    private void StartBackgroundStaging(LauncherUpdateInfo update)
    {
        if (activeBackgroundStageTask is { IsCompleted: false }
            && activeBackgroundStageTarget is { } target
            && string.Equals(target.Version, update.Version, StringComparison.Ordinal)
            && string.Equals(target.Sha256, update.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        activeBackgroundStageTarget = update;
        activeBackgroundStageTask = StageUpdateInBackgroundAsync(update);
    }

    private async Task StageUpdateInBackgroundAsync(LauncherUpdateInfo update)
    {
        try
        {
            var result = await launcherSelfUpdateService.StageUpdateAsync(update);
            if (result.Succeeded)
            {
                logger.LogInformation("Background launcher update staged for exit apply. Version={Version}", update.Version);
                if (ReferenceEquals(availableUpdate, update)
                    && launcherSelfUpdateService.IsUpdateStaged(update))
                {
                    IsStagedUpdateReady = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Background launcher update staging threw an unexpected exception. Version={Version}", update.Version);
        }
        finally
        {
            if (ReferenceEquals(activeBackgroundStageTarget, update))
            {
                activeBackgroundStageTarget = null;
                activeBackgroundStageTask = null;
            }
        }
    }

    private void ApplyUpdateDownloadProgress(LauncherUpdateDownloadProgress progress)
    {
        UpdateDownloadProgressPercent = progress.Percent;
        UpdateDownloadProgressText = FormatUpdateDownloadProgress(progress);
    }

    private static string FormatUpdateDownloadProgress(LauncherUpdateDownloadProgress progress)
    {
        var percentText = $"{Math.Round(progress.Percent):0}%";
        if (progress.TotalBytes is > 0)
        {
            var downloadedMb = progress.DownloadedBytes / (1024d * 1024d);
            var totalMb = progress.TotalBytes.Value / (1024d * 1024d);
            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{percentText} ({downloadedMb:0.0} / {totalMb:0.0} MB)");
        }

        return percentText;
    }

    private void CancelActiveUpdateCheck()
    {
        try
        {
            activeUpdateCheckCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void CancelActiveUpdateWait()
    {
        try
        {
            activeUpdateWaitCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private bool CanCheckUpdates()
    {
        return !IsStartingUpdate && !isUpdateCheckRunning;
    }

    private bool CanConfirmUpdate()
    {
#if DEBUG
        return !IsStartingUpdate;
#else
        return !IsStartingUpdate && !isUpdateDialogPreview;
#endif
    }

    private bool CanRestartToApplyStagedUpdate()
    {
#if DEBUG
        if (isPreviewUpdateStaged)
            return IsStagedUpdateReady && !IsStartingUpdate;
#endif
        return IsStagedUpdateReady && !IsStartingUpdate && availableUpdate is { CanAutoInstall: true };
    }

    partial void OnIsCheckingUpdatesChanged(bool value)
    {
        OnPropertyChanged(nameof(CheckUpdatesButtonText));
    }

    partial void OnIsStartingUpdateChanged(bool value)
    {
        OnPropertyChanged(nameof(ConfirmUpdateButtonText));
        CheckUpdatesCommand.NotifyCanExecuteChanged();
        ConfirmUpdateCommand.NotifyCanExecuteChanged();
        RestartToApplyStagedUpdateCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsStagedUpdateReadyChanged(bool value)
    {
        RestartToApplyStagedUpdateCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsUpdateAvailableDialogOpenChanged(bool value)
    {
        if (!value)
        {
            if (IsStartingUpdate && !updateMovedToBackground && !updateCanceledFromDialog && !pendingRestartForUpdate)
            {
#if DEBUG
                if (isUpdateDialogPreview)
                {
                    if (!isPreviewUpdateStaged)
                    {
                        updateCanceledFromDialog = true;
                        CancelActiveUpdateWait();
                        if (!AutoUpdateEnabled)
                        {
                            CancelPreviewDownload();
                            RestoreRealStagedReadyState();
                        }
                    }
                    return;
                }
#endif
                updateCanceledFromDialog = true;
                CancelActiveUpdateWait();
                if (availableUpdate is { CanAutoInstall: true } update && !isUpdateDialogPreview)
                {
                    if (launcherSelfUpdateService.IsUpdateStaged(update))
                    {
                        IsStagedUpdateReady = true;
                    }
                    else if (AutoUpdateEnabled || userRequestedBackgroundDownload)
                    {
                        StartBackgroundStaging(update);
                    }
                    else
                    {
                        IsStagedUpdateReady = false;
                        launcherSelfUpdateService.CancelStagedUpdate();
                    }
                }
            }
        }
    }

    partial void OnAutoUpdateEnabledChanged(bool value)
    {
        Persist(settings => settings.AutoUpdateEnabled = value);
        if (!CanPersist)
            return;

        if (value)
        {
            if (availableUpdate is { CanAutoInstall: true } update
                && !isUpdateDialogPreview
                && !launcherSelfUpdateService.IsUpdateStaged(update))
            {
                StartBackgroundStaging(update);
            }
        }
        else
        {
            var hasReadyStagedUpdate = IsStagedUpdateReady
                || (availableUpdate is { CanAutoInstall: true } update && launcherSelfUpdateService.IsUpdateStaged(update));
#if DEBUG
            if (!isPreviewUpdateStaged && !IsStartingUpdate)
            {
                CancelPreviewDownload();
                if (isUpdateDialogPreview)
                    RestoreRealStagedReadyState();
            }
            hasReadyStagedUpdate |= isPreviewUpdateStaged;
#endif
            if (!IsStartingUpdate && !userRequestedBackgroundDownload && !hasReadyStagedUpdate)
            {
                IsStagedUpdateReady = false;
                launcherSelfUpdateService.CancelStagedUpdate();
            }
        }
    }

    partial void OnSelectedUpdateChannelOptionChanged(
        SettingsUpdateChannelOption? oldValue,
        SettingsUpdateChannelOption? newValue)
    {
        if (newValue is null)
        {
            LoadState(() => SelectedUpdateChannelOption = oldValue ?? UpdateChannelOptions[0]);
            return;
        }

        Persist(settings => settings.UpdateChannel = newValue.Channel);
        if (CanPersist)
        {
            updateCheckGeneration++;
            CancelActiveUpdateCheck();
            CancelActiveUpdateWait();
            userRequestedBackgroundDownload = false;
            pendingRestartForUpdate = false;
            IsUpdateDownloadingDialogPageVisible = false;
            IsUpdateAvailableDialogOpen = false;
#if DEBUG
            CancelPreviewDownload();
            isPreviewUpdateStaged = false;
            previewUpdate = null;
            isUpdateDialogPreview = false;
#endif
            IsStagedUpdateReady = false;
            availableUpdate = null;
            launcherSelfUpdateService.CancelStagedUpdate();
        }
    }

#if DEBUG
    private async Task RunPreviewUpdateConfirmAsync(LauncherUpdateInfo update)
    {
        if (isPreviewUpdateStaged)
        {
            IsUpdateAvailableDialogOpen = false;
            ReportVisibleStatus(Strings.Status_LauncherUpdateRestarting);
            return;
        }

        using var waitCts = new CancellationTokenSource();
        activeUpdateWaitCts = waitCts;
        updateMovedToBackground = false;
        updateCanceledFromDialog = false;
        IsStartingUpdate = true;
        UpdateDownloadingMessage = string.Format(Strings.Dialog_UpdateDownloadingMessageFormat, update.DisplayVersion);
        ApplyUpdateDownloadProgress(new LauncherUpdateDownloadProgress(
            (long)(20L * 1024 * 1024 * (previewDownloadProgressPercent / 100d)),
            20L * 1024 * 1024));
        IsUpdateDownloadingDialogPageVisible = true;
        ReportStatus(Strings.Status_DownloadingLauncherUpdate);

        try
        {
            var downloadTask = EnsurePreviewDownloadRunningAsync();
            await downloadTask.WaitAsync(waitCts.Token);
            if (isPreviewUpdateStaged
                && !waitCts.IsCancellationRequested
                && !updateMovedToBackground
                && !updateCanceledFromDialog)
            {
                isPreviewUpdateStaged = false;
                IsUpdateAvailableDialogOpen = false;
                RestoreRealStagedReadyState();
                ReportVisibleStatus(Strings.Status_LauncherUpdateRestarting);
            }
        }
        catch (OperationCanceledException) when (waitCts.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(activeUpdateWaitCts, waitCts))
                activeUpdateWaitCts = null;
            IsStartingUpdate = false;
        }
    }

    private Task EnsurePreviewDownloadRunningAsync()
    {
        if (isPreviewUpdateStaged)
            return Task.CompletedTask;
        if (previewDownloadTask is { IsCompleted: false })
            return previewDownloadTask;

        CancelPreviewDownload();
        var cts = new CancellationTokenSource();
        previewDownloadCts = cts;
        previewDownloadProgressPercent = 0;
        previewDownloadTask = SimulatePreviewDownloadAsync(cts);
        return previewDownloadTask;
    }

    private async Task SimulatePreviewDownloadAsync(CancellationTokenSource cts)
    {
        const long previewTotalBytes = 20L * 1024 * 1024;
        const int steps = 40;
        try
        {
            for (var step = 1; step <= steps; step++)
            {
                await Task.Delay(120, cts.Token);
                var downloaded = previewTotalBytes * step / steps;
                var progress = new LauncherUpdateDownloadProgress(downloaded, previewTotalBytes);
                previewDownloadProgressPercent = progress.Percent;
                if (isUpdateDialogPreview)
                    ApplyUpdateDownloadProgress(progress);
            }

            isPreviewUpdateStaged = true;
            IsStagedUpdateReady = true;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(previewDownloadCts, cts))
            {
                previewDownloadCts = null;
                previewDownloadTask = null;
            }
            cts.Dispose();
        }
    }

    private void RestoreRealStagedReadyState()
    {
        isUpdateDialogPreview = false;
        previewUpdate = null;
        IsStagedUpdateReady = availableUpdate is { CanAutoInstall: true } update
            && launcherSelfUpdateService.IsUpdateStaged(update);
    }

    private void CancelPreviewDownload()
    {
        previewDownloadProgressPercent = 0;
        try
        {
            previewDownloadCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
#endif
}
