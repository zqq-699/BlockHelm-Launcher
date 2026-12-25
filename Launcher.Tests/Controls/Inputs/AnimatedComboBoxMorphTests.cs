/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using Launcher.App.Controls;

namespace Launcher.Tests.Controls.Inputs;

public sealed class AnimatedComboBoxMorphTests
{
    [Theory]
    [InlineData(false, 34, 146, 5, 34)]
    [InlineData(false, 34, 146, 73, 34)]
    [InlineData(false, 34, 146, 107, 34)]
    [InlineData(true, 34, 146, 5, 34)]
    [InlineData(true, 34, 146, 73, 34)]
    [InlineData(true, 34, 146, 107, 34)]
    public void SelectedItemAlignsExactlyWithCollapsedSlotAtStartOfMorph(
        bool opensAbove,
        double collapsedHeight,
        double expandedHeight,
        double itemBaseTop,
        double itemHeight)
    {
        var listTranslate = AnimatedComboBox.CalculateCollapsedListTranslate(
            opensAbove,
            collapsedHeight,
            expandedHeight,
            itemBaseTop,
            itemHeight);

        var renderedTopInViewport = itemBaseTop + listTranslate;
        var expectedCollapsedTop = opensAbove
            ? (expandedHeight - collapsedHeight) + ((collapsedHeight - itemHeight) / 2d)
            : (collapsedHeight - itemHeight) / 2d;

        Assert.Equal(expectedCollapsedTop, renderedTopInViewport, precision: 6);
    }

    [Fact]
    public void ResolvePopupDirectionOpensDownwardWhenEnoughSpaceBelow()
    {
        var (opensAbove, clampedHeight) = AnimatedComboBox.ResolvePopupDirectionAndHeight(
            controlTopDip: 200,
            controlHeightDip: 34,
            desiredExpandedHeightDip: 180,
            workAreaTopDip: 0,
            workAreaBottomDip: 900);

        Assert.False(opensAbove);
        Assert.Equal(180, clampedHeight, precision: 6);
    }

    [Fact]
    public void ResolvePopupDirectionFlipsUpwardAndClampsNearBottomEdge()
    {
        var (opensAbove, clampedHeight) = AnimatedComboBox.ResolvePopupDirectionAndHeight(
            controlTopDip: 820,
            controlHeightDip: 34,
            desiredExpandedHeightDip: 260,
            workAreaTopDip: 0,
            workAreaBottomDip: 900);

        Assert.True(opensAbove);
        Assert.Equal(260, clampedHeight, precision: 6);
    }

    [Fact]
    public void ResolvePopupDirectionClampsHeightWhenNeitherSideFitsDesiredHeight()
    {
        var (opensAbove, clampedHeight) = AnimatedComboBox.ResolvePopupDirectionAndHeight(
            controlTopDip: 120,
            controlHeightDip: 34,
            desiredExpandedHeightDip: 260,
            workAreaTopDip: 0,
            workAreaBottomDip: 240);

        Assert.True(opensAbove);
        Assert.Equal(138, clampedHeight, precision: 6);
    }

    [Fact]
    public void CalculateShadowSideScaleScalesLinearlyWithVisibleHeight()
    {
        var collapsedScale = AnimatedComboBox.CalculateShadowSideScale(34, 146);
        var expandedScale = AnimatedComboBox.CalculateShadowSideScale(146, 146);

        Assert.InRange(collapsedScale, 0.1, 0.2);
        Assert.Equal(1d, expandedScale, precision: 6);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(73)]
    [InlineData(107)]
    [InlineData(209)]
    public void ResolveAnchoredPopupPlacementKeepsSelectedItemStationaryWhenRoomAvailable(double selectedItemTop)
    {
        var (verticalOffset, clampedHeight, anchorTop) = AnimatedComboBox.ResolveAnchoredPopupPlacement(
            controlTopDip: 400,
            controlHeightDip: 34,
            desiredExpandedHeightDip: 248,
            desiredOffsetFromControlTopDip: -selectedItemTop,
            workAreaTopDip: 0,
            workAreaBottomDip: 1000);

        Assert.Equal(-selectedItemTop, verticalOffset, precision: 6);
        Assert.Equal(248, clampedHeight, precision: 6);
        Assert.Equal(selectedItemTop, anchorTop, precision: 6);

        // 选中项未触边裁剪时，展开前后位移应严格为 0。
        var listTranslate = AnimatedComboBox.CalculateCollapsedListTranslateForAnchor(
            anchorTop,
            collapsedHeight: 34,
            itemBaseTop: selectedItemTop,
            itemHeight: 34);
        Assert.Equal(0d, listTranslate, precision: 6);
    }

    [Fact]
    public void ResolveAnchoredPopupPlacementClampsWithinMonitorWorkArea()
    {
        // 靠屏幕顶部时向上展开会被安全限制在工作区内。
        var (topOffset, topHeight, topAnchor) = AnimatedComboBox.ResolveAnchoredPopupPlacement(
            controlTopDip: 60,
            controlHeightDip: 34,
            desiredExpandedHeightDip: 248,
            desiredOffsetFromControlTopDip: -209,
            workAreaTopDip: 0,
            workAreaBottomDip: 1000);

        Assert.Equal(-44, topOffset, precision: 6);
        Assert.Equal(248, topHeight, precision: 6);
        Assert.Equal(44, topAnchor, precision: 6);

        // 靠屏幕底部时向下展开也会被安全限制在工作区内。
        var (bottomOffset, bottomHeight, bottomAnchor) = AnimatedComboBox.ResolveAnchoredPopupPlacement(
            controlTopDip: 840,
            controlHeightDip: 34,
            desiredExpandedHeightDip: 248,
            desiredOffsetFromControlTopDip: -5,
            workAreaTopDip: 0,
            workAreaBottomDip: 900);

        Assert.Equal(-204, bottomOffset, precision: 6);
        Assert.Equal(248, bottomHeight, precision: 6);
        Assert.Equal(204, bottomAnchor, precision: 6);
    }

    [Fact]
    public void ControlStylesInputsBindsPopupVerticalOffsetAndUsesCanvasClipHost()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var xamlPath = Path.Combine(repoRoot, "Launcher.App", "Styles", "ControlStyles.Inputs.xaml");
        var document = XDocument.Load(xamlPath);
        XNamespace wpfx = "http://schemas.microsoft.com/winfx/2006/xaml";

        var popup = document.Descendants()
            .Single(element => element.Name.LocalName == "Popup"
                && string.Equals(element.Attribute(wpfx + "Name")?.Value, "PART_Popup", StringComparison.Ordinal));
        Assert.Equal("{TemplateBinding PopupVerticalOffset}", popup.Attribute("VerticalOffset")?.Value);

        var clipHost = document.Descendants()
            .Single(element => string.Equals(element.Attribute(wpfx + "Name")?.Value, "PopupListClipHost", StringComparison.Ordinal));
        Assert.Equal("Canvas", clipHost.Name.LocalName);
        Assert.Equal("True", clipHost.Attribute("ClipToBounds")?.Value);
    }

    [Fact]
    public void PopupVerticalOffsetStaysSyncedAfterUnloadAndReload()
    {
        RunOnStaThread(() =>
        {
            var template = (ControlTemplate)XamlReader.Parse(
                """
                <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                 xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                                 xmlns:controls="clr-namespace:Launcher.App.Controls;assembly=BlockHelm_Launcher_x64"
                                 TargetType="{x:Type controls:AnimatedComboBox}">
                    <Grid>
                        <ToggleButton x:Name="ToggleButton"
                                      IsChecked="{Binding IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}" />
                        <Popup x:Name="PART_Popup"
                               AllowsTransparency="True"
                               Focusable="False"
                               IsOpen="{TemplateBinding IsPopupOpen}"
                               PlacementTarget="{Binding RelativeSource={RelativeSource TemplatedParent}}"
                               Placement="Relative"
                               HorizontalOffset="0"
                               VerticalOffset="{TemplateBinding PopupVerticalOffset}"
                               PopupAnimation="None">
                            <Grid x:Name="PopupSurface" Margin="16" Opacity="0">
                                <Border x:Name="PopupMorphCard" VerticalAlignment="Top">
                                    <Border.RenderTransform>
                                        <TranslateTransform x:Name="PopupMorphCardTranslate" />
                                    </Border.RenderTransform>
                                </Border>
                                <Canvas x:Name="PopupListClipHost" Margin="1" VerticalAlignment="Top" ClipToBounds="True">
                                    <Canvas.RenderTransform>
                                        <TranslateTransform x:Name="PopupListClipTranslate" />
                                    </Canvas.RenderTransform>
                                    <Grid x:Name="PopupViewport" VerticalAlignment="Top">
                                        <Grid.RenderTransform>
                                            <TranslateTransform x:Name="PopupViewportCounterTranslate" />
                                        </Grid.RenderTransform>
                                        <ListBox x:Name="PART_DropDownList"
                                                 Margin="4"
                                                 ItemsSource="{Binding RelativeSource={RelativeSource TemplatedParent}, Path=Items}"
                                                 SelectedItem="{Binding RelativeSource={RelativeSource TemplatedParent}, Path=SelectedItem, Mode=OneWay}">
                                            <ListBox.ItemContainerStyle>
                                                <Style TargetType="ListBoxItem">
                                                    <Setter Property="MinHeight" Value="34" />
                                                </Style>
                                            </ListBox.ItemContainerStyle>
                                            <ListBox.RenderTransform>
                                                <TranslateTransform x:Name="PopupListTranslate" />
                                            </ListBox.RenderTransform>
                                        </ListBox>
                                    </Grid>
                                </Canvas>
                            </Grid>
                        </Popup>
                    </Grid>
                </ControlTemplate>
                """);

            var host = new Grid();
            var comboBox = new AnimatedComboBox
            {
                Width = 220,
                Height = 34,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(120, 220, 0, 0),
                Template = template,
                ItemsSource = new[] { "A", "B", "C", "D", "E" },
                SelectedIndex = 2
            };
            host.Children.Add(comboBox);

            var window = new Window
            {
                Width = 600,
                Height = 600,
                Left = 200,
                Top = 150,
                ShowInTaskbar = false,
                AllowsTransparency = true,
                WindowStyle = WindowStyle.None,
                Opacity = 0.01,
                Content = host
            };

            try
            {
                window.Show();
                PumpDispatcher(DispatcherPriority.Loaded);

                // 模拟切换设置子页或重挂载触发 Unloaded -> Loaded，确保 PART_Popup 重新绑定且偏移不丢。
                host.Children.Remove(comboBox);
                PumpDispatcher(DispatcherPriority.Loaded);
                host.Children.Add(comboBox);
                PumpDispatcher(DispatcherPriority.Loaded);

                // ToggleButton 不应被本地 Opacity=1 覆盖，否则禁用态触发器的 Opacity=0.58 会失效。
                var toggleButton = Assert.IsType<ToggleButton>(comboBox.Template.FindName("ToggleButton", comboBox));
                Assert.Equal(DependencyProperty.UnsetValue, toggleButton.ReadLocalValue(UIElement.OpacityProperty));

                comboBox.IsDropDownOpen = true;
                PumpDispatcher(DispatcherPriority.Loaded);
                PumpDispatcher(DispatcherPriority.Render);

                var popup = Assert.IsType<Popup>(comboBox.Template.FindName("PART_Popup", comboBox));
                Assert.True(comboBox.PopupVerticalOffset < -40d);
                Assert.Equal(comboBox.PopupVerticalOffset, popup.VerticalOffset, precision: 3);

                // 收起槽高度小于列表总高度时，Canvas 宿主不会给 PopupViewport 注入 LayoutClip，避免非首项在动画中消失。
                var clipHost = Assert.IsType<Canvas>(comboBox.Template.FindName("PopupListClipHost", comboBox));
                var viewport = Assert.IsType<Grid>(comboBox.Template.FindName("PopupViewport", comboBox));
                clipHost.Height = 32d;
                clipHost.UpdateLayout();
                Assert.Null(VisualTreeHelper.GetClip(viewport));
                Assert.Null(LayoutInformation.GetLayoutClip(viewport));
            }
            finally
            {
                comboBox.IsDropDownOpen = false;
                window.Close();
            }
        });
    }

    [Fact]
    public void SelectionPresenterTriggersToggleBetweenTemplateAndFallbackText()
    {
        RunOnStaThread(() =>
        {
            var template = (ControlTemplate)XamlReader.Parse(
                """
                <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                 xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                                 xmlns:controls="clr-namespace:Launcher.App.Controls;assembly=BlockHelm_Launcher_x64"
                                 TargetType="controls:AnimatedComboBox">
                    <Grid>
                        <TextBlock x:Name="SelectionTextBlock"
                                   Text="{Binding SelectionBoxItem, RelativeSource={RelativeSource TemplatedParent}}"
                                   Visibility="Collapsed" />
                        <ContentPresenter x:Name="SelectionContentPresenter"
                                          Content="{Binding SelectedItem, RelativeSource={RelativeSource TemplatedParent}}"
                                          ContentTemplate="{TemplateBinding SelectionItemTemplate}"
                                          ContentTemplateSelector="{TemplateBinding SelectionItemTemplateSelector}" />
                    </Grid>
                    <ControlTemplate.Triggers>
                        <MultiTrigger>
                            <MultiTrigger.Conditions>
                                <Condition Property="SelectionItemTemplate" Value="{x:Null}" />
                                <Condition Property="SelectionItemTemplateSelector" Value="{x:Null}" />
                            </MultiTrigger.Conditions>
                            <Setter TargetName="SelectionTextBlock" Property="Visibility" Value="Visible" />
                            <Setter TargetName="SelectionContentPresenter" Property="Visibility" Value="Collapsed" />
                        </MultiTrigger>
                        <Trigger Property="SelectedItem" Value="{x:Null}">
                            <Setter TargetName="SelectionTextBlock" Property="Visibility" Value="Visible" />
                            <Setter TargetName="SelectionContentPresenter" Property="Visibility" Value="Collapsed" />
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
                """);
            var selectionTemplate = (DataTemplate)XamlReader.Parse(
                """
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                    <TextBlock Text="{Binding}" />
                </DataTemplate>
                """);

            var comboBox = new AnimatedComboBox
            {
                Template = template,
                SelectionItemTemplate = selectionTemplate,
                ItemsSource = new[] { "Blue", "Green" },
                SelectedIndex = 0
            };
            comboBox.ApplyTemplate();

            var textBlock = Assert.IsType<TextBlock>(comboBox.Template.FindName("SelectionTextBlock", comboBox));
            var presenter = Assert.IsType<ContentPresenter>(comboBox.Template.FindName("SelectionContentPresenter", comboBox));

            Assert.Equal(Visibility.Collapsed, textBlock.Visibility);
            Assert.Equal(Visibility.Visible, presenter.Visibility);

            comboBox.SelectedItem = null;
            Assert.Equal(Visibility.Visible, textBlock.Visibility);
            Assert.Equal(Visibility.Collapsed, presenter.Visibility);

            comboBox.SelectedIndex = 1;
            Assert.Equal(Visibility.Collapsed, textBlock.Visibility);
            Assert.Equal(Visibility.Visible, presenter.Visibility);

            comboBox.SelectionItemTemplate = null;
            Assert.Equal(Visibility.Visible, textBlock.Visibility);
            Assert.Equal(Visibility.Collapsed, presenter.Visibility);
        });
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
        Exception? exception = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                exception = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (exception is not null)
            ExceptionDispatchInfo.Capture(exception).Throw();
    }
}
