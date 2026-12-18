using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Clover
{
    partial class StartupManagerWindow
    {
        enum SortColumn { Name, Publisher, Status, Location, Command }

        SortColumn sortColumn = SortColumn.Name;
        bool sortDescending;
        readonly Dictionary<SortColumn, GridViewColumnHeader> columnHeaders = new Dictionary<SortColumn, GridViewColumnHeader>();

        Border BuildTableCard()
        {
            List.Background = Brushes.Transparent;
            List.Foreground = Ui.Fg;
            List.BorderThickness = new Thickness(0);
            List.SelectionMode = SelectionMode.Extended;
            List.ItemContainerStyle = BuildRowStyle();
            AutomationProperties.SetName(List, "启动项列表");
            VirtualizingPanel.SetIsVirtualizing(List, true);
            VirtualizingPanel.SetVirtualizationMode(List, VirtualizationMode.Recycling);
            ScrollViewer.SetCanContentScroll(List, true);
            ScrollViewer.SetHorizontalScrollBarVisibility(List, ScrollBarVisibility.Disabled);

            GridView view = new GridView();
            view.ColumnHeaderContainerStyle = BuildHeaderStyle();
            view.Columns.Add(BuildNameColumn());
            view.Columns.Add(BuildTextColumn("发布者", "PublisherDisplay", SortColumn.Publisher, 150, true));
            view.Columns.Add(BuildStatusColumn());
            view.Columns.Add(BuildTextColumn("位置", "LocationLabel", SortColumn.Location, 155, true));
            view.Columns.Add(BuildTextColumn("命令", "Command", SortColumn.Command, 260, true));
            UpdateHeaderLabels();

            List.View = view;
            List.SelectionChanged += delegate { deniedEntry = null; UpdateDetails(); };
            List.ContextMenuOpening += OnListContextMenuOpening;
            List.SizeChanged += delegate
            {
                double available = Math.Max(520, List.ActualWidth - 22);
                double statusW = 104;
                double locationW = available >= 760 ? 156 : 132;
                double publisherW = available >= 760 ? 148 : 108;
                double rest = Math.Max(220, available - statusW - locationW - publisherW);
                double nameW = Math.Max(130, Math.Min(230, rest * 0.42));
                double cmdW = Math.Max(110, rest - nameW);
                view.Columns[0].Width = nameW;
                view.Columns[1].Width = publisherW;
                view.Columns[2].Width = statusW;
                view.Columns[3].Width = locationW;
                view.Columns[4].Width = cmdW;
            };

            Border card = new Border
            {
                Background = Ui.Bg,
                BorderBrush = Ui.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(Ui.R.Md),
                ClipToBounds = true,
                Child = List
            };
            return card;
        }

        Style BuildRowStyle()
        {
            Style itemStyle = new Style(typeof(ListViewItem));
            itemStyle.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
            itemStyle.Setters.Add(new Setter(Control.ForegroundProperty, new Binding { Source = Ui.Fg }));
            itemStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            itemStyle.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 40.0));

            ControlTemplate rowTemplate = new ControlTemplate(typeof(ListViewItem));
            FrameworkElementFactory rowBorder = new FrameworkElementFactory(typeof(Border));
            rowBorder.SetBinding(Border.BackgroundProperty, new Binding("Background") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            rowBorder.SetBinding(Border.BorderBrushProperty, new Binding { Source = Ui.Line });
            rowBorder.SetValue(Border.BorderThicknessProperty, new Thickness(0, 0, 0, 1));
            rowBorder.SetValue(Border.PaddingProperty, new Thickness(8, 6, 8, 6));
            FrameworkElementFactory rowPresenter = new FrameworkElementFactory(typeof(GridViewRowPresenter));
            rowPresenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            rowPresenter.SetBinding(GridViewRowPresenter.ContentProperty, new Binding("Content") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            rowPresenter.SetBinding(GridViewRowPresenter.ColumnsProperty, new Binding("View.Columns") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(ListView), 1) });
            rowBorder.AppendChild(rowPresenter);
            rowTemplate.VisualTree = rowBorder;
            itemStyle.Setters.Add(new Setter(Control.TemplateProperty, rowTemplate));

            Trigger hoverStyle = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverStyle.Setters.Add(new Setter(Control.BackgroundProperty, new Binding { Source = Ui.Hover }));
            itemStyle.Triggers.Add(hoverStyle);

            Trigger selectedStyle = new Trigger { Property = ListViewItem.IsSelectedProperty, Value = true };
            selectedStyle.Setters.Add(new Setter(Control.BackgroundProperty, new Binding { Source = Ui.AccentSoft }));
            selectedStyle.Setters.Add(new Setter(Control.ForegroundProperty, new Binding { Source = Ui.Fg }));
            itemStyle.Triggers.Add(selectedStyle);
            return itemStyle;
        }

        Style BuildHeaderStyle()
        {
            Style headerStyle = new Style(typeof(GridViewColumnHeader));
            headerStyle.Setters.Add(new Setter(Control.BackgroundProperty, new Binding { Source = Ui.SearchBg }));
            headerStyle.Setters.Add(new Setter(Control.ForegroundProperty, new Binding { Source = Ui.Sub }));
            headerStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Left));
            headerStyle.Setters.Add(new Setter(Control.FontSizeProperty, 12.0));
            headerStyle.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));

            ControlTemplate headerTemplate = new ControlTemplate(typeof(GridViewColumnHeader));
            FrameworkElementFactory headerBorder = new FrameworkElementFactory(typeof(Border));
            headerBorder.SetBinding(Border.BackgroundProperty, new Binding("Background") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            headerBorder.SetBinding(Border.BorderBrushProperty, new Binding { Source = Ui.Line });
            headerBorder.SetValue(Border.BorderThicknessProperty, new Thickness(0, 0, 0, 1));
            headerBorder.SetValue(Border.PaddingProperty, new Thickness(12, 9, 8, 9));
            FrameworkElementFactory headerContent = new FrameworkElementFactory(typeof(ContentPresenter));
            headerContent.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            headerBorder.AppendChild(headerContent);
            headerTemplate.VisualTree = headerBorder;
            headerStyle.Setters.Add(new Setter(Control.TemplateProperty, headerTemplate));

            Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Control.BackgroundProperty, new Binding { Source = Ui.Hover }));
            hover.Setters.Add(new Setter(Control.ForegroundProperty, new Binding { Source = Ui.Fg }));
            headerStyle.Triggers.Add(hover);
            return headerStyle;
        }

        GridViewColumnHeader MakeSortHeader(string title, SortColumn column)
        {
            GridViewColumnHeader header = new GridViewColumnHeader { Tag = title, Content = title };
            header.Click += delegate
            {
                if (sortColumn == column) sortDescending = !sortDescending;
                else { sortColumn = column; sortDescending = false; }
                UpdateHeaderLabels();
                Rebuild();
            };
            columnHeaders[column] = header;
            return header;
        }

        void UpdateHeaderLabels()
        {
            foreach (KeyValuePair<SortColumn, GridViewColumnHeader> kv in columnHeaders)
            {
                string title = kv.Value.Tag as string ?? "";
                kv.Value.Content = kv.Key == sortColumn ? title + (sortDescending ? " ▾" : " ▴") : title;
            }
        }

        GridViewColumn BuildNameColumn()
        {
            FrameworkElementFactory dock = new FrameworkElementFactory(typeof(DockPanel));
            dock.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);

            FrameworkElementFactory iconHost = new FrameworkElementFactory(typeof(Grid));
            iconHost.SetValue(FrameworkElement.WidthProperty, 20.0);
            iconHost.SetValue(FrameworkElement.HeightProperty, 20.0);
            iconHost.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
            iconHost.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            iconHost.SetValue(DockPanel.DockProperty, Dock.Left);

            FrameworkElementFactory fallback = new FrameworkElementFactory(typeof(Border), "Fallback");
            fallback.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            fallback.SetBinding(Border.BackgroundProperty, new Binding { Source = Ui.SearchBg });
            fallback.SetBinding(Border.BorderBrushProperty, new Binding { Source = Ui.Line });
            fallback.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            FrameworkElementFactory glyph = new FrameworkElementFactory(typeof(TextBlock));
            glyph.SetValue(TextBlock.TextProperty, "⚙");
            glyph.SetValue(TextBlock.FontSizeProperty, 11.0);
            glyph.SetBinding(TextBlock.ForegroundProperty, new Binding { Source = Ui.Sub });
            glyph.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            glyph.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            fallback.AppendChild(glyph);
            iconHost.AppendChild(fallback);

            FrameworkElementFactory img = new FrameworkElementFactory(typeof(StartupIconImage), "Icon");
            img.SetValue(FrameworkElement.WidthProperty, 18.0);
            img.SetValue(FrameworkElement.HeightProperty, 18.0);
            img.SetValue(RenderOptions.BitmapScalingModeProperty, BitmapScalingMode.HighQuality);
            img.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            img.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            iconHost.AppendChild(img);
            dock.AppendChild(iconHost);

            FrameworkElementFactory text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding("Name"));
            text.SetBinding(TextBlock.ToolTipProperty, new Binding("Name"));
            text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            text.SetValue(TextBlock.FontSizeProperty, 13.0);
            text.SetBinding(TextBlock.ForegroundProperty, new Binding { Source = Ui.Fg });
            dock.AppendChild(text);

            return new GridViewColumn
            {
                Header = MakeSortHeader("名称", SortColumn.Name),
                Width = 190,
                CellTemplate = new DataTemplate { VisualTree = dock }
            };
        }

        sealed class StartupIconImage : Image
        {
            public StartupIconImage()
            {
                DataContextChanged += delegate { BindRowIcon(this); };
                Loaded += delegate { BindRowIcon(this); };
            }
        }

        static void BindRowIcon(Image image)
        {
            if (image == null) return;
            StartupManager.Entry entry = image.DataContext as StartupManager.Entry;
            string exe = entry == null ? "" : entry.Executable;
            if (string.IsNullOrEmpty(exe)) { image.Source = null; SetFallbackVisible(image, true); return; }
            ImageSource cached;
            if (AppIcons.TryGetCached(exe, out cached))
            {
                image.Source = cached;
                SetFallbackVisible(image, cached == null);
                return;
            }
            image.Source = null;
            SetFallbackVisible(image, true);
            AppIcons.GetAsync(exe, delegate(ImageSource loaded)
            {
                if (loaded == null) return;
                Dispatcher dispatcher = image.Dispatcher;
                if (dispatcher == null) return;
                dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
                {
                    if (ReferenceEquals(image.DataContext, entry))
                    {
                        image.Source = loaded;
                        SetFallbackVisible(image, false);
                    }
                }));
            });
        }

        static void SetFallbackVisible(Image image, bool visible)
        {
            Grid host = image.Parent as Grid;
            if (host == null || host.Children.Count == 0) return;
            UIElement fallback = host.Children[0];
            if (fallback != null && !ReferenceEquals(fallback, image))
                fallback.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        GridViewColumn BuildTextColumn(string title, string path, SortColumn column, double width, bool muted)
        {
            FrameworkElementFactory text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding(path));
            text.SetBinding(TextBlock.ToolTipProperty, new Binding(path));
            text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            text.SetValue(TextBlock.FontSizeProperty, 12.5);
            text.SetBinding(TextBlock.ForegroundProperty, new Binding { Source = muted ? Ui.Sub : Ui.Fg });
            return new GridViewColumn
            {
                Header = MakeSortHeader(title, column),
                Width = width,
                CellTemplate = new DataTemplate { VisualTree = text }
            };
        }

        /// <summary>Argus 风格状态列：行内拨动开关 + 状态文字（已启用 / 已禁用 / 状态未知）。</summary>
        GridViewColumn BuildStatusColumn()
        {
            FrameworkElementFactory row = new FrameworkElementFactory(typeof(StackPanel));
            row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
            row.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);

            ControlTemplate switchTemplate = new ControlTemplate(typeof(System.Windows.Controls.Button));
            FrameworkElementFactory track = new FrameworkElementFactory(typeof(Border), "Track");
            track.SetValue(FrameworkElement.WidthProperty, 34.0);
            track.SetValue(FrameworkElement.HeightProperty, 18.0);
            track.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
            track.SetBinding(Border.BackgroundProperty, new Binding { Source = Ui.Line });
            track.SetValue(Border.PaddingProperty, new Thickness(3, 0, 3, 0));

            FrameworkElementFactory thumb = new FrameworkElementFactory(typeof(Ellipse), "Thumb");
            thumb.SetValue(FrameworkElement.WidthProperty, 12.0);
            thumb.SetValue(FrameworkElement.HeightProperty, 12.0);
            thumb.SetValue(Shape.FillProperty, Brushes.White);
            thumb.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
            thumb.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            track.AppendChild(thumb);
            switchTemplate.VisualTree = track;

            // Setter 的 Freezable 值不能直接传共享 Ui.* 刷子，必须用 Binding 引用避免切主题抛只读异常。
            DataTrigger onTrigger = new DataTrigger { Binding = new Binding("Status"), Value = "已启用" };
            onTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new Binding { Source = Ui.Accent }, "Track"));
            onTrigger.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right, "Thumb"));
            switchTemplate.Triggers.Add(onTrigger);

            Trigger disabledSwitch = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabledSwitch.Setters.Add(new Setter(UIElement.OpacityProperty, 0.42, "Track"));
            switchTemplate.Triggers.Add(disabledSwitch);

            FrameworkElementFactory toggle = new FrameworkElementFactory(typeof(System.Windows.Controls.Button), "Toggle");
            toggle.SetValue(Control.TemplateProperty, switchTemplate);
            toggle.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            toggle.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
            toggle.SetValue(FrameworkElement.CursorProperty, Cursors.Hand);
            toggle.SetValue(FrameworkElement.FocusableProperty, true);
            toggle.SetBinding(UIElement.IsEnabledProperty, new Binding("CanChange"));
            toggle.SetBinding(AutomationProperties.NameProperty, new Binding("Name") { StringFormat = "切换 {0} 的启动状态" });
            toggle.AddHandler(System.Windows.Controls.Button.ClickEvent, new RoutedEventHandler(async delegate(object sender, RoutedEventArgs e)
            {
                if (Busy) return;
                List.SelectedItem = ((FrameworkElement)sender).DataContext;
                await ChangeSelectedAsync();
            }));
            row.AppendChild(toggle);

            FrameworkElementFactory text = new FrameworkElementFactory(typeof(TextBlock), "StatusText");
            text.SetBinding(TextBlock.TextProperty, new Binding("Status"));
            text.SetBinding(TextBlock.ToolTipProperty, new Binding("Status"));
            text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            text.SetValue(TextBlock.FontSizeProperty, 12.5);
            text.SetBinding(TextBlock.ForegroundProperty, new Binding { Source = Ui.Fg });
            row.AppendChild(text);

            DataTemplate template = new DataTemplate { VisualTree = row };
            DataTrigger mutedText = new DataTrigger { Binding = new Binding("Status"), Value = "已禁用" };
            mutedText.Setters.Add(new Setter(TextBlock.ForegroundProperty, new Binding { Source = Ui.Sub }, "StatusText"));
            template.Triggers.Add(mutedText);
            DataTrigger unknownText = new DataTrigger { Binding = new Binding("Status"), Value = "状态未知" };
            unknownText.Setters.Add(new Setter(TextBlock.ForegroundProperty, new Binding { Source = Ui.Sub }, "StatusText"));
            template.Triggers.Add(unknownText);

            return new GridViewColumn
            {
                Header = MakeSortHeader("状态", SortColumn.Status),
                Width = 104,
                CellTemplate = template
            };
        }

        List<StartupManager.Entry> SortRows(IEnumerable<StartupManager.Entry> rows)
        {
            IOrderedEnumerable<StartupManager.Entry> ordered;
            switch (sortColumn)
            {
                case SortColumn.Publisher:
                    ordered = sortDescending
                        ? rows.OrderByDescending(e => e.PublisherDisplay, StringComparer.CurrentCultureIgnoreCase)
                        : rows.OrderBy(e => e.PublisherDisplay, StringComparer.CurrentCultureIgnoreCase);
                    break;
                case SortColumn.Status:
                    ordered = sortDescending
                        ? rows.OrderByDescending(e => e.State == StartupManager.State.Enabled ? 2 : e.State == StartupManager.State.Disabled ? 1 : 0)
                        : rows.OrderBy(e => e.State == StartupManager.State.Enabled ? 0 : e.State == StartupManager.State.Disabled ? 1 : 2);
                    break;
                case SortColumn.Location:
                    ordered = sortDescending
                        ? rows.OrderByDescending(e => e.LocationLabel, StringComparer.CurrentCultureIgnoreCase)
                        : rows.OrderBy(e => e.LocationLabel, StringComparer.CurrentCultureIgnoreCase);
                    break;
                case SortColumn.Command:
                    ordered = sortDescending
                        ? rows.OrderByDescending(e => e.Command, StringComparer.OrdinalIgnoreCase)
                        : rows.OrderBy(e => e.Command, StringComparer.OrdinalIgnoreCase);
                    break;
                default:
                    ordered = sortDescending
                        ? rows.OrderByDescending(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                        : rows.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase);
                    break;
            }
            return ordered.ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
        }

        void OnListContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            StartupManager.Entry selected = List.SelectedItem as StartupManager.Entry;
            if (selected == null) { List.ContextMenu = null; return; }
            ContextMenu menu = new ContextMenu();

            MenuItem toggleItem = new MenuItem
            {
                Header = selected.State == StartupManager.State.Enabled ? "禁用此启动项" : "启用此启动项",
                IsEnabled = !Busy && selected.CanChange && selected.State != StartupManager.State.Unknown
            };
            toggleItem.Click += async delegate { await ChangeSelectedAsync(); };
            menu.Items.Add(toggleItem);

            menu.Items.Add(new Separator());

            MenuItem openLoc = new MenuItem { Header = "打开文件位置", IsEnabled = !string.IsNullOrEmpty(selected.Executable) };
            openLoc.Click += delegate { OpenLocation(); };
            menu.Items.Add(openLoc);

            MenuItem openSys = new MenuItem { Header = "打开对应系统位置" };
            openSys.Click += delegate { OpenSystem(); };
            menu.Items.Add(openSys);

            MenuItem copyCmd = new MenuItem { Header = "复制命令", IsEnabled = !string.IsNullOrEmpty(selected.Command) };
            copyCmd.Click += delegate { string error; if (!ClipboardService.TrySetText(selected.Command, out error)) SetStatus(error); };
            menu.Items.Add(copyCmd);

            MenuItem props = new MenuItem { Header = "属性 / 查看详情…" };
            props.Click += async delegate { await ShowPropertiesAsync(selected); };
            menu.Items.Add(props);

            if (selected.ManagedPlan != null)
            {
                menu.Items.Add(new Separator());
                MenuItem edit = new MenuItem { Header = "编辑归位策略…", IsEnabled = !Busy };
                edit.Click += delegate { OpenEditor(selected); };
                menu.Items.Add(edit);

                MenuItem remove = new MenuItem { Header = "移除归位入口…", IsEnabled = !Busy };
                remove.Click += async delegate { await RemoveOwnedAsync(); };
                menu.Items.Add(remove);
            }

            List.ContextMenu = menu;
        }
    }
}
