/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Launcher.App.Services;
using Launcher.App.ViewModels.Resources;
using Launcher.Domain.Models;

namespace Launcher.Tests.Services;

[Collection(TransitionRenderingTestCollection.Name)]
public sealed class SnapshotSlideTransitionCoordinatorTests
{
    private static readonly TransitionRenderCacheCapabilities SupportedCapabilities = new(
        RenderingTier: 2,
        MaximumTextureSize: new Size(8192d, 8192d),
        MaximumEstimatedBytes: TransitionRenderCacheCapabilities.DefaultMaximumEstimatedBytes);

    [Fact]
    public void DependencyNavigationRaisesBeforeAndAfterEventsWithMatchingDirections()
    {
        var page = new ResourcesModPageViewModel(new ResourcesPageViewModel());
        var root = CreateProject("mouse-tweaks", "Mouse Tweaks");
        var depA = CreateProject("fabric-api", "Fabric API");
        var depB = CreateProject("fabric-loader-helper", "Fabric Loader Helper");
        var trace = new List<string>();

        page.Details.ProjectTransitionStarting += direction =>
            trace.Add($"starting:{direction}:{page.Details.CurrentProject?.Project.ProjectId}");
        page.Details.ProjectTransitioned += direction =>
            trace.Add($"transitioned:{direction}:{page.Details.CurrentProject?.Project.ProjectId}");

        page.Details.SelectRoot(root);
        Assert.Empty(trace);

        page.Details.OpenDependency(depA);
        page.Details.OpenDependency(depB);
        Assert.True(page.Details.TryGoBack(out var backToA));
        Assert.Equal("fabric-api", backToA?.Project.ProjectId);
        Assert.True(page.Details.TryGoBack(out var backToRoot));
        Assert.Equal("mouse-tweaks", backToRoot?.Project.ProjectId);
        Assert.False(page.Details.TryGoBack(out _));

        Assert.Equal(
            [
                "starting:Forward:mouse-tweaks",
                "transitioned:Forward:fabric-api",
                "starting:Forward:fabric-api",
                "transitioned:Forward:fabric-loader-helper",
                "starting:Backward:fabric-loader-helper",
                "transitioned:Backward:fabric-api",
                "starting:Backward:fabric-api",
                "transitioned:Backward:mouse-tweaks"
            ],
            trace);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PrepareAndCommitSlidesOutgoingSnapshotAndIncomingContentInExpectedDirection(bool isForward)
    {
        RunOnStaThread(() =>
        {
            UiTransitionGate.ResetForTesting(Dispatcher.CurrentDispatcher);
            var fixture = CreateFixture();
            try
            {
                fixture.Window.Show();
                PumpDispatcher(DispatcherPriority.Render);

                var snapshot = CreateDummyBitmap();
                var coordinator = new SnapshotSlideTransitionCoordinator(
                    fixture.Host,
                    fixture.Host,
                    fixture.ContentLayer,
                    fixture.OutgoingLayer,
                    _ => snapshot,
                    (kind, elements) => TransitionRenderCacheScope.TryAcquire(kind, elements, SupportedCapabilities));

                coordinator.PrepareTransition(isForward);
                coordinator.CommitTransition();

                var direction = isForward ? 1d : -1d;
                Assert.True(UiTransitionGate.IsTransitionActive);
                Assert.Same(snapshot, fixture.OutgoingLayer.Source);
                Assert.Equal(Visibility.Visible, fixture.OutgoingLayer.Visibility);
                Assert.Equal(Visibility.Visible, fixture.ContentLayer.Visibility);

                var outgoingTranslate = Assert.IsType<TranslateTransform>(fixture.OutgoingLayer.RenderTransform);
                var contentTranslate = Assert.IsType<TranslateTransform>(fixture.ContentLayer.RenderTransform);

                // 等待一帧让动画时钟推进，确认滑出方向与滑入方向符号相反。
                WaitAndPump(TimeSpan.FromMilliseconds(40));
                if (isForward)
                {
                    Assert.True(outgoingTranslate.X <= 0d, $"Expected outgoing slide left, got {outgoingTranslate.X}");
                    Assert.True(contentTranslate.X >= 0d, $"Expected incoming slide from right, got {contentTranslate.X}");
                }
                else
                {
                    Assert.True(outgoingTranslate.X >= 0d, $"Expected outgoing slide right, got {outgoingTranslate.X}");
                    Assert.True(contentTranslate.X <= 0d, $"Expected incoming slide from left, got {contentTranslate.X}");
                }

                // 验证 Reset 中断后立即归位并释放快照和过渡闸门。
                coordinator.Reset();

                Assert.False(UiTransitionGate.IsTransitionActive);
                Assert.Null(fixture.OutgoingLayer.Source);
                Assert.Equal(Visibility.Collapsed, fixture.OutgoingLayer.Visibility);
                Assert.Equal(0d, fixture.OutgoingLayer.Opacity);
                Assert.Equal(0d, outgoingTranslate.X);
                Assert.Equal(Visibility.Visible, fixture.ContentLayer.Visibility);
                Assert.Equal(1d, fixture.ContentLayer.Opacity);
                Assert.Equal(0d, contentTranslate.X);
                Assert.Equal(direction, isForward ? 1d : -1d);
            }
            finally
            {
                fixture.Window.Close();
                UiTransitionGate.ResetForTesting();
            }
        });
    }

    [Fact]
    public void UnloadCancelsInFlightTransitionAndExitsTransitionGate()
    {
        RunOnStaThread(() =>
        {
            UiTransitionGate.ResetForTesting(Dispatcher.CurrentDispatcher);
            var fixture = CreateFixture();
            try
            {
                fixture.Window.Show();
                PumpDispatcher(DispatcherPriority.Render);

                var coordinator = new SnapshotSlideTransitionCoordinator(
                    fixture.Host,
                    fixture.Host,
                    fixture.ContentLayer,
                    fixture.OutgoingLayer,
                    _ => CreateDummyBitmap(),
                    (kind, elements) => TransitionRenderCacheScope.TryAcquire(kind, elements, SupportedCapabilities));

                coordinator.PrepareTransition(isForward: true);
                coordinator.CommitTransition();
                Assert.True(UiTransitionGate.IsTransitionActive);

                fixture.Window.Content = null;
                PumpDispatcher(DispatcherPriority.Loaded);

                Assert.False(UiTransitionGate.IsTransitionActive);
                Assert.Null(fixture.OutgoingLayer.Source);
                Assert.Equal(Visibility.Collapsed, fixture.OutgoingLayer.Visibility);
            }
            finally
            {
                fixture.Window.Close();
                UiTransitionGate.ResetForTesting();
            }
        });
    }

    private static ResourcesModProjectItemViewModel CreateProject(string id, string title)
    {
        return new ResourcesModProjectItemViewModel(
            new ResourceProject
            {
                Kind = ResourceProjectKind.Mod,
                Source = ResourceProjectSource.Modrinth,
                ProjectId = id,
                Slug = id,
                Title = title,
                Description = $"{title} description"
            },
            fallbackIconKey: "instance_setting_page/mod",
            typeOptions: []);
    }

    private static ImageSource CreateDummyBitmap()
    {
        var bitmap = BitmapSource.Create(
            4,
            4,
            96d,
            96d,
            PixelFormats.Pbgra32,
            palette: null,
            pixels: new byte[4 * 4 * 4],
            stride: 4 * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static Fixture CreateFixture()
    {
        var contentLayer = new Grid
        {
            Width = 400,
            Height = 300,
            Background = Brushes.SlateGray,
            RenderTransform = new TranslateTransform()
        };
        var outgoingLayer = new Image
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Stretch = Stretch.None,
            Visibility = Visibility.Collapsed,
            Opacity = 0,
            RenderTransform = new TranslateTransform()
        };
        var host = new Grid
        {
            Width = 400,
            Height = 300,
            ClipToBounds = true
        };
        host.Children.Add(contentLayer);
        host.Children.Add(outgoingLayer);

        var window = new Window
        {
            Width = 440,
            Height = 340,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000,
            Content = host
        };

        return new Fixture(window, host, contentLayer, outgoingLayer);
    }

    private static void WaitAndPump(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = duration
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void PumpDispatcher(DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            priority,
            new DispatcherOperationCallback(_ =>
            {
                frame.Continue = false;
                return null;
            }),
            null);
        Dispatcher.PushFrame(frame);
    }

    private static void RunOnStaThread(Action action)
    {
        ExceptionDispatchInfo? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                captured = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        captured?.Throw();
    }

    private sealed record Fixture(
        Window Window,
        Grid Host,
        Grid ContentLayer,
        Image OutgoingLayer);
}
