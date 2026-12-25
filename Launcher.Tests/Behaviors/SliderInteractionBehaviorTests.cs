/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Windows.Controls;
using System.Windows.Media;
using Launcher.App.Behaviors;

namespace Launcher.Tests.Behaviors;

public sealed class SliderInteractionBehaviorTests
{
    [Fact]
    public void SnapValueRespectsTickFrequencyExplicitTicksAndBounds()
    {
        RunOnStaThread(() =>
        {
            var continuous = new Slider { Minimum = 0, Maximum = 100, IsSnapToTickEnabled = false };
            Assert.Equal(42.3, SliderInteractionBehavior.SnapValue(continuous, 42.3), 3);
            Assert.Equal(0d, SliderInteractionBehavior.SnapValue(continuous, -10));
            Assert.Equal(100d, SliderInteractionBehavior.SnapValue(continuous, 150));

            var stepped = new Slider
            {
                Minimum = 4,
                Maximum = 64,
                TickFrequency = 2,
                IsSnapToTickEnabled = true
            };
            Assert.Equal(10d, SliderInteractionBehavior.SnapValue(stepped, 10.7));
            Assert.Equal(12d, SliderInteractionBehavior.SnapValue(stepped, 11.4));

            var discrete = new Slider
            {
                Minimum = 0,
                Maximum = 100,
                IsSnapToTickEnabled = true,
                Ticks = new DoubleCollection([0, 25, 60, 100])
            };
            Assert.Equal(25d, SliderInteractionBehavior.SnapValue(discrete, 38));
            Assert.Equal(60d, SliderInteractionBehavior.SnapValue(discrete, 50));
        });
    }

    [Fact]
    public void EnablingBehaviorSynchronizesInitialAnimatedValueAndResetsPressedStateOnDisable()
    {
        RunOnStaThread(() =>
        {
            var slider = new Slider { Minimum = 0, Maximum = 100, Value = 68 };
            SliderInteractionBehavior.SetIsEnabled(slider, true);

            Assert.Equal(68d, SliderInteractionBehavior.GetAnimatedValue(slider));

            // 未加载时更新 Value 直接同步视觉值
            slider.Value = 24;
            Assert.Equal(24d, SliderInteractionBehavior.GetAnimatedValue(slider));

            SliderInteractionBehavior.SetIsThumbPressed(slider, true);
            SliderInteractionBehavior.SetIsEnabled(slider, false);
            Assert.False(SliderInteractionBehavior.GetIsThumbPressed(slider));
        });
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw failure;
    }
}
