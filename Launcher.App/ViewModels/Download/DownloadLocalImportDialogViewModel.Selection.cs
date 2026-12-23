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

public sealed partial class DownloadLocalImportDialogViewModel
{
[RelayCommand]
    private void SelectFile()
    {
        var filePath = filePickerService.PickLocalImportFile();
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        if (!TryResolveSingleFile([filePath], out _))
            return;

        SetSelectedFile(filePath, "picker");
    }

    partial void OnSelectedFilePathChanged(string value)
    {
        OnPropertyChanged(nameof(HasSelectedFile));
        RefreshConfirmImportCanExecute();
    }

    partial void OnIsImportingChanged(bool value)
    {
        RefreshConfirmImportCanExecute();
    }

    partial void OnInstanceNameChanged(string value)
    {
        IsInstanceNameInvalid = false;
        externallyUnavailableInstanceName = string.Empty;
        if (DialogState is DownloadLocalImportDialogState.ConfirmImport)
            RequestInstanceNameAvailabilityCheck();
        else
            RefreshConfirmImportCanExecute();
    }

    partial void OnInstanceNameDuplicateMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasInstanceNameDuplicateMessage));
        RefreshConfirmImportCanExecute();
    }

    partial void OnIsCheckingInstanceNameAvailabilityChanged(bool value)
    {
        RefreshConfirmImportCanExecute();
    }

    partial void OnDialogStateChanged(DownloadLocalImportDialogState value)
    {
        OnPropertyChanged(nameof(IsSelectionState));
        OnPropertyChanged(nameof(IsConfirmImportState));
        OnPropertyChanged(nameof(IsUnrecognizedState));
        RefreshConfirmImportCanExecute();
    }

    private void SetSelectedFile(string path, string source)
    {
        // 选择新文件会清除上一文件的识别结果，防止确认按钮沿用旧格式判断。
        var normalizedPath = Path.GetFullPath(path);
        SelectedFilePath = normalizedPath;
        SelectedFileName = Path.GetFileName(normalizedPath);
        DialogState = DownloadLocalImportDialogState.Selection;
        logger.LogInformation(
            "Selected local import file. Source={Source} SelectedFileName={SelectedFileName}",
            source,
            SelectedFileName);
    }

    private async Task ShowConfirmImportStateAsync(
        string archivePath,
        string? packageName,
        bool openDialog,
        string source)
    {
        var displayFileName = Path.GetFileName(archivePath);
        var defaultInstanceName = SanitizeDefaultInstanceName(packageName, displayFileName);
        await RefreshExistingInstanceNamesAsync(defaultInstanceName, CancellationToken.None).ConfigureAwait(false);
        logger.LogInformation(
            "Recognized local modpack archive; awaiting confirmation. Source={Source} SelectedFileName={SelectedFileName} DefaultInstanceName={DefaultInstanceName}",
            source,
            displayFileName,
            defaultInstanceName);
        ExecuteOnUiThread(() => ApplyConfirmImportState(displayFileName, defaultInstanceName, openDialog));
    }

    private void ApplyConfirmImportState(
        string displayFileName,
        string defaultInstanceName,
        bool openDialog)
    {
        SelectedFileName = displayFileName;
        InstanceName = defaultInstanceName;
        IsInstanceNameInvalid = false;
        IsDragOver = false;
        DialogState = DownloadLocalImportDialogState.ConfirmImport;
        RefreshInstanceNameDuplicateMessage();
        RefreshConfirmImportCanExecute();
        if (openDialog)
            IsOpen = true;
    }

    private async Task RefreshExistingInstanceNamesAsync(
        string candidateInstanceName,
        CancellationToken cancellationToken)
    {
        if (instanceService is not null)
        {
            try
            {
                instanceNameTracker.ReplaceExisting(await instanceService.GetInstancesAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Failed to refresh existing instance names for modpack confirmation.");
            }
        }

        await CheckInstanceNameAvailabilityAsync(candidateInstanceName, debounce: false, cancellationToken).ConfigureAwait(false);
    }

    private void RefreshInstanceNameDuplicateMessage()
    {
        var normalizedName = InstanceName?.Trim() ?? string.Empty;
        ExecuteOnUiThread(() =>
        {
            InstanceNameDuplicateMessage = !string.IsNullOrWhiteSpace(normalizedName)
                && (instanceNameTracker.IsUnavailable(normalizedName)
                    || string.Equals(
                        externallyUnavailableInstanceName,
                        normalizedName,
                        StringComparison.OrdinalIgnoreCase))
                    ? Strings.Status_DuplicateInstanceName
                    : string.Empty;
        });
    }

    private void RequestInstanceNameAvailabilityCheck()
    {
        RefreshInstanceNameDuplicateMessage();
        var normalizedName = InstanceName?.Trim() ?? string.Empty;
        if (instanceInstallNameAvailabilityService is null
            || string.IsNullOrEmpty(minecraftDirectory)
            || !VersionDirectoryName.IsSafeDirectoryName(normalizedName))
        {
            CancelNameAvailabilityRequest();
            return;
        }

        _ = CheckInstanceNameAvailabilityAsync(normalizedName, debounce: true, CancellationToken.None);
    }

    private async Task<bool> EnsureInstanceNameAvailableAsync(string normalizedName)
    {
        if (instanceNameTracker.IsUnavailable(normalizedName))
        {
            RefreshInstanceNameDuplicateMessage();
            return false;
        }

        if (instanceInstallNameAvailabilityService is not null
            && !string.IsNullOrEmpty(minecraftDirectory))
        {
            await CheckInstanceNameAvailabilityAsync(normalizedName, debounce: false, CancellationToken.None).ConfigureAwait(false);
            if (string.Equals(externallyUnavailableInstanceName, normalizedName, StringComparison.OrdinalIgnoreCase)
                || instanceNameTracker.IsUnavailable(normalizedName))
            {
                RefreshInstanceNameDuplicateMessage();
                return false;
            }
        }

        return true;
    }

    private async Task CheckInstanceNameAvailabilityAsync(
        string? candidateName,
        bool debounce,
        CancellationToken cancellationToken)
    {
        var normalizedName = candidateName?.Trim() ?? string.Empty;
        if (instanceInstallNameAvailabilityService is null
            || string.IsNullOrEmpty(minecraftDirectory)
            || !VersionDirectoryName.IsSafeDirectoryName(normalizedName))
        {
            CancelNameAvailabilityRequest();
            if (string.Equals(InstanceName?.Trim(), normalizedName, StringComparison.Ordinal))
                RefreshInstanceNameDuplicateMessage();
            return;
        }

        var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var previousCancellation = Interlocked.Exchange(ref nameAvailabilityCancellation, requestCancellation);
        previousCancellation?.Cancel();
        ExecuteOnUiThread(() => IsCheckingInstanceNameAvailability = true);
        try
        {
            if (debounce)
                await Task.Delay(TimeSpan.FromMilliseconds(120), requestCancellation.Token).ConfigureAwait(false);

            var availability = await instanceInstallNameAvailabilityService.CheckAsync(
                minecraftDirectory,
                normalizedName,
                requestCancellation.Token).ConfigureAwait(false);
            if (!IsNameAvailabilityRequestCurrent(requestCancellation, normalizedName, ignoreCurrentInstanceName: !debounce))
                return;

            externallyUnavailableInstanceName = availability is InstanceInstallNameAvailability.Occupied
                ? normalizedName
                : string.Empty;
            if (!debounce || string.Equals(InstanceName?.Trim(), normalizedName, StringComparison.Ordinal))
                RefreshInstanceNameDuplicateMessage();
        }
        catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (IsNameAvailabilityRequestCurrent(requestCancellation, normalizedName, ignoreCurrentInstanceName: !debounce))
            {
                externallyUnavailableInstanceName = string.Empty;
                RefreshInstanceNameDuplicateMessage();
            }

            logger.LogWarning(
                exception,
                "Failed to check modpack instance name availability. InstanceName={InstanceName}",
                normalizedName);
        }
        finally
        {
            if (Interlocked.CompareExchange(ref nameAvailabilityCancellation, null, requestCancellation) == requestCancellation)
                ExecuteOnUiThread(() => IsCheckingInstanceNameAvailability = false);
            requestCancellation.Dispose();
        }
    }

    private bool IsNameAvailabilityRequestCurrent(
        CancellationTokenSource requestCancellation,
        string normalizedName,
        bool ignoreCurrentInstanceName)
    {
        return !requestCancellation.IsCancellationRequested
            && ReferenceEquals(nameAvailabilityCancellation, requestCancellation)
            && (ignoreCurrentInstanceName
                || string.Equals(InstanceName?.Trim(), normalizedName, StringComparison.Ordinal));
    }

    private void CancelNameAvailabilityRequest()
    {
        var previousCancellation = Interlocked.Exchange(ref nameAvailabilityCancellation, null);
        previousCancellation?.Cancel();
        ExecuteOnUiThread(() => IsCheckingInstanceNameAvailability = false);
    }

    private static string SanitizeDefaultInstanceName(string? packageName, string displayFileName)
    {
        var fallbackName = Path.GetFileNameWithoutExtension(displayFileName);
        var rawDefaultName = string.IsNullOrWhiteSpace(packageName)
            ? fallbackName
            : packageName;
        return VersionDirectoryName.Sanitize(rawDefaultName, fallbackName);
    }

    private TaskCompletionSource<string?>? TakePendingNameConfirmation()
    {
        TaskCompletionSource<string?>? completion = null;
        ExecuteOnUiThread(() =>
        {
            completion = pendingNameConfirmation;
            pendingNameConfirmation = null;
        });
        return completion;
    }

    private bool CanConfirmImport()
    {
        if (IsImporting)
            return false;

        return DialogState switch
        {
            DownloadLocalImportDialogState.Selection => HasSelectedFile,
            DownloadLocalImportDialogState.ConfirmImport =>
                !string.IsNullOrWhiteSpace(InstanceName)
                && !IsCheckingInstanceNameAvailability
                && !HasInstanceNameDuplicateMessage
                && (HasSelectedFile || pendingNameConfirmation is not null),
            _ => false
        };
    }

    private void RefreshConfirmImportCanExecute()
    {
        ExecuteOnUiThread(() => ConfirmImportCommand.NotifyCanExecuteChanged());
    }

    private void ExecuteOnUiThread(Action action)
    {
        // 导入服务可在线程池报告进度，所有 ObservableProperty 更新统一切回 UI 线程。
        if (uiDispatcher.HasAccess)
        {
            action();
            return;
        }

        uiDispatcher.Invoke(action);
    }

    private void Close(bool resetDialogState)
    {
        // 关闭时保留当前展示内容，等下次打开再重置，避免淡出期间闪回“选择文件”界面。
        CancelNameAvailabilityRequest();
        IsOpen = false;
        SelectedFilePath = string.Empty;
        IsDragOver = false;
    }
}
