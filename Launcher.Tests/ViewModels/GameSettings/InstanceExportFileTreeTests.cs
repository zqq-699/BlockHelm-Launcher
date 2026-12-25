/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Diagnostics;
using System.Reflection;
using Launcher.App.Controls;
using Launcher.App.Resources;
using Launcher.App.Services;
using Launcher.App.ViewModels.Download;
using Launcher.App.ViewModels.GameSettings;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Infrastructure.FileSystem;

namespace Launcher.Tests.ViewModels.GameSettings;

public sealed class InstanceExportFileTreeTests
{
    [Fact]
    public async Task FileTreeServiceListsNestedEntriesSortedDirectoriesFirstAndSkipsReparsePoints()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bhl-file-tree-{Guid.NewGuid():N}");
        var instanceDir = Path.Combine(tempRoot, "instance");
        var externalDir = Path.Combine(tempRoot, "external");
        try
        {
            var service = new InstanceFileTreeService();
            Assert.Empty(await service.GetFileTreeAsync(instanceDir));

            Directory.CreateDirectory(Path.Combine(instanceDir, ".custom-hidden"));
            Directory.CreateDirectory(Path.Combine(instanceDir, ".fabric"));
            Directory.CreateDirectory(Path.Combine(instanceDir, "BHL"));
            Directory.CreateDirectory(Path.Combine(instanceDir, "logs"));
            Directory.CreateDirectory(Path.Combine(instanceDir, "crash-reports"));
            Directory.CreateDirectory(Path.Combine(instanceDir, "natives"));
            Directory.CreateDirectory(Path.Combine(instanceDir, "mods", ".connector"));
            Directory.CreateDirectory(Path.Combine(instanceDir, "config", "aether"));
            Directory.CreateDirectory(Path.Combine(instanceDir, "config", "accountsx"));
            Directory.CreateDirectory(Path.Combine(instanceDir, "essential"));
            Directory.CreateDirectory(Path.Combine(instanceDir, "empty-dir"));
            Directory.CreateDirectory(externalDir);

            File.SetAttributes(Path.Combine(instanceDir, ".custom-hidden"), FileAttributes.Directory | FileAttributes.Hidden);
            await File.WriteAllTextAsync(Path.Combine(instanceDir, ".custom-hidden", "keep.txt"), "visible");
            await File.WriteAllTextAsync(Path.Combine(instanceDir, ".fabric", "remapped.txt"), "excluded");
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "BHL", "instance-settings.json"), "{}");
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "logs", "latest.log"), "log");
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "instance.jar"), "game-jar");
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "instance.json"), "{}");
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "launcher_accounts.json"), "secret-token");
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "essential", "microsoft_accounts.json"), "secret-ms");
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "essential", "config.toml"), "ok");
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "accountsx", "creds.json"), "secret");
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "ias.json"), "secret-ias");
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "options.txt"), "fov:70");
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "AAA.txt"), "root");
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "aether", "client.toml"), "enabled=true");
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "mods", "example.jar"), "jar");
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "mods", "disabled.jar.disabled"), "disabled");
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "mods", ".connector", "cache.jar"), "cache");
            await File.WriteAllTextAsync(Path.Combine(externalDir, "secret.txt"), "outside");

            TryCreateDirectoryJunction(Path.Combine(instanceDir, "linked-outside"), externalDir);

            var entries = await service.GetFileTreeAsync(instanceDir);

            Assert.Equal([".custom-hidden", "config", "empty-dir", "essential", "mods", "AAA.txt", "options.txt"], entries.Select(entry => entry.Name));
            Assert.DoesNotContain(entries, entry => entry.Name is ".fabric" or "BHL" or "logs" or "crash-reports" or "natives" or "linked-outside" or "instance.jar" or "instance.json" or "launcher_accounts.json");

            var config = Assert.Single(entries, entry => entry.Name == "config");
            Assert.True(config.IsDirectory);
            Assert.Equal("config", config.RelativePath);
            Assert.DoesNotContain(config.Children, child => child.Name is "accountsx" or "ias.json");

            var aether = Assert.Single(config.Children);
            Assert.Equal("config/aether", aether.RelativePath);

            var clientToml = Assert.Single(aether.Children);
            Assert.False(clientToml.IsDirectory);
            Assert.Equal("config/aether/client.toml", clientToml.RelativePath);

            var essential = Assert.Single(entries, entry => entry.Name == "essential");
            Assert.Equal(["config.toml"], essential.Children.Select(child => child.Name));

            var mods = Assert.Single(entries, entry => entry.Name == "mods");
            Assert.Equal(["disabled.jar.disabled", "example.jar"], mods.Children.Select(child => child.Name));

            var emptyDir = Assert.Single(entries, entry => entry.Name == "empty-dir");
            Assert.True(emptyDir.IsDirectory);
            Assert.Empty(emptyDir.Children);
        }
        finally
        {
            var junctionPath = Path.Combine(instanceDir, "linked-outside");
            if (Directory.Exists(junctionPath))
                Directory.Delete(junctionPath);
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ExportSectionLoadsTreeOnActivationAndIgnoresStaleLoadAfterInstanceSwitch()
    {
        var firstDirectory = Path.Combine(Path.GetTempPath(), $"bhl-export-a-{Guid.NewGuid():N}");
        var secondDirectory = Path.Combine(Path.GetTempPath(), $"bhl-export-b-{Guid.NewGuid():N}");
        var firstScanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstScan = new TaskCompletionSource<IReadOnlyList<InstanceFileTreeEntry>>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var fileTreeService = new DelegateInstanceFileTreeService(async (directory, cancellationToken) =>
        {
            if (string.Equals(directory, firstDirectory, StringComparison.OrdinalIgnoreCase))
            {
                firstScanStarted.TrySetResult();
                return await releaseFirstScan.Task;
            }

            return
            [
                new InstanceFileTreeEntry(
                    "config",
                    "config",
                    IsDirectory: true,
                    [new InstanceFileTreeEntry("mod.toml", "config/mod.toml", IsDirectory: false, [])]),
                new InstanceFileTreeEntry("options.txt", "options.txt", IsDirectory: false, [])
            ];
        });

        using var details = CreateDetailsViewModel(fileTreeService);
        var export = details.Export;

        details.SetSelectedInstance(CreateInstanceItem("InstanceA", firstDirectory));
        var firstLoadTask = export.OnSectionActivatedAsync();
        await firstScanStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(export.ShowExportContentLoadingState);

        details.SetSelectedInstance(CreateInstanceItem("InstanceB", secondDirectory));
        await export.OnSectionActivatedAsync();

        // 旧实例扫描结果晚到时不得覆盖新实例的文件树。
        releaseFirstScan.TrySetResult(
        [
            new InstanceFileTreeEntry("stale.txt", "stale.txt", IsDirectory: false, [])
        ]);
        await firstLoadTask;

        Assert.False(export.IsExportContentLoading);
        Assert.False(export.ShowExportContentEmptyState);
        Assert.False(export.ShowExportContentErrorState);
        Assert.Equal(["config", "options.txt"], export.ExportContentTree.VisibleNodes.Select(node => node.Name));
        Assert.Equal(Strings.GameSettings_ExportTagConfig, export.ExportContentTree.Roots[0].Description);
        Assert.Equal(Strings.GameSettings_ExportTagOptions, export.ExportContentTree.Roots[1].Description);

        export.ExportContentTree.ToggleExpand(export.ExportContentTree.Roots[0]);
        Assert.Equal(["config", "mod.toml", "options.txt"], export.ExportContentTree.VisibleNodes.Select(node => node.Name));
        Assert.Null(export.ExportContentTree.VisibleNodes[1].Description);
    }

    [Theory]
    [InlineData("mods", "mods", true, nameof(Strings.GameSettings_ExportTagMods))]
    [InlineData("shaderpacks", "shaderpacks", true, nameof(Strings.GameSettings_ExportTagShaderPacks))]
    [InlineData("resourcepacks", "resourcepacks", true, nameof(Strings.GameSettings_ExportTagResourcePacks))]
    [InlineData("saves", "saves", true, nameof(Strings.GameSettings_ExportTagSaves))]
    [InlineData("datapacks", "datapacks", true, nameof(Strings.GameSettings_ExportTagDataPacks))]
    [InlineData("config", "config", true, nameof(Strings.GameSettings_ExportTagConfig))]
    [InlineData("BHL", "BHL", true, nameof(Strings.GameSettings_ExportTagLauncherConfig))]
    [InlineData("options.txt", "options.txt", false, nameof(Strings.GameSettings_ExportTagOptions))]
    [InlineData("servers.dat", "servers.dat", false, nameof(Strings.GameSettings_ExportTagServers))]
    public void FileTagResolverLabelsCommonTopLevelEntries(
        string name,
        string relativePath,
        bool isDirectory,
        string expectedResourceProperty)
    {
        var entry = new InstanceFileTreeEntry(name, relativePath, isDirectory, []);
        var expected = typeof(Strings).GetProperty(expectedResourceProperty)?.GetValue(null) as string;

        Assert.False(string.IsNullOrWhiteSpace(expected));
        Assert.Equal(expected, InstanceExportFileTagResolver.Resolve(entry));
    }

    [Theory]
    [InlineData("mods", "saves/world/mods", true)]
    [InlineData("options.txt", "config/options.txt", false)]
    [InlineData("mods", "mods", false)]
    [InlineData("options.txt", "options.txt", true)]
    [InlineData("README.txt", "README.txt", false)]
    public void FileTagResolverIgnoresNestedMismatchedAndUnknownEntries(
        string name,
        string relativePath,
        bool isDirectory)
    {
        var entry = new InstanceFileTreeEntry(name, relativePath, isDirectory, []);

        Assert.Null(InstanceExportFileTagResolver.Resolve(entry));
    }

    [Fact]
    public void OpenExportItemLocationOpensDirectoriesRevealsFilesAndBlocksTraversal()
    {
        var instanceDir = Path.Combine(Path.GetTempPath(), $"bhl-open-item-{Guid.NewGuid():N}");
        var folderService = new RecordingInstanceFolderService();
        var statusService = new RecordingStatusService();
        using var details = CreateDetailsViewModel(
            new DelegateInstanceFileTreeService((_, _) => Task.FromResult<IReadOnlyList<InstanceFileTreeEntry>>([])),
            folderService,
            statusService);
        details.SetSelectedInstance(CreateInstanceItem("Demo", instanceDir));

        var configNode = new FileTreeNode("config", "config", isDirectory: true);
        var fileNode = new FileTreeNode("mod.toml", "config/mod.toml", isDirectory: false);
        var missingFileNode = new FileTreeNode("gone.toml", "config/gone.toml", isDirectory: false);
        var traversalNode = new FileTreeNode("secret.txt", "../secret.txt", isDirectory: false);

        details.Export.OpenExportItemLocationCommand.Execute(configNode);
        Assert.Equal([Path.Combine(instanceDir, "config")], folderService.OpenedFolders);

        details.Export.OpenExportItemLocationCommand.Execute(fileNode);
        Assert.Equal([Path.Combine(instanceDir, "config", "mod.toml")], folderService.RevealedFiles);

        folderService.RevealResult = false;
        details.Export.OpenExportItemLocationCommand.Execute(missingFileNode);
        Assert.Equal(
            [Path.Combine(instanceDir, "config"), Path.Combine(instanceDir, "config")],
            folderService.OpenedFolders);

        folderService.OpenedFolders.Clear();
        folderService.RevealedFiles.Clear();
        statusService.Messages.Clear();
        details.Export.OpenExportItemLocationCommand.Execute(traversalNode);
        Assert.Empty(folderService.OpenedFolders);
        Assert.Empty(folderService.RevealedFiles);
        Assert.Equal([Strings.Status_OpenInstanceFolderFailed], statusService.Messages);
    }

    [Fact]
    public async Task SameInstanceCatalogRefreshSkipsRescanAndExplicitRefreshPreservesExpandedAndCheckedState()
    {
        var instanceDir = Path.Combine(Path.GetTempPath(), $"bhl-preserve-{Guid.NewGuid():N}");
        var scanCount = 0;
        var includeExtraFile = false;
        var fileTreeService = new DelegateInstanceFileTreeService((_, _) =>
        {
            scanCount++;
            List<InstanceFileTreeEntry> configChildren =
            [
                new InstanceFileTreeEntry("a.toml", "config/a.toml", IsDirectory: false, [])
            ];
            if (includeExtraFile)
            {
                configChildren.Add(new InstanceFileTreeEntry("b.toml", "config/b.toml", IsDirectory: false, []));
                configChildren.Add(new InstanceFileTreeEntry(
                    "jei",
                    "config/jei",
                    IsDirectory: true,
                    [
                        new InstanceFileTreeEntry(
                            "world",
                            "config/jei/world",
                            IsDirectory: true,
                            [new InstanceFileTreeEntry("bookmarks.ini", "config/jei/world/bookmarks.ini", IsDirectory: false, [])])
                    ]));
            }

            return Task.FromResult<IReadOnlyList<InstanceFileTreeEntry>>(
            [
                new InstanceFileTreeEntry("config", "config", IsDirectory: true, configChildren),
                new InstanceFileTreeEntry("options.txt", "options.txt", IsDirectory: false, [])
            ]);
        });

        using var details = CreateDetailsViewModel(fileTreeService);
        details.SetSelectedInstance(CreateInstanceItem("BetterMC", instanceDir));
        await details.Export.OnSectionActivatedAsync();

        var configNode = details.Export.ExportContentTree.Roots[0];
        var optionsNode = details.Export.ExportContentTree.Roots[1];
        Assert.True(configNode.IsChecked);
        Assert.True(optionsNode.IsChecked);

        details.Export.ExportContentTree.ToggleExpand(configNode);
        // 用户手动取消勾选 options.txt，刷新时必须保留这次取消勾选。
        details.Export.ExportContentTree.SetChecked(optionsNode, false);
        Assert.Equal(1, scanCount);
        Assert.True(configNode.IsExpanded);
        Assert.Equal(["config/a.toml"], details.Export.ExportContentTree.GetCheckedRelativePaths());

        // 模拟后台 CatalogRevision 刷新：用新包装对象指向同一实例目录并再次激活分区，保留展开、勾选与已填写表单。
        details.Export.ExportModpackName = "BetterMC Pack";
        details.Export.ExportAuthor = "Quan";
        details.Export.ExportVersion = "2.0.0";
        details.Export.ExportDescription = "Adventure pack";
        details.SetSelectedInstance(CreateInstanceItem("BetterMC", instanceDir));
        await details.Export.OnSectionActivatedAsync();

        Assert.Equal(1, scanCount);
        Assert.Equal("BetterMC Pack", details.Export.ExportModpackName);
        Assert.Equal("Quan", details.Export.ExportAuthor);
        Assert.Equal("2.0.0", details.Export.ExportVersion);
        Assert.Equal("Adventure pack", details.Export.ExportDescription);
        Assert.True(details.Export.ExportContentTree.Roots[0].IsExpanded);
        Assert.False(details.Export.ExportContentTree.Roots[1].IsChecked);
        Assert.Equal(["config/a.toml"], details.Export.ExportContentTree.GetCheckedRelativePaths());

        // 离开导出页再返回时，应自动保态刷新：读取新增文件、保留展开目录与手动取消勾选，同时对新增文件应用默认勾选规则。
        includeExtraFile = true;
        details.Export.OnSectionDeactivated();
        await details.Export.OnSectionActivatedAsync();

        Assert.Equal(2, scanCount);
        var refreshedConfig = details.Export.ExportContentTree.Roots[0];
        Assert.True(refreshedConfig.IsExpanded);
        Assert.Null(refreshedConfig.IsChecked); // a.toml/b.toml 已选 + jei/world 未选 => 半选
        Assert.False(details.Export.ExportContentTree.Roots[1].IsChecked);
        Assert.Equal(["config", "a.toml", "b.toml", "jei", "options.txt"], details.Export.ExportContentTree.VisibleNodes.Select(node => node.Name));
        Assert.Equal(["config/a.toml", "config/b.toml"], details.Export.ExportContentTree.GetCheckedRelativePaths());

        // 切换到另一个实例时，应清空已填写的名称、作者、版本与描述。
        var otherInstanceDir = Path.Combine(Path.GetTempPath(), $"bhl-preserve-other-{Guid.NewGuid():N}");
        details.SetSelectedInstance(CreateInstanceItem("OtherPack", otherInstanceDir));
        Assert.Equal(string.Empty, details.Export.ExportModpackName);
        Assert.Equal(string.Empty, details.Export.ExportAuthor);
        Assert.Equal(string.Empty, details.Export.ExportVersion);
        Assert.Equal(string.Empty, details.Export.ExportDescription);
    }

    [Theory]
    [InlineData("mods/jei.jar", false, true)]
    [InlineData("mods/jei.jar.disabled", false, false)]
    [InlineData("mods/jei.jar.old", false, false)]
    [InlineData("config/aether/client.toml", false, true)]
    [InlineData("config/jei/world/bookmarks.ini", false, false)]
    [InlineData("config/worldedit/worldedit.properties", false, true)]
    [InlineData("config/worldedit/sessions/tmp.dat", false, false)]
    [InlineData("config/spark/config.json", false, true)]
    [InlineData("config/spark/profile.spark", false, false)]
    [InlineData("defaultconfigs/server.toml", false, true)]
    [InlineData("configureddefaults/options.txt", false, true)]
    [InlineData("resourcepacks/pack.zip", false, true)]
    [InlineData("shaderpacks/complementary.zip", false, true)]
    [InlineData("shaderpacks/complementary.zip.txt", false, true)]
    [InlineData("datapacks/custom.zip", false, true)]
    [InlineData("kubejs/server_scripts/recipes.js", false, true)]
    [InlineData("kubejs/probe/generated.d.ts", false, false)]
    [InlineData("kubejs/exported/dump.json", false, false)]
    [InlineData("kubejs/jsconfig.json", false, false)]
    [InlineData("kubejs/README.txt", false, false)]
    [InlineData("scripts/crafttweaker.zs", false, true)]
    [InlineData("tacz/custom_pack.zip", false, true)]
    [InlineData("template-pack/level.dat", false, true)]
    [InlineData("template-pack/playerdata/abc.dat", false, false)]
    [InlineData("essential/config.toml", false, true)]
    [InlineData("essential/sub/cache.bin", false, false)]
    [InlineData("essential/essential.jar", false, false)]
    [InlineData("journeymap/config/jm.cfg", false, true)]
    [InlineData("journeymap/data/mp/tile.png", false, false)]
    [InlineData("options.txt", false, true)]
    [InlineData("optionsof.txt", false, true)]
    [InlineData("optionsshaders.txt", false, true)]
    [InlineData("saves/MyWorld/level.dat", false, false)]
    [InlineData("servers.dat", false, false)]
    [InlineData("screenshots/2026.png", false, false)]
    [InlineData("schematics/castle.litematic", false, false)]
    [InlineData("xaero/world-map/data.bin", false, false)]
    [InlineData("emi.json", false, false)]
    [InlineData("patchouli_data.json", false, false)]
    [InlineData("data/custom.bin", false, false)]
    [InlineData("README.txt", false, false)]
    public void DefaultSelectionPolicyAppliesFineGrainedWhitelistAndSubItemExclusions(
        string relativePath,
        bool isDirectory,
        bool expectedSelected)
    {
        Assert.Equal(expectedSelected, InstanceExportDefaultSelectionPolicy.ShouldSelectByDefault(relativePath, isDirectory));
    }

    [Fact]
    public async Task ExportSectionShowsErrorStateWhenFileTreeScanFails()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"bhl-export-err-{Guid.NewGuid():N}");
        var fileTreeService = new DelegateInstanceFileTreeService((_, _) =>
            Task.FromException<IReadOnlyList<InstanceFileTreeEntry>>(new IOException("disk read error")));

        using var details = CreateDetailsViewModel(fileTreeService);
        details.SetSelectedInstance(CreateInstanceItem("Broken", directory));

        await details.Export.OnSectionActivatedAsync();

        Assert.False(details.Export.IsExportContentLoading);
        Assert.False(details.Export.ShowExportContentEmptyState);
        Assert.True(details.Export.ShowExportContentErrorState);
        Assert.Empty(details.Export.ExportContentTree.Roots);
    }

    [Theory]
    [InlineData("Better MC.jar", "Better MC.jar", false)]
    [InlineData("Better MC.json", "Better MC.json", false)]
    [InlineData("1.21.1-natives", "1.21.1-natives", true)]
    [InlineData("natives-windows", "natives-windows", true)]
    [InlineData("BHL", "BHL", true)]
    [InlineData("PCL", "PCL", true)]
    [InlineData("logs", "logs", true)]
    [InlineData("crash-reports", "crash-reports", true)]
    [InlineData(".fabric", ".fabric", true)]
    [InlineData("accountsx", "config/accountsx", true)]
    [InlineData("ias", "config/ias", true)]
    [InlineData("ias.json", "config/ias.json", false)]
    [InlineData("reauth.cfg", "config/reauth.cfg", false)]
    [InlineData("authme.json5", "config/authme.json5", false)]
    [InlineData("microsoft_accounts.json", "essential/microsoft_accounts.json", false)]
    [InlineData("microsoft_accounts.json.bak", "essential/microsoft_accounts.json.bak", false)]
    [InlineData("launcher_accounts.json", "launcher_accounts.json", false)]
    [InlineData("launcher_msa_credentials.bin", "launcher_msa_credentials.bin", false)]
    [InlineData("account-state.json", "sub/account-state.json", false)]
    [InlineData("usercache.json", "usercache.json", false)]
    [InlineData(".env.local", "config/.env.local", false)]
    [InlineData("private.pem", "config/private.pem", false)]
    [InlineData("servers.dat_old", "servers.dat_old", false)]
    [InlineData("hs_err_pid123.log", "hs_err_pid123.log", false)]
    [InlineData(".connector", "mods/.connector", true)]
    [InlineData("mcef-cache", "mods/mcef-cache", true)]
    [InlineData(".bobby", ".bobby", true)]
    [InlineData(".voxy", ".voxy", true)]
    [InlineData("native", "config/epicfight/native", true)]
    [InlineData("mod.pw.toml", "mods/.index/mod.pw.toml", false)]
    [InlineData(".DS_Store", "config/.DS_Store", false)]
    public void ExportExclusionPolicyExcludesRuntimeMetadataAndCredentials(
        string name,
        string relativePath,
        bool isDirectory)
    {
        var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Better MC" };
        Assert.True(InstanceExportExclusionPolicy.ShouldExclude(relativePath, name, isDirectory, stems));
    }

    [Theory]
    [InlineData("mods", "mods", true)]
    [InlineData("a.jar.disabled", "mods/a.jar.disabled", false)]
    [InlineData("a.jar.old", "mods/a.jar.old", false)]
    [InlineData("profile.json", "config/profile.json", false)]
    [InlineData("saves", "saves", true)]
    [InlineData("screenshots", "screenshots", true)]
    [InlineData("schematics", "schematics", true)]
    [InlineData("backups", "backups", true)]
    [InlineData("data", "data", true)]
    [InlineData("options.txt", "options.txt", false)]
    [InlineData("servers.dat", "servers.dat", false)]
    public void ExportExclusionPolicyPreservesSelectableModpackEntries(
        string name,
        string relativePath,
        bool isDirectory)
    {
        var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Better MC" };
        Assert.False(InstanceExportExclusionPolicy.ShouldExclude(relativePath, name, isDirectory, stems));
    }

    [Fact]
    public async Task ExportCommandPassesCheckedTreePathsHandlesEmptySelectionAndRefreshesWhenFilesWereSkipped()
    {
        var instanceDir = Path.Combine(Path.GetTempPath(), $"bhl-vm-export-{Guid.NewGuid():N}");
        var scanCount = 0;
        var fileTreeService = new DelegateInstanceFileTreeService((_, _) =>
        {
            scanCount++;
            return Task.FromResult<IReadOnlyList<InstanceFileTreeEntry>>(
            [
                new InstanceFileTreeEntry(
                    "config",
                    "config",
                    IsDirectory: true,
                    [new InstanceFileTreeEntry("a.toml", "config/a.toml", IsDirectory: false, [])]),
                new InstanceFileTreeEntry("options.txt", "options.txt", IsDirectory: false, [])
            ]);
        });
        var exportService = new RecordingModpackExportService();
        var filePicker = new RecordingFilePickerService(Path.Combine(instanceDir, "pack.mrpack"));
        var floatingMessages = new RecordingFloatingMessageService();
        var statusService = new RecordingStatusService();

        using var details = CreateDetailsViewModel(
            fileTreeService,
            statusService: statusService,
            modpackExportService: exportService,
            filePickerService: filePicker,
            floatingMessageService: floatingMessages);
        details.SetSelectedInstance(CreateInstanceItem("MyPack", instanceDir));
        await details.Export.OnSectionActivatedAsync();

        details.Export.ExportModpackName = "MyPack";
        Assert.Equal("modrinth", details.Export.SelectedExportTypeOption?.Id);

        // 全部取消勾选后点导出：不应弹出保存对话框，直接提示至少选择一个文件。
        details.Export.ExportContentTree.UnselectAll();
        await details.Export.ExportCommand.ExecuteAsync(null);
        Assert.Equal(0, filePicker.PickCount);
        Assert.Null(exportService.LastRequest);
        Assert.Contains(Strings.Status_ModpackExportNoFilesSelected, floatingMessages.Messages);

        // 仅勾选 config/a.toml 并开启全部本地打包，模拟后端跳过 1 个缺失文件：应传递精确勾选路径、描述与开关并提示跳过数、触发保态刷新。
        floatingMessages.Messages.Clear();
        details.Export.ExportDescription = "Lightweight pack";
        details.Export.BundleAllFilesLocally = true;
        details.Export.ExportContentTree.SetChecked(details.Export.ExportContentTree.Roots[0], true);
        exportService.NextResult = new ModpackExportResult(
            true,
            OutputArchivePath: filePicker.OutputPath,
            ManifestFileCount: 0,
            OverrideFileCount: 1,
            SkippedMissingFileCount: 1);

        await details.Export.ExportCommand.ExecuteAsync(null);

        Assert.Equal(1, filePicker.PickCount);
        Assert.NotNull(exportService.LastRequest);
        Assert.Equal(ModpackExportKind.Modrinth, exportService.LastRequest!.Kind);
        Assert.True(exportService.LastRequest.BundleAllFilesLocally);
        Assert.Equal("Lightweight pack", exportService.LastRequest.Description);
        Assert.Equal(["config/a.toml"], exportService.LastRequest.SelectedRelativePaths);
        Assert.Contains(
            string.Format(Strings.Status_ModpackExportedWithSkippedMissingFormat, 1),
            floatingMessages.Messages);
        Assert.Equal(2, scanCount);
    }

    [Fact]
    public async Task ExportCommandTracksProgressCompletionFailureAndCancellationInDownloadTasksPage()
    {
        var instanceDir = Path.Combine(Path.GetTempPath(), $"bhl-vm-export-task-{Guid.NewGuid():N}");
        var fileTreeService = new DelegateInstanceFileTreeService((_, _) => Task.FromResult<IReadOnlyList<InstanceFileTreeEntry>>(
        [
            new InstanceFileTreeEntry("options.txt", "options.txt", IsDirectory: false, [])
        ]));
        var exportService = new RecordingModpackExportService();
        var filePicker = new RecordingFilePickerService(Path.Combine(instanceDir, "pack.mrpack"));
        var floatingMessages = new RecordingFloatingMessageService();
        var statusService = new RecordingStatusService();
        var downloadTasksPage = new DownloadTasksPageViewModel(completedTaskRetention: TimeSpan.FromMinutes(1));

        using var details = CreateDetailsViewModel(
            fileTreeService,
            statusService: statusService,
            modpackExportService: exportService,
            filePickerService: filePicker,
            floatingMessageService: floatingMessages,
            downloadTasksPage: downloadTasksPage);
        details.SetSelectedInstance(CreateInstanceItem("MyPack", instanceDir));
        await details.Export.OnSectionActivatedAsync();

        details.Export.ExportModpackName = "MyPack";
        Assert.Equal("modrinth", details.Export.SelectedExportTypeOption?.Id);

        // 1. 进行中实时进度更新与完成态。
        var exportStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseExport = new TaskCompletionSource<ModpackExportResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<LauncherProgress>? capturedProgress = null;
        exportService.Handler = (request, progress, _) =>
        {
            capturedProgress = progress;
            exportStarted.TrySetResult();
            return releaseExport.Task;
        };

        var runTask = details.Export.ExportCommand.ExecuteAsync(null);
        await exportStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var activeTask = Assert.Single(downloadTasksPage.Tasks);
        Assert.Equal(Strings.DownloadTask_ModpackExportTitle, activeTask.Title);
        Assert.Contains("MyPack", activeTask.Subtitle, StringComparison.Ordinal);
        Assert.Contains(Strings.GameSettings_ExportTypeModrinth, activeTask.Subtitle, StringComparison.Ordinal);
        Assert.Equal(Strings.DownloadTask_Exporting, activeTask.StateText);
        Assert.Contains(Strings.Status_ModpackExportTaskStarted, floatingMessages.Messages);

        capturedProgress!.Report(new LauncherProgress(ExportProgressStages.WritingArchive, "1/2", 72));
        Assert.Equal(72, activeTask.ProgressPercent);
        Assert.Equal(string.Format(Strings.Status_ModpackExportWritingArchiveFormat, "1/2"), activeTask.StatusMessage);

        releaseExport.TrySetResult(new ModpackExportResult(true, OutputArchivePath: filePicker.OutputPath, OverrideFileCount: 1));
        await runTask;

        Assert.Equal(DownloadTaskState.Completed, activeTask.State);
        Assert.Equal(100, activeTask.ProgressPercent);
        Assert.Equal(Strings.Status_ModpackExported, activeTask.StatusMessage);
        Assert.False(details.Export.IsExporting);

        // 2. 在下载中心取消进行中的导出任务。
        downloadTasksPage.Tasks.Clear();
        floatingMessages.Messages.Clear();
        var cancelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        exportService.Handler = async (_, _, cancellationToken) =>
        {
            cancelStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new ModpackExportResult(true);
        };

        var cancelRunTask = details.Export.ExportCommand.ExecuteAsync(null);
        await cancelStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var cancelingTask = Assert.Single(downloadTasksPage.Tasks);
        downloadTasksPage.CancelTask(cancelingTask);
        await cancelRunTask;

        Assert.Empty(downloadTasksPage.Tasks);
        Assert.False(details.Export.IsExporting);
        Assert.DoesNotContain(Strings.Status_ModpackExportFailed, floatingMessages.Messages);

        // 3. 导出失败时任务进入 Failed 状态并展示友好错误。
        exportService.Handler = null;
        exportService.NextResult = new ModpackExportResult(false, ModpackExportFailureReason.ModrinthApiFailed);
        await details.Export.ExportCommand.ExecuteAsync(null);

        var failedTask = Assert.Single(downloadTasksPage.Tasks);
        Assert.Equal(DownloadTaskState.Failed, failedTask.State);
        Assert.Equal(Strings.Status_ModpackExportModrinthApiFailed, failedTask.StatusMessage);
    }

    [Fact]
    public async Task DeleteInstanceDialogBlocksDeletingWhileExportIsRunning()
    {
        var instanceDir = Path.Combine(Path.GetTempPath(), $"bhl-export-delete-guard-{Guid.NewGuid():N}");
        var activityCoordinator = new InstanceActivityCoordinator();
        var statusService = new RecordingStatusService();
        var floatingMessages = new RecordingFloatingMessageService();
        var instanceService = new BusyOnDeleteInstanceService(activityCoordinator);
        using var details = CreateDetailsViewModel(
            new DelegateInstanceFileTreeService((_, _) => Task.FromResult<IReadOnlyList<InstanceFileTreeEntry>>([])),
            statusService: statusService,
            floatingMessageService: floatingMessages);

        var dialogs = new GameSettingsDialogsViewModel(
            instanceService,
            statusService,
            details,
            activityCoordinator: activityCoordinator,
            floatingMessageService: floatingMessages);
        var item = CreateInstanceItem("GuardedPack", instanceDir);

        // 1. 导出进行中点击删除按钮：不打开确认弹窗并弹出友好提示。
        using (activityCoordinator.EnterExport(instanceDir))
        {
            dialogs.OpenDeleteInstance(item);
            Assert.False(dialogs.IsDeleteInstanceDialogOpen);
            Assert.Contains(Strings.Status_DeleteInstanceBlockedByExport, floatingMessages.Messages);
            Assert.Contains(Strings.Status_DeleteInstanceBlockedByExport, statusService.Messages);
        }

        // 2. 先打开确认弹窗，随后导出开始再点确认删除：后端协调器拦截并展示导出占用原因。
        floatingMessages.Messages.Clear();
        statusService.Messages.Clear();
        dialogs.OpenDeleteInstance(item);
        Assert.True(dialogs.IsDeleteInstanceDialogOpen);

        using (activityCoordinator.EnterExport(instanceDir))
        {
            await dialogs.ConfirmDeleteInstanceDialogCommand.ExecuteAsync(null);
            Assert.True(dialogs.IsDeleteInstanceDialogOpen);
            Assert.True(dialogs.HasDeleteInstanceDialogError);
            Assert.Equal(Strings.Status_DeleteInstanceBlockedByExport, dialogs.DeleteInstanceDialogMessage);
            Assert.Equal(0, instanceService.CommittedDeleteCount);
        }

        // 3. 导出结束后重试删除应正常提交。
        await dialogs.ConfirmDeleteInstanceDialogCommand.ExecuteAsync(null);
        Assert.False(dialogs.IsDeleteInstanceDialogOpen);
        Assert.Equal(1, instanceService.CommittedDeleteCount);
    }

    [Fact]
    public async Task EditInstanceDialogBlocksRenamingWhileExportIsRunning()
    {
        var instanceDir = Path.Combine(Path.GetTempPath(), $"bhl-export-rename-guard-{Guid.NewGuid():N}");
        var activityCoordinator = new InstanceActivityCoordinator();
        var statusService = new RecordingStatusService();
        var floatingMessages = new RecordingFloatingMessageService();
        var instanceService = new BusyOnDeleteInstanceService(activityCoordinator);
        var editDialog = new GameSettingsEditDialogViewModel(
            instanceService,
            statusService,
            activityCoordinator,
            floatingMessages);
        var item = CreateInstanceItem("GuardedPack", instanceDir);

        // 1. 导出进行中尝试修改实例名称：拦截并展示友好提示，不提交重命名。
        editDialog.Open(item);
        editDialog.InstanceName = "RenamedPack";
        using (activityCoordinator.EnterExport(instanceDir))
        {
            await editDialog.ConfirmCommand.ExecuteAsync(null);
            Assert.True(editDialog.IsEditInstanceResultStep);
            Assert.False(editDialog.IsEditInstanceSuccessful);
            Assert.Equal(Strings.Status_RenameInstanceBlockedByExport, editDialog.EditInstanceMessage);
            Assert.Contains(Strings.Status_RenameInstanceBlockedByExport, floatingMessages.Messages);
            Assert.Equal(0, instanceService.CommittedRenameCount);
        }

        // 2. 即使绕过前置检查，后端协调器抛出 Exporting 冲突也应被弹窗友好捕获。
        var backendOnlyDialog = new GameSettingsEditDialogViewModel(
            instanceService,
            statusService,
            activityCoordinator: null,
            floatingMessages);
        backendOnlyDialog.Open(item);
        backendOnlyDialog.InstanceName = "RenamedPack";
        using (activityCoordinator.EnterExport(instanceDir))
        {
            await backendOnlyDialog.ConfirmCommand.ExecuteAsync(null);
            Assert.True(backendOnlyDialog.IsEditInstanceResultStep);
            Assert.False(backendOnlyDialog.IsEditInstanceSuccessful);
            Assert.Equal(Strings.Status_RenameInstanceBlockedByExport, backendOnlyDialog.EditInstanceMessage);
            Assert.Equal(0, instanceService.CommittedRenameCount);
        }

        // 3. 导出结束后应可正常重命名；且重命名进行中不允许启动导出。
        using (activityCoordinator.EnterRename(instanceDir))
        {
            var busy = Assert.Throws<InstanceBusyException>(() => activityCoordinator.EnterExport(instanceDir));
            Assert.Equal(InstanceBusyReason.Renaming, busy.Reason);
        }

        editDialog.Open(item);
        editDialog.InstanceName = "RenamedPack";
        await editDialog.ConfirmCommand.ExecuteAsync(null);
        Assert.False(editDialog.IsEditInstanceDialogOpen);
        Assert.Equal(1, instanceService.CommittedRenameCount);
    }

    private static void TryCreateDirectoryJunction(string junctionPath, string targetPath)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        process?.WaitForExit(5000);
    }

    private static GameSettingsDetailsViewModel CreateDetailsViewModel(
        IInstanceFileTreeService fileTreeService,
        IInstanceFolderService? folderService = null,
        IStatusService? statusService = null,
        IModpackExportService? modpackExportService = null,
        IFilePickerService? filePickerService = null,
        IFloatingMessageService? floatingMessageService = null,
        DownloadTasksPageViewModel? downloadTasksPage = null)
    {
        var monitor = Stub<IInstanceDirectoryMonitor>();
        var resolvedStatusService = statusService ?? Stub<IStatusService>();
        return new GameSettingsDetailsViewModel(
            null!,
            Stub<IGameInstanceService>(),
            resolvedStatusService,
            folderService ?? Stub<IInstanceFolderService>(),
            Stub<ISystemMemoryService>(),
            Stub<IModService>(),
            Stub<IInstanceBackupService>(),
            downloadTasksPage ?? new DownloadTasksPageViewModel(),
            new LocalModsViewModel(Stub<IModService>(), resolvedStatusService, monitor),
            new LocalSavesViewModel(Stub<ILocalSaveService>(), resolvedStatusService, monitor),
            new LocalResourcePacksViewModel(Stub<ILocalResourcePackService>(), resolvedStatusService, monitor),
            new LocalShaderPacksViewModel(Stub<ILocalShaderPackService>(), resolvedStatusService, monitor),
            Stub<IJavaRuntimeDiscoveryService>(),
            filePickerService ?? Stub<IFilePickerService>(),
            Stub<IInstanceContentImportPathValidator>(),
            floatingMessageService ?? Stub<IFloatingMessageService>(),
            ImmediateUiDispatcher.Instance,
            modpackExportService: modpackExportService,
            instanceFileTreeService: fileTreeService);
    }

    private static GameSettingsInstanceItem CreateInstanceItem(string name, string instanceDirectory) => new(
        new GameInstance
        {
            Name = name,
            VersionName = name,
            MinecraftVersion = "1.21.1",
            Loader = LoaderKind.Fabric,
            LoaderVersion = "0.16.10",
            InstanceDirectory = instanceDirectory
        },
        "release");

    private static T Stub<T>() where T : class => DispatchProxy.Create<T, DefaultValueProxy>();

    private sealed class RecordingInstanceFolderService : IInstanceFolderService
    {
        public bool RevealResult { get; set; } = true;
        public List<string> OpenedFolders { get; } = [];
        public List<string> RevealedFiles { get; } = [];

        public bool DirectoryExists(string folderPath) => true;
        public string EnsureDirectoryExists(string folderPath) => folderPath;
        public bool TryOpen(string folderPath)
        {
            OpenedFolders.Add(folderPath);
            return true;
        }
        public bool TryOpenFile(string filePath) => true;
        public bool TryRevealFile(string filePath)
        {
            RevealedFiles.Add(filePath);
            return RevealResult;
        }
    }

    private sealed class RecordingStatusService : IStatusService
    {
        public event Action<string>? MessageReported;
        public List<string> Messages { get; } = [];

        public void Report(string message)
        {
            Messages.Add(message);
            MessageReported?.Invoke(message);
        }
    }

    private sealed class BusyOnDeleteInstanceService(InstanceActivityCoordinator activityCoordinator) : IGameInstanceService
    {
        public int CommittedDeleteCount { get; private set; }
        public int CommittedRenameCount { get; private set; }

        public Task<IReadOnlyList<GameInstance>> GetStoredInstancesAsync(LauncherSettings settings, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GameInstance>>([]);
        public Task<IReadOnlyList<GameInstance>> GetInstancesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GameInstance>>([]);
        public Task<GameInstance?> GetDefaultInstanceAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<GameInstance?>(null);
        public Task<GameInstance> CreateInstanceAsync(
            string minecraftVersion,
            LoaderKind loader,
            string? loaderVersion,
            string? name,
            IProgress<LauncherProgress>? progress,
            CancellationToken cancellationToken = default,
            DownloadSourcePreference downloadSourcePreference = LauncherDefaults.DefaultDownloadSourcePreference,
            int downloadSpeedLimitMbPerSecond = 0,
            bool installFabricApi = true,
            string? fabricApiVersionId = null,
            string? quiltStandardLibraryVersionId = null) =>
            throw new NotSupportedException();
        public Task SaveInstanceAsync(GameInstance instance, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<GameInstance> RenameInstanceAsync(string instanceDirectory, string? newName, string? newIconSource, CancellationToken cancellationToken = default)
        {
            using var _ = activityCoordinator.EnterRename(instanceDirectory);
            CommittedRenameCount++;
            return Task.FromResult(new GameInstance
            {
                Name = newName ?? "Renamed",
                VersionName = newName ?? "Renamed",
                InstanceDirectory = instanceDirectory
            });
        }
        public Task<bool> SetDefaultInstanceAsync(string instanceDirectory, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> DeleteInstanceAsync(string instanceDirectory, CancellationToken cancellationToken = default)
        {
            using var _ = activityCoordinator.EnterDelete(instanceDirectory);
            CommittedDeleteCount++;
            return Task.FromResult(true);
        }
    }

    private sealed class RecordingModpackExportService : IModpackExportService
    {
        public ModpackExportRequest? LastRequest { get; private set; }
        public ModpackExportResult NextResult { get; set; } = new(true);
        public Func<ModpackExportRequest, IProgress<LauncherProgress>?, CancellationToken, Task<ModpackExportResult>>? Handler { get; set; }

        public Task<ModpackExportResult> ExportAsync(
            ModpackExportRequest request,
            IProgress<LauncherProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Handler is not null
                ? Handler(request, progress, cancellationToken)
                : Task.FromResult(NextResult);
        }
    }

    private sealed class RecordingFilePickerService(string outputPath) : IFilePickerService
    {
        public string OutputPath { get; } = outputPath;
        public int PickCount { get; private set; }

        public string? PickMinecraftSkin() => null;
        public string? PickJavaExecutable() => null;
        public string? PickLocalImportFile() => null;
        public string? PickModFile() => null;
        public string? PickSaveArchive() => null;
        public string? PickResourcePackArchive() => null;
        public string? PickShaderPackArchive() => null;
        public string? PickModpackExportArchive(string defaultFileName, ModpackExportKind kind)
        {
            PickCount++;
            return OutputPath;
        }
        public string? PickLaunchDiagnosticExportArchive(string instanceName) => null;
        public string? PickCustomDownloadDestination(string defaultFileName) => null;
        public string? PickFolder(string title, string? initialDirectory = null) => null;
    }

    private sealed class RecordingFloatingMessageService : IFloatingMessageService
    {
        event Action<FloatingMessageRequest>? IFloatingMessageService.MessageRequested
        {
            add { }
            remove { }
        }

        public List<string> Messages { get; } = [];
        public void Show(string message) => Messages.Add(message);
        public void ShowDragHint(object source, string message) { }
        public void ClearDragHint(object source) { }
        public void ClearDragHint() { }
    }

    private sealed class DelegateInstanceFileTreeService(
        Func<string, CancellationToken, Task<IReadOnlyList<InstanceFileTreeEntry>>> handler)
        : IInstanceFileTreeService
    {
        public Task<IReadOnlyList<InstanceFileTreeEntry>> GetFileTreeAsync(
            string instanceDirectory,
            InstanceFileTreeOptions? options,
            CancellationToken cancellationToken = default) =>
            handler(instanceDirectory, cancellationToken);
    }

    private class DefaultValueProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null || targetMethod.ReturnType == typeof(void))
                return null;

            if (targetMethod.ReturnType == typeof(Task))
                return Task.CompletedTask;

            if (targetMethod.ReturnType.IsGenericType
                && targetMethod.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var resultType = targetMethod.ReturnType.GetGenericArguments()[0];
                var defaultResult = resultType.IsValueType ? Activator.CreateInstance(resultType) : null;
                return typeof(Task)
                    .GetMethod(nameof(Task.FromResult))!
                    .MakeGenericMethod(resultType)
                    .Invoke(null, [defaultResult]);
            }

            return targetMethod.ReturnType.IsValueType
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }
}
