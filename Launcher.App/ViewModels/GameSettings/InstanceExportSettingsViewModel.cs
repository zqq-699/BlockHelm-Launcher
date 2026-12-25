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

using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.App.Controls;
using Launcher.App.Resources;
using Launcher.App.Services;
using Launcher.App.Utilities;
using Launcher.App.ViewModels.Download;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.ViewModels.GameSettings;

public sealed partial class InstanceExportSettingsViewModel : GameSettingsDetailsSectionViewModelBase, IDisposable
{
    private const string DefaultExportVersion = "1.0.0";
    private readonly IModpackExportService? modpackExportService;
    private readonly IInstanceFileTreeService? instanceFileTreeService;
    private readonly IInstanceFolderService? instanceFolderService;
    private readonly DownloadTasksPageViewModel? downloadTasksPage;
    private readonly IFilePickerService filePickerService;
    private readonly IStatusService statusService;
    private readonly IFloatingMessageService floatingMessageService;
    private readonly IUiDispatcher uiDispatcher;
    private readonly ILogger logger;
    private CancellationTokenSource? contentTreeCancellation;
    private string? currentInstanceDirectory;
    private string? loadedInstanceDirectory;
    private bool needsRefreshOnNextActivate;
    private int contentLoadVersion;

    [ObservableProperty]
    private InstanceExportTypeOption? selectedExportTypeOption;

    [ObservableProperty]
    private bool bundleAllFilesLocally;

    [ObservableProperty]
    private string exportModpackName = string.Empty;

    [ObservableProperty]
    private string exportAuthor = string.Empty;

    [ObservableProperty]
    private string exportVersion = string.Empty;

    [ObservableProperty]
    private string exportDescription = string.Empty;

    [ObservableProperty]
    private bool isExporting;

    [ObservableProperty]
    private bool isExportContentLoading;

    [ObservableProperty]
    private bool hasExportContentLoadFailed;

    [ObservableProperty]
    private bool hasExportContentItems;

    public InstanceExportSettingsViewModel(
        GameSettingsDetailsViewModel parent,
        IFilePickerService filePickerService,
        IStatusService statusService,
        IFloatingMessageService floatingMessageService,
        IModpackExportService? modpackExportService = null,
        IInstanceFileTreeService? instanceFileTreeService = null,
        IInstanceFolderService? instanceFolderService = null,
        IUiDispatcher? uiDispatcher = null,
        ILogger<InstanceExportSettingsViewModel>? logger = null,
        DownloadTasksPageViewModel? downloadTasksPage = null)
        : base(parent)
    {
        this.filePickerService = filePickerService;
        this.statusService = statusService;
        this.floatingMessageService = floatingMessageService;
        this.modpackExportService = modpackExportService;
        this.instanceFileTreeService = instanceFileTreeService;
        this.instanceFolderService = instanceFolderService;
        this.downloadTasksPage = downloadTasksPage;
        this.uiDispatcher = uiDispatcher ?? ImmediateUiDispatcher.Instance;
        this.logger = logger ?? NullLogger<InstanceExportSettingsViewModel>.Instance;
        ExportTypeOptions.Add(new InstanceExportTypeOption("modrinth", Strings.GameSettings_ExportTypeModrinth));
        ExportTypeOptions.Add(new InstanceExportTypeOption("curseforge", Strings.GameSettings_ExportTypeCurseForge));
        SelectedExportTypeOption = ExportTypeOptions[0];
    }

    public override bool UsesFullViewportLayout => true;

    public bool CanExport =>
        !IsExporting
        && !IsExportContentLoading
        && modpackExportService is not null
        && Parent.SelectedInstance is not null
        && !IsExportModpackNameEmpty;

    public bool IsExportModpackNameEmpty => string.IsNullOrWhiteSpace(ExportModpackName);

    public FileTreeState ExportContentTree { get; } = new();

    public bool ShowExportContentLoadingState => IsExportContentLoading && !HasExportContentItems;

    public bool ShowExportContentEmptyState =>
        !IsExportContentLoading && !HasExportContentLoadFailed && !HasExportContentItems;

    public bool ShowExportContentErrorState => !IsExportContentLoading && HasExportContentLoadFailed;

    public ObservableCollection<InstanceExportTypeOption> ExportTypeOptions { get; } = [];

    public override void OnSelectedInstanceChanged(GameInstance? instance)
    {
        OnPropertyChanged(nameof(CanExport));
        ExportCommand.NotifyCanExecuteChanged();

        var nextDirectory = instance?.InstanceDirectory;
        if (MinecraftDirectoryPath.Equals(currentInstanceDirectory, nextDirectory))
            return;

        currentInstanceDirectory = nextDirectory;
        loadedInstanceDirectory = null;
        needsRefreshOnNextActivate = false;
        ExportModpackName = string.Empty;
        ExportAuthor = string.Empty;
        ExportVersion = string.Empty;
        ExportDescription = string.Empty;
        CancelContentTreeLoad();
        ClearContentTree();
    }

    public override Task OnSectionActivatedAsync()
    {
        var targetDirectory = Parent.SelectedInstance?.Instance.InstanceDirectory;
        if (!string.IsNullOrWhiteSpace(targetDirectory)
            && MinecraftDirectoryPath.Equals(loadedInstanceDirectory, targetDirectory))
        {
            if (!needsRefreshOnNextActivate)
                return Task.CompletedTask;

            needsRefreshOnNextActivate = false;
            return RefreshExportContentTreeAsync(preserveExistingState: true);
        }

        needsRefreshOnNextActivate = false;
        return RefreshExportContentTreeAsync(preserveExistingState: false);
    }

    public override void OnSectionDeactivated()
    {
        if (!string.IsNullOrWhiteSpace(loadedInstanceDirectory))
            needsRefreshOnNextActivate = true;

        CancelContentTreeLoad();
        IsExportContentLoading = false;
    }

    public void Dispose()
    {
        CancelContentTreeLoad();
    }

    public async Task RefreshExportContentTreeAsync(bool preserveExistingState = true)
    {
        CancelContentTreeLoad();

        var instance = Parent.SelectedInstance?.Instance;
        var targetDirectory = instance?.InstanceDirectory;
        currentInstanceDirectory = targetDirectory;

        if (instance is null || string.IsNullOrWhiteSpace(targetDirectory) || instanceFileTreeService is null)
        {
            loadedInstanceDirectory = null;
            ClearContentTree();
            return;
        }

        var cancellation = new CancellationTokenSource();
        contentTreeCancellation = cancellation;
        var loadVersion = Interlocked.Increment(ref contentLoadVersion);
        var cancellationToken = cancellation.Token;
        var fileTreeOptions = CreateFileTreeOptions(instance);

        IsExportContentLoading = true;
        HasExportContentLoadFailed = false;

        try
        {
            var entries = await instanceFileTreeService
                .GetFileTreeAsync(targetDirectory, fileTreeOptions, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var nodes = BuildTreeNodes(entries);
            await uiDispatcher.PostAfterTransitionAsync(() =>
            {
                if (!IsCurrentContentLoad(loadVersion, targetDirectory, cancellationToken))
                    return;

                var shouldPreserveState = preserveExistingState
                    && MinecraftDirectoryPath.Equals(loadedInstanceDirectory, targetDirectory)
                    && ExportContentTree.Roots.Count > 0;
                if (shouldPreserveState)
                {
                    CaptureTreeState(
                        ExportContentTree.Roots,
                        out var expandedDirectoryPaths,
                        out var knownLeafStates);
                    ApplyCapturedTreeState(nodes, expandedDirectoryPaths, knownLeafStates);
                }

                ExportContentTree.SetRoots(nodes);
                loadedInstanceDirectory = targetDirectory;
                HasExportContentItems = nodes.Count > 0;
                HasExportContentLoadFailed = false;
                IsExportContentLoading = false;
                logger.LogDebug(
                    "Instance export file tree loaded. InstanceDirectory={InstanceDirectory} RootCount={RootCount} PreservedState={PreservedState}",
                    targetDirectory,
                    nodes.Count,
                    shouldPreserveState);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Failed to load instance export file tree. InstanceDirectory={InstanceDirectory}",
                targetDirectory);

            await uiDispatcher.PostAfterTransitionAsync(() =>
            {
                if (!IsCurrentContentLoad(loadVersion, targetDirectory, cancellationToken))
                    return;

                loadedInstanceDirectory = null;
                ExportContentTree.SetRoots([]);
                HasExportContentItems = false;
                HasExportContentLoadFailed = true;
                IsExportContentLoading = false;
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void OpenExportItemLocation(FileTreeNode? node)
    {
        var instanceDirectory = Parent.SelectedInstance?.Instance.InstanceDirectory;
        if (node is null
            || instanceFolderService is null
            || string.IsNullOrWhiteSpace(instanceDirectory)
            || string.IsNullOrWhiteSpace(node.RelativePath))
        {
            return;
        }

        if (!TryResolveInstanceItemFullPath(instanceDirectory, node.RelativePath, out var fullPath))
        {
            logger.LogWarning(
                "Blocked opening export item outside instance directory. InstanceDirectory={InstanceDirectory} RelativePath={RelativePath}",
                instanceDirectory,
                node.RelativePath);
            statusService.Report(Strings.Status_OpenInstanceFolderFailed);
            return;
        }

        try
        {
            var opened = node.IsDirectory
                ? instanceFolderService.TryOpen(fullPath)
                : instanceFolderService.TryRevealFile(fullPath)
                  || (Path.GetDirectoryName(fullPath) is { Length: > 0 } parentDirectory
                      && instanceFolderService.TryOpen(parentDirectory));
            if (!opened)
            {
                logger.LogWarning(
                    "Failed to open export item location. InstanceDirectory={InstanceDirectory} RelativePath={RelativePath} IsDirectory={IsDirectory}",
                    instanceDirectory,
                    node.RelativePath,
                    node.IsDirectory);
                statusService.Report(Strings.Status_OpenInstanceFolderFailed);
            }
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Failed to open export item location. InstanceDirectory={InstanceDirectory} RelativePath={RelativePath}",
                instanceDirectory,
                node.RelativePath);
            statusService.Report(Strings.Status_OpenInstanceFolderFailed);
        }
    }

    [RelayCommand(CanExecute = nameof(CanExport))]
    private Task ExportAsync()
    {
        var selectedInstance = Parent.SelectedInstance?.Instance;
        if (selectedInstance is null || modpackExportService is null)
            return Task.CompletedTask;

        var selectedPaths = ExportContentTree.GetCheckedRelativePaths();
        if (selectedPaths.Count == 0)
        {
            floatingMessageService.Show(Strings.Status_ModpackExportNoFilesSelected);
            statusService.Report(Strings.Status_ModpackExportNoFilesSelected);
            return Task.CompletedTask;
        }

        var exportKind = SelectedExportKind;
        var outputPath = filePickerService.PickModpackExportArchive(
            CreateDefaultArchiveFileName(exportKind),
            exportKind);
        if (string.IsNullOrWhiteSpace(outputPath))
            return Task.CompletedTask;

        var modpackName = ExportModpackName.Trim();
        var exportTypeTitle = SelectedExportTypeOption?.Title ?? ResolveExportTypeTitle(exportKind);
        var request = new ModpackExportRequest(
            selectedInstance,
            exportKind,
            ExportModpackName,
            ExportAuthor,
            ResolveExportVersion(),
            outputPath,
            IncludeMods: false,
            IncludeDisabledMods: false,
            IncludeResourcePacks: false,
            IncludeShaderPacks: false,
            IncludeConfig: false,
            SelectedRelativePaths: selectedPaths,
            BundleAllFilesLocally: BundleAllFilesLocally,
            Description: ExportDescription);

        var exportTask = downloadTasksPage?.BeginTask(
            Strings.DownloadTask_ModpackExportTitle,
            $"{modpackName} · {exportTypeTitle}",
            runningStateText: Strings.DownloadTask_Exporting,
            initialStatusMessage: Strings.Status_ModpackExportPreparing);
        floatingMessageService.Show(exportTask is not null
            ? Strings.Status_ModpackExportTaskStarted
            : Strings.Status_ModpackExporting);

        var operation = RunExportTaskAsync(request, selectedInstance.InstanceDirectory, exportTask);
        downloadTasksPage?.TrackBackgroundTask(operation);
        return operation;
    }

    private async Task RunExportTaskAsync(
        ModpackExportRequest request,
        string instanceDirectory,
        DownloadTaskItem? exportTask)
    {
        using var diagnosticOperation = DownloadDiagnostics.BeginOperation(
            logger,
            "ModpackExport",
            exportTask?.Id ?? Guid.NewGuid().ToString("N"));
        IsExporting = true;
        try
        {
            ModpackExportResult result;
            using (var progressRelay = exportTask is null
                ? null
                : new DownloadInstallProgress(exportTask, 0, ReportExportProgress, uiDispatcher))
            {
                result = await modpackExportService!.ExportAsync(
                    request,
                    progressRelay,
                    exportTask?.CancellationToken ?? CancellationToken.None);
            }

            if (exportTask?.IsCancellationRequested == true)
            {
                downloadTasksPage?.CancelTask(exportTask);
                return;
            }

            if (result.IsSuccess)
            {
                if (result.SkippedMissingFileCount > 0)
                {
                    var skippedMessage = string.Format(
                        Strings.Status_ModpackExportedWithSkippedMissingFormat,
                        result.SkippedMissingFileCount);
                    exportTask?.Complete(skippedMessage);
                    floatingMessageService.Show(skippedMessage);
                    RefreshTreeIfStillSelected(instanceDirectory);
                }
                else
                {
                    exportTask?.Complete(Strings.Status_ModpackExported);
                    floatingMessageService.Show(Strings.Status_ModpackExported);
                }

                statusService.Report(string.Format(Strings.Status_ModpackExportedFormat, result.OutputArchivePath));
                return;
            }

            var failureMessage = ResolveFailureMessage(result.FailureReason);
            exportTask?.Fail(failureMessage);
            floatingMessageService.Show(failureMessage);
            statusService.Report(failureMessage);
            if (result.FailureReason is ModpackExportFailureReason.NoSelectedFiles)
                RefreshTreeIfStillSelected(instanceDirectory);
        }
        catch (OperationCanceledException) when (exportTask?.IsCancellationRequested == true)
        {
            logger.LogInformation(
                "Modpack export canceled. InstanceDirectory={InstanceDirectory} OutputArchivePath={OutputArchivePath}",
                instanceDirectory,
                request.OutputArchivePath);
            downloadTasksPage?.CancelTask(exportTask);
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Unexpected modpack export failure. InstanceDirectory={InstanceDirectory}",
                instanceDirectory);
            exportTask?.Fail(Strings.Status_ModpackExportFailed);
            floatingMessageService.Show(Strings.Status_ModpackExportFailed);
            statusService.Report(Strings.Status_ModpackExportFailed);
        }
        finally
        {
            IsExporting = false;
        }
    }

    private static void ReportExportProgress(
        DownloadTaskItem exportTask,
        LauncherProgress progress,
        long _)
    {
        exportTask.Report(progress with
        {
            Message = LauncherProgressTextFormatter.Format(progress)
        });
    }

    private void RefreshTreeIfStillSelected(string instanceDirectory)
    {
        if (MinecraftDirectoryPath.Equals(Parent.SelectedInstance?.Instance.InstanceDirectory, instanceDirectory))
            _ = RefreshExportContentTreeAsync(preserveExistingState: true);
    }

    private static string ResolveExportTypeTitle(ModpackExportKind kind) =>
        kind is ModpackExportKind.Modrinth
            ? Strings.GameSettings_ExportTypeModrinth
            : Strings.GameSettings_ExportTypeCurseForge;

    partial void OnExportModpackNameChanged(string value)
    {
        NotifyCanExportChanged();
    }

    partial void OnExportAuthorChanged(string value)
    {
        NotifyCanExportChanged();
    }

    partial void OnExportVersionChanged(string value)
    {
        NotifyCanExportChanged();
    }

    partial void OnSelectedExportTypeOptionChanged(InstanceExportTypeOption? value)
    {
        NotifyCanExportChanged();
    }

    partial void OnIsExportingChanged(bool value)
    {
        NotifyCanExportChanged();
    }

    partial void OnIsExportContentLoadingChanged(bool value)
    {
        NotifyExportContentStateChanged();
        NotifyCanExportChanged();
    }

    partial void OnHasExportContentLoadFailedChanged(bool value)
    {
        NotifyExportContentStateChanged();
    }

    partial void OnHasExportContentItemsChanged(bool value)
    {
        NotifyExportContentStateChanged();
    }

    private ModpackExportKind SelectedExportKind =>
        string.Equals(SelectedExportTypeOption?.Id, "modrinth", StringComparison.OrdinalIgnoreCase)
            ? ModpackExportKind.Modrinth
            : ModpackExportKind.CurseForge;

    private void NotifyCanExportChanged()
    {
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(IsExportModpackNameEmpty));
        ExportCommand.NotifyCanExecuteChanged();
    }

    private void NotifyExportContentStateChanged()
    {
        OnPropertyChanged(nameof(ShowExportContentLoadingState));
        OnPropertyChanged(nameof(ShowExportContentEmptyState));
        OnPropertyChanged(nameof(ShowExportContentErrorState));
    }

    private void ClearContentTree()
    {
        ExportContentTree.SetRoots([]);
        HasExportContentItems = false;
        HasExportContentLoadFailed = false;
        IsExportContentLoading = false;
    }

    private void CancelContentTreeLoad()
    {
        Interlocked.Increment(ref contentLoadVersion);
        var previous = Interlocked.Exchange(ref contentTreeCancellation, null);
        previous?.Cancel();
        previous?.Dispose();
    }

    private bool IsCurrentContentLoad(
        int loadVersion,
        string targetDirectory,
        CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && Volatile.Read(ref contentLoadVersion) == loadVersion
        && MinecraftDirectoryPath.Equals(Parent.SelectedInstance?.Instance.InstanceDirectory, targetDirectory);

    private static IReadOnlyList<FileTreeNode> BuildTreeNodes(IReadOnlyList<InstanceFileTreeEntry> entries)
    {
        var roots = new List<FileTreeNode>(entries.Count);
        var pending = new Stack<(FileTreeNode Node, IReadOnlyList<InstanceFileTreeEntry> Children)>();

        foreach (var entry in entries)
        {
            var rootNode = CreateTreeNode(entry);
            roots.Add(rootNode);
            if (entry.Children.Count > 0)
                pending.Push((rootNode, entry.Children));
        }

        while (pending.Count > 0)
        {
            var (parent, children) = pending.Pop();
            foreach (var childEntry in children)
            {
                var childNode = parent.AddChild(CreateTreeNode(childEntry));
                if (childEntry.Children.Count > 0)
                    pending.Push((childNode, childEntry.Children));
            }
        }

        return roots;
    }

    private static InstanceFileTreeOptions CreateFileTreeOptions(GameInstance instance)
    {
        List<string> versionStems = [];
        if (!string.IsNullOrWhiteSpace(instance.VersionName))
            versionStems.Add(instance.VersionName.Trim());
        if (!string.IsNullOrWhiteSpace(instance.Name))
            versionStems.Add(instance.Name.Trim());

        return new InstanceFileTreeOptions(
            ApplyExportExclusions: true,
            ExcludedRootVersionStems: versionStems);
    }

    private static FileTreeNode CreateTreeNode(InstanceFileTreeEntry entry) =>
        new(
            entry.Name,
            entry.RelativePath,
            entry.IsDirectory,
            description: InstanceExportFileTagResolver.Resolve(entry),
            isChecked: InstanceExportDefaultSelectionPolicy.ShouldSelectByDefault(entry.RelativePath, entry.IsDirectory),
            isExpanded: false);

    private static void CaptureTreeState(
        IReadOnlyList<FileTreeNode> roots,
        out HashSet<string> expandedDirectoryPaths,
        out Dictionary<string, bool> knownLeafStates)
    {
        expandedDirectoryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        knownLeafStates = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<FileTreeNode>(roots);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (node.IsDirectory)
            {
                if (node.IsExpanded)
                    expandedDirectoryPaths.Add(node.RelativePath);
                if (!node.HasChildren)
                    knownLeafStates[node.RelativePath] = node.IsChecked == true;

                foreach (var child in node.Children)
                    pending.Push(child);
            }
            else
            {
                knownLeafStates[node.RelativePath] = node.IsChecked == true;
            }
        }
    }

    private static void ApplyCapturedTreeState(
        IReadOnlyList<FileTreeNode> roots,
        HashSet<string> expandedDirectoryPaths,
        Dictionary<string, bool> knownLeafStates)
    {
        var pending = new Stack<FileTreeNode>(roots);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (node.IsDirectory)
            {
                if (node.HasChildren && expandedDirectoryPaths.Contains(node.RelativePath))
                    node.IsExpanded = true;
                if (!node.HasChildren && knownLeafStates.TryGetValue(node.RelativePath, out var wasChecked))
                    node.IsChecked = wasChecked;

                foreach (var child in node.Children)
                    pending.Push(child);
            }
            else if (knownLeafStates.TryGetValue(node.RelativePath, out var wasChecked))
            {
                node.IsChecked = wasChecked;
            }
        }
    }

    private static bool TryResolveInstanceItemFullPath(
        string instanceDirectory,
        string relativePath,
        out string fullPath)
    {
        fullPath = string.Empty;
        try
        {
            var normalizedRoot = Path.GetFullPath(instanceDirectory);
            var normalizedRelative = relativePath.Replace('/', Path.DirectorySeparatorChar);
            var candidate = Path.GetFullPath(Path.Combine(normalizedRoot, normalizedRelative));
            var relativeFromRoot = Path.GetRelativePath(normalizedRoot, candidate);
            if (string.IsNullOrWhiteSpace(relativeFromRoot)
                || relativeFromRoot == "."
                || relativeFromRoot == ".."
                || relativeFromRoot.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || relativeFromRoot.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal)
                || Path.IsPathRooted(relativeFromRoot))
            {
                return false;
            }

            fullPath = candidate;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private string CreateDefaultArchiveFileName(ModpackExportKind kind)
    {
        var fileName = string.IsNullOrWhiteSpace(ExportModpackName)
            ? "modpack"
            : ExportModpackName.Trim();
        foreach (var invalidChar in Path.GetInvalidFileNameChars())
            fileName = fileName.Replace(invalidChar, '_');

        var extension = kind is ModpackExportKind.Modrinth ? ".mrpack" : ".zip";
        return fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            ? fileName
            : $"{fileName}{extension}";
    }

    private string ResolveExportVersion()
    {
        return string.IsNullOrWhiteSpace(ExportVersion)
            ? DefaultExportVersion
            : ExportVersion;
    }

    private static string ResolveFailureMessage(ModpackExportFailureReason reason)
    {
        return reason switch
        {
            ModpackExportFailureReason.MissingCurseForgeApiKey => Strings.Status_ModpackExportMissingCurseForgeApiKey,
            ModpackExportFailureReason.MissingLoaderVersion => Strings.Status_ModpackExportMissingLoaderVersion,
            ModpackExportFailureReason.UnsupportedType => Strings.Status_ModrinthExportUnsupported,
            ModpackExportFailureReason.CurseForgeApiFailed => Strings.Status_ModpackExportCurseForgeApiFailed,
            ModpackExportFailureReason.ModrinthApiFailed => Strings.Status_ModpackExportModrinthApiFailed,
            ModpackExportFailureReason.NoSelectedFiles => Strings.Status_ModpackExportNoFilesSelected,
            ModpackExportFailureReason.InvalidRequest => Strings.Status_ModpackExportInvalidRequest,
            ModpackExportFailureReason.FileSystemError => Strings.Status_ModpackExportFileSystemFailed,
            _ => Strings.Status_ModpackExportFailed
        };
    }
}
