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

using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Launcher.App.Controls;

/// <summary>
/// 文件树中的单个目录或文件节点，支持三态勾选与展开/收起状态。
/// </summary>
public sealed partial class FileTreeNode : ObservableObject
{
    private const double IndentStepPixels = 22d;

    private readonly List<FileTreeNode> children = [];
    private Action<FileTreeNode, bool?, bool?>? checkedChangedCallback;
    private bool suppressCheckedCallback;

    [ObservableProperty]
    private bool isExpanded;

    [ObservableProperty]
    private bool? isChecked = false;

    public FileTreeNode(
        string name,
        string relativePath,
        bool isDirectory,
        string? description = null,
        bool isChecked = false,
        bool isExpanded = false)
    {
        Name = name;
        RelativePath = relativePath;
        IsDirectory = isDirectory;
        Description = description;
        this.isChecked = isChecked;
        this.isExpanded = isDirectory && isExpanded;
    }

    public string Name { get; }

    public string RelativePath { get; }

    public bool IsDirectory { get; }

    public string? Description { get; }

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public FileTreeNode? Parent { get; private set; }

    public IReadOnlyList<FileTreeNode> Children => children;

    public bool HasChildren => children.Count > 0;

    public bool CanExpand => IsDirectory && HasChildren;

    public int Depth { get; private set; }

    public Thickness IndentMargin => new(Depth * IndentStepPixels, 0, 0, 0);

    public FileTreeNode AddChild(FileTreeNode child)
    {
        ArgumentNullException.ThrowIfNull(child);
        var hadChildren = children.Count > 0;
        child.Parent = this;
        child.SetDepthRecursive(Depth + 1);
        children.Add(child);
        if (!hadChildren)
        {
            OnPropertyChanged(nameof(HasChildren));
            OnPropertyChanged(nameof(CanExpand));
        }

        return child;
    }

    internal void AttachCheckedCallback(Action<FileTreeNode, bool?, bool?> callback)
    {
        checkedChangedCallback = callback;
        foreach (var child in children)
            child.AttachCheckedCallback(callback);
    }

    internal void SetCheckedSilently(bool? value)
    {
        if (IsChecked == value)
            return;

        suppressCheckedCallback = true;
        try
        {
            IsChecked = value;
        }
        finally
        {
            suppressCheckedCallback = false;
        }
    }

    partial void OnIsCheckedChanged(bool? oldValue, bool? newValue)
    {
        if (suppressCheckedCallback)
            return;

        checkedChangedCallback?.Invoke(this, oldValue, newValue);
    }

    private void SetDepthRecursive(int depth)
    {
        Depth = depth;
        OnPropertyChanged(nameof(Depth));
        OnPropertyChanged(nameof(IndentMargin));
        foreach (var child in children)
            child.SetDepthRecursive(depth + 1);
    }
}
