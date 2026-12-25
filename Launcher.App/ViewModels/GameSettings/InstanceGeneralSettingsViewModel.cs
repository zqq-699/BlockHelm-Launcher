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
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.App.Resources;
using Launcher.App.Services;
using Launcher.App.Utilities;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.ViewModels.GameSettings;

public sealed partial class InstanceGeneralSettingsViewModel : GameSettingsDetailsSectionViewModelBase, IDisposable
{
    private static readonly TimeSpan DescriptionSaveDelay = TimeSpan.FromMilliseconds(450);
    private readonly GameSettingsEditDialogViewModel editDialog;
    private readonly IInstanceFolderService instanceFolderService;
    private readonly IStatusService statusService;
    private readonly InstanceSettingsPersistenceCoordinator persistence;
    private readonly IInstanceCleanupService? cleanupService;
    private readonly IInstanceDiskUsageService? diskUsageService;
    private readonly IUiDispatcher uiDispatcher;
    private readonly IFloatingMessageService floatingMessageService;
    private readonly ILogger logger;
    private INotifyPropertyChanged? selectedInstanceNotifier;
    private GameSettingsInstanceItem? selectedInstance;
    private GameInstance? settingsInstance;
    private bool suppressAutoSave;
    private InstanceCleanupPreview? cleanupPreview;
    private CancellationTokenSource? diskUsageCancellation;

    [ObservableProperty] private bool isCleanupDialogOpen;
    [ObservableProperty] private bool isCleanupBusy;

    [ObservableProperty]
    private string descriptionText = string.Empty;

    [ObservableProperty]
    private string instanceDiskUsageText = string.Empty;

    internal InstanceGeneralSettingsViewModel(
        GameSettingsEditDialogViewModel editDialog,
        IInstanceFolderService instanceFolderService,
        IStatusService statusService,
        InstanceSettingsPersistenceCoordinator persistence,
        IInstanceCleanupService? cleanupService,
        IInstanceDiskUsageService? diskUsageService,
        IUiDispatcher uiDispatcher,
        IFloatingMessageService floatingMessageService,
        ILogger<InstanceGeneralSettingsViewModel>? logger)
    {
        this.editDialog = editDialog;
        this.instanceFolderService = instanceFolderService;
        this.statusService = statusService;
        this.persistence = persistence;
        this.cleanupService = cleanupService;
        this.diskUsageService = diskUsageService;
        this.uiDispatcher = uiDispatcher ?? ImmediateUiDispatcher.Instance;
        this.floatingMessageService = floatingMessageService;
        this.logger = logger ?? NullLogger<InstanceGeneralSettingsViewModel>.Instance;
    }

    public event Action<GameSettingsInstanceItem>? DeleteInstanceRequested;

    public string InstanceName => selectedInstance?.Name ?? string.Empty;

    public string InstanceIconSource => selectedInstance?.IconSource ?? string.Empty;

    public string InstanceSubtitle => selectedInstance?.Subtitle ?? string.Empty;

    public string InstanceMinecraftVersionText => selectedInstance is null
        ? string.Empty
        : GameInstanceDisplayFormatter.GetMinecraftVersion(selectedInstance.Instance);

    public string InstanceLoaderText => selectedInstance is null
        ? string.Empty
        : GameInstanceDisplayFormatter.GetLoaderLabel(selectedInstance.Instance.Loader);

    public string InstanceLoaderVersionText => selectedInstance is null
        ? string.Empty
        : LoaderVersionDisplayFormatter.Format(
            selectedInstance.Instance.Loader,
            selectedInstance.Instance.LoaderVersion);

    public bool HasLoaderVersion => selectedInstance?.Instance is { Loader: not LoaderKind.Vanilla }
        && !string.IsNullOrWhiteSpace(InstanceLoaderVersionText);

    public string InstanceLaunchCountText => selectedInstance is null
        ? string.Empty
        : string.Format(
            Strings.GameSettings_GeneralLaunchCountFormat,
            Math.Max(0, selectedInstance.Instance.LaunchCount));

    public string InstancePlayTimeText => selectedInstance is null
        ? string.Empty
        : FormatPlayTime(selectedInstance.Instance.TotalPlayTimeSeconds);

    public string InstanceCreatedAtText => selectedInstance?.Instance.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? string.Empty;

    public void SetSelectedInstance(GameSettingsInstanceItem? value, GameInstance? editableInstance = null)
    {
        var previousInstance = selectedInstance?.Instance;
        var previousDirectory = previousInstance?.InstanceDirectory;
        var instanceChanged = !ReferenceEquals(previousInstance, value?.Instance);
        if (instanceChanged)
        {
            IsCleanupDialogOpen = false;
            cleanupPreview = null;
        }

        if (selectedInstanceNotifier is not null)
            selectedInstanceNotifier.PropertyChanged -= SelectedInstance_PropertyChanged;

        selectedInstance = value;
        settingsInstance = editableInstance ?? value?.Instance;
        selectedInstanceNotifier = value;
        if (selectedInstanceNotifier is not null)
            selectedInstanceNotifier.PropertyChanged += SelectedInstance_PropertyChanged;

        NotifyInstanceDisplayChanged();
        if (!persistence.HasPendingSave("description"))
            LoadDescriptionFromInstance();

        var nextDirectory = value?.Instance.InstanceDirectory;
        if (value is null)
        {
            CancelDiskUsageCalculation();
            InstanceDiskUsageText = string.Empty;
        }
        else if (instanceChanged
                 || !MinecraftDirectoryPath.Equals(previousDirectory, nextDirectory)
                 || string.IsNullOrWhiteSpace(InstanceDiskUsageText))
        {
            RefreshDiskUsage(showCalculatingState: true);
        }
    }

    public void RefreshOverview()
    {
        NotifyInstanceDisplayChanged();
        if (selectedInstance is not null)
            RefreshDiskUsage(showCalculatingState: string.IsNullOrWhiteSpace(InstanceDiskUsageText));
    }

    public void Dispose()
    {
        CancelDiskUsageCalculation();
        if (selectedInstanceNotifier is not null)
            selectedInstanceNotifier.PropertyChanged -= SelectedInstance_PropertyChanged;
        selectedInstanceNotifier = null;
    }

    internal static string FormatPlayTime(long totalSeconds)
    {
        if (totalSeconds <= 0L)
            return string.Format(Strings.GameSettings_GeneralPlayTimeMinutesFormat, 0);

        if (totalSeconds < 60L)
            return Strings.GameSettings_GeneralPlayTimeLessThanMinute;

        var totalMinutes = totalSeconds / 60L;
        if (totalMinutes < 60L)
            return string.Format(Strings.GameSettings_GeneralPlayTimeMinutesFormat, totalMinutes);

        var hours = totalMinutes / 60L;
        var minutes = totalMinutes % 60L;
        return minutes == 0L
            ? string.Format(Strings.GameSettings_GeneralPlayTimeHoursFormat, hours)
            : string.Format(Strings.GameSettings_GeneralPlayTimeHoursMinutesFormat, hours, minutes);
    }

    internal static string FormatDiskUsage(long bytes)
    {
        if (bytes <= 0)
            return "0 B";

        const double kilobyte = 1024d;
        const double megabyte = 1024d * 1024d;
        const double gigabyte = 1024d * 1024d * 1024d;

        if (bytes < kilobyte)
            return string.Format(CultureInfo.InvariantCulture, "{0} B", bytes);
        if (bytes < megabyte)
            return string.Format(CultureInfo.InvariantCulture, "{0:0.##} KB", bytes / kilobyte);
        if (bytes < gigabyte)
            return string.Format(CultureInfo.InvariantCulture, "{0:0.##} MB", bytes / megabyte);

        return string.Format(CultureInfo.InvariantCulture, "{0:0.##} GB", bytes / gigabyte);
    }

    partial void OnDescriptionTextChanged(string value)
    {
        if (suppressAutoSave || settingsInstance is null)
            return;

        var instance = settingsInstance;
        var normalizedDescription = NormalizeDescription(value);
        persistence.Schedule(
            "description",
            instance,
            target =>
            {
                var originalDescription = target.Description;
                if (string.Equals(originalDescription, normalizedDescription, StringComparison.Ordinal))
                    return null;

                target.Description = normalizedDescription;
                return () => target.Description = originalDescription;
            },
            LoadDescriptionFromInstance,
            DescriptionSaveDelay);
    }

    [RelayCommand]
    private void RequestEditInstance()
    {
        if (selectedInstance is not null)
            editDialog.Open(selectedInstance);
    }

    [RelayCommand]
    private void OpenInstanceDirectory()
    {
        if (selectedInstance is null)
            return;

        var folderPath = selectedInstance.Instance.InstanceDirectory;
        if (!instanceFolderService.DirectoryExists(folderPath))
        {
            statusService.Report(Strings.Status_InstanceFolderNotFound);
            return;
        }

        if (!instanceFolderService.TryOpen(folderPath))
            statusService.Report(Strings.Status_OpenInstanceFolderFailed);
    }

    private bool CanRequestCleanup() => cleanupService is not null && !IsCleanupBusy;

    partial void OnIsCleanupBusyChanged(bool value) => RequestCleanupCommand.NotifyCanExecuteChanged();

    [RelayCommand(CanExecute = nameof(CanRequestCleanup))]
    private async Task RequestCleanupAsync()
    {
        if (selectedInstance is null || cleanupService is null || IsCleanupBusy) return;
        var instance = selectedInstance.Instance;
        IsCleanupBusy = true;
        try
        {
            var preview = await cleanupService.ScanAsync(instance);
            if (!MinecraftDirectoryPath.Equals(selectedInstance?.Instance.InstanceDirectory, instance.InstanceDirectory))
                return;
            cleanupPreview = preview;
            IsCleanupDialogOpen = true;
        }
        catch (InstanceCleanupBusyException) { floatingMessageService.Show(Strings.GameSettings_CleanupBusy); }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Instance cleanup scan failed. InstanceDirectory={InstanceDirectory}", instance.InstanceDirectory);
            floatingMessageService.Show(Strings.GameSettings_CleanupFailed);
        }
        finally { IsCleanupBusy = false; }
    }

    [RelayCommand]
    private void CancelCleanup() { IsCleanupDialogOpen = false; cleanupPreview = null; }

    [RelayCommand]
    private async Task ConfirmCleanupAsync()
    {
        var preview = cleanupPreview;
        if (cleanupService is null || preview is null || IsCleanupBusy) return;
        var categories = Enum.GetValues<InstanceCleanupCategory>().ToHashSet();
        IsCleanupDialogOpen = false;
        cleanupPreview = null;
        IsCleanupBusy = true;
        try
        {
            var result = await cleanupService.CleanAsync(preview, categories);
            var message = string.Format(Strings.GameSettings_CleanupResultFormat, result.Deleted, result.Skipped);
            statusService.Report(message);
            floatingMessageService.Show(message);
            if (MinecraftDirectoryPath.Equals(selectedInstance?.Instance.InstanceDirectory, preview.Instance.InstanceDirectory))
                RefreshDiskUsage(showCalculatingState: false);
        }
        catch (InstanceCleanupBusyException) { floatingMessageService.Show(Strings.GameSettings_CleanupBusy); }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Instance cleanup failed. InstanceDirectory={InstanceDirectory}", preview.Instance.InstanceDirectory);
            floatingMessageService.Show(Strings.GameSettings_CleanupFailed);
        }
        finally { IsCleanupBusy = false; }
    }

    [RelayCommand]
    private void RequestDeleteInstance()
    {
        if (selectedInstance is not null)
            DeleteInstanceRequested?.Invoke(selectedInstance);
    }

    private void RefreshDiskUsage(bool showCalculatingState)
    {
        CancelDiskUsageCalculation();

        var instance = selectedInstance?.Instance;
        if (instance is null)
        {
            InstanceDiskUsageText = string.Empty;
            return;
        }

        if (diskUsageService is null || string.IsNullOrWhiteSpace(instance.InstanceDirectory))
        {
            InstanceDiskUsageText = Strings.GameSettings_GeneralDiskUsageUnavailable;
            return;
        }

        var cancellation = new CancellationTokenSource();
        diskUsageCancellation = cancellation;
        if (showCalculatingState)
            InstanceDiskUsageText = Strings.GameSettings_GeneralDiskUsageCalculating;
        _ = LoadDiskUsageAsync(instance, cancellation.Token);
    }

    private async Task LoadDiskUsageAsync(GameInstance instance, CancellationToken cancellationToken)
    {
        var targetDirectory = instance.InstanceDirectory;
        try
        {
            var totalBytes = await diskUsageService!
                .CalculateDirectorySizeBytesAsync(targetDirectory, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var formatted = FormatDiskUsage(totalBytes);
            uiDispatcher.Post(() =>
            {
                if (!cancellationToken.IsCancellationRequested
                    && MinecraftDirectoryPath.Equals(selectedInstance?.Instance.InstanceDirectory, targetDirectory))
                {
                    InstanceDiskUsageText = formatted;
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Failed to calculate instance disk usage. InstanceDirectory={InstanceDirectory}",
                targetDirectory);
            uiDispatcher.Post(() =>
            {
                if (!cancellationToken.IsCancellationRequested
                    && MinecraftDirectoryPath.Equals(selectedInstance?.Instance.InstanceDirectory, targetDirectory))
                {
                    InstanceDiskUsageText = Strings.GameSettings_GeneralDiskUsageUnavailable;
                }
            });
        }
    }

    private void CancelDiskUsageCalculation()
    {
        var previous = Interlocked.Exchange(ref diskUsageCancellation, null);
        previous?.Cancel();
        previous?.Dispose();
    }

    private void SelectedInstance_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        NotifyInstanceDisplayChanged();
    }

    private void NotifyInstanceDisplayChanged()
    {
        OnPropertyChanged(nameof(InstanceName));
        OnPropertyChanged(nameof(InstanceIconSource));
        OnPropertyChanged(nameof(InstanceSubtitle));
        OnPropertyChanged(nameof(InstanceMinecraftVersionText));
        OnPropertyChanged(nameof(InstanceLoaderText));
        OnPropertyChanged(nameof(InstanceLoaderVersionText));
        OnPropertyChanged(nameof(HasLoaderVersion));
        OnPropertyChanged(nameof(InstanceLaunchCountText));
        OnPropertyChanged(nameof(InstancePlayTimeText));
        OnPropertyChanged(nameof(InstanceCreatedAtText));
    }

    private void LoadDescriptionFromInstance()
    {
        suppressAutoSave = true;
        try
        {
            DescriptionText = settingsInstance?.Description ?? string.Empty;
        }
        finally
        {
            suppressAutoSave = false;
        }
    }

    private static string NormalizeDescription(string? value)
    {
        return value?.Trim() ?? string.Empty;
    }
}
