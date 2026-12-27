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

    [Fact]
    public async Task OpeningConfirmDialogPreservesExternallyOccupiedDefaultNameImmediately()
    {
        var archivePath = CreateDummyArchive("occupied.mrpack");
        var importService = new RecordingLocalModpackImportService(
            ModpackRecognitionResult.Success("OccupiedPack"));
        var tasksPage = new DownloadTasksPageViewModel(ImmediateUiDispatcher.Instance);
        var viewModel = CreateViewModel(
            importService,
            tasksPage,
            nameAvailabilityService: new StubNameAvailabilityService("OccupiedPack"));
        viewModel.ApplyMinecraftDirectory(Path.Combine(TempRoot, ".minecraft"));

        var handled = await viewModel.ImportDroppedFilesAsync([archivePath]);

        Assert.True(handled);
        Assert.True(viewModel.IsOpen);
        Assert.True(viewModel.IsConfirmImportState);
        Assert.Equal("OccupiedPack", viewModel.InstanceName);
        Assert.True(viewModel.HasInstanceNameDuplicateMessage);
        Assert.False(viewModel.ConfirmImportCommand.CanExecute(null));
    }

    [Fact]
    public async Task ReservePendingInstanceNameBlocksDuplicateConfirmationUntilDisposed()
    {
        var importService = new RecordingLocalModpackImportService(
            ModpackRecognitionResult.Success("OnlinePack"));
        var tasksPage = new DownloadTasksPageViewModel(ImmediateUiDispatcher.Instance);
        var viewModel = CreateViewModel(importService, tasksPage);

        using (viewModel.ReservePendingInstanceName("OnlinePack"))
        {
            var confirmationTask = viewModel.RequestNameConfirmationAsync("pack.mrpack", "OnlinePack");
            await WaitUntilAsync(() => viewModel.IsOpen && viewModel.IsConfirmImportState);

            Assert.True(viewModel.HasInstanceNameDuplicateMessage);
            Assert.False(viewModel.ConfirmImportCommand.CanExecute(null));

            viewModel.CancelCommand.Execute(null);
            Assert.Null(await confirmationTask);
        }

        var retryTask = viewModel.RequestNameConfirmationAsync("pack.mrpack", "OnlinePack");
        await WaitUntilAsync(() => viewModel.IsOpen && viewModel.IsConfirmImportState);
        Assert.False(viewModel.HasInstanceNameDuplicateMessage);
        Assert.True(viewModel.ConfirmImportCommand.CanExecute(null));
        await viewModel.ConfirmImportCommand.ExecuteAsync(null);
        Assert.Equal("OnlinePack", await retryTask);
    }

    [Fact]
    public async Task ConfirmSelectionSwitchesToUnrecognizedWhenRecognitionThrows()
    {
        var archivePath = CreateDummyArchive("broken.mrpack");
        var importService = new RecordingLocalModpackImportService(
            ModpackRecognitionResult.Success("BrokenPack"),
            recognizeAsync: _ => throw new IOException("Corrupted archive"));
        var tasksPage = new DownloadTasksPageViewModel(ImmediateUiDispatcher.Instance);
        var viewModel = CreateViewModel(importService, tasksPage);
        viewModel.Open();
        Assert.True(viewModel.ApplyDroppedFiles([archivePath]));

        await viewModel.ConfirmImportCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsUnrecognizedState);
        Assert.False(viewModel.IsImporting);
    }

    [Fact]
    public async Task CancelingDuringRecognitionDisablesPickerAndIgnoresStaleRecognitionResult()
    {
        var archiveA = CreateDummyArchive("pack-a.mrpack");
        var archiveB = CreateDummyArchive("pack-b.mrpack");
        var recognitionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRecognitionFinish = new TaskCompletionSource<ModpackRecognitionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedToken = CancellationToken.None;
        var importService = new RecordingLocalModpackImportService(
            ModpackRecognitionResult.Success("PackA"),
            recognizeAsync: (_, token) =>
            {
                receivedToken = token;
                recognitionStarted.TrySetResult();
                return allowRecognitionFinish.Task;
            });
        var tasksPage = new DownloadTasksPageViewModel(ImmediateUiDispatcher.Instance);
        var viewModel = CreateViewModel(importService, tasksPage);
        viewModel.Open();
        Assert.True(viewModel.ApplyDroppedFiles([archiveA]));

        var confirmTask = viewModel.ConfirmImportCommand.ExecuteAsync(null);
        await recognitionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(viewModel.IsImporting);
        Assert.False(viewModel.SelectFileCommand.CanExecute(null));

        viewModel.CancelCommand.Execute(null);
        Assert.True(receivedToken.IsCancellationRequested);
        Assert.False(viewModel.IsOpen);
        Assert.False(viewModel.IsImporting);

        viewModel.Open();
        Assert.True(viewModel.ApplyDroppedFiles([archiveB]));
        allowRecognitionFinish.TrySetResult(ModpackRecognitionResult.Success("PackA"));
        await confirmTask;

        Assert.True(viewModel.IsSelectionState);
        Assert.Equal(Path.GetFullPath(archiveB), viewModel.SelectedFilePath);
        Assert.Equal("pack-b.mrpack", viewModel.SelectedFileName);
        Assert.False(viewModel.IsImporting);
        Assert.True(viewModel.SelectFileCommand.CanExecute(null));
    }

    [Fact]
    public async Task CancelingDuringNameAvailabilityCheckPreventsStartingImport()
    {
        var checkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockCheck = false;
        var availabilityService = new StubNameAvailabilityService(
            checkAsync: async (_, token) =>
            {
                if (!blockCheck)
                    return InstanceInstallNameAvailability.Available;

                checkStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return InstanceInstallNameAvailability.Available;
            });
        var importService = new RecordingLocalModpackImportService(
            ModpackRecognitionResult.Success("OnlinePack"));
        var tasksPage = new DownloadTasksPageViewModel(ImmediateUiDispatcher.Instance);
        var viewModel = CreateViewModel(
            importService,
            tasksPage,
            nameAvailabilityService: availabilityService);
        viewModel.ApplyMinecraftDirectory(Path.Combine(TempRoot, ".minecraft"));

        var confirmationTask = viewModel.RequestNameConfirmationAsync("online.mrpack", "OnlinePack");
        await WaitUntilAsync(() => viewModel.IsOpen && viewModel.IsConfirmImportState && !viewModel.IsCheckingInstanceNameAvailability);

        blockCheck = true;
        var confirmTask = viewModel.ConfirmImportCommand.ExecuteAsync(null);
        await checkStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        viewModel.CancelCommand.Execute(null);
        await confirmTask;

        Assert.Null(await confirmationTask);
        Assert.Equal(0, importService.ImportCallCount);
        Assert.Empty(tasksPage.Tasks);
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

    private sealed class StubNameAvailabilityService : IInstanceInstallNameAvailabilityService
    {
        private readonly HashSet<string> occupied;
        private readonly Func<string, CancellationToken, Task<InstanceInstallNameAvailability>>? checkAsync;

        public StubNameAvailabilityService(params string[] occupiedNames)
        {
            occupied = new HashSet<string>(occupiedNames, StringComparer.OrdinalIgnoreCase);
        }

        public StubNameAvailabilityService(
            Func<string, CancellationToken, Task<InstanceInstallNameAvailability>> checkAsync)
        {
            occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            this.checkAsync = checkAsync;
        }

        public Task<InstanceInstallNameAvailability> CheckAsync(
            string minecraftDirectory,
            string instanceName,
            CancellationToken cancellationToken = default) =>
            checkAsync is not null
                ? checkAsync(instanceName, cancellationToken)
                : Task.FromResult(occupied.Contains(instanceName.Trim())
                    ? InstanceInstallNameAvailability.Occupied
                    : InstanceInstallNameAvailability.Available);
    }

    private sealed class RecordingLocalModpackImportService(
        ModpackRecognitionResult recognitionResult,
        Func<string, CancellationToken, Task<ModpackRecognitionResult>>? recognizeAsync = null)
        : ILocalModpackImportService
    {
        public RecordingLocalModpackImportService(
            ModpackRecognitionResult recognitionResult,
            Func<string, Task<ModpackRecognitionResult>> recognizeAsync)
            : this(recognitionResult, (path, _) => recognizeAsync(path))
        {
        }

        public int ImportCallCount { get; private set; }
        public string? LastPreferredInstanceName { get; private set; }
        public TaskCompletionSource ImportStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ModpackRecognitionResult> RecognizeArchiveAsync(
            string archivePath,
            CancellationToken cancellationToken = default) =>
            recognizeAsync is not null
                ? recognizeAsync(archivePath, cancellationToken)
                : Task.FromResult(recognitionResult);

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
