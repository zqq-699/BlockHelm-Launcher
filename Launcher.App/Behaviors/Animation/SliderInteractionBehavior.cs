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
using System.Windows.Media.Animation;

namespace Launcher.App.Behaviors;

/// <summary>
/// 为 Slider 提供点击轨道非线性平滑过渡、按住轨道连续拖动以及滑块按压状态跟踪。
/// </summary>
public static class SliderInteractionBehavior
{
    private const double DragStartThresholdPixels = 3d;
    private static readonly MouseButtonEventHandler PreviewMouseLeftButtonDownHandler = Slider_PreviewMouseLeftButtonDown;
    private static readonly MouseEventHandler PreviewMouseMoveHandler = Slider_PreviewMouseMove;
    private static readonly MouseButtonEventHandler PreviewMouseLeftButtonUpHandler = Slider_PreviewMouseLeftButtonUp;
    private static readonly DragStartedEventHandler ThumbDragStartedHandler = Slider_ThumbDragStarted;
    private static readonly DragCompletedEventHandler ThumbDragCompletedHandler = Slider_ThumbDragCompleted;

    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(SliderInteractionBehavior),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static readonly DependencyProperty DurationMillisecondsProperty =
        DependencyProperty.RegisterAttached(
            "DurationMilliseconds",
            typeof(double),
            typeof(SliderInteractionBehavior),
            new PropertyMetadata(320d));

    public static readonly DependencyProperty AnimatedValueProperty =
        DependencyProperty.RegisterAttached(
            "AnimatedValue",
            typeof(double),
            typeof(SliderInteractionBehavior),
            new PropertyMetadata(0d));

    public static readonly DependencyProperty IsThumbPressedProperty =
        DependencyProperty.RegisterAttached(
            "IsThumbPressed",
            typeof(bool),
            typeof(SliderInteractionBehavior),
            new PropertyMetadata(false));

    private static readonly DependencyProperty StateProperty =
        DependencyProperty.RegisterAttached(
            "State",
            typeof(InteractionState),
            typeof(SliderInteractionBehavior),
            new PropertyMetadata(null));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    public static double GetDurationMilliseconds(DependencyObject element) => (double)element.GetValue(DurationMillisecondsProperty);

    public static void SetDurationMilliseconds(DependencyObject element, double value) => element.SetValue(DurationMillisecondsProperty, value);

    public static double GetAnimatedValue(DependencyObject element) => (double)element.GetValue(AnimatedValueProperty);

    public static void SetAnimatedValue(DependencyObject element, double value) => element.SetValue(AnimatedValueProperty, value);

    public static bool GetIsThumbPressed(DependencyObject element) => (bool)element.GetValue(IsThumbPressedProperty);

    public static void SetIsThumbPressed(DependencyObject element, bool value) => element.SetValue(IsThumbPressedProperty, value);

    private static InteractionState GetOrCreateState(Slider slider)
    {
        if (slider.GetValue(StateProperty) is InteractionState existing)
            return existing;

        var created = new InteractionState();
        slider.SetValue(StateProperty, created);
        return created;
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Slider slider)
            return;

        if ((bool)e.NewValue)
        {
            slider.Loaded += Slider_Loaded;
            slider.Unloaded += Slider_Unloaded;
            slider.ValueChanged += Slider_ValueChanged;
            slider.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, PreviewMouseLeftButtonDownHandler, handledEventsToo: true);
            slider.AddHandler(UIElement.PreviewMouseMoveEvent, PreviewMouseMoveHandler, handledEventsToo: true);
            slider.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, PreviewMouseLeftButtonUpHandler, handledEventsToo: true);
            slider.LostMouseCapture += Slider_LostMouseCapture;
            slider.AddHandler(Thumb.DragStartedEvent, ThumbDragStartedHandler);
            slider.AddHandler(Thumb.DragCompletedEvent, ThumbDragCompletedHandler);
            SyncAnimatedValueImmediate(slider, slider.Value);
            return;
        }

        slider.Loaded -= Slider_Loaded;
        slider.Unloaded -= Slider_Unloaded;
        slider.ValueChanged -= Slider_ValueChanged;
        slider.RemoveHandler(UIElement.PreviewMouseLeftButtonDownEvent, PreviewMouseLeftButtonDownHandler);
        slider.RemoveHandler(UIElement.PreviewMouseMoveEvent, PreviewMouseMoveHandler);
        slider.RemoveHandler(UIElement.PreviewMouseLeftButtonUpEvent, PreviewMouseLeftButtonUpHandler);
        slider.LostMouseCapture -= Slider_LostMouseCapture;
        slider.RemoveHandler(Thumb.DragStartedEvent, ThumbDragStartedHandler);
        slider.RemoveHandler(Thumb.DragCompletedEvent, ThumbDragCompletedHandler);
        slider.BeginAnimation(AnimatedValueProperty, null);
        SetIsThumbPressed(slider, false);
        slider.ClearValue(StateProperty);
    }

    private static void Slider_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Slider slider)
            SyncAnimatedValueImmediate(slider, slider.Value);
    }

    private static void Slider_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Slider slider)
            return;

        var state = GetOrCreateState(slider);
        state.AnimationVersion++;
        state.ResetPointerState();
        SetIsThumbPressed(slider, false);
        if (slider.IsMouseCaptured)
            slider.ReleaseMouseCapture();
        slider.BeginAnimation(AnimatedValueProperty, null);
    }

    private static void Slider_ThumbDragStarted(object sender, DragStartedEventArgs e)
    {
        if (sender is not Slider slider)
            return;

        var state = GetOrCreateState(slider);
        state.IsThumbDragging = true;
        SetIsThumbPressed(slider, true);
        SyncAnimatedValueImmediate(slider, slider.Value);
    }

    private static void Slider_ThumbDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (sender is not Slider slider)
            return;

        var state = GetOrCreateState(slider);
        state.IsThumbDragging = false;
        SetIsThumbPressed(slider, false);
    }

    private static void Slider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Slider slider || !slider.IsEnabled)
            return;

        if (e.OriginalSource is DependencyObject source && HasAncestor<Thumb>(source))
        {
            SetIsThumbPressed(slider, true);
            return;
        }

        var track = FindTrack(slider);
        if (track is null || track.ActualWidth <= 0)
            return;

        var state = GetOrCreateState(slider);
        state.IsTrackPointerCaptured = slider.CaptureMouse();
        state.IsTrackDragging = false;
        state.TrackPressPoint = e.GetPosition(slider);
        if (state.IsTrackPointerCaptured)
            SetIsThumbPressed(slider, true);

        var targetValue = ResolveValueFromTrackPoint(slider, track, e.GetPosition(track));
        UpdateSliderValue(slider, targetValue, animate: true);
        e.Handled = true;
    }

    private static void Slider_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not Slider slider || !slider.IsEnabled)
            return;

        var state = GetOrCreateState(slider);
        if (!state.IsTrackPointerCaptured)
            return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndTrackPointerInteraction(slider);
            return;
        }

        var currentPoint = e.GetPosition(slider);
        if (!state.IsTrackDragging)
        {
            var deltaX = Math.Abs(currentPoint.X - state.TrackPressPoint.X);
            var deltaY = Math.Abs(currentPoint.Y - state.TrackPressPoint.Y);
            if (Math.Max(deltaX, deltaY) < DragStartThresholdPixels)
                return;

            state.IsTrackDragging = true;
        }

        var track = FindTrack(slider);
        if (track is null || track.ActualWidth <= 0)
            return;

        var targetValue = ResolveValueFromTrackPoint(slider, track, e.GetPosition(track));
        UpdateSliderValue(slider, targetValue, animate: false);
        e.Handled = true;
    }

    private static void Slider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Slider slider)
            return;

        var state = GetOrCreateState(slider);
        if (state.IsTrackPointerCaptured)
        {
            EndTrackPointerInteraction(slider);
            e.Handled = true;
            return;
        }

        if (!state.IsThumbDragging)
            SetIsThumbPressed(slider, false);
    }

    private static void Slider_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (sender is not Slider slider)
            return;

        var state = GetOrCreateState(slider);
        if (state.IsTrackPointerCaptured)
        {
            state.ResetPointerState();
            SetIsThumbPressed(slider, false);
        }
    }

    private static void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender is not Slider slider || !GetIsEnabled(slider))
            return;

        var state = GetOrCreateState(slider);
        if (state.SuppressValueChangedAnimation)
            return;

        if (!slider.IsLoaded || state.IsThumbDragging || state.IsTrackDragging)
        {
            SyncAnimatedValueImmediate(slider, e.NewValue);
            return;
        }

        AnimateToValue(slider, e.NewValue);
    }

    private static void EndTrackPointerInteraction(Slider slider)
    {
        var state = GetOrCreateState(slider);
        state.ResetPointerState();
        SetIsThumbPressed(slider, false);
        if (slider.IsMouseCaptured)
            slider.ReleaseMouseCapture();
    }

    private static void UpdateSliderValue(Slider slider, double targetValue, bool animate)
    {
        var state = GetOrCreateState(slider);
        state.SuppressValueChangedAnimation = true;
        try
        {
            if (Math.Abs(slider.Value - targetValue) > 1e-6)
                slider.SetCurrentValue(RangeBase.ValueProperty, targetValue);
        }
        finally
        {
            state.SuppressValueChangedAnimation = false;
        }

        if (animate && slider.IsLoaded)
            AnimateToValue(slider, slider.Value);
        else
            SyncAnimatedValueImmediate(slider, slider.Value);
    }

    private static void SyncAnimatedValueImmediate(Slider slider, double value)
    {
        var state = GetOrCreateState(slider);
        state.AnimationVersion++;
        var clamped = ClampToRange(slider, value);
        slider.BeginAnimation(AnimatedValueProperty, null);
        SetAnimatedValue(slider, clamped);
    }

    private static void AnimateToValue(Slider slider, double targetValue)
    {
        var clampedTarget = ClampToRange(slider, targetValue);
        var current = ClampToRange(slider, GetAnimatedValue(slider));
        var range = slider.Maximum - slider.Minimum;
        var epsilon = range > 0 ? range * 1e-4 : 1e-4;
        if (Math.Abs(clampedTarget - current) <= epsilon)
        {
            SyncAnimatedValueImmediate(slider, clampedTarget);
            return;
        }

        var state = GetOrCreateState(slider);
        var version = ++state.AnimationVersion;
        var durationMilliseconds = Math.Clamp(GetDurationMilliseconds(slider), 80d, 900d);

        var animation = new DoubleAnimation
        {
            From = current,
            To = clampedTarget,
            Duration = TimeSpan.FromMilliseconds(durationMilliseconds),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };

        animation.Completed += (_, _) =>
        {
            if (state.AnimationVersion != version)
                return;

            SetAnimatedValue(slider, clampedTarget);
            slider.BeginAnimation(AnimatedValueProperty, null);
        };

        slider.BeginAnimation(AnimatedValueProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    internal static double SnapValue(Slider slider, double value)
    {
        var clamped = ClampToRange(slider, value);
        if (!slider.IsSnapToTickEnabled)
            return clamped;

        if (slider.Ticks is { Count: > 0 } ticks)
        {
            var nearest = clamped;
            var bestDistance = double.PositiveInfinity;
            foreach (var tick in ticks)
            {
                var distance = Math.Abs(tick - clamped);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    nearest = tick;
                }
            }

            return ClampToRange(slider, nearest);
        }

        var frequency = slider.TickFrequency;
        if (frequency <= 0 || double.IsNaN(frequency) || double.IsInfinity(frequency))
            return clamped;

        var steps = Math.Round((clamped - slider.Minimum) / frequency);
        return ClampToRange(slider, slider.Minimum + steps * frequency);
    }

    private static double ResolveValueFromTrackPoint(Slider slider, Track track, Point pointInTrack)
    {
        var raw = track.ValueFromPoint(pointInTrack);
        if (double.IsNaN(raw) || double.IsInfinity(raw))
            return slider.Value;

        return SnapValue(slider, raw);
    }

    private static double ClampToRange(Slider slider, double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return slider.Minimum;

        return slider.Maximum >= slider.Minimum
            ? Math.Clamp(value, slider.Minimum, slider.Maximum)
            : slider.Minimum;
    }

    private static Track? FindTrack(Slider slider) =>
        slider.Template?.FindName("PART_Track", slider) as Track;

    private static bool HasAncestor<T>(DependencyObject element) where T : DependencyObject
    {
        var current = element;
        while (current is not null)
        {
            if (current is T)
                return true;

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private sealed class InteractionState
    {
        public bool IsThumbDragging { get; set; }
        public bool IsTrackPointerCaptured { get; set; }
        public bool IsTrackDragging { get; set; }
        public bool SuppressValueChangedAnimation { get; set; }
        public Point TrackPressPoint { get; set; }
        public int AnimationVersion { get; set; }

        public void ResetPointerState()
        {
            IsThumbDragging = false;
            IsTrackPointerCaptured = false;
            IsTrackDragging = false;
        }
    }
}
