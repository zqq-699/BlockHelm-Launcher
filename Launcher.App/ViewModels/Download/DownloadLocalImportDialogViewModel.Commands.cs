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
    private void Cancel()
    {
        logger.LogInformation(
            "Canceled local import dialog. DialogState={DialogState} SelectedFileName={SelectedFileName}",
            DialogState,
            string.IsNullOrWhiteSpace(SelectedFileName) ? "<none>" : SelectedFileName);

        var completion = TakePendingNameConfirmation();
        Close(resetDialogState: true);
        completion?.TrySetResult(null);
    }

    [RelayCommand(CanExecute = nameof(CanConfirmImport))]
    private async Task ConfirmImportAsync()
    {
        // 先识别格式再决定是否进入确认步骤；未知格式需要用户显式确认，不能猜测并写入实例目录。
        if (!CanConfirmImport())
            return;

        var importPath = SelectedFilePath;
        var importFileName = SelectedFileName;
        if (DialogState is DownloadLocalImportDialogState.ConfirmImport)
        {
            var confirmSessionVersion = Volatile.Read(ref dialogSessionVersion);
            var trimmedInstanceName = InstanceName.Trim();
            if (!VersionDirectoryName.IsSafeDirectoryName(trimmedInstanceName))
            {
                ExecuteOnUiThread(() => IsInstanceNameInvalid = true);
                return;
            }

            if (!await EnsureInstanceNameAvailableAsync(trimmedInstanceName, confirmSessionVersion))
                return;

            if (!IsDialogSessionCurrent(confirmSessionVersion))
                return;

            var completion = TakePendingNameConfirmation();
            if (completion is not null)
            {
                logger.LogInformation(
                    "Confirmed online modpack import name. SelectedFileName={SelectedFileName} InstanceName={InstanceName}",
                    importFileName,
                    trimmedInstanceName);
                ExecuteOnUiThread(() => Close(resetDialogState: true));
                completion.TrySetResult(trimmedInstanceName);
                return;
            }

            if (string.IsNullOrWhiteSpace(importPath))
                return;

            logger.LogInformation(
                "Confirmed local modpack import. SelectedFileName={SelectedFileName} InstanceName={InstanceName}",
                importFileName,
                trimmedInstanceName);
            StartImportTask(importPath, importFileName, trimmedInstanceName);
            return;
        }

        logger.LogInformation(
            "Recognizing selected local modpack for confirmation. SelectedFileName={SelectedFileName}",
            importFileName);
        var recognitionCts = BeginRecognitionSession(out var sessionVersion);
        var recognitionToken = recognitionCts.Token;
        IsImporting = true;

        try
        {
            var recognitionResult = await modpackImportService.RecognizeArchiveAsync(importPath, recognitionToken);
            if (!IsDialogSessionCurrent(sessionVersion) || recognitionToken.IsCancellationRequested)
                return;

            if (!recognitionResult.IsSuccess)
            {
                logger.LogInformation(
                    "Selected local import file was not recognized. SelectedFileName={SelectedFileName} FailureReason={FailureReason}",
                    importFileName,
                    recognitionResult.FailureReason);
                ExecuteOnUiThread(() =>
                {
                    if (!IsDialogSessionCurrent(sessionVersion))
                        return;

                    DialogState = DownloadLocalImportDialogState.Unrecognized;
                });
                return;
            }

            await ShowConfirmImportStateAsync(
                importPath,
                recognitionResult.PackageName,
                openDialog: false,
                source: "selection",
                sessionVersion,
                recognitionToken);
        }
        catch (OperationCanceledException) when (recognitionToken.IsCancellationRequested || !IsDialogSessionCurrent(sessionVersion))
        {
        }
        catch (Exception exception)
        {
            if (!IsDialogSessionCurrent(sessionVersion))
                return;

            logger.LogError(
                exception,
                "Unexpected local modpack recognition failure. SelectedFileName={SelectedFileName}",
                importFileName);
            ExecuteOnUiThread(() =>
            {
                if (!IsDialogSessionCurrent(sessionVersion))
                    return;

                DialogState = DownloadLocalImportDialogState.Unrecognized;
            });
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

    private void StartImportTask(string importPath, string importFileName, string? preferredInstanceName)
    {
        if (!string.IsNullOrWhiteSpace(preferredInstanceName))
            instanceNameTracker.AddPending(preferredInstanceName);

        var displayName = string.IsNullOrWhiteSpace(preferredInstanceName)
            ? importFileName
            : preferredInstanceName;
        DownloadTaskItem createdTask = null!;
        ExecuteOnUiThread(() =>
        {
            floatingMessageService.Show(Strings.Status_InstallPreparing);
            createdTask = downloadTasksPage.BeginTask(Strings.Download_LocalImportTaskTitle, displayName);
            createdTask.Report(new LauncherProgress(InstallProgressStages.Preparing, Strings.Status_InstallPreparing, 0));
            Close(resetDialogState: true);
        });

        var importTask = RunImportTaskAsync(
            importPath,
            importFileName,
            preferredInstanceName,
            createdTask,
            downloadSourcePreference,
            downloadSpeedLimitMbPerSecond);
        downloadTasksPage.TrackBackgroundTask(importTask);
    }
}
