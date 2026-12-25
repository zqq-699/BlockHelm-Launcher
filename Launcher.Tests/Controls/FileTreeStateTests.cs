/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.App.Controls;

namespace Launcher.Tests.Controls;

public sealed class FileTreeStateTests
{
    [Fact]
    public void ExpandAndCollapsePreserveNestedExpansionAndRelativeOrder()
    {
        var config = new FileTreeNode("config", "config", isDirectory: true, isExpanded: true);
        var nested = config.AddChild(new FileTreeNode("advanced", "config/advanced", isDirectory: true, isExpanded: true));
        nested.AddChild(new FileTreeNode("general.toml", "config/advanced/general.toml", isDirectory: false, isChecked: true));
        var other = config.AddChild(new FileTreeNode("aether", "config/aether", isDirectory: true, isExpanded: false));
        other.AddChild(new FileTreeNode("client.toml", "config/aether/client.toml", isDirectory: false, isChecked: true));
        var rootFile = new FileTreeNode("options.txt", "options.txt", isDirectory: false, isChecked: false);

        var tree = new FileTreeState([config, rootFile]);

        Assert.Equal(
            ["config", "advanced", "general.toml", "aether", "options.txt"],
            tree.VisibleNodes.Select(node => node.Name));

        tree.ToggleExpand(config);
        Assert.Equal(["config", "options.txt"], tree.VisibleNodes.Select(node => node.Name));

        // 重新展开父目录时保留子目录原本的展开状态
        tree.ToggleExpand(config);
        Assert.Equal(
            ["config", "advanced", "general.toml", "aether", "options.txt"],
            tree.VisibleNodes.Select(node => node.Name));

        tree.ToggleExpand(other);
        Assert.Equal(
            ["config", "advanced", "general.toml", "aether", "client.toml", "options.txt"],
            tree.VisibleNodes.Select(node => node.Name));
    }

    [Fact]
    public void CheckedStatePropagatesBetweenAncestorsAndDescendants()
    {
        var config = new FileTreeNode("config", "config", isDirectory: true, isExpanded: true);
        var folder = config.AddChild(new FileTreeNode("mod", "config/mod", isDirectory: true, isExpanded: true));
        var fileA = folder.AddChild(new FileTreeNode("a.toml", "config/mod/a.toml", isDirectory: false, isChecked: true));
        var fileB = folder.AddChild(new FileTreeNode("b.toml", "config/mod/b.toml", isDirectory: false, isChecked: false));

        var tree = new FileTreeState([config]);

        // 初始自动汇总为半选中
        Assert.Null(folder.IsChecked);
        Assert.Null(config.IsChecked);
        Assert.Equal(["config/mod/a.toml"], tree.GetCheckedRelativePaths());

        // 模拟 WPF CheckBox(IsThreeState=False) 在半选态被点击（先把 null 置为 false）-> 应转为全选
        config.IsChecked = false;
        Assert.True(config.IsChecked);
        Assert.True(folder.IsChecked);
        Assert.True(fileA.IsChecked);
        Assert.True(fileB.IsChecked);
        Assert.Equal(["config/mod/a.toml", "config/mod/b.toml"], tree.GetCheckedRelativePaths());

        // 取消单个子文件后，祖先全部自动回落为半选中
        fileA.IsChecked = false;
        Assert.Null(folder.IsChecked);
        Assert.Null(config.IsChecked);
        Assert.Equal(["config/mod/b.toml"], tree.GetCheckedRelativePaths());

        // 再取消最后一个子文件后，祖先全部变为未选中
        fileB.IsChecked = false;
        Assert.False(folder.IsChecked);
        Assert.False(config.IsChecked);
        Assert.Empty(tree.GetCheckedRelativePaths());
    }

    [Fact]
    public void BulkOperationsBatchVisibleNodesUpdatesAndRaiseSingleReset()
    {
        var tree = new FileTreeState();
        var resetCount = 0;
        var nonBatchCollectionChanges = 0;
        tree.VisibleNodesReset += (_, _) => resetCount++;
        tree.VisibleNodes.CollectionChanged += (_, _) =>
        {
            if (!tree.IsBatchUpdating)
                nonBatchCollectionChanges++;
        };

        var root = new FileTreeNode("config", "config", isDirectory: true, isExpanded: false);
        for (var i = 0; i < 20; i++)
            root.AddChild(new FileTreeNode($"file-{i}.toml", $"config/file-{i}.toml", isDirectory: false));

        tree.SetRoots([root]);
        tree.ExpandAll();
        tree.CollapseAll();

        Assert.Equal(3, resetCount);
        Assert.Equal(0, nonBatchCollectionChanges);
        Assert.Equal(["config"], tree.VisibleNodes.Select(node => node.Name));
    }

    [Fact]
    public void SetExpandedTrueWhileDescendantsStillVisibleDoesNotDuplicateNodes()
    {
        var folder = new FileTreeNode("config", "config", isDirectory: true, isExpanded: true);
        folder.AddChild(new FileTreeNode("a.toml", "config/a.toml", isDirectory: false));
        folder.AddChild(new FileTreeNode("b.toml", "config/b.toml", isDirectory: false));
        var tree = new FileTreeState([folder]);

        // 模拟收起退场动画等待期：节点先置 IsExpanded=false，但后代尚未从 VisibleNodes 移除。
        folder.IsExpanded = false;
        tree.SetExpanded(folder, true);

        Assert.True(folder.IsExpanded);
        Assert.Equal(["config", "a.toml", "b.toml"], tree.VisibleNodes.Select(node => node.Name));
    }

    [Fact]
    public void LargeFolderExpandAndCollapseRaiseSingleCollectionNotificationEach()
    {
        var mods = new FileTreeNode("mods", "mods", isDirectory: true, isExpanded: false);
        for (var i = 0; i < 120; i++)
            mods.AddChild(new FileTreeNode($"mod-{i:000}.jar", $"mods/mod-{i:000}.jar", isDirectory: false));
        var tail = new FileTreeNode("options.txt", "options.txt", isDirectory: false);
        var tree = new FileTreeState([mods, tail]);

        var notificationCount = 0;
        tree.VisibleNodes.CollectionChanged += (_, _) => notificationCount++;

        tree.SetExpanded(mods, true);
        Assert.Equal(1, notificationCount);
        Assert.Equal(122, tree.VisibleNodes.Count);
        Assert.Equal("mod-000.jar", tree.VisibleNodes[1].Name);
        Assert.Equal("options.txt", tree.VisibleNodes[^1].Name);

        tree.SetExpanded(mods, false);
        Assert.Equal(2, notificationCount);
        Assert.Equal(["mods", "options.txt"], tree.VisibleNodes.Select(node => node.Name));
    }
}
