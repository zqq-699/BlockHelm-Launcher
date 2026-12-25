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
using CommunityToolkit.Mvvm.ComponentModel;

namespace Launcher.App.Controls;

/// <summary>
/// 维护文件树的层级结构、增量展开/收起可见投影以及父子三态勾选联动。
/// </summary>
public sealed class FileTreeState : ObservableObject
{
    private readonly List<FileTreeNode> roots = [];
    private readonly RangeObservableCollection<FileTreeNode> visibleNodes = [];

    public FileTreeState(IEnumerable<FileTreeNode>? rootNodes = null)
    {
        if (rootNodes is not null)
            SetRoots(rootNodes);
    }

    public IReadOnlyList<FileTreeNode> Roots => roots;

    public ObservableCollection<FileTreeNode> VisibleNodes => visibleNodes;

    internal bool IsBatchUpdating { get; private set; }

    internal event EventHandler? VisibleNodesReset;

    public void SetRoots(IEnumerable<FileTreeNode> rootNodes)
    {
        ArgumentNullException.ThrowIfNull(rootNodes);
        IsBatchUpdating = true;
        try
        {
            roots.Clear();
            var nextVisible = new List<FileTreeNode>();

            foreach (var root in rootNodes)
            {
                root.AttachCheckedCallback(OnNodeUserCheckedChanged);
                SyncDirectoryCheckedStateBottomUp(root);
                roots.Add(root);
                AppendVisibleSubtree(root, nextVisible);
            }

            visibleNodes.ReplaceAll(nextVisible);
        }
        finally
        {
            IsBatchUpdating = false;
        }

        VisibleNodesReset?.Invoke(this, EventArgs.Empty);
    }

    public void ToggleExpand(FileTreeNode? node)
    {
        if (node is null || !node.CanExpand)
            return;

        SetExpanded(node, !node.IsExpanded);
    }

    public void SetExpanded(FileTreeNode? node, bool isExpanded)
    {
        if (node is null || !node.CanExpand || node.IsExpanded == isExpanded)
            return;

        node.IsExpanded = isExpanded;
        var index = VisibleNodes.IndexOf(node);
        if (index < 0)
            return;

        if (isExpanded)
        {
            // 若该节点正处于收起动画等待期（后代仍在 VisibleNodes 中），避免重复插入。
            if (GetVisibleDescendants(node).Count > 0)
                return;

            var inserted = new List<FileTreeNode>();
            CollectVisibleDescendants(node, inserted);
            visibleNodes.InsertRange(index + 1, inserted);
        }
        else
        {
            RemoveVisibleDescendantsAt(index, node.Depth);
        }
    }

    internal IReadOnlyList<FileTreeNode> GetVisibleDescendants(FileTreeNode node)
    {
        var index = VisibleNodes.IndexOf(node);
        if (index < 0)
            return [];

        var results = new List<FileTreeNode>();
        for (var i = index + 1; i < VisibleNodes.Count && VisibleNodes[i].Depth > node.Depth; i++)
            results.Add(VisibleNodes[i]);

        return results;
    }

    internal IReadOnlyList<FileTreeNode> ExpandAndCollectInsertedNodes(FileTreeNode node)
    {
        if (!node.CanExpand)
            return [];

        var index = VisibleNodes.IndexOf(node);
        if (index < 0)
        {
            node.IsExpanded = true;
            return [];
        }

        // 若正处于收起退场动画中途被重新展开，子项仍在列表中，直接恢复展开状态并返回现有可见子项。
        var existingDescendants = GetVisibleDescendants(node);
        if (existingDescendants.Count > 0)
        {
            node.IsExpanded = true;
            return existingDescendants;
        }

        node.IsExpanded = true;
        var inserted = new List<FileTreeNode>();
        CollectVisibleDescendants(node, inserted);
        visibleNodes.InsertRange(index + 1, inserted);
        return inserted;
    }

    internal void CommitCollapse(FileTreeNode node)
    {
        node.IsExpanded = false;
        var index = VisibleNodes.IndexOf(node);
        if (index < 0)
            return;

        RemoveVisibleDescendantsAt(index, node.Depth);
    }

    public void ToggleCheck(FileTreeNode? node)
    {
        if (node is null)
            return;

        // 半选中或未选中时优先全选，已全选时取消选中。
        var targetState = node.IsChecked != true;
        ApplyCheckedState(node, targetState);
    }

    public void SetChecked(FileTreeNode? node, bool isChecked)
    {
        if (node is null)
            return;

        ApplyCheckedState(node, isChecked);
    }

    public void ExpandAll()
    {
        foreach (var root in roots)
            SetExpandedRecursive(root, isExpanded: true);

        RebuildVisibleNodes();
    }

    public void CollapseAll()
    {
        foreach (var root in roots)
            SetExpandedRecursive(root, isExpanded: false);

        RebuildVisibleNodes();
    }

    public void SelectAll()
    {
        foreach (var root in roots)
            SetCheckedRecursive(root, isChecked: true);
    }

    public void UnselectAll()
    {
        foreach (var root in roots)
            SetCheckedRecursive(root, isChecked: false);
    }

    public IReadOnlyList<string> GetCheckedRelativePaths()
    {
        var results = new List<string>();
        foreach (var root in roots)
            CollectCheckedFiles(root, results);

        return results;
    }

    private void OnNodeUserCheckedChanged(FileTreeNode node, bool? oldValue, bool? newValue)
    {
        // WPF CheckBox(IsThreeState=False) 在半选态(null)被点击时会先置为 false，此处转为全选更符合树形选择直觉。
        var targetState = oldValue is null && newValue == false
            ? true
            : newValue == true;

        ApplyCheckedState(node, targetState);
    }

    private void ApplyCheckedState(FileTreeNode node, bool targetState)
    {
        SetCheckedRecursive(node, targetState);
        UpdateAncestorsCheckedState(node.Parent);
    }

    private static void SetCheckedRecursive(FileTreeNode node, bool isChecked)
    {
        node.SetCheckedSilently(isChecked);
        foreach (var child in node.Children)
            SetCheckedRecursive(child, isChecked);
    }

    private static void UpdateAncestorsCheckedState(FileTreeNode? ancestor)
    {
        while (ancestor is not null)
        {
            ancestor.SetCheckedSilently(ComputeAggregateCheckedState(ancestor.Children));
            ancestor = ancestor.Parent;
        }
    }

    private static bool? SyncDirectoryCheckedStateBottomUp(FileTreeNode node)
    {
        if (!node.HasChildren)
            return node.IsChecked;

        foreach (var child in node.Children)
            SyncDirectoryCheckedStateBottomUp(child);

        var aggregate = ComputeAggregateCheckedState(node.Children);
        node.SetCheckedSilently(aggregate);
        return aggregate;
    }

    private static bool? ComputeAggregateCheckedState(IReadOnlyList<FileTreeNode> children)
    {
        if (children.Count == 0)
            return false;

        var hasChecked = false;
        var hasUnchecked = false;
        foreach (var child in children)
        {
            if (child.IsChecked is null)
                return null;

            if (child.IsChecked == true)
                hasChecked = true;
            else
                hasUnchecked = true;

            if (hasChecked && hasUnchecked)
                return null;
        }

        return hasChecked;
    }

    private static void AppendVisibleSubtree(FileTreeNode node, List<FileTreeNode> target)
    {
        target.Add(node);
        if (!node.IsExpanded || !node.HasChildren)
            return;

        foreach (var child in node.Children)
            AppendVisibleSubtree(child, target);
    }

    private static void CollectVisibleDescendants(FileTreeNode parent, List<FileTreeNode> target)
    {
        foreach (var child in parent.Children)
        {
            target.Add(child);
            if (child.IsExpanded && child.HasChildren)
                CollectVisibleDescendants(child, target);
        }
    }

    private void RemoveVisibleDescendantsAt(int parentIndex, int parentDepth)
    {
        var startIndex = parentIndex + 1;
        var endIndex = startIndex;
        while (endIndex < visibleNodes.Count && visibleNodes[endIndex].Depth > parentDepth)
            endIndex++;

        visibleNodes.RemoveRange(startIndex, endIndex - startIndex);
    }

    private void RebuildVisibleNodes()
    {
        IsBatchUpdating = true;
        try
        {
            var nextVisible = new List<FileTreeNode>();
            foreach (var root in roots)
                AppendVisibleSubtree(root, nextVisible);

            visibleNodes.ReplaceAll(nextVisible);
        }
        finally
        {
            IsBatchUpdating = false;
        }

        VisibleNodesReset?.Invoke(this, EventArgs.Empty);
    }

    private static void SetExpandedRecursive(FileTreeNode node, bool isExpanded)
    {
        if (!node.CanExpand)
            return;

        node.IsExpanded = isExpanded;
        foreach (var child in node.Children)
            SetExpandedRecursive(child, isExpanded);
    }

    private static void CollectCheckedFiles(FileTreeNode node, List<string> results)
    {
        if (!node.IsDirectory)
        {
            if (node.IsChecked == true)
                results.Add(node.RelativePath);
            return;
        }

        foreach (var child in node.Children)
            CollectCheckedFiles(child, results);
    }
}
