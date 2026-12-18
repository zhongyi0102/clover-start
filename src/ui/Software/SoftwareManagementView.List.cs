using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Clover
{
    partial class SoftwareManagementView
    {
        const string RowHeaderName = "SoftwareRowHeader";
        const string RowChevronName = "SoftwareRowChevron";
        const string RowSelectionName = "SoftwareRowSelection";
        const string RowMetaPillName = "SoftwareRowMetaPill";
        const double RowHeight = 52, ChevronWidth = 16;
        enum InstallType { All, Installed, Portable, Packaged, Discovered }

        internal sealed class SoftwareRow
        {
            internal readonly SoftwareInventory.Instance Item;
            internal readonly bool OutsideResults;
            internal readonly bool OtherInstallation;
            internal readonly AppItem App;
            readonly InstallType type;

            internal SoftwareRow(SoftwareInventory.Instance item, AppItem app = null, bool outside = false, bool other = false)
            {
                Item = item; App = app; OutsideResults = outside; OtherInstallation = other; type = TypeOf(item);
            }

            internal string Key { get { return App == null ? Item.Id : "app:" + App.Path; } }
            public string Name { get { return App == null ? Item.Name : App.Name; } }
            public string NameTooltip { get { return string.Join("\n", new[] { Name, SoftwareStorage.InstallPath(Item) }.Where(s => !string.IsNullOrEmpty(s))); } }
            public string Metadata { get { return string.Join(" · ", new[] { Item.Version, Item.Stale ? "上次发现" : null,
                OtherInstallation ? "其他已安装" : App == null ? "未添加到全部" : null }.Where(s => !string.IsNullOrWhiteSpace(s))); } }
            public string AccessibleName { get { return Metadata.Length == 0 ? Name : Name + " · " + Metadata; } }
            internal string IconPath
            {
                get
                {
                    if (App != null) return LaunchEntries.Icon(App);
                    if (Item.Stale) return "";
                    var exe = Item.Locations.FirstOrDefault(p => p.Purpose == SoftwareInventory.Purpose.Program && !p.Directory && p.CanInspect);
                    return exe != null ? exe.Path : AppPaths.FromAumid(Item.Aumids.FirstOrDefault());
                }
            }
            internal bool IsType(int index) { return index <= 0 || (int)type == index; }
        }

        static readonly string[] TypeLabels = { "全部类型", "已安装", "便携", "打包应用", "其他应用" };

        static InstallType TypeOf(SoftwareInventory.Instance item)
        {
            if (!string.IsNullOrEmpty(item.Family) || !string.IsNullOrEmpty(item.PackageName)) return InstallType.Packaged;
            if (item.Registration != null) return InstallType.Installed;
            if (!string.IsNullOrEmpty(item.PortablePath) || (item.Kind ?? "").StartsWith("便携", StringComparison.Ordinal)) return InstallType.Portable;
            return InstallType.Discovered;
        }

        int FilterRank(SoftwareRow row, bool searching)
        {
            if (!row.IsType(typeFilter.SelectedIndex)) return SearchRanking.NoMatch;
            if (searching) return SoftwareInventory.MatchRank(row.Item, query, row.App);
            if (otherInstallations != row.OtherInstallation ||
                !otherInstallations && row.App == null && typeFilter.SelectedIndex != (int)InstallType.Portable)
                return SearchRanking.NoMatch;
            return 0;
        }

        List<SoftwareRow> FilteredRows()
        {
            if (!HasQuery) return inventoryRows.Where(row => FilterRank(row, false) < SearchRanking.NoMatch).ToList();
            return inventoryRows.Select(row => new { Row = row, Rank = FilterRank(row, true) })
                .Where(hit => hit.Rank < SearchRanking.NoMatch).OrderBy(hit => hit.Rank)
                .ThenBy(hit => hit.Row.Item.Stale).Select(hit => hit.Row).ToList();
        }

        List<SoftwareRow> ProjectRows()
        {
            var rows = new List<SoftwareRow>();
            var linked = new HashSet<SoftwareInventory.Instance>();
            var previous = inventoryRows.Where(r => r.App != null && !string.IsNullOrEmpty(r.App.Path))
                .ToDictionary(r => r.App.Path, r => r.Item, StringComparer.OrdinalIgnoreCase);
            foreach (AppItem app in owner.SoftwarePanelApps())
            {
                SoftwareInventory.Instance item = null;
                if (snapshot != null) snapshot.Tiles.TryGetValue(app.Path ?? "", out item);
                SoftwareInventory.Instance old;
                if (item == null && snapshot != null && snapshot.Warnings.Count > 0 && previous.TryGetValue(app.Path ?? "", out old))
                    item = snapshot.Items.Find(r => r.Stale && SoftwareInventory.Equal(r.Id, old.Id));
                if (item != null) linked.Add(item);
                else item = new SoftwareInventory.Instance { Id = "tile:" + app.Path, Name = app.Name,
                    Version = app.Version, Publisher = app.Publisher, Kind = app.Source == AppPaths.SourcePortable ? "便携" : null };
                rows.Add(new SoftwareRow(item, app));
            }
            if (snapshot != null)
            {
                rows.AddRange(snapshot.Items.Where(item => !string.IsNullOrEmpty(item.PortablePath) && !linked.Contains(item)
                    && !item.IsComponent && !item.HiddenAssociation && owner.IsUnlinkedPortableVisible(item.PortablePath)).Select(item => new SoftwareRow(item)));
                rows.AddRange(snapshot.Items.Where(item => string.IsNullOrEmpty(item.PortablePath) && !linked.Contains(item)
                    && SoftwareInventory.OtherInstallation(item) && owner.OtherSoftwareVisible(item)).Select(item => new SoftwareRow(item, other: true)));
            }
            return rows;
        }

        ComboBox MakeTypeFilter()
        {
            var combo = new ComboBox { ItemsSource = TypeLabels, SelectedIndex = 0, MinWidth = 100, MinHeight = 30,
                FontFamily = Ui.YaHei, FontSize = 12, Background = Ui.GlassStrip, BorderBrush = Ui.Line, Foreground = Ui.Fg,
                Template = StartupManagerWindow.ComboTemplate() };
            var itemStyle = new Style(typeof(ComboBoxItem));
            itemStyle.Setters.Add(new Setter(Control.BackgroundProperty, new Binding { Source = Ui.SolidBg }));
            itemStyle.Setters.Add(new Setter(Control.ForegroundProperty, new Binding { Source = Ui.Fg }));
            itemStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(Ui.S.Sm, 6, Ui.S.Sm, 6)));
            AddRowState(itemStyle.Triggers, ComboBoxItem.IsHighlightedProperty, Control.BackgroundProperty, Ui.Hover);
            combo.ItemContainerStyle = itemStyle;
            AutomationProperties.SetName(combo, "按安装类型筛选");
            return combo;
        }

        void ConfigureList()
        {
            List.Background = Brushes.Transparent;
            List.Margin = new Thickness(Ui.S.Xs);
            List.BorderThickness = new Thickness(0);
            List.Padding = new Thickness(0);
            AutomationProperties.SetName(List, "软件清单");
            VirtualizingPanel.SetIsVirtualizing(List, true);
            VirtualizingPanel.SetVirtualizationMode(List, VirtualizationMode.Recycling);
            VirtualizingPanel.SetScrollUnit(List, ScrollUnit.Pixel);
            ScrollViewer.SetCanContentScroll(List, true);
            ScrollViewer.SetHorizontalScrollBarVisibility(List, ScrollBarVisibility.Disabled);

            var style = new Style(typeof(ListBoxItem));
            style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
            style.Setters.Add(new Setter(AutomationProperties.NameProperty, new Binding("AccessibleName")));
            style.Setters.Add(new EventSetter(UIElement.MouseLeftButtonUpEvent, new MouseButtonEventHandler(OnRowClick)) { HandledEventsToo = true });
            var template = new ControlTemplate(typeof(ListBoxItem));
            var item = new FrameworkElementFactory(typeof(Grid));
            var frame = new FrameworkElementFactory(typeof(Border), RowHeaderName);
            frame.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            frame.SetValue(Border.CornerRadiusProperty, new CornerRadius(Ui.R.Sm));
            frame.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            frame.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
            frame.SetValue(Border.MinHeightProperty, RowHeight);
            frame.SetValue(Border.PaddingProperty, new Thickness(Ui.S.Sm, Ui.S.Xs, Ui.S.Sm, Ui.S.Xs));
            frame.AppendChild(BuildRowCells());
            item.AppendChild(frame);
            var marker = new FrameworkElementFactory(typeof(Border), RowSelectionName);
            marker.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
            marker.SetValue(UIElement.IsHitTestVisibleProperty, false);
            marker.SetBinding(Border.BackgroundProperty, new Binding { Source = Ui.Accent });
            marker.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
            marker.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            marker.SetValue(FrameworkElement.MarginProperty, new Thickness(3, 0, 0, 0));
            marker.SetValue(FrameworkElement.WidthProperty, 3.0);
            marker.SetValue(FrameworkElement.HeightProperty, 24.0);
            marker.SetValue(Border.CornerRadiusProperty, new CornerRadius(1.5));
            item.AppendChild(marker);
            template.VisualTree = item;
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, new Binding { Source = Ui.TileHover }, RowHeaderName));
            hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.75, RowChevronName));
            template.Triggers.Add(hover);
            var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
            selected.Setters.Add(new Setter(Border.BackgroundProperty, new Binding { Source = Ui.AccentSoft }, RowHeaderName));
            selected.Setters.Add(new Setter(TextBlock.ForegroundProperty, new Binding { Source = Ui.AccentText }, RowChevronName));
            selected.Setters.Add(new Setter(UIElement.OpacityProperty, 1.0, RowChevronName));
            selected.Setters.Add(new Setter(Border.BackgroundProperty, new Binding { Source = Ui.Card }, RowMetaPillName));
            selected.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, RowSelectionName));
            template.Triggers.Add(selected);
            AddRowState(template.Triggers, UIElement.IsKeyboardFocusWithinProperty, Border.BorderBrushProperty, Ui.Line, RowHeaderName);
            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            List.ItemContainerStyle = style;
        }

        static void AddRowState(TriggerCollection triggers, DependencyProperty state, DependencyProperty property, Brush brush, string target = null)
        {
            var trigger = new Trigger { Property = state, Value = true };
            // Binding keeps a template from freezing a shared theme brush.
            var color = new Binding { Source = brush };
            trigger.Setters.Add(target == null ? new Setter(property, color) : new Setter(property, color, target));
            triggers.Add(trigger);
        }

        static FrameworkElementFactory BuildRowCells()
        {
            var cells = new FrameworkElementFactory(typeof(DockPanel));
            cells.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            var chevron = new FrameworkElementFactory(typeof(TextBlock), RowChevronName);
            chevron.SetValue(DockPanel.DockProperty, Dock.Right);
            chevron.SetValue(FrameworkElement.WidthProperty, ChevronWidth);
            chevron.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            chevron.SetValue(TextBlock.FontFamilyProperty, Ui.Mdl);
            chevron.SetValue(TextBlock.FontSizeProperty, 10.0);
            chevron.SetValue(TextBlock.TextAlignmentProperty, TextAlignment.Right);
            chevron.SetValue(TextBlock.TextProperty, "\uE76C");
            chevron.SetValue(UIElement.OpacityProperty, 0.0);
            chevron.SetBinding(TextBlock.ForegroundProperty, new Binding { Source = Ui.Sub });
            cells.AppendChild(chevron);
            var icon = new FrameworkElementFactory(typeof(SoftwareRowIcon));
            icon.SetValue(DockPanel.DockProperty, Dock.Left);
            icon.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, Ui.S.Sm, 0));
            cells.AppendChild(icon);
            var identity = new FrameworkElementFactory(typeof(StackPanel));
            identity.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            identity.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, Ui.S.Sm, 0));
            var name = RowText("Name", 13, Ui.Fg, "NameTooltip");
            name.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            identity.AppendChild(name);
            var metaPill = new FrameworkElementFactory(typeof(Border), RowMetaPillName);
            metaPill.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
            metaPill.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 2, 0, 0));
            metaPill.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            metaPill.SetValue(Border.PaddingProperty, new Thickness(5, 1, 5, 1));
            metaPill.SetBinding(Border.BackgroundProperty, new Binding { Source = Ui.GlassStrip });
            metaPill.SetBinding(UIElement.VisibilityProperty, new Binding("Metadata") { Converter = new MetadataVisibility() });
            var metadata = RowText("Metadata", 11, Ui.Sub, "Metadata");
            metaPill.AppendChild(metadata);
            identity.AppendChild(metaPill);
            cells.AppendChild(identity);
            return cells;
        }

        static FrameworkElementFactory RowText(string path, double size, Brush brush, string tip)
        {
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding(path));
            text.SetBinding(FrameworkElement.ToolTipProperty, new Binding(tip));
            text.SetValue(TextBlock.FontFamilyProperty, Ui.YaHei);
            text.SetValue(TextBlock.FontSizeProperty, size);
            text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            text.SetBinding(TextBlock.ForegroundProperty, new Binding { Source = brush });
            text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            return text;
        }

        void OnRowClick(object sender, MouseButtonEventArgs e)
        {
            if (Busy || (wide && ShowingDetail)) return;
            var row = List.ItemContainerGenerator.ItemFromContainer((ListBoxItem)sender) as SoftwareRow;
            if (row == null || row != List.SelectedItem) return;
            if (wide)
            {
                Inspect(row);
                RestoreListAfterLayout(null, reveal: true);
            }
            else OpenSelected();
        }

        sealed class MetadataVisibility : IValueConverter
        {
            public object Convert(object value, Type target, object parameter, System.Globalization.CultureInfo culture)
            { return string.IsNullOrEmpty(value as string) ? Visibility.Collapsed : Visibility.Visible; }
            public object ConvertBack(object value, Type target, object parameter, System.Globalization.CultureInfo culture)
            { throw new NotSupportedException(); }
        }

        // Instantiated only for realized rows. Recycled rows cannot receive the previous software's icon.
        public sealed class SoftwareRowIcon : Grid
        {
            readonly Image image;
            readonly Border placeholder;
            int generation;

            public SoftwareRowIcon()
            {
                Width = Height = 24;
                VerticalAlignment = VerticalAlignment.Center;
                IsHitTestVisible = false;
                var generic = Ui.T("\uE7B8", 12, Ui.AccentText);
                generic.FontFamily = Ui.Mdl;
                generic.HorizontalAlignment = HorizontalAlignment.Center;
                generic.VerticalAlignment = VerticalAlignment.Center;
                placeholder = new Border { Background = Ui.AccentSoft, CornerRadius = new CornerRadius(Ui.R.Sm), Child = generic };
                image = new Image { Margin = new Thickness(1), Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                Children.Add(placeholder); Children.Add(image);
                Loaded += delegate { RefreshIcon(); };
                DataContextChanged += delegate { if (IsLoaded) RefreshIcon(); };
                Unloaded += delegate { generation++; };
            }

            void RefreshIcon()
            {
                var row = DataContext as SoftwareRow;
                int ticket = ++generation;
                if (row == null) { ShowIcon(null); return; }
                string path = row.IconPath;
                ImageSource cached;
                if (AppIcons.TryGetCached(path, out cached)) { ShowIcon(cached); return; }
                ShowIcon(null);
                if (string.IsNullOrEmpty(path)) return;
                AppIcons.GetAsync(path, loaded =>
                {
                    if (loaded == null || Dispatcher.HasShutdownStarted) return;
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
                    {
                        if (ticket == generation && IsLoaded && ReferenceEquals(DataContext, row)) ShowIcon(loaded);
                    }));
                });
            }

            void ShowIcon(ImageSource source)
            {
                image.Source = source;
                image.Visibility = source == null ? Visibility.Collapsed : Visibility.Visible;
                placeholder.Visibility = source == null ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }
}
