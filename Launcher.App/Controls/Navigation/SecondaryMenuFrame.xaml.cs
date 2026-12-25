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
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Launcher.Domain.Models;

namespace Launcher.App.Controls;

public sealed class SecondaryMenuWidthChangedEventArgs(RoutedEvent routedEvent, object source, double width)
    : RoutedEventArgs(routedEvent, source)
{
    public double Width { get; } = width;
}

public partial class SecondaryMenuFrame : UserControl
{
    // 为右侧内容区保留的最小总宽度（24 左外边距 + 24 中间间距 + 24 右外边距 + 440 右侧内容最小宽度）。
    internal const double MinimumRightContentReserve = 512d;

    public static readonly DependencyProperty SharedPanelWidthProperty =
        DependencyProperty.RegisterAttached(
            "SharedPanelWidth",
            typeof(double),
            typeof(SecondaryMenuFrame),
            new FrameworkPropertyMetadata(
                LauncherDefaults.DefaultSecondaryMenuWidth,
                FrameworkPropertyMetadataOptions.Inherits,
                OnSharedPanelWidthChanged));

    private static readonly DependencyPropertyKey EffectivePanelWidthPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(EffectivePanelWidth),
            typeof(double),
            typeof(SecondaryMenuFrame),
            new PropertyMetadata(LauncherDefaults.DefaultSecondaryMenuWidth));

    public static readonly DependencyProperty EffectivePanelWidthProperty =
        EffectivePanelWidthPropertyKey.DependencyProperty;

    public static readonly RoutedEvent PanelWidthChangedEvent =
        EventManager.RegisterRoutedEvent(
            "PanelWidthChanged",
            RoutingStrategy.Bubble,
            typeof(RoutedEventHandler),
            typeof(SecondaryMenuFrame));

    public static readonly RoutedEvent PanelWidthCommittedEvent =
        EventManager.RegisterRoutedEvent(
            "PanelWidthCommitted",
            RoutingStrategy.Bubble,
            typeof(RoutedEventHandler),
            typeof(SecondaryMenuFrame));

    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(SecondaryMenuFrame), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty MenuContentProperty =
        DependencyProperty.Register(
            nameof(MenuContent),
            typeof(object),
            typeof(SecondaryMenuFrame),
            new PropertyMetadata(null, OnContentHostPropertyChanged));

    public static readonly DependencyProperty UseInternalScrollViewerProperty =
        DependencyProperty.Register(
            nameof(UseInternalScrollViewer),
            typeof(bool),
            typeof(SecondaryMenuFrame),
            new PropertyMetadata(true, OnContentHostPropertyChanged));

    public static readonly DependencyProperty FooterContentProperty =
        DependencyProperty.Register(
            nameof(FooterContent),
            typeof(object),
            typeof(SecondaryMenuFrame),
            new PropertyMetadata(null));

    private FrameworkElement? observedHost;
    private IInputElement? dragCoordinateOrigin;
    private bool isDraggingWidth;
    private bool hasMutatedSharedWidthDuringDrag;
    private double dragStartSharedWidth;
    private double dragStartWidth;
    private double dragCurrentWidth;
    private double dragStartPointerX;

    public SecondaryMenuFrame()
    {
        InitializeComponent();
        UpdateContentHost();
        Loaded += SecondaryMenuFrame_OnLoaded;
        Unloaded += SecondaryMenuFrame_OnUnloaded;
    }

    public static double GetSharedPanelWidth(DependencyObject element) =>
        (double)element.GetValue(SharedPanelWidthProperty);

    public static void SetSharedPanelWidth(DependencyObject element, double value) =>
        element.SetValue(SharedPanelWidthProperty, value);

    public double EffectivePanelWidth
    {
        get => (double)GetValue(EffectivePanelWidthProperty);
        private set => SetValue(EffectivePanelWidthPropertyKey, value);
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public object? MenuContent
    {
        get => GetValue(MenuContentProperty);
        set => SetValue(MenuContentProperty, value);
    }

    public bool UseInternalScrollViewer
    {
        get => (bool)GetValue(UseInternalScrollViewerProperty);
        set => SetValue(UseInternalScrollViewerProperty, value);
    }

    public object? FooterContent
    {
        get => GetValue(FooterContentProperty);
        set => SetValue(FooterContentProperty, value);
    }

    internal static double NormalizeRequestedPanelWidth(double requestedWidth)
    {
        if (!double.IsFinite(requestedWidth) || requestedWidth <= 0d)
            return LauncherDefaults.DefaultSecondaryMenuWidth;

        return Math.Clamp(
            Math.Round(requestedWidth),
            LauncherDefaults.MinimumSecondaryMenuWidth,
            LauncherDefaults.MaximumSecondaryMenuWidth);
    }

    internal static double CalculateMaxPanelWidth(double hostWidth)
    {
        if (!double.IsFinite(hostWidth) || hostWidth <= 0d)
            return LauncherDefaults.MaximumSecondaryMenuWidth;

        var dynamicMax = Math.Floor(hostWidth - MinimumRightContentReserve);
        return Math.Clamp(
            dynamicMax,
            LauncherDefaults.MinimumSecondaryMenuWidth,
            LauncherDefaults.MaximumSecondaryMenuWidth);
    }

    internal static double CalculateEffectivePanelWidth(double requestedWidth, double hostWidth)
    {
        var normalized = NormalizeRequestedPanelWidth(requestedWidth);
        return Math.Min(normalized, CalculateMaxPanelWidth(hostWidth));
    }

    internal static double CalculateDraggedPanelWidth(double startWidth, double deltaX, double hostWidth)
    {
        var raw = double.IsFinite(deltaX) ? startWidth + deltaX : startWidth;
        return Math.Clamp(
            Math.Round(raw),
            LauncherDefaults.MinimumSecondaryMenuWidth,
            CalculateMaxPanelWidth(hostWidth));
    }

    internal void ResetPanelWidthToDefault()
    {
        ApplyPanelWidthChange(LauncherDefaults.DefaultSecondaryMenuWidth, commit: true);
    }

    private static void OnSharedPanelWidthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SecondaryMenuFrame frame)
            frame.UpdateEffectivePanelWidth();
    }

    private static void OnContentHostPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((SecondaryMenuFrame)d).UpdateContentHost();
    }

    private void SecondaryMenuFrame_OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachHostSizeObserver();
        UpdateEffectivePanelWidth();
    }

    private void SecondaryMenuFrame_OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (isDraggingWidth && hasMutatedSharedWidthDuringDrag)
            RollbackPanelWidthOnUnload(dragStartSharedWidth);

        isDraggingWidth = false;
        hasMutatedSharedWidthDuringDrag = false;
        dragCoordinateOrigin = null;
        DetachHostSizeObserver();
    }

    private void AttachHostSizeObserver()
    {
        var nextHost = ResolveHostElement();
        if (ReferenceEquals(observedHost, nextHost))
            return;

        DetachHostSizeObserver();
        observedHost = nextHost;
        if (observedHost is not null)
            observedHost.SizeChanged += ObservedHost_OnSizeChanged;
    }

    private void DetachHostSizeObserver()
    {
        if (observedHost is not null)
            observedHost.SizeChanged -= ObservedHost_OnSizeChanged;
        observedHost = null;
    }

    private void ObservedHost_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            UpdateEffectivePanelWidth();
    }

    private FrameworkElement? ResolveHostElement()
    {
        return Parent as FrameworkElement
            ?? VisualTreeHelper.GetParent(this) as FrameworkElement;
    }

    private double GetHostWidth()
    {
        var host = observedHost ?? ResolveHostElement();
        return host?.ActualWidth ?? double.NaN;
    }

    private void UpdateEffectivePanelWidth()
    {
        EffectivePanelWidth = CalculateEffectivePanelWidth(
            GetSharedPanelWidth(this),
            GetHostWidth());
    }

    private void ResizeThumb_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            e.Handled = true;
            ResetPanelWidthToDefault();
        }
    }

    private void ResizeThumb_OnDragStarted(object sender, DragStartedEventArgs e)
    {
        isDraggingWidth = true;
        hasMutatedSharedWidthDuringDrag = false;
        dragStartSharedWidth = GetSharedPanelWidth(this);
        dragStartWidth = EffectivePanelWidth;
        dragCurrentWidth = dragStartWidth;
        dragCoordinateOrigin = Window.GetWindow(this) ?? (IInputElement?)ResolveHostElement();
        dragStartPointerX = dragCoordinateOrigin is not null
            ? Mouse.GetPosition(dragCoordinateOrigin).X
            : 0d;
    }

    private void ResizeThumb_OnDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!isDraggingWidth)
            return;

        // Thumb 会随面板宽度一起平移，使用窗口坐标系差值可避免局部坐标系抖动与越界回弹。
        var deltaX = dragCoordinateOrigin is not null
            ? Mouse.GetPosition(dragCoordinateOrigin).X - dragStartPointerX
            : e.HorizontalChange;
        var nextWidth = CalculateDraggedPanelWidth(dragStartWidth, deltaX, GetHostWidth());
        if (Math.Abs(nextWidth - dragCurrentWidth) < 0.5d)
            return;

        dragCurrentWidth = nextWidth;
        hasMutatedSharedWidthDuringDrag = true;
        ApplyPanelWidthChange(nextWidth, commit: false);
    }

    private void ResizeThumb_OnDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!isDraggingWidth)
            return;

        var hadMutation = hasMutatedSharedWidthDuringDrag;
        isDraggingWidth = false;
        hasMutatedSharedWidthDuringDrag = false;
        dragCoordinateOrigin = null;

        if (e.Canceled)
        {
            if (hadMutation)
                ApplyPanelWidthChange(dragStartSharedWidth, commit: false);
            return;
        }

        if (Math.Abs(dragCurrentWidth - dragStartWidth) >= 0.5d)
            ApplyPanelWidthChange(dragCurrentWidth, commit: true);
        else if (hadMutation)
            ApplyPanelWidthChange(dragStartSharedWidth, commit: false);
    }

    private void RollbackPanelWidthOnUnload(double width)
    {
        var changedArgs = new SecondaryMenuWidthChangedEventArgs(PanelWidthChangedEvent, this, width);
        if (dragCoordinateOrigin is UIElement originElement && !ReferenceEquals(originElement, this))
            originElement.RaiseEvent(changedArgs);
        else
            RaiseEvent(changedArgs);
    }

    private void ApplyPanelWidthChange(double width, bool commit)
    {
        var changedArgs = new SecondaryMenuWidthChangedEventArgs(PanelWidthChangedEvent, this, width);
        RaiseEvent(changedArgs);
        if (!changedArgs.Handled)
            SetSharedPanelWidth(this, width);

        if (commit)
        {
            var committedArgs = new SecondaryMenuWidthChangedEventArgs(PanelWidthCommittedEvent, this, width);
            RaiseEvent(committedArgs);
        }
    }

    private void UpdateContentHost()
    {
        if (ScrollableContentHost is null || DirectContentHost is null)
            return;

        if (UseInternalScrollViewer)
        {
            DirectContentHost.Content = null;
            ScrollableContentHost.Content = MenuContent;
        }
        else
        {
            ScrollableContentHost.Content = null;
            DirectContentHost.Content = MenuContent;
        }
    }
}
