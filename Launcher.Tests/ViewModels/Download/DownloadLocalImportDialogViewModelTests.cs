/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.App.Resources;
using Launcher.App.Services;
using Launcher.App.ViewModels.Download;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Tests.Fakes;

namespace Launcher.Tests.ViewModels.Download;

public sealed class DownloadLocalImportDialogViewModelTests : TestTempDirectory
{
    [Fact]
    public async Task DroppedRecognizedModpackOpensConfirmDialogWithSanitizedDefaultNameBeforeImporting()
    {
        var archivePath = CreateDummyArchive("demo-pack.mrpack");
        var importService = new RecordingLocalModpackImportService(
            ModpackRecognitionResult.Success("All the Mods 9: No Frills"));
        var tasksPage = new DownloadTasksPageViewModel(ImmediateUiDispatcher.Instance);
        var viewModel = CreateViewModel(importService, tasksPage);

        var handled = await viewModel.ImportDroppedFilesAsync([archivePath]);

        Assert.True(handled);
        Assert.True(viewModel.IsOpen);
        Assert.Equal(DownloadLocalImportDialogState.ConfirmImport, viewModel.DialogState);
        Assert.Equal("All the Mods 9- No Frills", viewModel.InstanceName);
        Assert.Equal("demo-pack.mrpack", viewModel.SelectedFileName);
        Assert.Equal(0, importService.ImportCallCount);
        Assert.Empty(tasksPage.Tasks);
    }

    [Fact]
    public async Task ConfirmingDroppedModpackPassesEditedNameAndClosesDialog()
    {
        var archivePath = CreateDummyArchive("demo-pack.mrpack");
        var importService = new RecordingLocalModpackImportService(
            ModpackRecognitionResult.Success("Original Pack"));
        var tasksPage = new DownloadTasksPageViewModel(ImmediateUiDispatcher.Instance);
        var viewModel = CreateViewModel(importService, tasksPage);

        await viewModel.ImportDroppedFilesAsync([archivePath]);
        viewModel.InstanceName = "  Custom Pack Name  ";
        await viewModel.ConfirmImportCommand.ExecuteAsync(null);
        await importService.ImportStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(viewModel.IsOpen);
        Assert.Equal(string.Empty, viewModel.SelectedFilePath);
        Assert.Equal(1, importService.ImportCallCount);
        Assert.Equal("Custom Pack Name", importService.LastPreferredInstanceName);
        Assert.Equal("Custom Pack Name", Assert.Single(tasksPage.Tasks).Subtitle);

        viewModel.Open();
        Assert.Equal(DownloadLocalImportDialogState.Selection, viewModel.DialogState);
        Assert.Equal(string.Empty, viewModel.InstanceName);
    }

    [Fact]
    public async Task ConfirmingDroppedModpackWithInvalidNameShowsValidationWithoutImporting()
    {
        var archivePath = CreateDummyArchive("demo-pack.mrpack");
        var importService = new RecordingLocalModpackImportService(
            ModpackRecognitionResult.Success("Original Pack"));
        var tasksPage = new DownloadTasksPageViewModel(ImmediateUiDispatcher.Instance);
        var viewModel = CreateViewModel(importService, tasksPage);

        await viewModel.ImportDroppedFilesAsync([archivePath]);
        viewModel.InstanceName = "bad/name";
        await viewModel.ConfirmImportCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsOpen);
        Assert.Equal(DownloadLocalImportDialogState.ConfirmImport, viewModel.DialogState);
        Assert.True(viewModel.IsInstanceNameInvalid);
        Assert.Equal(0, importService.ImportCallCount);
        Assert.Empty(tasksPage.Tasks);
    }

    [Fact]
    public async Task DroppedUnrecognizedArchiveOpensUnrecognizedStateWithoutImporting()
    {
        var archivePath = CreateDummyArchive("unknown.zip");
        var importService = new RecordingLocalModpackImportService(
            ModpackRecognitionResult.Failure(ModpackRecognitionFailureReason.InvalidManifest));
        var tasksPage = new DownloadTasksPageViewModel(ImmediateUiDispatcher.Instance);
        var viewModel = CreateViewModel(importService, tasksPage);

        var handled = await viewModel.ImportDroppedFilesAsync([archivePath]);

        Assert.True(handled);
        Assert.True(viewModel.IsOpen);
        Assert.Equal(DownloadLocalImportDialogState.Unrecognized, viewModel.DialogState);
        Assert.Equal(0, importService.ImportCallCount);
        Assert.Empty(tasksPage.Tasks);
    }

    [Fact]
    public async Task CancelingDroppedModpackConfirmationResetsDialogWithoutImporting()
    {
        var archivePath = CreateDummyArchive("demo-pack.mrpack");
        var importService = new RecordingLocalModpackImportService(
            ModpackRecognitionResult.Success("Original Pack"));
        var tasksPage = new DownloadTasksPageViewModel(ImmediateUiDispatcher.Instance);
        var viewModel = CreateViewModel(importService, tasksPage);

        await viewModel.ImportDroppedFilesAsync([archivePath]);
        viewModel.CancelCommand.Execute(null);

        Assert.False(viewModel.IsOpen);
        Assert.Equal(string.Empty, viewModel.SelectedFilePath);
        Assert.Equal(DownloadLocalImportDialogState.ConfirmImport, viewModel.DialogState);
        Assert.Equal(0, importService.ImportCallCount);

        viewModel.Open();
        Assert.Equal(DownloadLocalImportDialogState.Selection, viewModel.DialogState);
        Assert.Equal(string.Empty, viewModel.InstanceName);
    }

    [Fact]
    public async Task ManualSelectionTransitionsToConfirmImportBeforeStartingImport()
    {
        var archivePath = CreateDummyArchive("selected-pack.zip");
        var importService = new RecordingLocalModpackImportService(
            ModpackRecognitionResult.Success("Selected Pack"));
        var tasksPage = new DownloadTasksPageViewModel(ImmediateUiDispatcher.Instance);
        var viewModel = CreateViewModel(importService, tasksPage);

        viewModel.Open();
        Assert.True(viewModel.ApplyDroppedFiles([archivePath]));
        await viewModel.ConfirmImportCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsOpen);
        Assert.Equal(DownloadLocalImportDialogState.ConfirmImport, viewModel.DialogState);
        Assert.Equal("Selected Pack", viewModel.InstanceName);
        Assert.Equal(0, importService.ImportCallCount);

        viewModel.InstanceName = "Renamed Local Pack";
        await viewModel.ConfirmImportCommand.ExecuteAsync(null);
        await importService.ImportStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(viewModel.IsOpen);
        Assert.Equal(1, importService.ImportCallCount);
        Assert.Equal("Renamed Local Pack", importService.LastPreferredInstanceName);
    }

    [Fact]
    public async Task RequestNameConfirmationSupportsConfirmWithEditedNameAndCancel()
    {
        var importService = new RecordingLocalModpackImportService(
            ModpackRecognitionResult.Success("Ignored"));
        var tasksPage = new DownloadTasksPageViewModel(ImmediateUiDispatcher.Instance);
        var viewModel = CreateViewModel(importService, tasksPage);

        var confirmTask = viewModel.RequestNameConfirmationAsync("online-pack.mrpack", "Online: Pack");
        Assert.True(viewModel.IsOpen);
        Assert.Equal(DownloadLocalImportDialogState.ConfirmImport, viewModel.DialogState);
        Assert.Equal("online-pack.mrpack", viewModel.SelectedFileName);
        Assert.Equal("Online- Pack", viewModel.InstanceName);
        Assert.True(viewModel.ConfirmImportCommand.CanExecute(null));

        viewModel.InstanceName = " My Online Pack ";
        await viewModel.ConfirmImportCommand.ExecuteAsync(null);
        Assert.Equal("My Online Pack", await confirmTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(viewModel.IsOpen);
        Assert.Equal(0, importService.ImportCallCount);

        var cancelTask = viewModel.RequestNameConfirmationAsync("online-pack.mrpack", "Online Pack");
        Assert.True(viewModel.IsOpen);
        viewModel.CancelCommand.Execute(null);
        Assert.Null(await cancelTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(viewModel.IsOpen);

        var canExecuteNotifications = 0;
        viewModel.ConfirmImportCommand.CanExecuteChanged += (_, _) => canExecuteNotifications++;
        var reopenTask = viewModel.RequestNameConfirmationAsync("online-pack.mrpack", "Online Pack");
        Assert.True(viewModel.IsOpen);
        Assert.True(viewModel.ConfirmImportCommand.CanExecute(null));
        Assert.True(canExecuteNotifications > 0);
        await viewModel.ConfirmImportCommand.ExecuteAsync(null);
        Assert.Equal("Online Pack", await reopenTask.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task DuplicateExistingOrDiskOccupiedNameShowsWarningAndBlocksConfirm()
    {
        var archivePath = CreateDummyArchive("demo-pack.mrpack");
        var importService = new RecordingLocalModpackImportService(
            ModpackRecognitionResult.Success("ExistingPack"));
        var tasksPage = new DownloadTasksPageViewModel(ImmediateUiDispatcher.Instance);
        var instanceService = new FakeGameInstanceService
        {
            GetInstancesHandler = (_, _) => Task.FromResult<IReadOnlyList<GameInstance>>(
                [new GameInstance { Name = "ExistingPack", VersionName = "ExistingPack" }])
        };
        var availabilityService = new StubNameAvailabilityService("DiskPack");
        var viewModel = CreateViewModel(importService, tasksPage, instanceService, availabilityService);
        viewModel.ApplyMinecraftDirectory(TempRoot);

        await viewModel.ImportDroppedFilesAsync([archivePath]);

        Assert.True(viewModel.IsOpen);
        Assert.Equal(DownloadLocalImportDialogState.ConfirmImport, viewModel.DialogState);
        Assert.True(viewModel.HasInstanceNameDuplicateMessage);
        Assert.Equal(Strings.Status_DuplicateInstanceName, viewModel.InstanceNameDuplicateMessage);
        Assert.False(viewModel.ConfirmImportCommand.CanExecute(null));

        await viewModel.ConfirmImportCommand.ExecuteAsync(null);
        Assert.Equal(0, importService.ImportCallCount);

        viewModel.InstanceName = "DiskPack";
        await WaitUntilAsync(() => !viewModel.IsCheckingInstanceNameAvailability);
        Assert.True(viewModel.HasInstanceNameDuplicateMessage);
        Assert.Equal(Strings.Status_DuplicateInstanceName, viewModel.InstanceNameDuplicateMessage);
        Assert.False(viewModel.ConfirmImportCommand.CanExecute(null));
        Assert.Equal(0, importService.ImportCallCount);

        viewModel.InstanceName = "FreshPack";
        await WaitUntilAsync(() => !viewModel.IsCheckingInstanceNameAvailability);
        Assert.False(viewModel.HasInstanceNameDuplicateMessage);
        Assert.True(viewModel.ConfirmImportCommand.CanExecute(null));
        await viewModel.ConfirmImportCommand.ExecuteAsync(null);
        await importService.ImportStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, importService.ImportCallCount);
        Assert.Equal("FreshPack", importService.LastPreferredInstanceName);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Timed out waiting for name availability check.");
            await Task.Delay(15);
        }
    }

    private string CreateDummyArchive(string fileName)
    {
        Directory.CreateDirectory(TempRoot);
        var path = Path.Combine(TempRoot, fileName);
        File.WriteAllText(path, "dummy");
        return path;
    }

    private static DownloadLocalImportDialogViewModel CreateViewModel(
        RecordingLocalModpackImportService importService,
        DownloadTasksPageViewModel tasksPage,
        IGameInstanceService? instanceService = null,
        IInstanceInstallNameAvailabilityService? nameAvailabilityService = null)
    {
        var manualDialog = new DownloadModpackManualDownloadsDialogViewModel(
            new StubInstanceFolderService(),
            new StubFloatingMessageService());
        return new DownloadLocalImportDialogViewModel(
            new StubFilePickerService(),
            importService,
            tasksPage,
            ImmediateUiDispatcher.Instance,
            new StubFloatingMessageService(),
            manualDialog,
            new AcceptingFilePathValidator(),
            logger: null,
            instanceService: instanceService,
            instanceNameTracker: new DownloadInstanceNameTracker(),
            instanceInstallNameAvailabilityService: nameAvailabilityService);
    }

    private sealed class StubNameAvailabilityService(params string[] occupiedNames)
        : IInstanceInstallNameAvailabilityService
    {
        private readonly HashSet<string> occupied = new(occupiedNames, StringComparer.OrdinalIgnoreCase);

        public Task<InstanceInstallNameAvailability> CheckAsync(
            string minecraftDirectory,
            string instanceName,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(occupied.Contains(instanceName.Trim())
                ? InstanceInstallNameAvailability.Occupied
                : InstanceInstallNameAvailability.Available);
    }

    private sealed class RecordingLocalModpackImportService(ModpackRecognitionResult recognitionResult)
        : ILocalModpackImportService
    {
        public int ImportCallCount { get; private set; }
        public string? LastPreferredInstanceName { get; private set; }
        public TaskCompletionSource ImportStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ModpackRecognitionResult> RecognizeArchiveAsync(
            string archivePath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(recognitionResult);

        public Task<ModpackImportResult> ImportFromArchiveAsync(
            string archivePath,
            IProgress<LauncherProgress>? progress,
            CancellationToken cancellationToken = default,
            DownloadSourcePreference downloadSourcePreference = LauncherDefaults.DefaultDownloadSourcePreference,
            int downloadSpeedLimitMbPerSecond = 0,
            Func<StagedModpackInstance, Task>? prepareInstanceAsync = null,
            string? preferredInstanceName = null)
        {
            ImportCallCount++;
            LastPreferredInstanceName = preferredInstanceName;
            ImportStarted.TrySetResult();
            return Task.FromResult(ModpackImportResult.Success(new GameInstance
            {
                Name = preferredInstanceName ?? "Imported"
            }));
        }
    }

    private sealed class AcceptingFilePathValidator : IExistingFilePathValidator
    {
        public bool TryNormalize(string? path, out string normalizedPath)
        {
            normalizedPath = string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetFullPath(path);
            return !string.IsNullOrWhiteSpace(normalizedPath) && File.Exists(normalizedPath);
        }
    }

    private sealed class StubFilePickerService : IFilePickerService
    {
        public string? PickMinecraftSkin() => null;
        public string? PickJavaExecutable() => null;
        public string? PickLocalImportFile() => null;
        public string? PickModFile() => null;
        public string? PickSaveArchive() => null;
        public string? PickResourcePackArchive() => null;
        public string? PickShaderPackArchive() => null;
        public string? PickModpackExportArchive(string defaultFileName, ModpackExportKind kind) => null;
        public string? PickLaunchDiagnosticExportArchive(string instanceName) => null;
        public string? PickCustomDownloadDestination(string defaultFileName) => null;
        public string? PickFolder(string title, string? initialDirectory = null) => null;
    }

    private sealed class StubInstanceFolderService : IInstanceFolderService
    {
        public bool DirectoryExists(string folderPath) => false;
        public string EnsureDirectoryExists(string folderPath) => folderPath;
        public bool TryOpen(string folderPath) => false;
        public bool TryOpenFile(string filePath) => false;
        public bool TryRevealFile(string filePath) => false;
    }

    private sealed class StubFloatingMessageService : IFloatingMessageService
    {
        public event Action<FloatingMessageRequest>? MessageRequested { add { } remove { } }
        public void Show(string message) { }
        public void ShowDragHint(object source, string message) { }
        public void ClearDragHint(object source) { }
        public void ClearDragHint() { }
    }
}
