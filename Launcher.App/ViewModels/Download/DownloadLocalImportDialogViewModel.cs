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

using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.App.Resources;
using Launcher.App.Services;
using Launcher.App.Utilities;
using Launcher.Domain.Models;
using Launcher.Application.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.ViewModels.Download;

public enum DownloadLocalImportDialogState
{
    Selection,
    ConfirmImport,
    Unrecognized
}

/// <summary>
/// 管理本地整合包文件选择、格式识别、未识别确认和导入进度对话框状态。
/// </summary>
public sealed partial class DownloadLocalImportDialogViewModel : ObservableObject
{
    // 文件预览只保存轻量路径状态；真正解压识别在用户确认或 Drop 完成后执行。
    private readonly IFilePickerService filePickerService;
    private readonly ILocalModpackImportService modpackImportService;
    private readonly DownloadTasksPageViewModel downloadTasksPage;
    private readonly IUiDispatcher uiDispatcher;
    private readonly IFloatingMessageService floatingMessageService;
    private readonly DownloadModpackManualDownloadsDialogViewModel modpackManualDownloadsDialog;
    private readonly IExistingFilePathValidator existingFilePathValidator;
    private readonly IGameInstanceService? instanceService;
    private readonly DownloadInstanceNameTracker instanceNameTracker;
    private readonly IInstanceInstallNameAvailabilityService? instanceInstallNameAvailabilityService;
    private readonly ILogger<DownloadLocalImportDialogViewModel> logger;
    private readonly SemaphoreSlim nameConfirmationGate = new(1, 1);
    private TaskCompletionSource<string?>? pendingNameConfirmation;
    private CancellationTokenSource? nameAvailabilityCancellation;
    private CancellationTokenSource? recognitionCancellation;
    private long dialogSessionVersion;
    private string minecraftDirectory = string.Empty;
    private string externallyUnavailableInstanceName = string.Empty;
    private DownloadSourcePreference downloadSourcePreference = LauncherDefaults.DefaultDownloadSourcePreference;
    private int downloadSpeedLimitMbPerSecond;

    [ObservableProperty]
    private bool isOpen;

    [ObservableProperty]
    private string selectedFilePath = string.Empty;

    [ObservableProperty]
    private string selectedFileName = string.Empty;

    [ObservableProperty]
    private string instanceName = string.Empty;

    [ObservableProperty]
    private bool isInstanceNameInvalid;

    [ObservableProperty]
    private string instanceNameDuplicateMessage = string.Empty;

    [ObservableProperty]
    private bool isCheckingInstanceNameAvailability;

    [ObservableProperty]
    private bool isDragOver;

    [ObservableProperty]
    private bool isImporting;

    [ObservableProperty]
    private DownloadLocalImportDialogState dialogState = DownloadLocalImportDialogState.Selection;

    public DownloadLocalImportDialogViewModel(
        IFilePickerService filePickerService,
        ILocalModpackImportService modpackImportService,
        DownloadTasksPageViewModel downloadTasksPage,
        IUiDispatcher uiDispatcher,
        IFloatingMessageService floatingMessageService,
        DownloadModpackManualDownloadsDialogViewModel modpackManualDownloadsDialog,
        IExistingFilePathValidator existingFilePathValidator,
        ILogger<DownloadLocalImportDialogViewModel>? logger = null)
        : this(
            filePickerService,
            modpackImportService,
            downloadTasksPage,
            uiDispatcher,
            floatingMessageService,
            modpackManualDownloadsDialog,
            existingFilePathValidator,
            logger,
            instanceService: null,
            instanceNameTracker: null,
            instanceInstallNameAvailabilityService: null)
    {
    }

    internal DownloadLocalImportDialogViewModel(
        IFilePickerService filePickerService,
        ILocalModpackImportService modpackImportService,
        DownloadTasksPageViewModel downloadTasksPage,
        IUiDispatcher uiDispatcher,
        IFloatingMessageService floatingMessageService,
        DownloadModpackManualDownloadsDialogViewModel modpackManualDownloadsDialog,
        IExistingFilePathValidator existingFilePathValidator,
        ILogger<DownloadLocalImportDialogViewModel>? logger,
        IGameInstanceService? instanceService,
        DownloadInstanceNameTracker? instanceNameTracker,
        IInstanceInstallNameAvailabilityService? instanceInstallNameAvailabilityService)
    {
        this.filePickerService = filePickerService;
        this.modpackImportService = modpackImportService;
        this.downloadTasksPage = downloadTasksPage;
        this.uiDispatcher = uiDispatcher;
        this.floatingMessageService = floatingMessageService;
        this.modpackManualDownloadsDialog = modpackManualDownloadsDialog;
        this.existingFilePathValidator = existingFilePathValidator;
        this.instanceService = instanceService;
        this.instanceNameTracker = instanceNameTracker ?? new DownloadInstanceNameTracker();
        this.instanceInstallNameAvailabilityService = instanceInstallNameAvailabilityService;
        this.logger = logger ?? NullLogger<DownloadLocalImportDialogViewModel>.Instance;
    }

    public event EventHandler<GameInstance>? ModpackImported;

    public bool HasSelectedFile => !string.IsNullOrWhiteSpace(SelectedFilePath);

    public bool HasInstanceNameDuplicateMessage => !string.IsNullOrWhiteSpace(InstanceNameDuplicateMessage);

    public bool IsSelectionState => DialogState is DownloadLocalImportDialogState.Selection;

    public bool IsConfirmImportState => DialogState is DownloadLocalImportDialogState.ConfirmImport;

    public bool IsUnrecognizedState => DialogState is DownloadLocalImportDialogState.Unrecognized;

    public bool CanAcceptDroppedFiles(IReadOnlyList<string> paths)
    {
        return !IsImporting && TryResolveSingleFile(paths, out _);
    }

    public async Task<bool> ImportDroppedFilesAsync(IReadOnlyList<string> paths)
    {
        if (!CanAcceptDroppedFiles(paths) || !TryResolveSingleFile(paths, out var resolvedPath))
            return false;

        Reset();
        SetSelectedFile(resolvedPath, "page-dragdrop");
        var importFileName = SelectedFileName;
        var recognitionCts = BeginRecognitionSession(out var sessionVersion);
        var recognitionToken = recognitionCts.Token;
        IsImporting = true;

        try
        {
            var recognitionResult = await modpackImportService.RecognizeArchiveAsync(resolvedPath, recognitionToken);
            if (!IsDialogSessionCurrent(sessionVersion) || recognitionToken.IsCancellationRequested)
                return false;

            if (!recognitionResult.IsSuccess)
            {
                logger.LogInformation(
                    "Dropped local import file was not recognized. SelectedFileName={SelectedFileName} FailureReason={FailureReason}",
                    importFileName,
                    recognitionResult.FailureReason);
                ExecuteOnUiThread(() =>
                {
                    if (!IsDialogSessionCurrent(sessionVersion))
                        return;

                    DialogState = DownloadLocalImportDialogState.Unrecognized;
                    IsOpen = true;
                });
                return true;
            }

            await ShowConfirmImportStateAsync(
                resolvedPath,
                recognitionResult.PackageName,
                openDialog: true,
                source: "page-dragdrop",
                sessionVersion,
                recognitionToken);
            return IsDialogSessionCurrent(sessionVersion);
        }
        catch (OperationCanceledException) when (recognitionToken.IsCancellationRequested || !IsDialogSessionCurrent(sessionVersion))
        {
            return false;
        }
        catch (Exception exception)
        {
            if (!IsDialogSessionCurrent(sessionVersion))
                return false;

            logger.LogError(
                exception,
                "Unexpected dropped local modpack recognition failure. SelectedFileName={SelectedFileName}",
                importFileName);
            ExecuteOnUiThread(() =>
            {
                if (!IsDialogSessionCurrent(sessionVersion))
                    return;

                DialogState = DownloadLocalImportDialogState.Unrecognized;
                IsOpen = true;
            });
            return true;
        }
        finally
        {
            CompleteRecognitionSession(recognitionCts);
            ExecuteOnUiThread(() =>
            {
                if (!IsDialogSessionCurrent(sessionVersion))
                    return;

                IsImporting = false;
                ConfirmImportCommand.NotifyCanExecuteChanged();
                SelectFileCommand.NotifyCanExecuteChanged();
            });
        }
    }

    public async Task<string?> RequestNameConfirmationAsync(
        string sourceDisplayName,
        string defaultPackageName,
        CancellationToken cancellationToken = default)
    {
        // 资源中心安装新整合包前复用同一确认弹窗，让三条入口共享完全一致的命名与校验路径。
        await nameConfirmationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var canOpen = false;
            var sanitizedDefaultName = SanitizeDefaultInstanceName(defaultPackageName, sourceDisplayName);
            await RefreshExistingInstanceNamesAsync(sanitizedDefaultName, cancellationToken).ConfigureAwait(false);
            ExecuteOnUiThread(() =>
            {
                if (IsOpen && pendingNameConfirmation is null)
                    return;

                AdvanceDialogSession();
                IsImporting = false;
                pendingNameConfirmation = completion;
                ApplyConfirmImportState(sourceDisplayName, sanitizedDefaultName, openDialog: true);
                canOpen = true;
            });

            if (!canOpen)
            {
                logger.LogInformation(
                    "Skipped modpack name confirmation because local import dialog is already open. SourceDisplayName={SourceDisplayName}",
                    sourceDisplayName);
                return null;
            }

            logger.LogInformation(
                "Opened modpack import name confirmation dialog. Source={Source} SourceDisplayName={SourceDisplayName} DefaultInstanceName={DefaultInstanceName}",
                "resource-center",
                sourceDisplayName,
                sanitizedDefaultName);

            return await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ExecuteOnUiThread(() =>
            {
                if (!ReferenceEquals(pendingNameConfirmation, completion))
                    return;

                pendingNameConfirmation = null;
                Close(resetDialogState: true);
            });
            nameConfirmationGate.Release();
        }
    }

    public void Open()
    {
        Reset();
        IsOpen = true;
        logger.LogInformation("Opened local import dialog.");
    }

    public void Reset()
    {
        AdvanceDialogSession();
        CancelNameAvailabilityRequest();
        SelectedFilePath = string.Empty;
        SelectedFileName = string.Empty;
        InstanceName = string.Empty;
        IsInstanceNameInvalid = false;
        externallyUnavailableInstanceName = string.Empty;
        InstanceNameDuplicateMessage = string.Empty;
        IsDragOver = false;
        IsImporting = false;
        DialogState = DownloadLocalImportDialogState.Selection;
    }

    public bool PreviewDroppedFiles(IReadOnlyList<string> paths)
    {
        // DragOver 高频调用只验证单文件和扩展名，避免反复读取大型压缩包。
        if (IsImporting || DialogState is not DownloadLocalImportDialogState.Selection)
        {
            IsDragOver = false;
            return false;
        }

        var canAccept = TryResolveSingleFile(paths, out _);
        IsDragOver = canAccept;
        return canAccept;
    }

    public bool ApplyDroppedFiles(IReadOnlyList<string> paths)
    {
        // Drop 时规范化一次路径并更新来源提示，后续确认始终使用同一快照。
        if (IsImporting || DialogState is not DownloadLocalImportDialogState.Selection)
        {
            IsDragOver = false;
            return false;
        }

        if (!TryResolveSingleFile(paths, out var resolvedPath))
        {
            IsDragOver = false;
            return false;
        }

        SetSelectedFile(resolvedPath, "dragdrop");
        IsDragOver = false;
        return true;
    }

    public void ClearDropState()
    {
        IsDragOver = false;
    }

    public void ApplyDownloadSourcePreference(DownloadSourcePreference preference)
    {
        downloadSourcePreference = preference;
    }

    public void ApplyDownloadSpeedLimit(int value)
    {
        downloadSpeedLimitMbPerSecond = Math.Max(value, 0);
    }

    public void ApplyMinecraftDirectory(string? directory)
    {
        var normalized = directory?.Trim() ?? string.Empty;
        if (string.Equals(minecraftDirectory, normalized, StringComparison.Ordinal))
            return;

        minecraftDirectory = normalized;
        if (DialogState is DownloadLocalImportDialogState.ConfirmImport)
            RequestInstanceNameAvailabilityCheck();
    }

    public void NotifyNameAvailabilityChanged()
    {
        if (DialogState is DownloadLocalImportDialogState.ConfirmImport)
        {
            RefreshInstanceNameDuplicateMessage();
            RequestInstanceNameAvailabilityCheck();
            return;
        }

        RefreshConfirmImportCanExecute();
    }

    public IDisposable ReservePendingInstanceName(string instanceName)
    {
        var trimmed = instanceName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
            return NoOpDisposable.Instance;

        instanceNameTracker.AddPending(trimmed);
        ExecuteOnUiThread(NotifyNameAvailabilityChanged);
        return new PendingInstanceNameLease(this, trimmed);
    }

    private void ReleasePendingInstanceName(string instanceName)
    {
        instanceNameTracker.RemovePending(instanceName);
        ExecuteOnUiThread(NotifyNameAvailabilityChanged);
    }

    private sealed class PendingInstanceNameLease(
        DownloadLocalImportDialogViewModel owner,
        string instanceName) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            owner.ReleasePendingInstanceName(instanceName);
        }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static NoOpDisposable Instance { get; } = new();

        public void Dispose()
        {
        }
    }
}
