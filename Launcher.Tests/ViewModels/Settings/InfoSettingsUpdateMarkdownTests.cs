using Launcher.App.Models;
using Launcher.App.Resources;
using Launcher.App.Services;
using Launcher.App.ViewModels.Settings;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Tests.ViewModels.Settings;

public sealed class InfoSettingsUpdateMarkdownTests
{
    private const string ValidSha256 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void MarkdownLinkCommandUsesExternalLinkService()
    {
        var links = new RecordingExternalLinkService(openResult: true);
        var messages = new RecordingFloatingMessageService();
        using var coordinator = CreateCoordinator();
        var viewModel = CreateViewModel(coordinator, links, messages);

        viewModel.OpenUpdateReleaseNotesLinkCommand.Execute("https://example.com/release");

        Assert.Equal("https://example.com/release", links.LastUrl);
        Assert.Empty(messages.Messages);
    }

    [Fact]
    public void MarkdownLinkFailureShowsFriendlyMessage()
    {
        var links = new RecordingExternalLinkService(openResult: false);
        var messages = new RecordingFloatingMessageService();
        using var coordinator = CreateCoordinator();
        var viewModel = CreateViewModel(coordinator, links, messages);

        viewModel.OpenUpdateReleaseNotesLinkCommand.Execute("file:///C:/unsafe.txt");

        Assert.Single(messages.Messages);
    }

    [Fact]
    public async Task AutoUpdateDefaultEnabledStagesInBackgroundAndOpensNotesDialog()
    {
        var update = CreateInstallableUpdate("9.9.9");
        var selfUpdate = new StubLauncherSelfUpdateService();
        using var coordinator = CreateCoordinator();
        var viewModel = CreateViewModel(
            coordinator,
            new RecordingExternalLinkService(openResult: true),
            new RecordingFloatingMessageService(),
            new StubLauncherUpdateService(update),
            selfUpdate);

        Assert.True(viewModel.AutoUpdateEnabled);
        await viewModel.CheckUpdatesOnStartupAsync();
        await selfUpdate.StageCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(viewModel.IsUpdateAvailableDialogOpen);
        Assert.True(viewModel.IsUpdateNotesDialogPageVisible);
        Assert.False(viewModel.IsUpdateDownloadingDialogPageVisible);
        Assert.True(viewModel.IsStagedUpdateReady);
        Assert.Equal("9.9.9", selfUpdate.LastStagedUpdate?.Version);
    }

    [Fact]
    public async Task RestartToApplyStagedUpdateCommandRequestsGracefulExitAndAppliesWithRestart()
    {
        var update = CreateInstallableUpdate("9.9.9");
        var selfUpdate = new StubLauncherSelfUpdateService();
        var exitService = new StubApplicationExitService();
        using var coordinator = CreateCoordinator();
        var viewModel = CreateViewModel(
            coordinator,
            new RecordingExternalLinkService(openResult: true),
            new RecordingFloatingMessageService(),
            new StubLauncherUpdateService(update),
            selfUpdate,
            exitService);

        await viewModel.CheckUpdatesOnStartupAsync();
        await selfUpdate.StageCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(viewModel.IsStagedUpdateReady);
        Assert.True(viewModel.RestartToApplyStagedUpdateCommand.CanExecute(null));

        await viewModel.RestartToApplyStagedUpdateCommand.ExecuteAsync(null);

        Assert.Equal(1, exitService.GracefulExitCount);
        Assert.Equal(0, exitService.ShutdownCount);
        Assert.True(viewModel.TryApplyStagedUpdateOnExit());
        Assert.Equal(1, selfUpdate.TryApplyOnExitCount);
        Assert.True(selfUpdate.LastApplyOnExitRestart);
    }

    [Fact]
    public async Task ChangingChannelWhileVerifyingStagedRestartDoesNotExitApp()
    {
        var update = CreateInstallableUpdate("9.9.9");
        var verifyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifyGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = new LauncherSettings { UpdateChannel = LauncherUpdateChannel.Release, AutoUpdateEnabled = true };
        using var coordinator = CreateCoordinator(settings);
        coordinator.Prime(settings);
        var selfUpdate = new StubLauncherSelfUpdateService
        {
            VerifyStarted = verifyStarted,
            VerifyGate = verifyGate
        };
        var exitService = new StubApplicationExitService();
        var viewModel = CreateViewModel(
            coordinator,
            new RecordingExternalLinkService(openResult: true),
            new RecordingFloatingMessageService(),
            new StubLauncherUpdateService(update),
            selfUpdate,
            exitService);
        viewModel.Load(settings);

        await viewModel.CheckUpdatesOnStartupAsync();
        await selfUpdate.StageCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var restartTask = viewModel.RestartToApplyStagedUpdateCommand.ExecuteAsync(null);
        await verifyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        viewModel.SelectedUpdateChannelOption = viewModel.UpdateChannelOptions.Single(option => option.Channel == LauncherUpdateChannel.Beta);
        verifyGate.TrySetResult(true);
        await restartTask;

        Assert.Equal(0, exitService.GracefulExitCount);
        Assert.False(viewModel.IsStagedUpdateReady);
    }

    [Fact]
    public async Task WindowClosingDuringForegroundDownloadPreventsUnexpectedRestart()
    {
        var update = CreateInstallableUpdate("9.9.9");
        var stageGate = new TaskCompletionSource<LauncherSelfUpdateStartResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var selfUpdate = new StubLauncherSelfUpdateService
        {
            IsStaged = false,
            StageGate = stageGate
        };
        var exitService = new StubApplicationExitService();
        using var coordinator = CreateCoordinator();
        var viewModel = CreateViewModel(
            coordinator,
            new RecordingExternalLinkService(openResult: true),
            new RecordingFloatingMessageService(),
            new StubLauncherUpdateService(update),
            selfUpdate,
            exitService);

        viewModel.Load(new LauncherSettings { AutoUpdateEnabled = true });
        await viewModel.CheckUpdatesOnStartupAsync();
        var confirmTask = viewModel.ConfirmUpdateCommand.ExecuteAsync(null);
        await selfUpdate.StageCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        viewModel.OnWindowClosingForExit();
        selfUpdate.IsStaged = true;
        stageGate.SetResult(LauncherSelfUpdateStartResult.Success("C:\\cached\\staged.exe"));
        await confirmTask;

        Assert.Equal(0, exitService.GracefulExitCount);
        Assert.True(viewModel.TryApplyStagedUpdateOnExit());
        Assert.False(selfUpdate.LastApplyOnExitRestart);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }

    [Fact]
    public async Task RestartToApplyStagedUpdateDoesNotExitWhenStagedPackageVerificationFails()
    {
        var update = CreateInstallableUpdate("9.9.9");
        var selfUpdate = new StubLauncherSelfUpdateService();
        var exitService = new StubApplicationExitService();
        var messages = new RecordingFloatingMessageService();
        using var coordinator = CreateCoordinator();
        var viewModel = CreateViewModel(
            coordinator,
            new RecordingExternalLinkService(openResult: true),
            messages,
            new StubLauncherUpdateService(update),
            selfUpdate,
            exitService);

        await viewModel.CheckUpdatesOnStartupAsync();
        await selfUpdate.StageCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        selfUpdate.VerifyStagedResult = false;

        await viewModel.RestartToApplyStagedUpdateCommand.ExecuteAsync(null);

        Assert.Equal(0, exitService.GracefulExitCount);
        Assert.False(viewModel.IsStagedUpdateReady);
        Assert.Contains(Strings.Status_LauncherUpdateStartFailed, messages.Messages);
    }

    [Fact]
    public async Task ChangingUpdateChannelDuringCheckDiscardsStaleResult()
    {
        var update = CreateInstallableUpdate("9.9.9");
        var checkGate = new TaskCompletionSource<LauncherUpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = new LauncherSettings { UpdateChannel = LauncherUpdateChannel.Release, AutoUpdateEnabled = true };
        using var coordinator = CreateCoordinator(settings);
        coordinator.Prime(settings);
        var selfUpdate = new StubLauncherSelfUpdateService();
        var viewModel = CreateViewModel(
            coordinator,
            new RecordingExternalLinkService(openResult: true),
            new RecordingFloatingMessageService(),
            new StubLauncherUpdateService(update, checkStarted, checkGate),
            selfUpdate);
        viewModel.Load(settings);

        var checkTask = viewModel.CheckUpdatesOnStartupAsync();
        await checkStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        viewModel.SelectedUpdateChannelOption = viewModel.UpdateChannelOptions.Single(option => option.Channel == LauncherUpdateChannel.Beta);
        checkGate.SetResult(LauncherUpdateCheckResult.Available("0.11.2", update));
        await checkTask;

        Assert.False(viewModel.IsUpdateAvailableDialogOpen);
        Assert.False(viewModel.IsStagedUpdateReady);
        Assert.Null(selfUpdate.LastStagedUpdate);
    }

    [Fact]
    public async Task CancelingCloseConfirmationClearsPendingRestartAndPreservesStagedUpdate()
    {
        var update = CreateInstallableUpdate("9.9.9");
        var selfUpdate = new StubLauncherSelfUpdateService();
        var exitService = new StubApplicationExitService();
        using var coordinator = CreateCoordinator();
        var viewModel = CreateViewModel(
            coordinator,
            new RecordingExternalLinkService(openResult: true),
            new RecordingFloatingMessageService(),
            new StubLauncherUpdateService(update),
            selfUpdate,
            exitService);

        await viewModel.CheckUpdatesOnStartupAsync();
        await selfUpdate.StageCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await viewModel.RestartToApplyStagedUpdateCommand.ExecuteAsync(null);
        Assert.Equal(1, exitService.GracefulExitCount);

        viewModel.CancelPendingRestartForUpdate();

        Assert.True(viewModel.IsStagedUpdateReady);
        Assert.True(viewModel.TryApplyStagedUpdateOnExit());
        Assert.False(selfUpdate.LastApplyOnExitRestart);
    }

    [Fact]
    public async Task ConfirmUpdateWhenNotYetStagedShowsDownloadPageAndBackgroundButtonClosesDialogWithoutStoppingDownload()
    {
        var update = CreateInstallableUpdate("9.9.9");
        var stageGate = new TaskCompletionSource<LauncherSelfUpdateStartResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var selfUpdate = new StubLauncherSelfUpdateService
        {
            IsStaged = false,
            StageGate = stageGate
        };
        var exitService = new StubApplicationExitService();
        using var coordinator = CreateCoordinator();
        var viewModel = CreateViewModel(
            coordinator,
            new RecordingExternalLinkService(openResult: true),
            new RecordingFloatingMessageService(),
            new StubLauncherUpdateService(update),
            selfUpdate,
            exitService);

        viewModel.Load(new LauncherSettings { AutoUpdateEnabled = false });
        await viewModel.CheckUpdatesOnStartupAsync();

        var confirmTask = viewModel.ConfirmUpdateCommand.ExecuteAsync(null);
        await selfUpdate.StageCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(viewModel.IsUpdateAvailableDialogOpen);
        Assert.True(viewModel.IsUpdateDownloadingDialogPageVisible);
        Assert.False(viewModel.IsUpdateNotesDialogPageVisible);

        viewModel.MoveUpdateDownloadToBackgroundCommand.Execute(null);
        await confirmTask;

        Assert.False(viewModel.IsUpdateAvailableDialogOpen);
        // 关闭动画期间保持当前下载页，避免淡出时闪回日志页；下次打开弹窗时再重置回日志页。
        Assert.True(viewModel.IsUpdateDownloadingDialogPageVisible);
        Assert.Equal(0, selfUpdate.CancelStagedCount);
        Assert.Equal(0, exitService.GracefulExitCount);
        Assert.Equal(0, exitService.ShutdownCount);

        selfUpdate.IsStaged = true;
        stageGate.SetResult(LauncherSelfUpdateStartResult.Success("C:\\cached\\staged.exe"));
        await WaitUntilAsync(() => viewModel.IsStagedUpdateReady);
        Assert.True(viewModel.IsStagedUpdateReady);
        Assert.True(viewModel.TryApplyStagedUpdateOnExit());
        Assert.Equal(1, selfUpdate.TryApplyOnExitCount);
        Assert.False(selfUpdate.LastApplyOnExitRestart);

        await viewModel.CheckUpdatesCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsUpdateAvailableDialogOpen);
        Assert.False(viewModel.IsUpdateDownloadingDialogPageVisible);
    }

    [Fact]
    public async Task ConfirmUpdateWhenAlreadyStagedRequestsGracefulExitWithoutOpeningDownloadPage()
    {
        var update = CreateInstallableUpdate("9.9.9");
        var selfUpdate = new StubLauncherSelfUpdateService
        {
            IsStaged = true
        };
        var exitService = new StubApplicationExitService();
        using var coordinator = CreateCoordinator();
        var viewModel = CreateViewModel(
            coordinator,
            new RecordingExternalLinkService(openResult: true),
            new RecordingFloatingMessageService(),
            new StubLauncherUpdateService(update),
            selfUpdate,
            exitService);

        viewModel.Load(new LauncherSettings { AutoUpdateEnabled = false });
        await viewModel.CheckUpdatesOnStartupAsync();
        await viewModel.ConfirmUpdateCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsUpdateDownloadingDialogPageVisible);
        Assert.False(viewModel.IsUpdateAvailableDialogOpen);
        Assert.Equal(0, selfUpdate.CancelStagedCount);
        Assert.Equal(1, exitService.GracefulExitCount);
        Assert.Equal(0, exitService.ShutdownCount);
        Assert.True(viewModel.TryApplyStagedUpdateOnExit());
        Assert.True(selfUpdate.LastApplyOnExitRestart);
    }

    [Fact]
    public async Task ConfirmUpdateWhenAutoUpdateDisabledCompletesDownloadAndAppliesRestartWithoutCancelingStagedPackage()
    {
        var update = CreateInstallableUpdate("9.9.9");
        var selfUpdate = new StubLauncherSelfUpdateService { IsStaged = false };
        var exitService = new StubApplicationExitService();
        using var coordinator = CreateCoordinator();
        var viewModel = CreateViewModel(
            coordinator,
            new RecordingExternalLinkService(openResult: true),
            new RecordingFloatingMessageService(),
            new StubLauncherUpdateService(update),
            selfUpdate,
            exitService);

        viewModel.Load(new LauncherSettings { AutoUpdateEnabled = false });
        await viewModel.CheckUpdatesOnStartupAsync();
        await viewModel.ConfirmUpdateCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsUpdateAvailableDialogOpen);
        Assert.True(viewModel.IsUpdateDownloadingDialogPageVisible);
        Assert.Equal(0, selfUpdate.CancelStagedCount);
        Assert.Equal(1, exitService.GracefulExitCount);
        Assert.True(viewModel.TryApplyStagedUpdateOnExit());
        Assert.Equal(1, selfUpdate.TryApplyOnExitCount);
        Assert.True(selfUpdate.LastApplyOnExitRestart);
    }

    [Fact]
    public async Task DisablingAutoUpdateCancelsInProgressBackgroundDownloadAndSkipsExitApply()
    {
        var settings = new LauncherSettings { AutoUpdateEnabled = true };
        using var coordinator = CreateCoordinator(settings);
        coordinator.Prime(settings);
        var selfUpdate = new StubLauncherSelfUpdateService { IsStaged = false };
        var viewModel = CreateViewModel(
            coordinator,
            new RecordingExternalLinkService(openResult: true),
            new RecordingFloatingMessageService(),
            new StubLauncherUpdateService(),
            selfUpdate);
        viewModel.Load(settings);

        viewModel.AutoUpdateEnabled = false;
        await coordinator.FlushAsync();

        Assert.False(settings.AutoUpdateEnabled);
        Assert.True(selfUpdate.CancelStagedCount >= 1);
        Assert.False(viewModel.IsStagedUpdateReady);
        Assert.False(viewModel.TryApplyStagedUpdateOnExit());
        Assert.Equal(0, selfUpdate.TryApplyOnExitCount);
    }

    [Fact]
    public async Task DisablingAutoUpdatePreservesAlreadyStagedUpdateReadyStateAndAllowsManualRestart()
    {
        var update = CreateInstallableUpdate("9.9.9");
        var settings = new LauncherSettings { AutoUpdateEnabled = true };
        using var coordinator = CreateCoordinator(settings);
        coordinator.Prime(settings);
        var selfUpdate = new StubLauncherSelfUpdateService();
        var exitService = new StubApplicationExitService();
        var viewModel = CreateViewModel(
            coordinator,
            new RecordingExternalLinkService(openResult: true),
            new RecordingFloatingMessageService(),
            new StubLauncherUpdateService(update),
            selfUpdate,
            exitService);
        viewModel.Load(settings);

        await viewModel.CheckUpdatesOnStartupAsync();
        await selfUpdate.StageCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => viewModel.IsStagedUpdateReady);

        viewModel.AutoUpdateEnabled = false;
        await coordinator.FlushAsync();

        Assert.False(settings.AutoUpdateEnabled);
        Assert.True(viewModel.IsStagedUpdateReady);
        Assert.Equal(0, selfUpdate.CancelStagedCount);

        await viewModel.RestartToApplyStagedUpdateCommand.ExecuteAsync(null);
        Assert.Equal(1, exitService.GracefulExitCount);
        Assert.True(viewModel.TryApplyStagedUpdateOnExit());
        Assert.True(selfUpdate.LastApplyOnExitRestart);
        Assert.Equal(1, selfUpdate.TryApplyOnExitCount);

        viewModel.CancelPendingRestartForUpdate();
        Assert.False(viewModel.TryApplyStagedUpdateOnExit());
        Assert.Equal(1, selfUpdate.TryApplyOnExitCount);
    }

#if DEBUG
    [Fact]
    public void DebugPreviewUsesRawMarkdownAndOpensDialog()
    {
        using var coordinator = CreateCoordinator();
        var viewModel = CreateViewModel(
            coordinator,
            new RecordingExternalLinkService(openResult: true),
            new RecordingFloatingMessageService());

        viewModel.PreviewUpdateDialogCommand.Execute(null);

        Assert.True(viewModel.IsUpdateAvailableDialogOpen);
        Assert.True(viewModel.HasUpdateReleaseNotes);
        Assert.StartsWith("# 1.0.0-preview", viewModel.UpdateReleaseNotesMarkdown, StringComparison.Ordinal);
        Assert.DoesNotContain(Strings.Dialog_UpdateAvailableTitle, viewModel.UpdateReleaseNotesMarkdown, StringComparison.Ordinal);
        Assert.Contains($"## {Strings.Dialog_UpdatePreviewNewFeaturesTitle}", viewModel.UpdateReleaseNotesMarkdown, StringComparison.Ordinal);
        Assert.Contains($"## {Strings.Dialog_UpdatePreviewFixesTitle}", viewModel.UpdateReleaseNotesMarkdown, StringComparison.Ordinal);
        Assert.Contains($"- {Strings.Dialog_UpdatePreviewNewFeatureOne}", viewModel.UpdateReleaseNotesMarkdown, StringComparison.Ordinal);
    }
#endif

    private static LauncherUpdateInfo CreateInstallableUpdate(string version) => new(
        version,
        version,
        "https://github.com/zqq-699/BlockHelm-Launcher/releases/tag/v" + version,
        "https://github.com/zqq-699/BlockHelm-Launcher/releases/download/v" + version + "/BlockHelm_Launcher_x64.exe",
        "# " + version,
        "BlockHelm_Launcher_x64.exe",
        LauncherUpdateAssetKind.WindowsExecutable,
        1024 * 1024,
        ValidSha256,
        VersionCode: 9090999);

    private static InfoSettingsViewModel CreateViewModel(
        SettingsPersistenceCoordinator coordinator,
        IExternalLinkService links,
        IFloatingMessageService messages,
        ILauncherUpdateService? updateService = null,
        ILauncherSelfUpdateService? selfUpdateService = null,
        IApplicationExitService? exitService = null) =>
        new(
            coordinator,
            new RecordingStatusService(),
            messages,
            links,
            updateService ?? new StubLauncherUpdateService(),
            selfUpdateService ?? new StubLauncherSelfUpdateService(),
            exitService ?? new StubApplicationExitService(),
            new StubReferenceProjectCatalog(),
            NullLogger<InfoSettingsViewModel>.Instance);

    private static SettingsPersistenceCoordinator CreateCoordinator(LauncherSettings? settings = null) =>
        new(
            new StubSettingsService(settings),
            new RecordingStatusService(),
            NullLogger<SettingsPersistenceCoordinator>.Instance);

    private sealed class StubSettingsService(LauncherSettings? backing = null) : ISettingsService
    {
        private readonly LauncherSettings backing = backing ?? new LauncherSettings();

        public Task<LauncherSettings> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(backing);

        public Task SaveAsync(LauncherSettings settings, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class RecordingStatusService : IStatusService
    {
        public event Action<string>? MessageReported
        {
            add { }
            remove { }
        }

        public void Report(string message)
        {
        }
    }

    private sealed class RecordingFloatingMessageService : IFloatingMessageService
    {
        public List<string> Messages { get; } = [];

        public event Action<FloatingMessageRequest>? MessageRequested
        {
            add { }
            remove { }
        }

        public void Show(string message) => Messages.Add(message);

        public void ShowDragHint(object source, string message)
        {
        }

        public void ClearDragHint(object source)
        {
        }

        public void ClearDragHint()
        {
        }
    }

    private sealed class RecordingExternalLinkService(bool openResult) : IExternalLinkService
    {
        public string? LastUrl { get; private set; }

        public bool TryOpen(string url)
        {
            LastUrl = url;
            return openResult;
        }
    }

    private sealed class StubLauncherUpdateService(
        LauncherUpdateInfo? availableUpdate = null,
        TaskCompletionSource? checkStarted = null,
        TaskCompletionSource<LauncherUpdateCheckResult>? checkGate = null) : ILauncherUpdateService
    {
        public async Task<LauncherUpdateCheckResult> CheckForUpdatesAsync(
            string currentVersion,
            LauncherUpdateChannel channel,
            CancellationToken cancellationToken = default)
        {
            checkStarted?.TrySetResult();
            if (checkGate is not null)
                return await checkGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return availableUpdate is null
                ? LauncherUpdateCheckResult.Latest(currentVersion)
                : LauncherUpdateCheckResult.Available(currentVersion, availableUpdate);
        }
    }

    private sealed class StubLauncherSelfUpdateService : ILauncherSelfUpdateService
    {
        public bool IsStaged { get; set; }
        public bool? VerifyStagedResult { get; set; }
        public TaskCompletionSource? VerifyStarted { get; set; }
        public TaskCompletionSource<bool>? VerifyGate { get; set; }
        public LauncherUpdateInfo? LastStagedUpdate { get; private set; }
        public TaskCompletionSource StageCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<LauncherSelfUpdateStartResult>? StageGate { get; set; }
        public int CancelStagedCount { get; private set; }
        public int TryApplyOnExitCount { get; private set; }
        public bool LastApplyOnExitRestart { get; private set; }

        public bool IsUpdateStaged(LauncherUpdateInfo update) => IsStaged;

        public async Task<bool> VerifyStagedUpdateAsync(
            LauncherUpdateInfo update,
            CancellationToken cancellationToken = default)
        {
            VerifyStarted?.TrySetResult();
            if (VerifyGate is not null)
                return await VerifyGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            var verified = VerifyStagedResult ?? IsStaged;
            if (!verified)
                IsStaged = false;
            return verified;
        }

        public async Task<LauncherSelfUpdateStartResult> StageUpdateAsync(
            LauncherUpdateInfo update,
            IProgress<LauncherUpdateDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            LastStagedUpdate = update;
            StageCalled.TrySetResult();
            if (StageGate is not null)
                return await StageGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            IsStaged = true;
            return LauncherSelfUpdateStartResult.Success("C:\\cached\\staged.exe");
        }

        public Task<LauncherSelfUpdateStartResult> StartUpdateAsync(
            LauncherUpdateInfo update,
            IProgress<LauncherUpdateDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(LauncherSelfUpdateStartResult.Failed());

        public void CancelStagedUpdate()
        {
            CancelStagedCount++;
            IsStaged = false;
        }

        public bool TryApplyStagedUpdateOnExit(string currentVersion, bool restart = false)
        {
            TryApplyOnExitCount++;
            LastApplyOnExitRestart = restart;
            return IsStaged;
        }
    }

    private sealed class StubApplicationExitService : IApplicationExitService
    {
        public int ShutdownCount { get; private set; }
        public int GracefulExitCount { get; private set; }
        public void Shutdown() => ShutdownCount++;
        public void RequestGracefulExit() => GracefulExitCount++;
    }

    private sealed class StubReferenceProjectCatalog : IInfoReferenceProjectCatalog
    {
        public IReadOnlyList<InfoReferenceProjectItem> GetProjects() => [];
    }
}
