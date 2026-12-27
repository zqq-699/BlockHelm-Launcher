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
using System.Windows.Media.Animation;

namespace Launcher.App.Behaviors;

public static class ProgressBarAnimation
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(ProgressBarAnimation),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static readonly DependencyProperty DurationMillisecondsProperty =
        DependencyProperty.RegisterAttached(
            "DurationMilliseconds",
            typeof(double),
            typeof(ProgressBarAnimation),
            new PropertyMetadata(360d));

    public static readonly DependencyProperty AnimateDecreaseProperty =
        DependencyProperty.RegisterAttached(
            "AnimateDecrease",
            typeof(bool),
            typeof(ProgressBarAnimation),
            new PropertyMetadata(false));

    public static readonly DependencyProperty AnimatedWidthProperty =
        DependencyProperty.RegisterAttached(
            "AnimatedWidth",
            typeof(double),
            typeof(ProgressBarAnimation),
            new PropertyMetadata(0d));

    private static readonly DependencyProperty AnimationVersionProperty =
        DependencyProperty.RegisterAttached(
            "AnimationVersion",
            typeof(int),
            typeof(ProgressBarAnimation),
            new PropertyMetadata(0));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    public static double GetDurationMilliseconds(DependencyObject element) => (double)element.GetValue(DurationMillisecondsProperty);

    public static void SetDurationMilliseconds(DependencyObject element, double value) => element.SetValue(DurationMillisecondsProperty, value);

    public static bool GetAnimateDecrease(DependencyObject element) => (bool)element.GetValue(AnimateDecreaseProperty);

    public static void SetAnimateDecrease(DependencyObject element, bool value) => element.SetValue(AnimateDecreaseProperty, value);

    public static double GetAnimatedWidth(DependencyObject element) => (double)element.GetValue(AnimatedWidthProperty);

    public static void SetAnimatedWidth(DependencyObject element, double value) => element.SetValue(AnimatedWidthProperty, value);

    private static int GetAnimationVersion(DependencyObject element) => (int)element.GetValue(AnimationVersionProperty);

    private static void SetAnimationVersion(DependencyObject element, int value) => element.SetValue(AnimationVersionProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ProgressBar progressBar)
            return;

        if ((bool)e.NewValue)
        {
            progressBar.Loaded += ProgressBar_Loaded;
            progressBar.Unloaded += ProgressBar_Unloaded;
            progressBar.SizeChanged += ProgressBar_SizeChanged;
            progressBar.ValueChanged += ProgressBar_ValueChanged;
            UpdateAnimatedWidth(progressBar, animate: false);
            return;
        }

        progressBar.Loaded -= ProgressBar_Loaded;
        progressBar.Unloaded -= ProgressBar_Unloaded;
        progressBar.SizeChanged -= ProgressBar_SizeChanged;
        progressBar.ValueChanged -= ProgressBar_ValueChanged;
        SetAnimationVersion(progressBar, GetAnimationVersion(progressBar) + 1);
        progressBar.BeginAnimation(AnimatedWidthProperty, null);
    }

    private static void ProgressBar_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is ProgressBar progressBar)
            UpdateAnimatedWidth(progressBar, animate: false);
    }

    private static void ProgressBar_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ProgressBar progressBar)
        {
            SetAnimationVersion(progressBar, GetAnimationVersion(progressBar) + 1);
            progressBar.BeginAnimation(AnimatedWidthProperty, null);
        }
    }

    private static void ProgressBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is ProgressBar progressBar)
            UpdateAnimatedWidth(progressBar, animate: false);
    }

    private static void ProgressBar_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender is ProgressBar progressBar)
            UpdateAnimatedWidth(progressBar, animate: true);
    }

    private static void UpdateAnimatedWidth(ProgressBar progressBar, bool animate)
    {
        var targetWidth = CalculateTargetWidth(progressBar);
        var currentWidth = GetAnimatedWidth(progressBar);

        if (!animate
            || !progressBar.IsLoaded
            || (!GetAnimateDecrease(progressBar) && targetWidth <= currentWidth)
            || Math.Abs(targetWidth - currentWidth) < 0.5)
        {
            SetAnimationVersion(progressBar, GetAnimationVersion(progressBar) + 1);
            progressBar.BeginAnimation(AnimatedWidthProperty, null);
            SetAnimatedWidth(progressBar, targetWidth);
            return;
        }

        var animationVersion = GetAnimationVersion(progressBar) + 1;
        SetAnimationVersion(progressBar, animationVersion);

        // 先将基值写入目标宽度，避免 FillBehavior.Stop 结束瞬间回落到旧基值导致单帧闪回。
        SetAnimatedWidth(progressBar, targetWidth);

        var durationMilliseconds = Math.Clamp(GetDurationMilliseconds(progressBar), 80d, 900d);
        var animation = new DoubleAnimation
        {
            From = currentWidth,
            To = targetWidth,
            Duration = TimeSpan.FromMilliseconds(durationMilliseconds),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };

        animation.Completed += (_, _) =>
        {
            if (GetAnimationVersion(progressBar) != animationVersion)
                return;

            progressBar.BeginAnimation(AnimatedWidthProperty, null);
            SetAnimatedWidth(progressBar, targetWidth);
        };

        progressBar.BeginAnimation(AnimatedWidthProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private static double CalculateTargetWidth(ProgressBar progressBar)
    {
        if (progressBar.ActualWidth <= 0
            || double.IsNaN(progressBar.ActualWidth)
            || double.IsInfinity(progressBar.ActualWidth))
        {
            return 0d;
        }

        var range = progressBar.Maximum - progressBar.Minimum;
        if (range <= 0 || double.IsNaN(range) || double.IsInfinity(range))
            return 0d;

        var ratio = (progressBar.Value - progressBar.Minimum) / range;
        ratio = Math.Clamp(ratio, 0d, 1d);
        return progressBar.ActualWidth * ratio;
    }
}
