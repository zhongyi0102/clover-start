using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace Clover
{
    /// <summary>
    /// 「设置」单例非模态窗口：分类导航、缓存页面与设置搜索。
    ///
    /// ── 为什么需要它 ──
    ///
    /// 右键菜单之前有 4 个级联子菜单（主题 / 任务栏 / 设置 / 维护与诊断），
    /// 配置项和动作混在一起，找一个开关要点三层。现在菜单只留动作 + 最常用的
    /// 两个开关，其余全收进这里。
    ///
    /// ── 风格 ──
    ///
    /// 单列纯色设置行、左侧名称说明与右侧原生开关；诊断详情默认折叠。
    /// 深浅色跟随主题（所有颜色走 Ui.* 刷子），修改即时生效。
    ///
    /// ── 单例 ──
    ///
    /// 重复点击「设置…」只激活已有窗口，不重复创建。
    ///
    /// ── 即时生效 ──
    ///
    /// 所有开关改动立即写盘并生效，没有「确定 / 应用」按钮。
    /// </summary>
    partial class SettingsWindow
    {
        // 保留原生 CheckBox 的鼠标、Space 和 TogglePattern 语义，只调整布局。
        static ControlTemplate SettingToggleTemplate(bool embedded = false)
        {
            ControlTemplate template = new ControlTemplate(typeof(CheckBox));
            FrameworkElementFactory layers = new FrameworkElementFactory(typeof(Grid));
            FrameworkElementFactory chrome = new FrameworkElementFactory(typeof(Border), "SettingChrome");
            // 独立开关自带轻卡片边框；嵌在连体卡片内时透明无边框，避免双层框线。
            if (embedded)
            {
                chrome.SetValue(Border.BackgroundProperty, Brushes.Transparent);
                chrome.SetValue(Border.BorderThicknessProperty, new Thickness(0));
            }
            else
            {
                chrome.SetBinding(Border.BackgroundProperty, new Binding { Source = Ui.Card });
                chrome.SetBinding(Border.BorderBrushProperty, new Binding { Source = Ui.Edge });
                chrome.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            }
            chrome.SetValue(Border.CornerRadiusProperty, new CornerRadius(Ui.R.Sm));
            chrome.SetBinding(Border.PaddingProperty, new Binding("Padding")
                { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            FrameworkElementFactory row = new FrameworkElementFactory(typeof(DockPanel));
            FrameworkElementFactory track = new FrameworkElementFactory(typeof(Border), "ToggleTrack");
            track.SetValue(DockPanel.DockProperty, Dock.Right);
            track.SetValue(FrameworkElement.WidthProperty, 38.0);
            track.SetValue(FrameworkElement.HeightProperty, 22.0);
            track.SetValue(FrameworkElement.MarginProperty, new Thickness(Ui.S.Lg, 0, 0, 0));
            track.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            track.SetValue(Border.CornerRadiusProperty, new CornerRadius(11));
            track.SetBinding(Border.BackgroundProperty, new Binding { Source = Ui.SearchBg });
            track.SetBinding(Border.BorderBrushProperty, new Binding { Source = Ui.Sub });
            track.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            FrameworkElementFactory thumb = new FrameworkElementFactory(typeof(Border), "ToggleThumb");
            thumb.SetValue(FrameworkElement.WidthProperty, 14.0);
            thumb.SetValue(FrameworkElement.HeightProperty, 14.0);
            thumb.SetValue(FrameworkElement.MarginProperty, new Thickness(3, 0, 3, 0));
            thumb.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
            thumb.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            thumb.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
            thumb.SetBinding(Border.BackgroundProperty, new Binding { Source = Ui.Sub });
            track.AppendChild(thumb);
            row.AppendChild(track);
            FrameworkElementFactory content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            row.AppendChild(content);
            chrome.AppendChild(row);
            layers.AppendChild(chrome);
            FrameworkElementFactory focus = new FrameworkElementFactory(typeof(Border), "SettingFocus");
            focus.SetValue(Border.CornerRadiusProperty, new CornerRadius(Ui.R.Sm));
            focus.SetValue(Border.BorderThicknessProperty, new Thickness(2));
            focus.SetBinding(Border.BorderBrushProperty, new Binding { Source = Ui.Accent });
            focus.SetValue(UIElement.IsHitTestVisibleProperty, false);
            focus.SetValue(UIElement.VisibilityProperty, Visibility.Hidden);
            layers.AppendChild(focus);
            template.VisualTree = layers;

            Trigger on = new Trigger { Property = CheckBox.IsCheckedProperty, Value = true };
            on.Setters.Add(new Setter(Border.BackgroundProperty, new Binding { Source = Ui.Accent }, "ToggleTrack"));
            on.Setters.Add(new Setter(Border.BorderBrushProperty, new Binding { Source = Ui.Accent }, "ToggleTrack"));
            // 开启态圆点用纯白，避免深绿圆点落在绿轨上发闷、对比不足。
            on.Setters.Add(new Setter(Border.BackgroundProperty, Brushes.White, "ToggleThumb"));
            on.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right, "ToggleThumb"));
            template.Triggers.Add(on);
            Trigger hover = new Trigger { Property = CheckBox.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, new Binding { Source = Ui.Hover }, "SettingChrome"));
            template.Triggers.Add(hover);
            Trigger focused = new Trigger { Property = CheckBox.IsKeyboardFocusedProperty, Value = true };
            focused.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "SettingFocus"));
            template.Triggers.Add(focused);
            Trigger pressed = new Trigger { Property = CheckBox.IsPressedProperty, Value = true };
            pressed.Setters.Add(new Setter(Border.BackgroundProperty, new Binding { Source = Ui.Pressed }, "SettingChrome"));
            template.Triggers.Add(pressed);
            Trigger disabled = new Trigger { Property = CheckBox.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45, "SettingChrome"));
            template.Triggers.Add(disabled);
            return template;
        }

        static void BindParent(FrameworkElementFactory target, DependencyProperty property, string path)
        {
            target.SetBinding(property, new Binding(path)
                { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
        }

        static ControlTemplate SettingsScrollTemplate()
        {
            ControlTemplate template = new ControlTemplate(typeof(ScrollViewer));
            FrameworkElementFactory root = new FrameworkElementFactory(typeof(DockPanel));
            FrameworkElementFactory bar = new FrameworkElementFactory(typeof(ScrollBar), "PART_VerticalScrollBar");
            bar.SetValue(DockPanel.DockProperty, Dock.Right);
            bar.SetValue(ScrollBar.OrientationProperty, Orientation.Vertical);
            bar.SetValue(FrameworkElement.WidthProperty, 8.0);
            BindParent(bar, UIElement.VisibilityProperty, "ComputedVerticalScrollBarVisibility");
            BindParent(bar, ScrollBar.MaximumProperty, "ScrollableHeight");
            BindParent(bar, ScrollBar.ViewportSizeProperty, "ViewportHeight");
            bar.SetBinding(ScrollBar.ValueProperty, new Binding("VerticalOffset")
                { Mode = BindingMode.OneWay, RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            // Track 不实现 IAddChild，不能用 FrameworkElementFactory.AppendChild。
            // XAML 的属性元素把三个原生部件明确接到 Track，仍由 ScrollViewer 处理滚动。
            ControlTemplate barTemplate = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(@"
<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                 xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='{x:Type ScrollBar}'>
  <Track x:Name='PART_Track' Orientation='Vertical' IsDirectionReversed='True'>
    <Track.DecreaseRepeatButton>
      <RepeatButton Command='{x:Static ScrollBar.PageUpCommand}' Focusable='False'>
        <RepeatButton.Template><ControlTemplate TargetType='{x:Type RepeatButton}'>
          <Border Background='Transparent'/>
        </ControlTemplate></RepeatButton.Template>
      </RepeatButton>
    </Track.DecreaseRepeatButton>
    <Track.Thumb>
      <Thumb MinHeight='28'>
        <Thumb.Template><ControlTemplate TargetType='{x:Type Thumb}'>
          <Border x:Name='Grip' Margin='2,2' CornerRadius='2'
                  Background='{Binding Foreground, RelativeSource={RelativeSource AncestorType={x:Type ScrollViewer}}}' Opacity='0.32'/>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Grip' Property='Opacity' Value='0.75'/></Trigger>
            <Trigger Property='IsDragging' Value='True'><Setter TargetName='Grip' Property='Opacity' Value='0.9'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate></Thumb.Template>
      </Thumb>
    </Track.Thumb>
    <Track.IncreaseRepeatButton>
      <RepeatButton Command='{x:Static ScrollBar.PageDownCommand}' Focusable='False'>
        <RepeatButton.Template><ControlTemplate TargetType='{x:Type RepeatButton}'>
          <Border Background='Transparent'/>
        </ControlTemplate></RepeatButton.Template>
      </RepeatButton>
    </Track.IncreaseRepeatButton>
  </Track>
</ControlTemplate>");
            bar.SetValue(Control.TemplateProperty, barTemplate);
            root.AppendChild(bar);
            FrameworkElementFactory presenter = new FrameworkElementFactory(typeof(ScrollContentPresenter), "PART_ScrollContentPresenter");
            BindParent(presenter, ContentPresenter.ContentProperty, "Content");
            BindParent(presenter, FrameworkElement.MarginProperty, "Padding");
            presenter.SetValue(UIElement.ClipToBoundsProperty, true);
            root.AppendChild(presenter);
            template.VisualTree = root;
            return template;
        }

        static ControlTemplate DiagnosticsTemplate()
        {
            ControlTemplate template = new ControlTemplate(typeof(Expander));
            FrameworkElementFactory stack = new FrameworkElementFactory(typeof(StackPanel));
            FrameworkElementFactory toggle = new FrameworkElementFactory(typeof(ToggleButton), "HeaderSite");
            toggle.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
            toggle.SetValue(FrameworkElement.MinHeightProperty, 32.0);
            toggle.SetBinding(Control.ForegroundProperty, new Binding { Source = Ui.Fg });
            toggle.SetValue(Control.PaddingProperty, new Thickness(Ui.S.Xs));
            toggle.SetValue(FrameworkElement.CursorProperty, Cursors.Hand);
            toggle.SetBinding(ToggleButton.IsCheckedProperty, new Binding("IsExpanded")
                { Mode = BindingMode.TwoWay, RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            BindParent(toggle, ContentControl.ContentProperty, "Header");
            toggle.SetValue(System.Windows.Automation.AutomationProperties.NameProperty, "诊断详情");
            ControlTemplate headerTemplate = new ControlTemplate(typeof(ToggleButton));
            FrameworkElementFactory chrome = new FrameworkElementFactory(typeof(Border), "HeaderChrome");
            chrome.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            chrome.SetValue(Border.CornerRadiusProperty, new CornerRadius(Ui.R.Sm));
            chrome.SetValue(Border.BorderThicknessProperty, new Thickness(2));
            chrome.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
            BindParent(chrome, Border.PaddingProperty, "Padding");
            FrameworkElementFactory row = new FrameworkElementFactory(typeof(DockPanel));
            FrameworkElementFactory arrow = new FrameworkElementFactory(typeof(TextBlock), "Arrow");
            arrow.SetValue(TextBlock.TextProperty, "\u203A");
            arrow.SetBinding(TextBlock.ForegroundProperty, new Binding { Source = Ui.Sub });
            arrow.SetValue(TextBlock.FontSizeProperty, 16.0);
            arrow.SetValue(FrameworkElement.WidthProperty, 18.0);
            arrow.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            row.AppendChild(arrow);
            FrameworkElementFactory label = new FrameworkElementFactory(typeof(ContentPresenter));
            label.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            row.AppendChild(label); chrome.AppendChild(row);
            headerTemplate.VisualTree = chrome;
            Trigger expanded = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
            expanded.Setters.Add(new Setter(TextBlock.TextProperty, "\u2304", "Arrow"));
            headerTemplate.Triggers.Add(expanded);
            Trigger hover = new Trigger { Property = ToggleButton.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, new Binding { Source = Ui.Hover }, "HeaderChrome"));
            headerTemplate.Triggers.Add(hover);
            Trigger focus = new Trigger { Property = ToggleButton.IsKeyboardFocusedProperty, Value = true };
            focus.Setters.Add(new Setter(Border.BorderBrushProperty, new Binding { Source = Ui.Accent }, "HeaderChrome"));
            headerTemplate.Triggers.Add(focus);
            Trigger pressed = new Trigger { Property = ToggleButton.IsPressedProperty, Value = true };
            pressed.Setters.Add(new Setter(Border.BackgroundProperty, new Binding { Source = Ui.Pressed }, "HeaderChrome"));
            headerTemplate.Triggers.Add(pressed);
            toggle.SetValue(Control.TemplateProperty, headerTemplate);
            stack.AppendChild(toggle);
            FrameworkElementFactory content = new FrameworkElementFactory(typeof(ContentPresenter), "DetailsContent");
            content.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
            stack.AppendChild(content);
            template.VisualTree = stack;
            Trigger show = new Trigger { Property = Expander.IsExpandedProperty, Value = true };
            show.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "DetailsContent"));
            template.Triggers.Add(show);
            return template;
        }

    }
}
