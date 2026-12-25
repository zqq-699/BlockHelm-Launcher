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

using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Launcher.App.Behaviors;
using Launcher.App.Utilities;

namespace Launcher.App.Controls;

/// <summary>
/// 在原生 ComboBox 之上实现与首页实例菜单一致的一体化展开/收起变形动画：
/// 收起态与展开态无缝合一，选中项沿列表连贯平移，整段动画只修改渲染级变换与透明度。
/// </summary>
public class AnimatedComboBox : ComboBox
{
    private const double PopupShadowPadding = 28;
    private const double PopupCornerRadius = 8;
    private const double PopupShadowSideInset = PopupCornerRadius * 2;
    private const double PopupScreenEdgeMargin = 16;
    private const double DefaultCollapsedHeight = 34;
    private const double DefaultDropDownItemHeight = 34;
    private const double PopupListVerticalPadding = 10;
    private const double TargetPopupShadowOpacity = 0.30;

    private static readonly Duration OpenDuration = TimeSpan.FromMilliseconds(300);
    private static readonly Duration CloseDuration = TimeSpan.FromMilliseconds(220);
    private static readonly Duration CloseHandoffFadeDuration = TimeSpan.FromMilliseconds(70);
    private static readonly Duration ChevronFadeOutDuration = TimeSpan.FromMilliseconds(140);
    private static readonly Duration OverlayCrossFadeDuration = TimeSpan.FromMilliseconds(200);
    private static readonly IEasingFunction OpenEasing = CreateFrozenPowerEase(3.0);
    private static readonly IEasingFunction CloseEasing = CreateFrozenPowerEase(2.8);

    private static IEasingFunction CreateFrozenPowerEase(double power)
    {
        var ease = new PowerEase { Power = power, EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }
    private static readonly ConditionalWeakTable<Dispatcher, PopupWheelIsolationState> PopupWheelIsolationStates = new();

    public static readonly DependencyProperty IsPopupOpenProperty =
        DependencyProperty.Register(
            nameof(IsPopupOpen),
            typeof(bool),
            typeof(AnimatedComboBox),
            new PropertyMetadata(false));

    public static readonly DependencyProperty IsDropDownClosingProperty =
        DependencyProperty.Register(
            nameof(IsDropDownClosing),
            typeof(bool),
            typeof(AnimatedComboBox),
            new PropertyMetadata(false));

    public static readonly DependencyProperty DropDownSelectionOpacityProperty =
        DependencyProperty.Register(
            nameof(DropDownSelectionOpacity),
            typeof(double),
            typeof(AnimatedComboBox),
            new PropertyMetadata(0d));

    public static readonly DependencyProperty IsDropDownInteractiveProperty =
        DependencyProperty.Register(
            nameof(IsDropDownInteractive),
            typeof(bool),
            typeof(AnimatedComboBox),
            new PropertyMetadata(false));

    public static readonly DependencyProperty PopupVerticalOffsetProperty =
        DependencyProperty.Register(
            nameof(PopupVerticalOffset),
            typeof(double),
            typeof(AnimatedComboBox),
            new PropertyMetadata(0d));

    public static readonly DependencyProperty ItemSelectionOpacityProperty =
        DependencyProperty.RegisterAttached(
            "ItemSelectionOpacity",
            typeof(double),
            typeof(AnimatedComboBox),
            new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.Inherits));

    public static readonly DependencyProperty IsDropDownScrollBarAllowedProperty =
        DependencyProperty.RegisterAttached(
            "IsDropDownScrollBarAllowed",
            typeof(bool),
            typeof(AnimatedComboBox),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static readonly DependencyProperty DropDownItemContainerStyleProperty =
        DependencyProperty.Register(
            nameof(DropDownItemContainerStyle),
            typeof(Style),
            typeof(AnimatedComboBox),
            new PropertyMetadata(null));

    public static readonly DependencyProperty SelectionItemTemplateProperty =
        DependencyProperty.Register(
            nameof(SelectionItemTemplate),
            typeof(DataTemplate),
            typeof(AnimatedComboBox),
            new PropertyMetadata(null));

    public static readonly DependencyProperty SelectionItemTemplateSelectorProperty =
        DependencyProperty.Register(
            nameof(SelectionItemTemplateSelector),
            typeof(DataTemplateSelector),
            typeof(AnimatedComboBox),
            new PropertyMetadata(null));

    private readonly DependencyPropertyDescriptor dropDownDescriptor;
    private ToggleButton? toggleButton;
    private Popup? popup;
    private ListBox? popupListBox;
    private FrameworkElement? popupSurface;
    private FrameworkElement? popupShadowHost;
    private FrameworkElement? popupShadowLeftBar;
    private FrameworkElement? popupShadowRightBar;
    private ScaleTransform? popupShadowLeftScale;
    private ScaleTransform? popupShadowRightScale;
    private TranslateTransform? popupShadowLeftTranslate;
    private TranslateTransform? popupShadowRightTranslate;
    private TranslateTransform? popupShadowTopTranslate;
    private TranslateTransform? popupShadowBottomTranslate;
    private FrameworkElement? popupMorphCard;
    private TranslateTransform? popupMorphCardTranslate;
    private FrameworkElement? popupListClipHost;
    private TranslateTransform? popupListClipTranslate;
    private FrameworkElement? popupCollapsedSurfaceOverlay;
    private FrameworkElement? popupCollapsedHoverOverlay;
    private FrameworkElement? popupViewport;
    private TranslateTransform? popupViewportCounterTranslate;
    private TranslateTransform? popupListTranslate;
    private FrameworkElement? popupChevronHost;
    private TranslateTransform? popupChevronHostTranslate;
    private FrameworkElement? popupChevron;
    private TranslateTransform? popupChevronTranslate;
    private TextBlock? selectionTextBlock;
    private ContentPresenter? selectionContentPresenter;
    private InputManager? popupInputManager;
    private Window? attachedHostWindow;
    private bool opensAbove;
    private bool isDropDownDescriptorAttached;
    private bool hasPointerPressedInsideList;
    private bool openedFromPointerHover;
    private double currentCollapsedHeight = DefaultCollapsedHeight;
    private double currentExpandedHeight = DefaultCollapsedHeight;
    private double currentPopupWidth;
    private double currentPopupVerticalOffset;
    private double currentAnchorTopInPopup;
    private object? anchoredSelectedItem;
    private long animationGeneration;
    private long openAnimationStartedGeneration = -1;

    static AnimatedComboBox()
    {
        // Popup 与宿主页面属于不同的路由树；在 ScrollViewer 类处理器处提供最后一道外层滚动隔离。
        EventManager.RegisterClassHandler(
            typeof(ScrollViewer),
            Mouse.PreviewMouseWheelEvent,
            new MouseWheelEventHandler(ScrollViewer_PreviewMouseWheelIsolation),
            handledEventsToo: true);
    }

    public AnimatedComboBox()
    {
        dropDownDescriptor = DependencyPropertyDescriptor.FromProperty(IsDropDownOpenProperty, typeof(ComboBox));
        AttachDropDownDescriptor();
        Loaded += AnimatedComboBox_Loaded;
        Unloaded += AnimatedComboBox_Unloaded;
    }

    public bool IsPopupOpen
    {
        get => (bool)GetValue(IsPopupOpenProperty);
        set => SetValue(IsPopupOpenProperty, value);
    }

    public bool IsDropDownClosing
    {
        get => (bool)GetValue(IsDropDownClosingProperty);
        set => SetValue(IsDropDownClosingProperty, value);
    }

    public double DropDownSelectionOpacity
    {
        get => (double)GetValue(DropDownSelectionOpacityProperty);
        set => SetValue(DropDownSelectionOpacityProperty, value);
    }

    public bool IsDropDownInteractive
    {
        get => (bool)GetValue(IsDropDownInteractiveProperty);
        set => SetValue(IsDropDownInteractiveProperty, value);
    }

    public double PopupVerticalOffset
    {
        get => (double)GetValue(PopupVerticalOffsetProperty);
        set => SetValue(PopupVerticalOffsetProperty, value);
    }

    public static double GetItemSelectionOpacity(DependencyObject element) =>
        (double)element.GetValue(ItemSelectionOpacityProperty);

    public static void SetItemSelectionOpacity(DependencyObject element, double value) =>
        element.SetValue(ItemSelectionOpacityProperty, value);

    public static bool GetIsDropDownScrollBarAllowed(DependencyObject element) =>
        (bool)element.GetValue(IsDropDownScrollBarAllowedProperty);

    public static void SetIsDropDownScrollBarAllowed(DependencyObject element, bool value) =>
        element.SetValue(IsDropDownScrollBarAllowedProperty, value);

    public Style? DropDownItemContainerStyle
    {
        get => (Style?)GetValue(DropDownItemContainerStyleProperty);
        set => SetValue(DropDownItemContainerStyleProperty, value);
    }

    public DataTemplate? SelectionItemTemplate
    {
        get => (DataTemplate?)GetValue(SelectionItemTemplateProperty);
        set => SetValue(SelectionItemTemplateProperty, value);
    }

    public DataTemplateSelector? SelectionItemTemplateSelector
    {
        get => (DataTemplateSelector?)GetValue(SelectionItemTemplateSelectorProperty);
        set => SetValue(SelectionItemTemplateSelectorProperty, value);
    }

    public override void OnApplyTemplate()
    {
        // 主题切换会重新应用模板，查找新部件前必须解除旧 Popup 和列表事件。
        DetachPopupListBox();
        DetachPopupSurface();
        DetachPopup();
        base.OnApplyTemplate();

        toggleButton = GetTemplateChild("ToggleButton") as ToggleButton;
        popup = GetTemplateChild("PART_Popup") as Popup;
        selectionTextBlock = GetTemplateChild("SelectionTextBlock") as TextBlock;
        selectionContentPresenter = GetTemplateChild("SelectionContentPresenter") as ContentPresenter;
        ClearPopupVisualReferences();
        ResolvePopupContentParts();

        AttachPopup();
        AttachPopupSurface();
        AttachPopupListBox();
        UpdateSelectionPresenterMode();

        if (IsPopupOpen)
        {
            ActivatePopupWheelIsolation();
            AttachPopupInputGuard();
            AttachHostWindowGuard();
            RestorePopupOpenVisualState();
        }
        else
        {
            RestoreToggleButtonVisibility();
            if (popupSurface is not null)
            {
                popupSurface.Opacity = 0;
                popupSurface.IsHitTestVisible = false;
            }
        }
    }

    internal static double CalculateCollapsedPanelOffset(
        bool opensAbove,
        double collapsedHeight,
        double expandedHeight)
    {
        var travel = Math.Max(0d, expandedHeight - collapsedHeight);
        return opensAbove ? travel : -travel;
    }

    internal static double CalculateCollapsedListTranslate(
        bool opensAbove,
        double collapsedHeight,
        double expandedHeight,
        double itemBaseTop,
        double itemHeight)
    {
        var anchorTop = opensAbove ? Math.Max(0d, expandedHeight - collapsedHeight) : 0d;
        return CalculateCollapsedListTranslateForAnchor(anchorTop, collapsedHeight, itemBaseTop, itemHeight);
    }

    internal static double CalculateCollapsedListTranslateForAnchor(
        double anchorTopInViewport,
        double collapsedHeight,
        double itemBaseTop,
        double itemHeight)
    {
        var slotTop = anchorTopInViewport + ((collapsedHeight - itemHeight) / 2d);
        return slotTop - itemBaseTop;
    }

    internal static double CalculateShadowSideScale(double targetVisibleHeight, double expandedHeight)
    {
        var expandedSpan = expandedHeight - PopupShadowSideInset;
        if (expandedSpan <= 0d)
            return 0d;

        return Math.Clamp((targetVisibleHeight - PopupShadowSideInset) / expandedSpan, 0d, 1d);
    }

    internal static (double VerticalOffset, double ClampedHeight, double AnchorTopInPopup) ResolveAnchoredPopupPlacement(
        double controlTopDip,
        double controlHeightDip,
        double desiredExpandedHeightDip,
        double desiredOffsetFromControlTopDip,
        double workAreaTopDip,
        double workAreaBottomDip)
    {
        var safeCollapsedHeight = Math.Max(1d, controlHeightDip);
        var maxAvailableHeight = Math.Max(
            safeCollapsedHeight,
            (workAreaBottomDip - workAreaTopDip) - (PopupScreenEdgeMargin * 2d));
        var clampedHeight = Math.Max(
            safeCollapsedHeight,
            Math.Min(Math.Max(safeCollapsedHeight, desiredExpandedHeightDip), maxAvailableHeight));

        var minOffset = (workAreaTopDip + PopupScreenEdgeMargin) - controlTopDip;
        var maxOffset = (workAreaBottomDip - PopupScreenEdgeMargin - clampedHeight) - controlTopDip;
        double verticalOffset;
        if (minOffset <= maxOffset)
            verticalOffset = Math.Clamp(desiredOffsetFromControlTopDip, minOffset, maxOffset);
        else
            verticalOffset = minOffset;

        var maxAnchorTop = Math.Max(0d, clampedHeight - safeCollapsedHeight);
        var anchorTop = Math.Clamp(-verticalOffset, 0d, maxAnchorTop);
        return (verticalOffset, clampedHeight, anchorTop);
    }

    internal static (bool OpensAbove, double ClampedHeight) ResolvePopupDirectionAndHeight(
        double controlTopDip,
        double controlHeightDip,
        double desiredExpandedHeightDip,
        double workAreaTopDip,
        double workAreaBottomDip)
    {
        var safeCollapsedHeight = Math.Max(1d, controlHeightDip);
        var safeDesiredHeight = Math.Max(safeCollapsedHeight, desiredExpandedHeightDip);
        var belowSpace = Math.Max(0d, workAreaBottomDip - controlTopDip - PopupScreenEdgeMargin);
        var aboveSpace = Math.Max(0d, (controlTopDip + safeCollapsedHeight) - workAreaTopDip - PopupScreenEdgeMargin);

        var opensAbove = belowSpace < safeDesiredHeight && aboveSpace > belowSpace;
        var availableSpace = opensAbove ? aboveSpace : belowSpace;
        var clampedHeight = Math.Max(safeCollapsedHeight, Math.Min(safeDesiredHeight, availableSpace));
        return (opensAbove, clampedHeight);
    }

    private void OnDropDownOpenChanged(object? sender, EventArgs e)
    {
        if (IsDropDownOpen)
        {
            BeginOpenAnimation();
            return;
        }

        BeginCloseAnimation();
    }

    private void BeginOpenAnimation()
    {
        if (Items.Count <= 0)
        {
            SetCurrentValue(IsDropDownOpenProperty, false);
            return;
        }

        ResolvePopupContentParts();
        IsDropDownClosing = false;
        hasPointerPressedInsideList = false;
        var generation = ++animationGeneration;

        // 如果正在收起动画中途重新点开且选中项未变，直接从当前飞行位置丝滑反演回展开态。
        if (IsPopupOpen && popupSurface is { Opacity: > 0.01 } && Equals(anchoredSelectedItem, SelectedItem))
        {
            StopAnimation(popupSurface, OpacityProperty);
            popupSurface.Opacity = 1;
            ActivatePopupWheelIsolation();
            AttachPopupInputGuard();
            AttachHostWindowGuard();
            IsDropDownInteractive = false;
            popupSurface.IsHitTestVisible = true;

            AnimateToExpandedState(generation);
            return;
        }

        if (IsPopupOpen)
        {
            StopAllMorphAnimations();
            IsPopupOpen = false;
        }

        anchoredSelectedItem = SelectedItem;
        currentCollapsedHeight = ActualHeight > 0 ? ActualHeight : DefaultCollapsedHeight;
        currentPopupWidth = ActualWidth > 0 ? ActualWidth : Math.Max(MinWidth, 160d);
        // 在 Popup 打开抢走 IsMouseOver 之前记录是否从悬停态点开，避免首帧背景亮度骤降。
        openedFromPointerHover = IsMouseOver || toggleButton?.IsMouseOver == true;
        var estimatedExpandedHeight = EstimateExpandedHeight();
        var estimatedDesiredOffset = EstimateAnchoredVerticalOffset(estimatedExpandedHeight);
        ConfigurePlacementAndGeometry(estimatedExpandedHeight, estimatedDesiredOffset);

        if (popupSurface is not null)
        {
            popupSurface.Opacity = 0;
            popupSurface.IsHitTestVisible = false;
        }

        ActivatePopupWheelIsolation();
        AttachPopupInputGuard();
        AttachHostWindowGuard();
        IsPopupOpen = true;
        ScheduleMorphOpenAnimation(generation);
    }

    private void ScheduleMorphOpenAnimation(long generation)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsPopupOpen || !IsDropDownOpen || generation != animationGeneration)
                return;

            ResolvePopupContentParts();
            if (popupSurface is not { IsLoaded: true })
                return;
            if (openAnimationStartedGeneration == generation)
                return;

            openAnimationStartedGeneration = generation;

            // 展开前确保当前选中项容器已生成并尽量居中到滚动视口，再按实测位置精准锁定到收起框原位。
            PrepareSelectedItemForMeasurement(out _, centerInViewport: true);
            var measuredExpandedHeight = RefineExpandedHeightFromRealizedItems();
            var desiredOffset = MeasureAnchoredVerticalOffset(measuredExpandedHeight);
            if (Math.Abs(measuredExpandedHeight - currentExpandedHeight) > 0.5
                || Math.Abs(desiredOffset - currentPopupVerticalOffset) > 0.25)
            {
                ConfigurePlacementAndGeometry(measuredExpandedHeight, desiredOffset);
                popupListBox?.UpdateLayout();
                PrepareSelectedItemForMeasurement(out _, centerInViewport: true);
                var refinedOffset = MeasureAnchoredVerticalOffset(currentExpandedHeight);
                if (Math.Abs(refinedOffset - currentPopupVerticalOffset) > 0.25)
                    ConfigurePlacementAndGeometry(currentExpandedHeight, refinedOffset);
            }

            // 以 Popup 实际落定的屏幕坐标反推收起槽在浮层内的精准位置，消除 150% DPI 像素取整或屏幕边界微调导致的错位。
            SyncAnchorTopFromActualPopupScreenPosition();

            var collapsedShadowBottomOffset = -(currentExpandedHeight - (currentAnchorTopInPopup + currentCollapsedHeight));
            var collapsedListTranslate = CalculateCollapsedListTranslateFromContainer();
            var collapsedSideScale = CalculateShadowSideScale(currentCollapsedHeight, currentExpandedHeight);

            // 先精确落到收起态坐标，再让不透明浮层覆盖原框并启动展开动画（不隐藏底层 ToggleButton，避免双 HWND 交接闪白/闪空）。
            AlignPopupChevronToToggleButton();
            IsDropDownInteractive = false;
            StopAllMorphAnimations();
            ApplyMorphImmediateState(
                cardHeight: currentCollapsedHeight,
                cardTranslateY: currentAnchorTopInPopup,
                listClipHeight: Math.Max(1d, currentCollapsedHeight - 2d),
                listClipTranslateY: currentAnchorTopInPopup,
                viewportCounterTranslateY: -currentAnchorTopInPopup,
                shadowTopOffset: currentAnchorTopInPopup,
                shadowBottomOffset: collapsedShadowBottomOffset,
                shadowSideTranslateY: currentAnchorTopInPopup,
                listTranslate: collapsedListTranslate,
                sideScale: collapsedSideScale,
                shadowOpacity: 0,
                selectionOpacity: 0,
                chevronOpacity: 1,
                collapsedOverlayOpacity: 1,
                collapsedHoverOpacity: openedFromPointerHover ? 1d : 0d);

            popupSurface.Opacity = 1;
            popupSurface.IsHitTestVisible = true;

            AnimateToExpandedState(generation);
        }, DispatcherPriority.Loaded);
    }

    private void BeginCloseAnimation()
    {
        if (!IsPopupOpen)
            return;

        var generation = ++animationGeneration;
        IsDropDownClosing = true;
        IsDropDownInteractive = false;

        if (popupSurface is null || popupSurface.Opacity < 0.01 || popupMorphCard is null)
        {
            FinishClose(generation);
            return;
        }

        popupSurface.IsHitTestVisible = false;
        var isMeasured = PrepareSelectedItemForMeasurement(out var selectedItemWasVisible, centerInViewport: false);
        if (isMeasured && !selectedItemWasVisible)
            NormalizeSelectedItemCollapseStart();

        var targetShadowTopOffset = currentAnchorTopInPopup;
        var targetShadowBottomOffset = -(currentExpandedHeight - (currentAnchorTopInPopup + currentCollapsedHeight));
        var targetListTranslate = CalculateCollapsedListTranslateFromContainer();
        var targetSideScale = CalculateShadowSideScale(currentCollapsedHeight, currentExpandedHeight);
        var targetListClipHeight = Math.Max(1d, currentCollapsedHeight - 2d);

        var targetHoverOverlayOpacity = IsCursorOverControl() ? 1d : 0d;

        var isPanelAnimated = AnimateDouble(
            popupMorphCard,
            HeightProperty,
            currentCollapsedHeight,
            CloseDuration,
            CloseEasing,
            generation,
            () => BeginCloseHandoffFade(generation));

        AnimateDouble(popupMorphCardTranslate, TranslateTransform.YProperty, currentAnchorTopInPopup, CloseDuration, CloseEasing, generation);
        AnimateDouble(popupListClipHost, HeightProperty, targetListClipHeight, CloseDuration, CloseEasing, generation);
        AnimateDouble(popupListClipTranslate, TranslateTransform.YProperty, currentAnchorTopInPopup, CloseDuration, CloseEasing, generation);
        AnimateDouble(popupViewportCounterTranslate, TranslateTransform.YProperty, -currentAnchorTopInPopup, CloseDuration, CloseEasing, generation);
        AnimateDouble(popupListTranslate, TranslateTransform.YProperty, targetListTranslate, CloseDuration, CloseEasing, generation);
        AnimateDouble(popupShadowTopTranslate, TranslateTransform.YProperty, targetShadowTopOffset, CloseDuration, CloseEasing, generation);
        AnimateDouble(popupShadowBottomTranslate, TranslateTransform.YProperty, targetShadowBottomOffset, CloseDuration, CloseEasing, generation);
        AnimateDouble(popupShadowLeftScale, ScaleTransform.ScaleYProperty, targetSideScale, CloseDuration, CloseEasing, generation);
        AnimateDouble(popupShadowRightScale, ScaleTransform.ScaleYProperty, targetSideScale, CloseDuration, CloseEasing, generation);
        AnimateDouble(popupShadowLeftTranslate, TranslateTransform.YProperty, currentAnchorTopInPopup, CloseDuration, CloseEasing, generation);
        AnimateDouble(popupShadowRightTranslate, TranslateTransform.YProperty, currentAnchorTopInPopup, CloseDuration, CloseEasing, generation);
        AnimateDouble(popupShadowHost, OpacityProperty, 0d, CloseDuration, CloseEasing, generation);
        AnimateDouble(this, DropDownSelectionOpacityProperty, 0d, CloseDuration, CloseEasing, generation);
        AnimateDouble(popupChevron, OpacityProperty, 1d, CloseDuration, CloseEasing, generation);
        AnimateDouble(popupCollapsedSurfaceOverlay, OpacityProperty, 1d, CloseDuration, CloseEasing, generation);
        AnimateDouble(popupCollapsedHoverOverlay, OpacityProperty, targetHoverOverlayOpacity, CloseDuration, CloseEasing, generation);

        if (!isPanelAnimated)
            BeginCloseHandoffFade(generation);
    }

    private void BeginCloseHandoffFade(long generation)
    {
        if (generation != animationGeneration)
            return;

        // 此时 Popup 已缩回到与底层 ToggleButton 完全重合的收起尺寸，做一段极短的透明度溶出，
        // 避免不透明浮层色与半透明/悬停态 ToggleButton 在关闭瞬间产生颜色硬切。
        var isFading = AnimateDouble(
            popupSurface,
            OpacityProperty,
            0d,
            CloseHandoffFadeDuration,
            CloseEasing,
            generation,
            () => FinishClose(generation));
        if (!isFading)
            FinishClose(generation);
    }

    private void AnimateToExpandedState(long generation)
    {
        var expandedHeight = Math.Max(currentCollapsedHeight, currentExpandedHeight);
        var expandedListClipHeight = Math.Max(1d, expandedHeight - 2d);
        var isPanelAnimated = AnimateDouble(
            popupMorphCard,
            HeightProperty,
            expandedHeight,
            OpenDuration,
            OpenEasing,
            generation,
            () =>
            {
                if (generation == animationGeneration && IsDropDownOpen)
                    IsDropDownInteractive = true;
            });
        AnimateDouble(popupMorphCardTranslate, TranslateTransform.YProperty, 0d, OpenDuration, OpenEasing, generation);
        AnimateDouble(popupListClipHost, HeightProperty, expandedListClipHeight, OpenDuration, OpenEasing, generation);
        AnimateDouble(popupListClipTranslate, TranslateTransform.YProperty, 0d, OpenDuration, OpenEasing, generation);
        AnimateDouble(popupViewportCounterTranslate, TranslateTransform.YProperty, 0d, OpenDuration, OpenEasing, generation);
        AnimateDouble(popupListTranslate, TranslateTransform.YProperty, 0d, OpenDuration, OpenEasing, generation);
        AnimateDouble(popupShadowTopTranslate, TranslateTransform.YProperty, 0d, OpenDuration, OpenEasing, generation);
        AnimateDouble(popupShadowBottomTranslate, TranslateTransform.YProperty, 0d, OpenDuration, OpenEasing, generation);
        AnimateDouble(popupShadowLeftScale, ScaleTransform.ScaleYProperty, 1d, OpenDuration, OpenEasing, generation);
        AnimateDouble(popupShadowRightScale, ScaleTransform.ScaleYProperty, 1d, OpenDuration, OpenEasing, generation);
        AnimateDouble(popupShadowLeftTranslate, TranslateTransform.YProperty, 0d, OpenDuration, OpenEasing, generation);
        AnimateDouble(popupShadowRightTranslate, TranslateTransform.YProperty, 0d, OpenDuration, OpenEasing, generation);
        AnimateDouble(popupShadowHost, OpacityProperty, TargetPopupShadowOpacity, OpenDuration, OpenEasing, generation);
        AnimateDouble(this, DropDownSelectionOpacityProperty, 1d, OpenDuration, OpenEasing, generation);
        AnimateDouble(popupChevron, OpacityProperty, 0d, ChevronFadeOutDuration, OpenEasing, generation);
        AnimateDouble(popupCollapsedSurfaceOverlay, OpacityProperty, 0d, OverlayCrossFadeDuration, OpenEasing, generation);
        AnimateDouble(popupCollapsedHoverOverlay, OpacityProperty, 0d, OverlayCrossFadeDuration, OpenEasing, generation);

        if (!isPanelAnimated)
            IsDropDownInteractive = true;
    }

    private void FinishClose(long generation)
    {
        if (generation != animationGeneration)
            return;

        StopAllMorphAnimations();
        RestoreToggleButtonVisibility();
        if (popupSurface is not null)
        {
            popupSurface.Opacity = 0;
            popupSurface.IsHitTestVisible = false;
        }

        IsPopupOpen = false;
        IsDropDownClosing = false;
        IsDropDownInteractive = false;
        DeactivatePopupWheelIsolation();
        DetachPopupInputGuard();
        DetachHostWindowGuard();
    }

    private void ForceCloseImmediate()
    {
        animationGeneration++;
        StopAllMorphAnimations();
        RestoreToggleButtonVisibility();
        if (popupSurface is not null)
        {
            popupSurface.Opacity = 0;
            popupSurface.IsHitTestVisible = false;
        }

        IsDropDownClosing = false;
        IsDropDownInteractive = false;
        if (IsDropDownOpen)
            SetCurrentValue(IsDropDownOpenProperty, false);
        IsPopupOpen = false;
        DeactivatePopupWheelIsolation();
        DetachPopupInputGuard();
        DetachHostWindowGuard();
    }

    private void ConfigurePlacementAndGeometry(double desiredExpandedHeight, double desiredVerticalOffset)
    {
        var (workAreaTopDip, workAreaBottomDip) = GetCurrentMonitorWorkAreaVerticalDip();
        var controlTopDip = GetControlTopDip();
        var (verticalOffset, clampedHeight, anchorTop) = ResolveAnchoredPopupPlacement(
            controlTopDip,
            currentCollapsedHeight,
            desiredExpandedHeight,
            desiredVerticalOffset,
            workAreaTopDip,
            workAreaBottomDip);

        currentPopupVerticalOffset = verticalOffset;
        currentExpandedHeight = clampedHeight;
        currentAnchorTopInPopup = anchorTop;
        opensAbove = anchorTop > (clampedHeight - currentCollapsedHeight) / 2d;

        // 通过 TemplateBinding 同步 VerticalOffset，即使控件经历 Unloaded/Loaded 重载也不会丢偏移；
        // 同时保持 Placement=Relative 与 HorizontalOffset=0，对齐 PopupSurface 外框。
        PopupVerticalOffset = currentPopupVerticalOffset;
        if (popup is not null)
        {
            popup.Placement = PlacementMode.Relative;
            popup.HorizontalOffset = 0;
        }

        UpdatePopupGeometryLayout();
    }

    private double EstimateAnchoredVerticalOffset(double expandedHeight)
    {
        if (Items.Count <= 0 || SelectedIndex < 0)
            return -5d;

        var itemHeight = GetDropDownItemHeightEstimate();
        var totalContentHeight = Items.Count * itemHeight + PopupListVerticalPadding;
        double estimatedItemTop;
        if (totalContentHeight <= expandedHeight + 0.5)
        {
            estimatedItemTop = 5d + (SelectedIndex * itemHeight);
        }
        else
        {
            var viewportHeight = Math.Max(itemHeight, expandedHeight - PopupListVerticalPadding);
            var desiredScrollOffset = Math.Clamp(
                (SelectedIndex * itemHeight) - ((viewportHeight - itemHeight) / 2d),
                0d,
                Math.Max(0d, (Items.Count * itemHeight) - viewportHeight));
            estimatedItemTop = 5d + ((SelectedIndex * itemHeight) - desiredScrollOffset);
        }

        var collapsedSlotTop = (currentCollapsedHeight - itemHeight) / 2d;
        return collapsedSlotTop - estimatedItemTop;
    }

    private double MeasureAnchoredVerticalOffset(double expandedHeight)
    {
        if (SelectedItem is null
            || popupListBox is null
            || popupSurface is null
            || popupListTranslate is null
            || popupListBox.ItemContainerGenerator.ContainerFromItem(SelectedItem) is not FrameworkElement container)
        {
            return EstimateAnchoredVerticalOffset(expandedHeight);
        }

        try
        {
            var collapsedCenterY = TryMeasureCollapsedContentCenterY(out var measuredCenterY)
                ? measuredCenterY
                : currentCollapsedHeight / 2d;
            var itemContent = VisualTreeSearch.FindDescendant<ContentPresenter>(container, _ => true)
                ?? container;
            var currentItemCenterY = itemContent
                .TransformToAncestor(popupSurface)
                .Transform(new Point(0, itemContent.ActualHeight / 2d))
                .Y;
            var viewportCounterY = popupViewportCounterTranslate?.Y ?? 0d;
            var listClipY = popupListClipTranslate?.Y ?? 0d;
            var baseItemCenterY = currentItemCenterY - popupListTranslate.Y - viewportCounterY - listClipY;
            return collapsedCenterY - baseItemCenterY;
        }
        catch (InvalidOperationException)
        {
            return EstimateAnchoredVerticalOffset(expandedHeight);
        }
    }

    private void UpdatePopupGeometryLayout()
    {
        var width = currentPopupWidth > 0 ? currentPopupWidth : Math.Max(ActualWidth, 160d);
        var expandedHeight = Math.Max(currentCollapsedHeight, currentExpandedHeight);

        if (popupSurface is not null)
        {
            popupSurface.Width = width;
            popupSurface.Height = expandedHeight;
        }

        if (popupShadowHost is not null)
        {
            popupShadowHost.Width = width;
            popupShadowHost.Height = expandedHeight;
        }

        if (popupShadowLeftBar is not null)
            popupShadowLeftBar.RenderTransformOrigin = new Point(0, 0);
        if (popupShadowRightBar is not null)
            popupShadowRightBar.RenderTransformOrigin = new Point(1, 0);

        if (popupMorphCard is not null)
        {
            popupMorphCard.Width = width;
            popupMorphCard.VerticalAlignment = VerticalAlignment.Top;
            if (double.IsNaN(popupMorphCard.Height) || !IsPopupOpen)
                popupMorphCard.Height = expandedHeight;
        }

        var innerWidth = Math.Max(1d, width - 2d);
        var innerHeight = Math.Max(1d, expandedHeight - 2d);
        if (popupListClipHost is not null)
        {
            popupListClipHost.Width = innerWidth;
            popupListClipHost.HorizontalAlignment = HorizontalAlignment.Left;
            popupListClipHost.VerticalAlignment = VerticalAlignment.Top;
            if (double.IsNaN(popupListClipHost.Height) || !IsPopupOpen)
                popupListClipHost.Height = innerHeight;
        }

        if (popupViewport is not null)
        {
            popupViewport.Width = innerWidth;
            popupViewport.Height = innerHeight;
            popupViewport.VerticalAlignment = VerticalAlignment.Top;
        }

        if (popupChevronHost is not null)
        {
            popupChevronHost.Height = currentCollapsedHeight;
            popupChevronHost.VerticalAlignment = VerticalAlignment.Top;
        }

        if (popupChevronHostTranslate is not null)
            popupChevronHostTranslate.Y = currentAnchorTopInPopup;
    }

    private double EstimateExpandedHeight()
    {
        var maxHeight = GetEffectiveMaxDropDownHeight();
        if (Items.Count <= 0)
            return currentCollapsedHeight;

        var estimated = Items.Count * GetDropDownItemHeightEstimate() + PopupListVerticalPadding;
        return Math.Max(currentCollapsedHeight, Math.Min(estimated, maxHeight));
    }

    private double RefineExpandedHeightFromRealizedItems()
    {
        var maxHeight = GetEffectiveMaxDropDownHeight();
        if (Items.Count <= 0 || popupListBox is null)
            return currentExpandedHeight;

        double? measuredItemHeight = null;
        if (SelectedItem is not null
            && popupListBox.ItemContainerGenerator.ContainerFromItem(SelectedItem) is FrameworkElement selectedContainer
            && selectedContainer.ActualHeight > 0)
        {
            measuredItemHeight = selectedContainer.ActualHeight;
        }
        else if (popupListBox.ItemContainerGenerator.ContainerFromIndex(0) is FrameworkElement firstContainer
            && firstContainer.ActualHeight > 0)
        {
            measuredItemHeight = firstContainer.ActualHeight;
        }

        if (measuredItemHeight is null)
            return currentExpandedHeight;

        var desired = Items.Count * measuredItemHeight.Value + PopupListVerticalPadding;
        return Math.Max(currentCollapsedHeight, Math.Min(desired, maxHeight));
    }

    private double GetEffectiveMaxDropDownHeight() =>
        double.IsNaN(MaxDropDownHeight) || MaxDropDownHeight <= 0 ? 418d : MaxDropDownHeight;

    private double GetDropDownItemHeightEstimate()
    {
        if (popupListBox is not null
            && popupListBox.ItemContainerGenerator.ContainerFromIndex(0) is FrameworkElement container
            && container.ActualHeight > 0)
        {
            return container.ActualHeight;
        }

        return DefaultDropDownItemHeight;
    }

    private bool PrepareSelectedItemForMeasurement(out bool wasVisible, bool centerInViewport = false)
    {
        wasVisible = false;
        var selectedItem = SelectedItem;
        if (selectedItem is null || popupListBox is null)
            return false;

        popupListBox.ApplyTemplate();
        popupListBox.UpdateLayout();
        SmoothScrollBehavior.CancelAnimationFromDescendant(popupListBox);

        var container = popupListBox.ItemContainerGenerator.ContainerFromItem(selectedItem) as FrameworkElement;
        wasVisible = IsWithinScrollViewport(container);
        if (!wasVisible)
        {
            popupListBox.ScrollIntoView(selectedItem);
            popupListBox.UpdateLayout();
            container = popupListBox.ItemContainerGenerator.ContainerFromItem(selectedItem) as FrameworkElement;
        }

        if (centerInViewport
            && container is { ActualHeight: > 0 }
            && VisualTreeSearch.FindDescendant<ScrollViewer>(popupListBox, _ => true) is { ScrollableHeight: > 0, ViewportHeight: > 0 } scrollViewer)
        {
            try
            {
                var topInViewport = container
                    .TransformToAncestor(scrollViewer)
                    .Transform(new Point(0, 0))
                    .Y;
                var desiredTop = (scrollViewer.ViewportHeight - container.ActualHeight) / 2d;
                var delta = topInViewport - desiredTop;
                if (Math.Abs(delta) > 1d)
                {
                    var targetOffset = Math.Clamp(scrollViewer.VerticalOffset + delta, 0d, scrollViewer.ScrollableHeight);
                    if (Math.Abs(targetOffset - scrollViewer.VerticalOffset) > 1d)
                    {
                        scrollViewer.ScrollToVerticalOffset(targetOffset);
                        popupListBox.UpdateLayout();
                        container = popupListBox.ItemContainerGenerator.ContainerFromItem(selectedItem) as FrameworkElement;
                    }
                }
            }
            catch (InvalidOperationException)
            {
            }
        }

        return container is { ActualHeight: > 0 };
    }

    private bool IsWithinScrollViewport(FrameworkElement? container)
    {
        if (container is null
            || container.ActualHeight <= 0
            || popupListBox is null
            || VisualTreeSearch.FindDescendant<ScrollViewer>(popupListBox, _ => true) is not { ActualHeight: > 0 } scrollViewer)
        {
            return false;
        }

        try
        {
            var top = container
                .TransformToAncestor(scrollViewer)
                .Transform(new Point(0, 0))
                .Y;
            var bottom = top + container.ActualHeight;
            return bottom > 0 && top < scrollViewer.ActualHeight;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void NormalizeSelectedItemCollapseStart()
    {
        if (SelectedItem is null
            || popupListBox is null
            || popupViewport is null
            || popupListTranslate is null
            || popupListBox.ItemContainerGenerator.ContainerFromItem(SelectedItem) is not FrameworkElement container)
        {
            return;
        }

        try
        {
            var currentTop = container
                .TransformToAncestor(popupViewport)
                .Transform(new Point(0, 0))
                .Y;
            var itemHeight = container.ActualHeight > 0 ? container.ActualHeight : DefaultDropDownItemHeight;
            var anchorTop = Math.Clamp(
                currentAnchorTopInPopup,
                5d,
                Math.Max(5d, currentExpandedHeight - itemHeight - 5d));
            var currentTranslate = popupListTranslate.Y;
            var normalizedTranslate = currentTranslate + anchorTop - currentTop;

            popupListTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            popupListTranslate.Y = normalizedTranslate;
        }
        catch (InvalidOperationException)
        {
        }
    }

    private double CalculateCollapsedListTranslateFromContainer()
    {
        if (SelectedItem is null
            || popupListBox is null
            || popupViewport is null
            || popupListTranslate is null
            || popupListBox.ItemContainerGenerator.ContainerFromItem(SelectedItem) is not FrameworkElement container)
        {
            return 0d;
        }

        try
        {
            // 优先直接对齐收起态内容呈现器与列表项内容呈现器的垂直中心，消除不同 DPI 舍入带来的 1-2px 偏移。
            if (popupSurface is not null
                && TryMeasureCollapsedContentCenterY(out var collapsedContentCenterY))
            {
                var itemContent = VisualTreeSearch.FindDescendant<ContentPresenter>(container, _ => true)
                    ?? container;
                var currentItemCenterY = itemContent
                    .TransformToAncestor(popupSurface)
                    .Transform(new Point(0, itemContent.ActualHeight / 2d))
                    .Y;
                var viewportCounterY = popupViewportCounterTranslate?.Y ?? 0d;
                var listClipY = popupListClipTranslate?.Y ?? 0d;
                var baseItemCenterY = currentItemCenterY - popupListTranslate.Y - viewportCounterY - listClipY;
                var targetCenterYInPopup = currentAnchorTopInPopup + collapsedContentCenterY;
                return targetCenterYInPopup - baseItemCenterY;
            }

            var currentTop = container
                .TransformToAncestor(popupViewport)
                .Transform(new Point(0, 0))
                .Y;
            var baseTop = currentTop - popupListTranslate.Y;
            var itemHeight = container.ActualHeight > 0 ? container.ActualHeight : DefaultDropDownItemHeight;
            var innerCollapsedHeight = Math.Max(1d, currentCollapsedHeight - 2d);
            return CalculateCollapsedListTranslateForAnchor(
                currentAnchorTopInPopup,
                innerCollapsedHeight,
                baseTop,
                itemHeight);
        }
        catch (InvalidOperationException)
        {
            return 0d;
        }
    }

    private bool TryMeasureCollapsedContentCenterY(out double centerY)
    {
        centerY = 0d;
        FrameworkElement? anchorContent = selectionContentPresenter is { Visibility: Visibility.Visible, ActualHeight: > 0 }
            ? selectionContentPresenter
            : selectionTextBlock is { Visibility: Visibility.Visible, ActualHeight: > 0 }
                ? selectionTextBlock
                : null;
        if (anchorContent is null)
            return false;

        try
        {
            centerY = anchorContent
                .TransformToAncestor(this)
                .Transform(new Point(0, anchorContent.ActualHeight / 2d))
                .Y;
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void SyncAnchorTopFromActualPopupScreenPosition()
    {
        if (popupSurface is null
            || PresentationSource.FromVisual(this) is null
            || PresentationSource.FromVisual(popupSurface) is null)
        {
            return;
        }

        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1d;
            var controlTopPx = PointToScreen(new Point(0, 0)).Y;
            var popupSurfaceTopPx = popupSurface.PointToScreen(new Point(0, 0)).Y;
            var measuredAnchorTop = (controlTopPx - popupSurfaceTopPx) / scaleY;
            var maxAnchorTop = Math.Max(0d, currentExpandedHeight - currentCollapsedHeight);
            currentAnchorTopInPopup = Math.Clamp(measuredAnchorTop, 0d, maxAnchorTop);
            if (popupChevronHostTranslate is not null)
                popupChevronHostTranslate.Y = currentAnchorTopInPopup;
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void AlignPopupChevronToToggleButton()
    {
        if (popupChevron is null || popupChevronTranslate is null || popupSurface is null || toggleButton is null)
            return;

        popupChevronTranslate.X = 0d;
        popupChevronTranslate.Y = 0d;

        var toggleChevron = VisualTreeSearch.FindDescendant<FrameworkElement>(
            toggleButton,
            element => string.Equals(element.Name, "ToggleChevron", StringComparison.Ordinal));
        if (toggleChevron is null || toggleChevron.ActualHeight <= 0 || popupChevron.ActualHeight <= 0)
            return;

        try
        {
            var targetCenter = toggleChevron
                .TransformToAncestor(this)
                .Transform(new Point(toggleChevron.ActualWidth / 2d, toggleChevron.ActualHeight / 2d));
            var expectedPopupCenterY = currentAnchorTopInPopup + targetCenter.Y;
            var currentPopupCenter = popupChevron
                .TransformToAncestor(popupSurface)
                .Transform(new Point(popupChevron.ActualWidth / 2d, popupChevron.ActualHeight / 2d));

            popupChevronTranslate.X = targetCenter.X - currentPopupCenter.X;
            popupChevronTranslate.Y = expectedPopupCenterY - currentPopupCenter.Y;
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void ApplyMorphImmediateState(
        double cardHeight,
        double cardTranslateY,
        double listClipHeight,
        double listClipTranslateY,
        double viewportCounterTranslateY,
        double shadowTopOffset,
        double shadowBottomOffset,
        double shadowSideTranslateY,
        double listTranslate,
        double sideScale,
        double shadowOpacity,
        double selectionOpacity,
        double chevronOpacity,
        double collapsedOverlayOpacity,
        double collapsedHoverOpacity = 0d)
    {
        if (popupMorphCard is not null)
            popupMorphCard.Height = cardHeight;
        if (popupMorphCardTranslate is not null)
            popupMorphCardTranslate.Y = cardTranslateY;
        if (popupListClipHost is not null)
            popupListClipHost.Height = listClipHeight;
        if (popupListClipTranslate is not null)
            popupListClipTranslate.Y = listClipTranslateY;
        if (popupViewportCounterTranslate is not null)
            popupViewportCounterTranslate.Y = viewportCounterTranslateY;
        if (popupListTranslate is not null)
            popupListTranslate.Y = listTranslate;
        if (popupShadowTopTranslate is not null)
            popupShadowTopTranslate.Y = shadowTopOffset;
        if (popupShadowBottomTranslate is not null)
            popupShadowBottomTranslate.Y = shadowBottomOffset;
        if (popupShadowLeftScale is not null)
            popupShadowLeftScale.ScaleY = sideScale;
        if (popupShadowRightScale is not null)
            popupShadowRightScale.ScaleY = sideScale;
        if (popupShadowLeftTranslate is not null)
            popupShadowLeftTranslate.Y = shadowSideTranslateY;
        if (popupShadowRightTranslate is not null)
            popupShadowRightTranslate.Y = shadowSideTranslateY;
        if (popupShadowHost is not null)
            popupShadowHost.Opacity = shadowOpacity;
        DropDownSelectionOpacity = selectionOpacity;
        if (popupChevron is not null)
            popupChevron.Opacity = chevronOpacity;
        if (popupCollapsedSurfaceOverlay is not null)
            popupCollapsedSurfaceOverlay.Opacity = collapsedOverlayOpacity;
        if (popupCollapsedHoverOverlay is not null)
            popupCollapsedHoverOverlay.Opacity = collapsedHoverOpacity;
    }

    private void StopAllMorphAnimations()
    {
        StopAnimation(popupSurface, OpacityProperty);
        StopAnimation(popupMorphCard, HeightProperty);
        StopAnimation(popupMorphCardTranslate, TranslateTransform.YProperty);
        StopAnimation(popupListClipHost, HeightProperty);
        StopAnimation(popupListClipTranslate, TranslateTransform.YProperty);
        StopAnimation(popupViewportCounterTranslate, TranslateTransform.YProperty);
        StopAnimation(popupListTranslate, TranslateTransform.YProperty);
        StopAnimation(popupShadowTopTranslate, TranslateTransform.YProperty);
        StopAnimation(popupShadowBottomTranslate, TranslateTransform.YProperty);
        StopAnimation(popupShadowLeftScale, ScaleTransform.ScaleYProperty);
        StopAnimation(popupShadowRightScale, ScaleTransform.ScaleYProperty);
        StopAnimation(popupShadowLeftTranslate, TranslateTransform.YProperty);
        StopAnimation(popupShadowRightTranslate, TranslateTransform.YProperty);
        StopAnimation(popupShadowHost, OpacityProperty);
        StopAnimation(this, DropDownSelectionOpacityProperty);
        StopAnimation(popupChevron, OpacityProperty);
        StopAnimation(popupCollapsedSurfaceOverlay, OpacityProperty);
        StopAnimation(popupCollapsedHoverOverlay, OpacityProperty);
    }

    private static void StopAnimation(DependencyObject? target, DependencyProperty property)
    {
        if (target is IAnimatable animatable)
            animatable.BeginAnimation(property, null);
    }

    private bool AnimateDouble(
        DependencyObject? target,
        DependencyProperty property,
        double to,
        Duration duration,
        IEasingFunction easing,
        long generation,
        Action? onCompleted = null)
    {
        if (target is null)
            return false;

        if (target is not IAnimatable animatable)
        {
            target.SetValue(property, to);
            return false;
        }

        var from = GetCurrentDouble(target, property);
        animatable.BeginAnimation(property, null);
        target.SetValue(property, from);

        if (Math.Abs(from - to) < 0.1)
        {
            target.SetValue(property, to);
            return false;
        }

        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = duration,
            FillBehavior = FillBehavior.Stop,
            EasingFunction = easing
        };
        animation.Completed += (_, _) =>
        {
            if (generation != animationGeneration)
                return;

            animatable.BeginAnimation(property, null);
            target.SetValue(property, to);
            onCompleted?.Invoke();
        };

        animatable.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
        return true;
    }

    private static double GetCurrentDouble(DependencyObject target, DependencyProperty property)
    {
        var value = (double)target.GetValue(property);
        return double.IsNaN(value) ? 0d : value;
    }

    private void RestorePopupOpenVisualState()
    {
        if (popupSurface is null)
            return;

        var expandedHeight = Math.Max(currentCollapsedHeight, currentExpandedHeight);
        UpdatePopupGeometryLayout();
        StopAllMorphAnimations();
        ApplyMorphImmediateState(
            cardHeight: expandedHeight,
            cardTranslateY: 0,
            listClipHeight: Math.Max(1d, expandedHeight - 2d),
            listClipTranslateY: 0,
            viewportCounterTranslateY: 0,
            shadowTopOffset: 0,
            shadowBottomOffset: 0,
            shadowSideTranslateY: 0,
            listTranslate: 0,
            sideScale: 1,
            shadowOpacity: TargetPopupShadowOpacity,
            selectionOpacity: 1,
            chevronOpacity: 0,
            collapsedOverlayOpacity: 0);
        popupSurface.Opacity = 1;
        popupSurface.IsHitTestVisible = true;
        IsDropDownInteractive = true;
    }

    private void RestoreToggleButtonVisibility()
    {
        if (toggleButton is not null)
            toggleButton.ClearValue(OpacityProperty);
    }

    private double GetControlTopDip()
    {
        try
        {
            var topLeftPixels = PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(this);
            var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1d;
            return topLeftPixels.Y / scaleY;
        }
        catch (InvalidOperationException)
        {
            return 0d;
        }
    }

    private (double TopDip, double BottomDip) GetCurrentMonitorWorkAreaVerticalDip()
    {
        try
        {
            var topLeftPixels = PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(this);
            var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1d;
            var monitor = MonitorFromPoint(
                new CursorPoint { X = (int)Math.Round(topLeftPixels.X), Y = (int)Math.Round(topLeftPixels.Y) },
                MonitorDefaultToNearest);
            if (monitor != IntPtr.Zero)
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (GetMonitorInfo(monitor, ref info))
                    return (info.WorkArea.Top / scaleY, info.WorkArea.Bottom / scaleY);
            }
        }
        catch (InvalidOperationException)
        {
        }

        return (SystemParameters.WorkArea.Top, SystemParameters.WorkArea.Bottom);
    }

    private void ClearPopupVisualReferences()
    {
        popupSurface = null;
        popupShadowHost = null;
        popupShadowLeftBar = null;
        popupShadowRightBar = null;
        popupShadowLeftScale = null;
        popupShadowRightScale = null;
        popupShadowLeftTranslate = null;
        popupShadowRightTranslate = null;
        popupShadowTopTranslate = null;
        popupShadowBottomTranslate = null;
        popupMorphCard = null;
        popupMorphCardTranslate = null;
        popupListClipHost = null;
        popupListClipTranslate = null;
        popupCollapsedSurfaceOverlay = null;
        popupCollapsedHoverOverlay = null;
        popupViewport = null;
        popupViewportCounterTranslate = null;
        popupListBox = null;
        popupListTranslate = null;
        popupChevronHost = null;
        popupChevronHostTranslate = null;
        popupChevron = null;
        popupChevronTranslate = null;
    }

    private void ResolvePopupContentParts()
    {
        if (Template is null)
            return;

        toggleButton ??= Template.FindName("ToggleButton", this) as ToggleButton;
        selectionTextBlock ??= Template.FindName("SelectionTextBlock", this) as TextBlock;
        selectionContentPresenter ??= Template.FindName("SelectionContentPresenter", this) as ContentPresenter;

        if (popup is null)
        {
            popup = Template.FindName("PART_Popup", this) as Popup;
            AttachPopup();
        }

        if (popupSurface is null)
        {
            popupSurface = Template.FindName("PopupSurface", this) as FrameworkElement;
            AttachPopupSurface();
        }

        popupShadowHost ??= Template.FindName("PopupShadowHost", this) as FrameworkElement;
        popupShadowLeftBar ??= Template.FindName("PopupShadowLeftBar", this) as FrameworkElement;
        popupShadowRightBar ??= Template.FindName("PopupShadowRightBar", this) as FrameworkElement;
        popupShadowLeftScale ??= Template.FindName("PopupShadowLeftScale", this) as ScaleTransform;
        popupShadowRightScale ??= Template.FindName("PopupShadowRightScale", this) as ScaleTransform;
        popupShadowLeftTranslate ??= Template.FindName("PopupShadowLeftTranslate", this) as TranslateTransform;
        popupShadowRightTranslate ??= Template.FindName("PopupShadowRightTranslate", this) as TranslateTransform;
        popupShadowTopTranslate ??= Template.FindName("PopupShadowTopTranslate", this) as TranslateTransform;
        popupShadowBottomTranslate ??= Template.FindName("PopupShadowBottomTranslate", this) as TranslateTransform;
        popupMorphCard ??= Template.FindName("PopupMorphCard", this) as FrameworkElement;
        popupMorphCardTranslate ??= Template.FindName("PopupMorphCardTranslate", this) as TranslateTransform;
        popupListClipHost ??= Template.FindName("PopupListClipHost", this) as FrameworkElement;
        popupListClipTranslate ??= Template.FindName("PopupListClipTranslate", this) as TranslateTransform;
        popupCollapsedSurfaceOverlay ??= Template.FindName("PopupCollapsedSurfaceOverlay", this) as FrameworkElement;
        popupCollapsedHoverOverlay ??= Template.FindName("PopupCollapsedHoverOverlay", this) as FrameworkElement;
        popupViewport ??= Template.FindName("PopupViewport", this) as FrameworkElement;
        popupViewportCounterTranslate ??= Template.FindName("PopupViewportCounterTranslate", this) as TranslateTransform;
        popupListTranslate ??= Template.FindName("PopupListTranslate", this) as TranslateTransform;
        popupChevronHost ??= Template.FindName("PopupChevronHost", this) as FrameworkElement;
        popupChevronHostTranslate ??= Template.FindName("PopupChevronHostTranslate", this) as TranslateTransform;
        popupChevron ??= Template.FindName("PopupChevron", this) as FrameworkElement;
        popupChevronTranslate ??= Template.FindName("PopupChevronTranslate", this) as TranslateTransform;

        if (popupListBox is null)
        {
            popupListBox = Template.FindName("PART_DropDownList", this) as ListBox;
            AttachPopupListBox();
        }
    }

    private void AttachPopupListBox()
    {
        if (popupListBox is null)
            return;

        popupListBox.SelectionChanged += PopupListBox_SelectionChanged;
        popupListBox.PreviewMouseLeftButtonDown += PopupListBox_PreviewMouseLeftButtonDown;
        popupListBox.PreviewMouseLeftButtonUp += PopupListBox_PreviewMouseLeftButtonUp;
        popupListBox.PreviewKeyDown += PopupListBox_PreviewKeyDown;
        popupListBox.PreviewMouseWheel += PopupDropDown_PreviewMouseWheel;
    }

    private void AttachPopupSurface()
    {
        if (popupSurface is null)
            return;

        popupSurface.Loaded += PopupSurface_Loaded;
        popupSurface.PreviewMouseWheel += PopupDropDown_PreviewMouseWheel;
    }

    private void DetachPopupListBox()
    {
        if (popupListBox is null)
            return;

        popupListBox.SelectionChanged -= PopupListBox_SelectionChanged;
        popupListBox.PreviewMouseLeftButtonDown -= PopupListBox_PreviewMouseLeftButtonDown;
        popupListBox.PreviewMouseLeftButtonUp -= PopupListBox_PreviewMouseLeftButtonUp;
        popupListBox.PreviewKeyDown -= PopupListBox_PreviewKeyDown;
        popupListBox.PreviewMouseWheel -= PopupDropDown_PreviewMouseWheel;
        popupListBox = null;
    }

    private void PopupListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 模板卸载或 ItemsSource 清理只会移除选择；这种瞬时 null 不能反向清空业务选择。
        var selectedItem = e.AddedItems.Cast<object?>().FirstOrDefault(item => item is not null);
        if (selectedItem is null)
            return;

        SetCurrentValue(SelectedItemProperty, selectedItem);
    }

    private void AnimatedComboBox_Loaded(object sender, RoutedEventArgs e)
    {
        AttachDropDownDescriptor();
        ResolvePopupContentParts();
    }

    private void AnimatedComboBox_Unloaded(object sender, RoutedEventArgs e)
    {
        animationGeneration++;
        StopAllMorphAnimations();
        RestoreToggleButtonVisibility();
        DetachPopupListBox();
        DetachPopupSurface();
        DeactivatePopupWheelIsolation();
        DetachPopupInputGuard();
        DetachHostWindowGuard();
        DetachPopup();
        DetachDropDownDescriptor();
    }

    private void AttachHostWindowGuard()
    {
        var window = Window.GetWindow(this);
        if (window is null || ReferenceEquals(attachedHostWindow, window))
            return;

        DetachHostWindowGuard();
        attachedHostWindow = window;
        attachedHostWindow.LocationChanged += HostWindow_GeometryOrActivationChanged;
        attachedHostWindow.SizeChanged += HostWindow_GeometryOrActivationChanged;
        attachedHostWindow.Deactivated += HostWindow_GeometryOrActivationChanged;
    }

    private void DetachHostWindowGuard()
    {
        if (attachedHostWindow is null)
            return;

        attachedHostWindow.LocationChanged -= HostWindow_GeometryOrActivationChanged;
        attachedHostWindow.SizeChanged -= HostWindow_GeometryOrActivationChanged;
        attachedHostWindow.Deactivated -= HostWindow_GeometryOrActivationChanged;
        attachedHostWindow = null;
    }

    private void HostWindow_GeometryOrActivationChanged(object? sender, EventArgs e)
    {
        if (IsPopupOpen || IsDropDownOpen)
            ForceCloseImmediate();
    }

    private void AttachDropDownDescriptor()
    {
        if (isDropDownDescriptorAttached)
            return;

        dropDownDescriptor.AddValueChanged(this, OnDropDownOpenChanged);
        isDropDownDescriptorAttached = true;
    }

    private void DetachDropDownDescriptor()
    {
        if (!isDropDownDescriptorAttached)
            return;

        dropDownDescriptor.RemoveValueChanged(this, OnDropDownOpenChanged);
        isDropDownDescriptorAttached = false;
    }

    private void DetachPopupSurface()
    {
        if (popupSurface is null)
            return;

        popupSurface.Loaded -= PopupSurface_Loaded;
        popupSurface.PreviewMouseWheel -= PopupDropDown_PreviewMouseWheel;
        popupSurface = null;
    }

    private void PopupSurface_Loaded(object sender, RoutedEventArgs e)
    {
        if (IsPopupOpen && IsDropDownOpen)
            ScheduleMorphOpenAnimation(animationGeneration);
    }

    private void AttachPopup()
    {
        if (popup is null)
            return;

        popup.Opened += Popup_Opened;
        popup.Closed += Popup_Closed;
    }

    private void DetachPopup()
    {
        if (popup is null)
            return;

        popup.Opened -= Popup_Opened;
        popup.Closed -= Popup_Closed;
        DetachPopupInputGuard();
        popup = null;
    }

    private void Popup_Opened(object? sender, EventArgs e)
    {
        ResolvePopupContentParts();
        AttachPopupInputGuard();
        popupListBox?.Focus();
    }

    private void Popup_Closed(object? sender, EventArgs e)
    {
        StopPopupScrollAnimation();
        RestoreToggleButtonVisibility();
        DeactivatePopupWheelIsolation();
        DetachPopupInputGuard();
        DetachHostWindowGuard();
    }

    private void PopupListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsDropDownOpen || sender is not ListBox listBox || e.OriginalSource is not DependencyObject source)
            return;

        if (ItemsControl.ContainerFromElement(listBox, source) is ListBoxItem { IsEnabled: true })
            hasPointerPressedInsideList = true;
    }

    private void PopupListBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // 只响应在列表内按下的点击，避免 ToggleButton ClickMode=Press 展开后同一次抬手立即把菜单关掉。
        if (!IsDropDownOpen || !hasPointerPressedInsideList || sender is not ListBox listBox || e.OriginalSource is not DependencyObject source)
            return;

        if (ItemsControl.ContainerFromElement(listBox, source) is ListBoxItem { IsEnabled: true })
        {
            hasPointerPressedInsideList = false;
            IsDropDownOpen = false;
        }
    }

    private void PopupListBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!IsDropDownOpen)
            return;

        if (e.Key is Key.Enter or Key.Space or Key.Escape)
        {
            IsDropDownOpen = false;
            e.Handled = true;
        }
    }

    private void PopupDropDown_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        ProcessOpenPopupMouseWheel(e, cursorOverPopup: true);
    }

    private void InputManager_PreProcessInput(object sender, PreProcessInputEventArgs e)
    {
        if (e.StagingItem.Input is not MouseWheelEventArgs mouseWheel
            || mouseWheel.RoutedEvent != Mouse.PreviewMouseWheelEvent)
        {
            return;
        }

        ProcessOpenPopupMouseWheel(mouseWheel, IsCursorOverPopupSurface());
    }

    internal bool ProcessOpenPopupMouseWheel(MouseWheelEventArgs e, bool cursorOverPopup)
    {
        if (!IsPopupOpen)
            return false;

        e.Handled = true;
        if (cursorOverPopup)
            ScrollPopupList(e);
        return true;
    }

    private void ScrollPopupList(MouseWheelEventArgs e)
    {
        if (popupListBox is not { } listBox)
            return;

        listBox.ApplyTemplate();
        listBox.UpdateLayout();
        SmoothScrollBehavior.HandleMouseWheelFromDescendant(listBox, e, handleWhenUnavailable: true);
    }

    internal void AttachPopupInputGuard()
    {
        var inputManager = InputManager.Current;
        if (ReferenceEquals(popupInputManager, inputManager))
            return;

        DetachPopupInputGuard();
        popupInputManager = inputManager;
        popupInputManager.PreProcessInput += InputManager_PreProcessInput;
    }

    internal void DetachPopupInputGuard()
    {
        if (popupInputManager is null)
            return;

        popupInputManager.PreProcessInput -= InputManager_PreProcessInput;
        popupInputManager = null;
    }

    internal void ActivatePopupWheelIsolation()
    {
        var state = PopupWheelIsolationStates.GetOrCreateValue(Dispatcher);
        state.ActiveComboBox = new WeakReference<AnimatedComboBox>(this);
    }

    internal void DeactivatePopupWheelIsolation()
    {
        if (!PopupWheelIsolationStates.TryGetValue(Dispatcher, out var state)
            || state.ActiveComboBox is not { } activeReference
            || !activeReference.TryGetTarget(out var activeComboBox)
            || !ReferenceEquals(activeComboBox, this))
        {
            return;
        }

        state.ActiveComboBox = null;
    }

    private static void ScrollViewer_PreviewMouseWheelIsolation(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer scrollViewer
            || !PopupWheelIsolationStates.TryGetValue(scrollViewer.Dispatcher, out var state)
            || state.ActiveComboBox is not { } activeReference
            || !activeReference.TryGetTarget(out var activeComboBox))
        {
            return;
        }

        if (!activeComboBox.IsPopupOpen)
        {
            state.ActiveComboBox = null;
            return;
        }

        if (!activeComboBox.IsPopupScrollViewer(scrollViewer))
            e.Handled = true;
    }

    private bool IsPopupScrollViewer(DependencyObject scrollViewer)
    {
        if (popupListBox is null)
            return false;

        for (DependencyObject? current = scrollViewer; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, popupListBox))
                return true;
        }

        return false;
    }

    private bool IsCursorOverControl()
    {
        if (!IsLoaded || ActualWidth <= 0 || ActualHeight <= 0 || !GetCursorPos(out var cursor))
            return false;

        try
        {
            var point = PointFromScreen(new Point(cursor.X, cursor.Y));
            return point.X >= 0
                && point.Y >= 0
                && point.X <= ActualWidth
                && point.Y <= ActualHeight;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private bool IsCursorOverPopupSurface()
    {
        if (popupSurface is null || !GetCursorPos(out var cursor))
            return false;

        var point = popupSurface.PointFromScreen(new Point(cursor.X, cursor.Y));
        return point.X >= 0
            && point.Y >= 0
            && point.X <= popupSurface.ActualWidth
            && point.Y <= popupSurface.ActualHeight;
    }

    private void UpdateSelectionPresenterMode()
    {
        if (selectionTextBlock is null || selectionContentPresenter is null)
            return;

        var useSelectionTemplate = SelectionItemTemplate is not null || SelectionItemTemplateSelector is not null;
        selectionTextBlock.Visibility = useSelectionTemplate ? Visibility.Collapsed : Visibility.Visible;
        selectionContentPresenter.Visibility = useSelectionTemplate ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StopPopupScrollAnimation()
    {
        if (popupListBox is null)
            return;

        popupListBox.ApplyTemplate();
        popupListBox.UpdateLayout();
        SmoothScrollBehavior.CancelAnimationFromDescendant(popupListBox);
    }

    private const uint MonitorDefaultToNearest = 2;

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(CursorPoint point, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo monitorInfo);

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect WorkArea;
        public uint Flags;
    }

    private sealed class PopupWheelIsolationState
    {
        public WeakReference<AnimatedComboBox>? ActiveComboBox { get; set; }
    }
}
