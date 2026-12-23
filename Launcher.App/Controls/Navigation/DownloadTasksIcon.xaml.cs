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

namespace Launcher.App.Controls;

public partial class DownloadTasksIcon : UserControl
{
    private const double ArrowCycleDistance = 28d;
    private const double InactiveLidOpacity = 0.28d;
    // 箱体路径周长 = 116 + 5*pi ≈ 131.707963；StrokeDashArray 单位为 StrokeThickness (4) 的倍数。
    private const double BoxPerimeterInStrokeUnits = (116d + 5d * Math.PI) / 4d;
    private static readonly TimeSpan MoveDuration = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan CycleDuration = TimeSpan.FromMilliseconds(1250);
    private static readonly TimeSpan ProgressTransitionDuration = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan CompletionTransitionDuration = TimeSpan.FromMilliseconds(280);

    public static readonly DependencyProperty IsAnimatingProperty =
        DependencyProperty.Register(
            nameof(IsAnimating),
            typeof(bool),
            typeof(DownloadTasksIcon),
            new PropertyMetadata(false, OnIsAnimatingChanged));

    public static readonly DependencyProperty ProgressProperty =
        DependencyProperty.Register(
            nameof(Progress),
            typeof(double),
            typeof(DownloadTasksIcon),
            new PropertyMetadata(0d, OnProgressChanged));

    private static readonly DependencyProperty DisplayedProgressProperty =
        DependencyProperty.Register(
            "DisplayedProgress",
            typeof(double),
            typeof(DownloadTasksIcon),
            new PropertyMetadata(100d, OnDisplayedProgressChanged));

    private bool isCycleRunning;
    private bool wasAnimating;
    private int animationGeneration;

    public DownloadTasksIcon()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateState(fromLoad: true);
        Unloaded += (_, _) => StopImmediately();
        IsVisibleChanged += (_, _) => UpdateState(fromLoad: false);
        ApplyProgressStroke(100d);
    }

    public bool IsAnimating
    {
        get => (bool)GetValue(IsAnimatingProperty);
        set => SetValue(IsAnimatingProperty, value);
    }

    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    private double DisplayedProgress
    {
        get => (double)GetValue(DisplayedProgressProperty);
        set => SetValue(DisplayedProgressProperty, value);
    }

    private bool ShouldRunAnimation => IsAnimating && IsLoaded && IsVisible;

    private static void OnIsAnimatingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((DownloadTasksIcon)d).UpdateState(fromLoad: false);
    }

    private static void OnProgressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var icon = (DownloadTasksIcon)d;
        if (!icon.ShouldRunAnimation)
            return;

        icon.AnimateDisplayedProgress(ClampProgress((double)e.NewValue), ProgressTransitionDuration);
    }

    private static void OnDisplayedProgressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((DownloadTasksIcon)d).ApplyProgressStroke((double)e.NewValue);
    }

    private static double ClampProgress(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return 0d;

        return Math.Clamp(value, 0d, 100d);
    }

    private void UpdateState(bool fromLoad)
    {
        if (!IsLoaded || !IsVisible)
        {
            StopImmediately();
            return;
        }

        var isActive = ShouldRunAnimation;
        if (isActive)
        {
            if (!wasAnimating || fromLoad)
            {
                wasAnimating = true;
                SetDisplayedProgressImmediate(ClampProgress(Progress));
                AnimateLidOpacity(InactiveLidOpacity, TimeSpan.FromMilliseconds(180));
            }

            if (!isCycleRunning)
                StartNextCycle();

            return;
        }

        if (wasAnimating)
        {
            wasAnimating = false;
            AnimateDisplayedProgress(100d, CompletionTransitionDuration);
            AnimateLidOpacity(1d, CompletionTransitionDuration);
            return;
        }

        if (fromLoad && !isCycleRunning)
        {
            SetDisplayedProgressImmediate(100d);
            SetLidOpacityImmediate(1d);
        }
    }

    private void StartNextCycle()
    {
        isCycleRunning = true;
        var generation = ++animationGeneration;

        var animation = new DoubleAnimationUsingKeyFrames
        {
            Duration = CycleDuration,
            FillBehavior = FillBehavior.Stop
        };

        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(
            ArrowCycleDistance,
            KeyTime.FromTimeSpan(MoveDuration),
            new CubicEase { EasingMode = EasingMode.EaseInOut }));
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(
            ArrowCycleDistance,
            KeyTime.FromTimeSpan(CycleDuration)));

        animation.Completed += (_, _) =>
        {
            if (generation != animationGeneration)
                return;

            ArrowTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            ArrowTranslate.Y = 0;
            isCycleRunning = false;

            if (ShouldRunAnimation)
            {
                StartNextCycle();
            }
            else
            {
                SetDisplayedProgressImmediate(100d);
                SetLidOpacityImmediate(1d);
            }
        };

        ArrowTranslate.BeginAnimation(
            TranslateTransform.YProperty,
            animation,
            HandoffBehavior.SnapshotAndReplace);
    }

    private void StopImmediately()
    {
        animationGeneration++;
        isCycleRunning = false;
        wasAnimating = false;
        ArrowTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        ArrowTranslate.Y = 0;

        if (IsAnimating)
        {
            SetDisplayedProgressImmediate(ClampProgress(Progress));
            SetLidOpacityImmediate(InactiveLidOpacity);
        }
        else
        {
            SetDisplayedProgressImmediate(100d);
            SetLidOpacityImmediate(1d);
        }
    }

    private void AnimateDisplayedProgress(double target, TimeSpan duration)
    {
        var animation = new DoubleAnimation(target, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(DisplayedProgressProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private void SetDisplayedProgressImmediate(double value)
    {
        BeginAnimation(DisplayedProgressProperty, null);
        DisplayedProgress = value;
        ApplyProgressStroke(value);
    }

    private void AnimateLidOpacity(double target, TimeSpan duration)
    {
        var animation = new DoubleAnimation(target, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        LidPath.BeginAnimation(OpacityProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private void SetLidOpacityImmediate(double value)
    {
        LidPath.BeginAnimation(OpacityProperty, null);
        LidPath.Opacity = value;
    }

    private void ApplyProgressStroke(double progressPercent)
    {
        var clamped = ClampProgress(progressPercent);
        if (clamped >= 99.9d)
        {
            BoxProgressPath.StrokeDashArray = null;
            BoxProgressPath.Visibility = Visibility.Visible;
            return;
        }

        if (clamped <= 0.1d)
        {
            BoxProgressPath.Visibility = Visibility.Collapsed;
            return;
        }

        var dashLength = BoxPerimeterInStrokeUnits * (clamped / 100d);
        BoxProgressPath.StrokeDashArray = new DoubleCollection { dashLength, BoxPerimeterInStrokeUnits + 2d };
        BoxProgressPath.Visibility = Visibility.Visible;
    }
}
