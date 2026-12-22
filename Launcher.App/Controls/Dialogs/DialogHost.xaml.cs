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
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using Launcher.App.Services;

namespace Launcher.App.Controls;

[ContentProperty(nameof(DialogContent))]
public partial class DialogHost : UserControl
{
    private static readonly Duration FadeInDuration = TimeSpan.FromMilliseconds(140);
    private static readonly Duration FadeOutDuration = TimeSpan.FromMilliseconds(180);

    public static readonly DependencyProperty DialogWidthProperty =
        DependencyProperty.Register(nameof(DialogWidth), typeof(double), typeof(DialogHost), new PropertyMetadata(420d));

    public static readonly DependencyProperty DialogContentProperty =
        DependencyProperty.Register(nameof(DialogContent), typeof(object), typeof(DialogHost), new PropertyMetadata(null));

    public static readonly DependencyProperty DialogContentTemplateProperty =
        DependencyProperty.Register(
            nameof(DialogContentTemplate), typeof(DataTemplate), typeof(DialogHost), new PropertyMetadata(null));

    public static readonly DependencyProperty IsOpenProperty =
        DependencyProperty.Register(nameof(IsOpen), typeof(bool), typeof(DialogHost), new PropertyMetadata(false, OnIsOpenChanged));

    public static readonly DependencyProperty UseIntegratedOverlayProperty =
        DependencyProperty.Register(
            nameof(UseIntegratedOverlay),
            typeof(bool),
            typeof(DialogHost),
            new PropertyMetadata(false, OnIntegratedOverlayPropertyChanged));

    private DialogOverlayService? integratedOverlayService;
    private Window? ownerWindow;
    private bool suppressIsOpenChanged;

    public DialogHost()
    {
        InitializeComponent();
        Loaded += DialogHost_Loaded;
        Unloaded += DialogHost_Unloaded;
    }

    public double DialogWidth
    {
        get => (double)GetValue(DialogWidthProperty);
        set => SetValue(DialogWidthProperty, value);
    }

    public object? DialogContent
    {
        get => GetValue(DialogContentProperty);
        set => SetValue(DialogContentProperty, value);
    }

    public DataTemplate? DialogContentTemplate
    {
        get => (DataTemplate?)GetValue(DialogContentTemplateProperty);
        set => SetValue(DialogContentTemplateProperty, value);
    }

    public bool IsOpen
    {
        get => (bool)GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    public bool UseIntegratedOverlay
    {
        get => (bool)GetValue(UseIntegratedOverlayProperty);
        set => SetValue(UseIntegratedOverlayProperty, value);
    }

    public bool IsSizeAnimating => integratedOverlayService?.IsSizeAnimating ?? false;

    public Grid OverlayRoot => RootOverlay;

    public Border SurfaceBorder => Surface;

    public void Show()
    {
        SetIsOpenValue(true);
        SetIsOpenCore(true);
    }

    public void Hide(Action? completed = null)
    {
        SetIsOpenValue(false);
        SetIsOpenCore(false, completed);
    }

    public void AnimateSizeChange(double previousHeight)
    {
        if (!EnsureIntegratedOverlayService())
            return;

        integratedOverlayService!.AnimateSizeChange(this, previousHeight);
    }

    private static void OnIsOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not DialogHost host || host.suppressIsOpenChanged)
            return;

        host.SetIsOpenCore((bool)e.NewValue);
    }

    private static void OnIntegratedOverlayPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not DialogHost host || !host.IsLoaded)
            return;

        host.ResetIntegratedOverlayService();
        if (host.UseIntegratedOverlay && host.IsOpen)
            host.SetIsOpenCore(true);
    }

    private void DialogHost_Loaded(object sender, RoutedEventArgs e)
    {
        // 启动时已打开的弹窗接入窗口遮罩，关闭的弹窗在首次打开时再进入布局。
        if (UseIntegratedOverlay && IsOpen)
            SetIsOpenCore(true);
    }

    private void DialogHost_Unloaded(object sender, RoutedEventArgs e)
    {
        ResetIntegratedOverlayService();
    }

    // 弹窗打开时遮罩铺满整个窗口，会连同标题栏一起盖住；主窗口是自绘标题栏
    // （WindowChrome.CaptionHeight=0），拖动完全依赖标题栏上的透明命中区。
    // 遮罩本身没有点击行为，因此把“按在遮罩上拖动”接管为移动窗口，
    // 否则更新提示这类自动弹出的窗口会让整个主窗口无法拖动。点击对话框表面不在此列。
    private void RootOverlay_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || e.ClickCount > 1)
            return;

        if (IsWithinDialogSurface(e.OriginalSource as DependencyObject))
            return;

        var window = Window.GetWindow(this);
        if (window is null)
            return;

        e.Handled = true;
        try
        {
            window.DragMove();
        }
        catch (InvalidOperationException)
        {
            // 鼠标键在进入拖动循环前已经释放，或窗口尚未激活，忽略这次拖动即可。
        }
    }

    private bool IsWithinDialogSurface(DependencyObject? source)
    {
        for (var current = source; current is not null; current = GetParent(current))
        {
            if (ReferenceEquals(current, Surface))
                return true;
        }

        return false;
    }

    private static DependencyObject? GetParent(DependencyObject node) => node switch
    {
        Visual or Visual3D => VisualTreeHelper.GetParent(node),
        _ => LogicalTreeHelper.GetParent(node)
    };

    private void SetIsOpenValue(bool value)
    {
        suppressIsOpenChanged = true;
        SetCurrentValue(IsOpenProperty, value);
        suppressIsOpenChanged = false;
    }

    private void SetIsOpenCore(bool isOpen, Action? completed = null)
    {
        if (UseIntegratedOverlay && EnsureIntegratedOverlayService())
        {
            if (isOpen)
                integratedOverlayService!.Show(this);
            else
                integratedOverlayService!.Hide(this, completed);

            return;
        }

        OverlayRoot.BeginAnimation(UIElement.OpacityProperty, null);

        if (isOpen)
        {
            OverlayRoot.Visibility = Visibility.Visible;
            OverlayRoot.Opacity = 0;
            OverlayRoot.BeginAnimation(
                UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, FadeInDuration)
                {
                    FillBehavior = FillBehavior.Stop
                });
            OverlayRoot.Opacity = 1;
            return;
        }

        var currentOpacity = OverlayRoot.Opacity;
        if (currentOpacity <= 0 || OverlayRoot.Visibility != Visibility.Visible)
        {
            OverlayRoot.Visibility = Visibility.Collapsed;
            OverlayRoot.Opacity = 0;
            completed?.Invoke();
            return;
        }

        var animation = new DoubleAnimation(currentOpacity, 0, FadeOutDuration)
        {
            FillBehavior = FillBehavior.Stop
        };
        animation.Completed += (_, _) =>
        {
            OverlayRoot.Visibility = Visibility.Collapsed;
            OverlayRoot.Opacity = 0;
            completed?.Invoke();
        };

        OverlayRoot.BeginAnimation(UIElement.OpacityProperty, animation);
    }

    private bool EnsureIntegratedOverlayService()
    {
        if (!UseIntegratedOverlay)
            return false;

        if (integratedOverlayService is not null)
            return true;

        ownerWindow = Window.GetWindow(this);
        if (ownerWindow is null)
            return false;

        integratedOverlayService = new DialogOverlayService(ownerWindow);
        return true;
    }

    private void ResetIntegratedOverlayService()
    {
        if (ownerWindow is not null)
        {
            ownerWindow = null;
        }

        integratedOverlayService = null;
    }
}
