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
using System.Collections.Specialized;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Launcher.App.Behaviors;

namespace Launcher.App.Controls;

public partial class FileTreeView : UserControl
{
    private const double FallbackRowHeight = 32d;
    private static readonly TimeSpan CollapseExitOverlap = TimeSpan.FromMilliseconds(300);

    public static readonly DependencyProperty TreeProperty = DependencyProperty.Register(
        nameof(Tree),
        typeof(FileTreeState),
        typeof(FileTreeView),
        new PropertyMetadata(null, OnTreeChanged));

    private readonly Dictionary<FileTreeNode, int> nodeTransitionGenerations = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<FileTreeNode, FileTreeCollapseSpacer> activeSpacers = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<FileTreeNode> pendingEntranceNodes = new(ReferenceEqualityComparer.Instance);
    private readonly List<FileTreeNode> pendingCollapseNodes = [];
    private readonly ConditionalWeakTable<FrameworkElement, StrongBox<int>> rowAnimationGenerations = new();
    private readonly ConditionalWeakTable<Border, FileTreeCollapseSpacer> animatedSpacersByBorder = new();
    private readonly List<ActiveLayoutShift> activeLayoutShifts = [];
    private FileTreeState? subscribedTree;
    private bool isTreeEventsSubscribed;
    private bool isSyncingDisplayItems;
    private int treeRevision;

    public FileTreeView()
    {
        InitializeComponent();
        Loaded += FileTreeView_Loaded;
        Unloaded += FileTreeView_Unloaded;
    }

    public FileTreeState? Tree
    {
        get => (FileTreeState?)GetValue(TreeProperty);
        set => SetValue(TreeProperty, value);
    }

    public ObservableCollection<object> DisplayItems { get; } = [];

    private static void OnTreeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FileTreeView view)
            view.AttachTree(e.NewValue as FileTreeState);
    }

    private void FileTreeView_Loaded(object sender, RoutedEventArgs e)
    {
        if (subscribedTree is not null && !isTreeEventsSubscribed)
        {
            SubscribeTreeEvents(subscribedTree);
            RebuildDisplayItemsFromTree();
        }
    }

    private void FileTreeView_Unloaded(object sender, RoutedEventArgs e)
    {
        CommitPendingCollapses();
        treeRevision++;
        CancelLayoutShifts();
        pendingEntranceNodes.Clear();
        nodeTransitionGenerations.Clear();
        ClearAllSpacers();
        UnsubscribeTreeEvents();
    }

    private void AttachTree(FileTreeState? nextTree)
    {
        CommitPendingCollapses();
        UnsubscribeTreeEvents();

        subscribedTree = nextTree;
        treeRevision++;
        nodeTransitionGenerations.Clear();
        pendingEntranceNodes.Clear();
        CancelLayoutShifts();
        activeSpacers.Clear();

        RebuildDisplayItemsFromTree();

        if (subscribedTree is not null)
            SubscribeTreeEvents(subscribedTree);
    }

    private void SubscribeTreeEvents(FileTreeState tree)
    {
        if (isTreeEventsSubscribed)
            return;

        tree.VisibleNodes.CollectionChanged += VisibleNodes_CollectionChanged;
        tree.VisibleNodesReset += Tree_VisibleNodesReset;
        isTreeEventsSubscribed = true;
    }

    private void UnsubscribeTreeEvents()
    {
        if (!isTreeEventsSubscribed || subscribedTree is null)
            return;

        subscribedTree.VisibleNodes.CollectionChanged -= VisibleNodes_CollectionChanged;
        subscribedTree.VisibleNodesReset -= Tree_VisibleNodesReset;
        isTreeEventsSubscribed = false;
    }

    private void Tree_VisibleNodesReset(object? sender, EventArgs e)
    {
        if (isSyncingDisplayItems)
            return;

        ResetAndRebuildDisplayItems();
    }

    private void VisibleNodes_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (isSyncingDisplayItems || subscribedTree is null || subscribedTree.IsBatchUpdating)
            return;

        // 外部单次增量变更（如代码直接调用 SetExpanded）尽量避免全量重建。
        if (e.Action is NotifyCollectionChangedAction.Add && e.NewItems is { Count: > 0 } && activeSpacers.Count == 0)
        {
            var insertIndex = Math.Clamp(e.NewStartingIndex, 0, DisplayItems.Count);
            foreach (var item in e.NewItems)
            {
                if (item is not null)
                    DisplayItems.Insert(insertIndex++, item);
            }

            return;
        }

        if (e.Action is NotifyCollectionChangedAction.Remove && e.OldItems is { Count: > 0 } && activeSpacers.Count == 0)
        {
            foreach (var item in e.OldItems)
            {
                if (item is not null)
                    DisplayItems.Remove(item);
            }

            return;
        }

        CommitPendingCollapses();
        ResetAndRebuildDisplayItems();
    }

    private void ResetAndRebuildDisplayItems()
    {
        treeRevision++;
        pendingCollapseNodes.Clear();
        nodeTransitionGenerations.Clear();
        CancelLayoutShifts();
        pendingEntranceNodes.Clear();
        activeSpacers.Clear();
        RebuildDisplayItemsFromTree();
    }

    private void RebuildDisplayItemsFromTree()
    {
        DisplayItems.Clear();
        if (subscribedTree is null)
            return;

        foreach (var node in subscribedTree.VisibleNodes)
            DisplayItems.Add(node);
    }

    private void CommitPendingCollapses()
    {
        if (pendingCollapseNodes.Count == 0 || subscribedTree is null)
        {
            pendingCollapseNodes.Clear();
            return;
        }

        var nodes = pendingCollapseNodes.ToArray();
        pendingCollapseNodes.Clear();

        isSyncingDisplayItems = true;
        try
        {
            foreach (var node in nodes)
            {
                if (node.IsExpanded)
                    continue;

                var descendants = subscribedTree.GetVisibleDescendants(node);
                subscribedTree.CommitCollapse(node);
                if (descendants.Count > 0)
                    RemoveNodesFromDisplay(descendants);
            }
        }
        finally
        {
            isSyncingDisplayItems = false;
        }
    }

    private void ExpandButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FileTreeNode node })
            ToggleNodeWithAnimation(node);
    }

    private void TreeListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;

        if (e.OriginalSource is not DependencyObject source)
            return;

        // 避免双击勾选框或展开按钮时重复切换状态。
        if (HasAncestor<ToggleButton>(source) || HasAncestor<ButtonBase>(source))
            return;

        var container = FindAncestor<ListBoxItem>(source);
        if (container?.DataContext is FileTreeNode { CanExpand: true } node)
        {
            ToggleNodeWithAnimation(node);
            e.Handled = true;
        }
    }

    private void ToggleNodeWithAnimation(FileTreeNode node)
    {
        if (subscribedTree is null || !node.CanExpand)
            return;

        if (node.IsExpanded)
            _ = CollapseNodeWithAnimationAsync(node);
        else
            ExpandNodeWithAnimation(node);
    }

    private void ExpandNodeWithAnimation(FileTreeNode node)
    {
        if (subscribedTree is null)
            return;

        var generation = NextNodeGeneration(node);
        var revision = treeRevision;
        pendingCollapseNodes.Remove(node);

        CancelLayoutShifts();
        var previousTops = CaptureContainerTops();

        // 先清掉该目录自身残留占位项；后续展开节点集合内的嵌套占位项一并清理。
        RemoveSpacerForNode(node);

        IReadOnlyList<FileTreeNode> insertedNodes;
        isSyncingDisplayItems = true;
        try
        {
            insertedNodes = subscribedTree.ExpandAndCollectInsertedNodes(node);
            foreach (var child in insertedNodes)
            {
                if (child.IsExpanded)
                    pendingCollapseNodes.Remove(child);
                RemoveSpacerForNode(child);
                pendingEntranceNodes.Add(child);
            }

            InsertMissingNodesIntoDisplay(node, insertedNodes);
        }
        finally
        {
            isSyncingDisplayItems = false;
        }

        PART_TreeListBox.UpdateLayout();
        ApplyLayoutShift(previousTops);

        var entranceRows = new List<(FileTreeNode Node, FrameworkElement Row)>();
        foreach (var child in insertedNodes)
        {
            if (PART_TreeListBox.ItemContainerGenerator.ContainerFromItem(child) is ListBoxItem container
                && FindRowContent(container) is { } rowContent)
            {
                if (IsContainerInViewport(container))
                {
                    HoldRowPendingVisual(rowContent);
                    entranceRows.Add((child, rowContent));
                }
                else
                {
                    // 已实现但在视口外的行（如收起中途滚动出视口又被重新展开），必须立刻复位可见度。
                    pendingEntranceNodes.Remove(child);
                    ResetRowVisual(rowContent);
                }
            }
            else
            {
                pendingEntranceNodes.Remove(child);
            }
        }

        if (entranceRows.Count == 0)
            return;

        // 让首帧 Opacity=0 先提交，再启动错峰入场，避免 WPF 直接落终值。
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (revision != treeRevision || GetNodeGeneration(node) != generation)
            {
                foreach (var (child, _) in entranceRows)
                    pendingEntranceNodes.Remove(child);
                return;
            }

            for (var index = 0; index < entranceRows.Count; index++)
            {
                var (child, row) = entranceRows[index];
                pendingEntranceNodes.Remove(child);
                if (ReferenceEquals(row.DataContext, child))
                    PlayRowEnterAnimation(row, index);
            }
        });
    }

    private async Task CollapseNodeWithAnimationAsync(FileTreeNode node)
    {
        if (subscribedTree is null)
            return;

        var generation = NextNodeGeneration(node);
        var revision = treeRevision;
        var descendants = subscribedTree.GetVisibleDescendants(node);
        node.IsExpanded = false;

        if (descendants.Count == 0)
            return;

        if (!pendingCollapseNodes.Contains(node))
            pendingCollapseNodes.Add(node);

        foreach (var child in descendants)
            pendingEntranceNodes.Remove(child);

        var visibleRows = new List<(FrameworkElement Row, double Height)>();
        foreach (var child in descendants)
        {
            if (PART_TreeListBox.ItemContainerGenerator.ContainerFromItem(child) is not ListBoxItem container
                || container.ActualHeight <= 0
                || !IsContainerInViewport(container))
            {
                continue;
            }

            if (FindRowContent(container) is { } rowContent)
                visibleRows.Add((rowContent, container.ActualHeight));
        }

        // 从最下面的可见行开始，依次向上错峰淡出（同模组版本选择页）。
        for (var index = 0; index < visibleRows.Count; index++)
            PlayRowExitAnimation(visibleRows[visibleRows.Count - 1 - index].Row, index);

        if (visibleRows.Count > 0)
        {
            var lastDelay = ListEntranceAnimationDefaults.GetStaggerDelay(visibleRows.Count - 1);
            var exitDuration = lastDelay + ListEntranceAnimationDefaults.Duration;
            var wait = exitDuration > CollapseExitOverlap
                ? exitDuration - CollapseExitOverlap
                : TimeSpan.Zero;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait);
        }

        if (revision != treeRevision
            || GetNodeGeneration(node) != generation
            || node.IsExpanded
            || subscribedTree is null)
        {
            pendingCollapseNodes.Remove(node);
            return;
        }

        pendingCollapseNodes.Remove(node);

        var collapseHeight = visibleRows.Count > 0
            ? visibleRows.Sum(item => item.Height)
            : Math.Min(descendants.Count * FallbackRowHeight, Math.Max(FallbackRowHeight, PART_TreeListBox.ActualHeight));
        if (PART_TreeListBox.ActualHeight > 0)
            collapseHeight = Math.Min(collapseHeight, PART_TreeListBox.ActualHeight);

        FileTreeCollapseSpacer? spacer = null;
        isSyncingDisplayItems = true;
        try
        {
            // 等待退场动画期间，用户可能展开了某个子节点；此处需重新快照当前可见后代再统一清理。
            var currentDescendants = subscribedTree.GetVisibleDescendants(node);
            subscribedTree.CommitCollapse(node);
            RemoveNodesFromDisplay(currentDescendants);

            var parentDisplayIndex = DisplayItems.IndexOf(node);
            if (parentDisplayIndex >= 0 && collapseHeight > 0.5)
            {
                spacer = new FileTreeCollapseSpacer(collapseHeight, ListEntranceAnimationDefaults.LayoutShiftDuration);
                activeSpacers[node] = spacer;
                DisplayItems.Insert(parentDisplayIndex + 1, spacer);
            }
        }
        finally
        {
            isSyncingDisplayItems = false;
        }

        PART_TreeListBox.UpdateLayout();

        if (spacer is null)
            return;

        await Task.Delay(spacer.Duration + TimeSpan.FromMilliseconds(50));
        if (revision != treeRevision)
            return;

        if (activeSpacers.TryGetValue(node, out var currentSpacer) && ReferenceEquals(currentSpacer, spacer))
        {
            activeSpacers.Remove(node);
            DisplayItems.Remove(spacer);
        }
    }

    private void InsertMissingNodesIntoDisplay(FileTreeNode parent, IReadOnlyList<FileTreeNode> nodes)
    {
        var parentDisplayIndex = DisplayItems.IndexOf(parent);
        if (parentDisplayIndex < 0)
            return;

        var existingSet = new HashSet<object>(DisplayItems, ReferenceEqualityComparer.Instance);
        var insertIndex = parentDisplayIndex + 1;
        foreach (var child in nodes)
        {
            while (insertIndex < DisplayItems.Count && DisplayItems[insertIndex] is FileTreeCollapseSpacer)
                insertIndex++;

            if (insertIndex < DisplayItems.Count && ReferenceEquals(DisplayItems[insertIndex], child))
            {
                insertIndex++;
                continue;
            }

            if (existingSet.Contains(child))
            {
                var existingIndex = DisplayItems.IndexOf(child);
                if (existingIndex >= 0)
                    insertIndex = existingIndex + 1;
                continue;
            }

            DisplayItems.Insert(insertIndex++, child);
            existingSet.Add(child);
        }
    }

    private void RemoveNodesFromDisplay(IReadOnlyList<FileTreeNode> nodes)
    {
        var toRemove = new HashSet<object>(nodes, ReferenceEqualityComparer.Instance);
        for (var i = DisplayItems.Count - 1; i >= 0; i--)
        {
            if (toRemove.Contains(DisplayItems[i])
                || (DisplayItems[i] is FileTreeCollapseSpacer spacer
                    && IsSpacerOwnedByRemovedNode(spacer, toRemove)))
            {
                DisplayItems.RemoveAt(i);
            }
        }
    }

    private bool IsSpacerOwnedByRemovedNode(FileTreeCollapseSpacer spacer, HashSet<object> removedNodes)
    {
        foreach (var pair in activeSpacers)
        {
            if (ReferenceEquals(pair.Value, spacer) && removedNodes.Contains(pair.Key))
            {
                activeSpacers.Remove(pair.Key);
                return true;
            }
        }

        return false;
    }

    private void RemoveSpacerForNode(FileTreeNode node)
    {
        if (activeSpacers.Remove(node, out var spacer))
            DisplayItems.Remove(spacer);
    }

    private void ClearAllSpacers()
    {
        foreach (var spacer in activeSpacers.Values)
            DisplayItems.Remove(spacer);

        activeSpacers.Clear();
    }

    private void CollapseSpacer_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border border)
            StartCollapseSpacerAnimationIfNeeded(border);
    }

    private void CollapseSpacer_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is Border border)
            StartCollapseSpacerAnimationIfNeeded(border);
    }

    private void StartCollapseSpacerAnimationIfNeeded(Border border)
    {
        if (border.DataContext is not FileTreeCollapseSpacer spacer)
        {
            border.BeginAnimation(HeightProperty, null);
            animatedSpacersByBorder.Remove(border);
            return;
        }

        if (animatedSpacersByBorder.TryGetValue(border, out var previous) && ReferenceEquals(previous, spacer))
            return;

        animatedSpacersByBorder.AddOrUpdate(border, spacer);
        border.BeginAnimation(HeightProperty, null);
        border.Height = spacer.Height;

        var animation = new DoubleAnimation(spacer.Height, 0, spacer.Duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        border.BeginAnimation(HeightProperty, animation);
    }

    private void RowContent_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement row)
            SyncRowInitialVisual(row);
    }

    private void RowContent_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is FrameworkElement row)
        {
            ClearRecycledContainerLayoutShift(row);
            SyncRowInitialVisual(row);
        }
    }

    private void ClearRecycledContainerLayoutShift(FrameworkElement row)
    {
        var container = FindAncestor<ListBoxItem>(row);
        if (container is null)
            return;

        var removed = activeLayoutShifts.RemoveAll(shift => ReferenceEquals(shift.Container, container));
        if (removed > 0)
            container.RenderTransform = null;
    }

    private void SyncRowInitialVisual(FrameworkElement row)
    {
        if (row.DataContext is FileTreeNode node && pendingEntranceNodes.Contains(node))
            HoldRowPendingVisual(row);
        else
            ResetRowVisual(row);
    }

    private int IncrementRowAnimationGeneration(FrameworkElement row)
    {
        var box = rowAnimationGenerations.GetOrCreateValue(row);
        return ++box.Value;
    }

    private int GetRowAnimationGeneration(FrameworkElement row) =>
        rowAnimationGenerations.TryGetValue(row, out var box) ? box.Value : 0;

    private void HoldRowPendingVisual(FrameworkElement row)
    {
        IncrementRowAnimationGeneration(row);
        row.BeginAnimation(OpacityProperty, null);
        row.Opacity = 0;
        row.RenderTransform = null;
    }

    private void ResetRowVisual(FrameworkElement row)
    {
        IncrementRowAnimationGeneration(row);
        row.BeginAnimation(OpacityProperty, null);
        row.Opacity = 1;
        row.RenderTransform = null;
    }

    private void PlayRowEnterAnimation(FrameworkElement row, int index)
    {
        if (!row.IsLoaded)
            return;

        var delay = ListEntranceAnimationDefaults.GetStaggerDelay(index);
        var duration = ListEntranceAnimationDefaults.Duration;
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var startScale = ListEntranceAnimationDefaults.StartScale;
        var offsetY = ListEntranceAnimationDefaults.OffsetY;

        var scaleTransform = new ScaleTransform(startScale, startScale);
        var translateTransform = new TranslateTransform(0, offsetY);
        row.RenderTransformOrigin = new Point(0, 0);
        row.RenderTransform = new TransformGroup
        {
            Children = { scaleTransform, translateTransform }
        };
        row.BeginAnimation(OpacityProperty, null);
        row.Opacity = 0;

        var generation = IncrementRowAnimationGeneration(row);

        var fade = new DoubleAnimation(0, 1, duration)
        {
            BeginTime = delay,
            EasingFunction = easing
        };
        fade.Completed += (_, _) =>
        {
            if (GetRowAnimationGeneration(row) == generation)
                ResetRowVisual(row);
        };
        row.BeginAnimation(OpacityProperty, fade);
        scaleTransform.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(startScale, 1, duration) { BeginTime = delay, EasingFunction = easing });
        scaleTransform.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new DoubleAnimation(startScale, 1, duration) { BeginTime = delay, EasingFunction = easing });
        translateTransform.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(offsetY, 0, duration) { BeginTime = delay, EasingFunction = easing });
    }

    private void PlayRowExitAnimation(FrameworkElement row, int index)
    {
        if (!row.IsLoaded)
            return;

        var delay = ListEntranceAnimationDefaults.GetStaggerDelay(index);
        var duration = ListEntranceAnimationDefaults.Duration;
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var opacity = row.Opacity;
        var currentScale = row.RenderTransform is TransformGroup { Children: { Count: >= 2 } transforms }
            && transforms[0] is ScaleTransform scale
            ? scale.ScaleX
            : 1d;
        var currentOffsetY = row.RenderTransform is TransformGroup { Children: { Count: >= 2 } offsets }
            && offsets[1] is TranslateTransform offset
            ? offset.Y
            : 0d;

        var scaleTransform = new ScaleTransform(currentScale, currentScale);
        var translateTransform = new TranslateTransform(0, currentOffsetY);
        row.RenderTransformOrigin = new Point(0, 0);
        row.RenderTransform = new TransformGroup
        {
            Children = { scaleTransform, translateTransform }
        };
        row.BeginAnimation(OpacityProperty, null);
        row.Opacity = opacity;

        IncrementRowAnimationGeneration(row);

        row.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(opacity, 0, duration) { BeginTime = delay, EasingFunction = easing });
        scaleTransform.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(currentScale, ListEntranceAnimationDefaults.StartScale, duration) { BeginTime = delay, EasingFunction = easing });
        scaleTransform.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new DoubleAnimation(currentScale, ListEntranceAnimationDefaults.StartScale, duration) { BeginTime = delay, EasingFunction = easing });
        translateTransform.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(currentOffsetY, ListEntranceAnimationDefaults.OffsetY, duration) { BeginTime = delay, EasingFunction = easing });
    }

    private Dictionary<object, LayoutShiftSnapshot> CaptureContainerTops()
    {
        var tops = new Dictionary<object, LayoutShiftSnapshot>(ReferenceEqualityComparer.Instance);
        var ancestor = GetLayoutShiftAncestor();
        if (ancestor is null)
            return tops;

        foreach (var container in FindRealizedContainers())
        {
            if (container.DataContext is not { } item)
                continue;

            var top = GetContainerTop(container, ancestor);
            if (!double.IsNaN(top))
                tops[item] = new LayoutShiftSnapshot(top, IsContainerInViewport(container));
        }

        return tops;
    }

    private void ApplyLayoutShift(Dictionary<object, LayoutShiftSnapshot> previousTops)
    {
        if (previousTops.Count == 0)
            return;

        var ancestor = GetLayoutShiftAncestor();
        if (ancestor is null)
            return;

        var duration = ListEntranceAnimationDefaults.LayoutShiftDuration;
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var viewportTravel = PART_TreeListBox.ActualHeight > 0 ? PART_TreeListBox.ActualHeight + 48d : 0d;

        foreach (var container in FindRealizedContainers())
        {
            if (container.DataContext is not { } item
                || !previousTops.TryGetValue(item, out var previous))
            {
                continue;
            }

            var currentTop = GetContainerTop(container, ancestor);
            if (double.IsNaN(currentTop))
                continue;

            var isVisibleAfter = IsContainerInViewport(container);
            if (!previous.WasVisible && !isVisibleAfter)
                continue;

            var delta = previous.Top - currentTop;
            if (Math.Abs(delta) < 0.5)
                continue;

            var start = delta;
            var end = 0d;
            if (viewportTravel > 0)
            {
                if (previous.WasVisible && !isVisibleAfter)
                {
                    end = delta > 0
                        ? delta - Math.Min(delta, viewportTravel)
                        : delta + Math.Min(-delta, viewportTravel);
                }
                else if (!previous.WasVisible && isVisibleAfter)
                {
                    start = delta > 0
                        ? Math.Min(delta, viewportTravel)
                        : Math.Max(delta, -viewportTravel);
                }
            }

            var translate = new TranslateTransform(0, start);
            container.RenderTransform = translate;
            var animation = new DoubleAnimation(start, end, duration)
            {
                EasingFunction = easing
            };
            animation.Completed += (_, _) =>
            {
                activeLayoutShifts.RemoveAll(shift => ReferenceEquals(shift.Transform, translate));
                if (ReferenceEquals(container.RenderTransform, translate))
                    container.RenderTransform = null;
            };
            translate.BeginAnimation(TranslateTransform.YProperty, animation);
            activeLayoutShifts.Add(new ActiveLayoutShift(container, translate));
        }
    }

    private void CancelLayoutShifts()
    {
        foreach (var shift in activeLayoutShifts)
        {
            if (ReferenceEquals(shift.Container.RenderTransform, shift.Transform))
                shift.Container.RenderTransform = null;
        }

        activeLayoutShifts.Clear();
    }

    private IEnumerable<ListBoxItem> FindRealizedContainers()
    {
        for (var i = 0; i < DisplayItems.Count; i++)
        {
            if (PART_TreeListBox.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem container)
                yield return container;
        }
    }

    private Visual? GetLayoutShiftAncestor() =>
        FindDescendant<ItemsPresenter>(PART_TreeListBox) ?? (Visual?)FindDescendant<ScrollViewer>(PART_TreeListBox) ?? PART_TreeListBox;

    private static double GetContainerTop(ListBoxItem container, Visual ancestor)
    {
        try
        {
            return container.TransformToAncestor(ancestor).Transform(new Point(0, 0)).Y;
        }
        catch (InvalidOperationException)
        {
            return double.NaN;
        }
    }

    private bool IsContainerInViewport(ListBoxItem container)
    {
        if (PART_TreeListBox.ActualHeight <= 0)
            return true;

        try
        {
            var bounds = container.TransformToAncestor(PART_TreeListBox).TransformBounds(
                new Rect(0, 0, container.ActualWidth, container.ActualHeight));
            return bounds.Bottom > 0 && bounds.Top < PART_TreeListBox.ActualHeight;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static FrameworkElement? FindRowContent(ListBoxItem container) =>
        FindDescendant<Border>(container, border => string.Equals(border.Name, "AnimatedRowContent", StringComparison.Ordinal));

    private int NextNodeGeneration(FileTreeNode node)
    {
        var next = nodeTransitionGenerations.GetValueOrDefault(node) + 1;
        nodeTransitionGenerations[node] = next;
        return next;
    }

    private int GetNodeGeneration(FileTreeNode node) =>
        nodeTransitionGenerations.GetValueOrDefault(node);

    private static bool HasAncestor<T>(DependencyObject element) where T : DependencyObject =>
        FindAncestor<T>(element) is not null;

    private static T? FindAncestor<T>(DependencyObject element) where T : DependencyObject
    {
        var current = element;
        while (current is not null)
        {
            if (current is T match)
                return match;

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private static T? FindDescendant<T>(DependencyObject root, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && (predicate is null || predicate(match)))
                return match;

            var nested = FindDescendant(child, predicate);
            if (nested is not null)
                return nested;
        }

        return null;
    }

    private readonly record struct ActiveLayoutShift(ListBoxItem Container, TranslateTransform Transform);

    private readonly record struct LayoutShiftSnapshot(double Top, bool WasVisible);
}

public sealed class FileTreeCollapseSpacer(double height, TimeSpan duration)
{
    public double Height { get; } = Math.Max(0, height);

    public TimeSpan Duration { get; } = duration;
}

public sealed class FileTreeExpandVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Visible : Visibility.Hidden;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
