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
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Launcher.App.Controls;
using Launcher.App.Diagnostics;

namespace Launcher.App.Services;

/// <summary>
/// 协调单层详情内容在原地切换数据时的左右滑动过渡：
/// 切换前将离开视图定格为快照层滑出，切换后将真实内容层从对侧滑入。
/// </summary>
public sealed class SnapshotSlideTransitionCoordinator
{
    private readonly FrameworkElement loadedElement;
    private readonly FrameworkElement contentHost;
    private readonly FrameworkElement contentLayer;
    private readonly Image outgoingSnapshotLayer;
    private readonly Func<FrameworkElement, ImageSource?> snapshotFactory;
    private readonly TransitionRenderCacheFactory renderCacheFactory;
    private PendingTransition? pendingTransition;
    private int transitionToken;
    private bool hasEnteredTransitionGate;
    private IDisposable? blurRefreshLease;
    private TransitionRenderCacheScope? renderCacheScope;
    private UiInteractionScope? interactionScope;

    public SnapshotSlideTransitionCoordinator(
        FrameworkElement loadedElement,
        FrameworkElement contentHost,
        FrameworkElement contentLayer,
        Image outgoingSnapshotLayer)
        : this(
            loadedElement,
            contentHost,
            contentLayer,
            outgoingSnapshotLayer,
            CaptureElementSnapshot,
            TransitionRenderCacheScope.TryAcquire)
    {
    }

    internal SnapshotSlideTransitionCoordinator(
        FrameworkElement loadedElement,
        FrameworkElement contentHost,
        FrameworkElement contentLayer,
        Image outgoingSnapshotLayer,
        Func<FrameworkElement, ImageSource?> snapshotFactory,
        TransitionRenderCacheFactory renderCacheFactory)
    {
        this.loadedElement = loadedElement;
        this.contentHost = contentHost;
        this.contentLayer = contentLayer;
        this.outgoingSnapshotLayer = outgoingSnapshotLayer;
        this.snapshotFactory = snapshotFactory;
        this.renderCacheFactory = renderCacheFactory;
        loadedElement.Unloaded += LoadedElement_Unloaded;
    }

    /// <summary>
    /// 在内容数据源被替换前捕获当前可见画面的快照，供紧随其后的 <see cref="CommitTransition"/> 滑出。
    /// </summary>
    public void PrepareTransition(bool isForward)
    {
        // 若上一次过渡尚未结束，先归位再截图，确保滑出快照始终从正中、完全不透明的状态出发。
        Reset();

        if (!loadedElement.IsLoaded
            || !loadedElement.IsVisible
            || contentHost.ActualWidth <= 0d
            || contentLayer.ActualWidth <= 0d
            || contentLayer.ActualHeight <= 0d)
        {
            return;
        }

        var snapshot = snapshotFactory(contentLayer);
        if (snapshot is null)
            return;

        pendingTransition = new PendingTransition(
            snapshot,
            contentLayer.ActualWidth,
            contentLayer.ActualHeight,
            isForward);
    }

    /// <summary>
    /// 在新内容数据已绑定后启动与 <see cref="SlidingContentTransitionCoordinator"/> 一致的双向滑动过渡。
    /// </summary>
    public void CommitTransition()
    {
        var pending = pendingTransition;
        pendingTransition = null;

        if (pending is null
            || !loadedElement.IsLoaded
            || !loadedElement.IsVisible
            || contentHost.ActualWidth <= 0d)
        {
            Reset();
            return;
        }

        ReleaseTransitionResources(requestFinalRefresh: true);

        var direction = pending.IsForward ? 1 : -1;
        var width = Math.Max(contentHost.ActualWidth, 1d);
        var token = ++transitionToken;

        var outgoingTranslate = EnsureTranslateTransform(outgoingSnapshotLayer);
        var contentTranslate = EnsureTranslateTransform(contentLayer);

        outgoingSnapshotLayer.BeginAnimation(UIElement.OpacityProperty, null);
        outgoingSnapshotLayer.Source = pending.Snapshot;
        outgoingSnapshotLayer.Width = pending.Width;
        outgoingSnapshotLayer.Height = pending.Height;
        outgoingSnapshotLayer.Visibility = Visibility.Visible;
        outgoingSnapshotLayer.Opacity = 1d;
        outgoingTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        outgoingTranslate.X = 0d;

        contentLayer.BeginAnimation(UIElement.OpacityProperty, null);
        contentLayer.Visibility = Visibility.Visible;
        contentLayer.Opacity = 0d;
        contentTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        contentTranslate.X = width * direction;

        if (BackdropBlurRefreshCoordinator.HasActiveImageBackdropBlur(contentLayer))
        {
            blurRefreshLease = BackdropBlurRefreshCoordinator.BeginContinuousRefresh(contentLayer);
        }
        else
        {
            renderCacheScope = renderCacheFactory(
                $"SnapshotSlide:{loadedElement.GetType().Name}",
                [contentLayer]);
            if (TransitionRenderCacheScope.RequiresContinuousRefreshFallback(
                    renderCacheScope.FallbackReason))
            {
                blurRefreshLease = BackdropBlurRefreshCoordinator.BeginContinuousRefresh(contentLayer);
            }
        }

        EnterTransitionGate();

        interactionScope = UiPerformanceLog.BeginInteraction(
            "LayerTransition",
            loadedElement.GetType().Name,
            loadedElement);
        interactionScope.RenderPath = UiRenderPaths.Resolve(
            renderCacheScope?.IsActive is true,
            blurRefreshLease is not null);

        var outgoingSlide = CreateTransitionAnimation(0d, -width * direction);
        var contentSlide = CreateTransitionAnimation(width * direction, 0d);
        var outgoingFade = CreateTransitionAnimation(1d, 0d);
        var contentFade = CreateTransitionAnimation(0d, 1d);

        contentSlide.Completed += (_, _) =>
        {
            if (token != transitionToken)
                return;

            ResetOutgoingSnapshotLayer();
            ResetContentLayer();
            ReleaseTransitionResources(requestFinalRefresh: true);
        };

        outgoingSnapshotLayer.BeginAnimation(UIElement.OpacityProperty, outgoingFade, HandoffBehavior.SnapshotAndReplace);
        contentLayer.BeginAnimation(UIElement.OpacityProperty, contentFade, HandoffBehavior.SnapshotAndReplace);
        outgoingTranslate.BeginAnimation(TranslateTransform.XProperty, outgoingSlide, HandoffBehavior.SnapshotAndReplace);
        contentTranslate.BeginAnimation(TranslateTransform.XProperty, contentSlide, HandoffBehavior.SnapshotAndReplace);
    }

    public void Reset()
    {
        ResetCore(requestFinalRefresh: true);
    }

    private void ResetCore(bool requestFinalRefresh)
    {
        pendingTransition = null;
        transitionToken++;
        ResetOutgoingSnapshotLayer();
        ResetContentLayer();
        ReleaseTransitionResources(requestFinalRefresh);
    }

    private void LoadedElement_Unloaded(object sender, RoutedEventArgs e)
    {
        ResetCore(requestFinalRefresh: false);
    }

    private void ResetContentLayer()
    {
        contentLayer.BeginAnimation(UIElement.OpacityProperty, null);
        var translate = EnsureTranslateTransform(contentLayer);
        translate.BeginAnimation(TranslateTransform.XProperty, null);
        translate.X = 0d;
        contentLayer.Opacity = 1d;
        contentLayer.Visibility = Visibility.Visible;
    }

    private void ResetOutgoingSnapshotLayer()
    {
        outgoingSnapshotLayer.BeginAnimation(UIElement.OpacityProperty, null);
        var translate = EnsureTranslateTransform(outgoingSnapshotLayer);
        translate.BeginAnimation(TranslateTransform.XProperty, null);
        translate.X = 0d;
        outgoingSnapshotLayer.Opacity = 0d;
        outgoingSnapshotLayer.Visibility = Visibility.Collapsed;
        outgoingSnapshotLayer.Source = null;
        outgoingSnapshotLayer.Width = double.NaN;
        outgoingSnapshotLayer.Height = double.NaN;
    }

    private void EnterTransitionGate()
    {
        if (hasEnteredTransitionGate)
            return;

        hasEnteredTransitionGate = true;
        UiTransitionGate.Enter();
    }

    private void ExitTransitionGate()
    {
        if (!hasEnteredTransitionGate)
            return;

        hasEnteredTransitionGate = false;
        UiTransitionGate.Exit();
    }

    private void ReleaseTransitionResources(bool requestFinalRefresh)
    {
        ExitTransitionGate();
        interactionScope?.Dispose();
        interactionScope = null;
        blurRefreshLease?.Dispose();
        blurRefreshLease = null;
        var usedRenderCache = renderCacheScope?.IsActive is true;
        renderCacheScope?.Dispose();
        renderCacheScope = null;

        if (requestFinalRefresh && usedRenderCache)
            BackdropBlurRefreshCoordinator.RequestScopeRefresh(contentLayer);
    }

    private static DoubleAnimation CreateTransitionAnimation(double from, double to)
    {
        return new DoubleAnimation(from, to, SlidingContentTransitionCoordinator.StepTransitionDuration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
    }

    private static TranslateTransform EnsureTranslateTransform(FrameworkElement layer)
    {
        if (layer.RenderTransform is TranslateTransform translate)
            return translate;

        if (layer.RenderTransform is TransformGroup group)
        {
            var existing = group.Children.OfType<TranslateTransform>().FirstOrDefault();
            if (existing is not null)
                return existing;

            var appended = new TranslateTransform();
            group.Children.Add(appended);
            return appended;
        }

        var created = new TranslateTransform();
        if (layer.RenderTransform is not null && layer.RenderTransform != Transform.Identity)
        {
            var transformGroup = new TransformGroup();
            transformGroup.Children.Add(layer.RenderTransform);
            transformGroup.Children.Add(created);
            layer.RenderTransform = transformGroup;
            return created;
        }

        layer.RenderTransform = created;
        return created;
    }

    private static ImageSource? CaptureElementSnapshot(FrameworkElement element)
    {
        var width = element.ActualWidth;
        var height = element.ActualHeight;
        if (width <= 0d || height <= 0d || double.IsNaN(width) || double.IsNaN(height))
            return null;

        try
        {
            var dpi = VisualTreeHelper.GetDpi(element);
            var scaleX = dpi.DpiScaleX > 0d ? dpi.DpiScaleX : 1d;
            var scaleY = dpi.DpiScaleY > 0d ? dpi.DpiScaleY : 1d;
            var pixelWidth = Math.Max(1, (int)Math.Ceiling(width * scaleX));
            var pixelHeight = Math.Max(1, (int)Math.Ceiling(height * scaleY));

            var maxTextureSize = RenderCapability.MaxHardwareTextureSize;
            if (maxTextureSize.Width > 0d && maxTextureSize.Height > 0d
                && (pixelWidth > maxTextureSize.Width || pixelHeight > maxTextureSize.Height))
            {
                return null;
            }

            var bitmap = new RenderTargetBitmap(
                pixelWidth,
                pixelHeight,
                96d * scaleX,
                96d * scaleY,
                PixelFormats.Pbgra32);

            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                // 显式指定绝对 Viewbox，避免子元素阴影外扩导致 VisualBrush 偏移而产生首帧跳动。
                var brush = new VisualBrush(element)
                {
                    Stretch = Stretch.None,
                    AlignmentX = AlignmentX.Left,
                    AlignmentY = AlignmentY.Top,
                    Viewbox = new Rect(0d, 0d, width, height),
                    ViewboxUnits = BrushMappingMode.Absolute
                };
                context.DrawRectangle(brush, null, new Rect(0d, 0d, width, height));
            }

            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private sealed record PendingTransition(
        ImageSource Snapshot,
        double Width,
        double Height,
        bool IsForward);
}
