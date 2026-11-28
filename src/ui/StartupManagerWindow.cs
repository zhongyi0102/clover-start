using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace Clover
{
    sealed class StartupManagerWindow
    {
        static StartupManagerWindow instance;
        internal readonly Window Dialog;
        readonly StartupManager.IPlatform platform;
        readonly Action onChanged;
        readonly Func<StartupManager.Entry, bool, Task<StartupManager.Result>> authorize;
        readonly StartupDuplicates.IPlatform duplicatePlatform;
        readonly Func<string> duplicateBackupRoot;
        internal StartupManager.Inventory Inventory = new StartupManager.Inventory();
        internal bool Busy { get; private set; }
        internal bool Ready { get { return !Busy && refreshBinding.Idle; } }
        bool closed;
        readonly StartupRefreshBinding refreshBinding;
        internal readonly TextBox Search = new TextBox();
        internal readonly ListView List = new ListView();
        internal readonly CheckBox DuplicateOnly = new CheckBox();
        internal string OperationStatus { get { return status.Text; } }
        readonly ComboBox tab, state, scope;
        internal ComboBox StateFilter { get { return state; } }
        internal ComboBox SourceFilter { get { return tab; } }
        readonly TextBlock status, details;
        readonly Button refresh, change, undo, location, system;
        string lastChangeMessage = "";
        StartupManager.Receipt receipt;
        readonly List<StartupManager.Receipt> batchReceipts = new List<StartupManager.Receipt>();
        volatile bool cancelBatch;
        StartupManager.Entry deniedEntry;
        string lastDedupMessage = "";
        bool deniedEnabled;
        readonly ContentControl pageHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        UIElement listPage;
        StartupSetupWindow editor;
        internal StartupSetupWindow Editor { get { return editor; } }
        internal static void Open(Window owner, Action onChanged)
        {
            if (instance != null && !instance.closed) { AppWindows.RestoreAndActivate(instance.Dialog); return; }
            instance = new StartupManagerWindow(owner, new WindowsStartupPlatform(), onChanged, null);
            StartupManagerWindow opened = instance;
            opened.Dialog.Closed += delegate { if (instance == opened) instance = null; };
            AppWindows.ShowWorkspace("startup-manager", opened.Dialog);
        }
        internal static void AddApplication(Window owner, AppItem app)
        {
            Open(owner, null);
            if (instance != null) instance.OpenEditor(null, app);
        }
        internal StartupManagerWindow(Window owner, StartupManager.IPlatform platform, Action onChanged,
            Func<StartupManager.Entry, bool, Task<StartupManager.Result>> authorize, StartupDuplicates.IPlatform duplicatePlatform = null, Func<string> duplicateBackupRoot = null)
        {
            this.platform = platform; this.onChanged = onChanged;
            this.duplicatePlatform = duplicatePlatform ?? new ManagedStartup.WindowsPlatform();
            this.duplicateBackupRoot = duplicateBackupRoot ?? delegate { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "config", "startup-backups"); };
            this.authorize = authorize ?? delegate(StartupManager.Entry e, bool enabled)
            { return StartupManager.RunSta(delegate { return StartupElevation.Change(Process.GetCurrentProcess().MainModule.FileName, e, enabled); }); };
            Rect workArea = SystemParameters.WorkArea;
            Dialog = AppWindows.Create(AppWindowKind.Workspace);
            Dialog.Title = "归位 · 启动项管理"; Dialog.Width = Math.Min(860, workArea.Width); Dialog.Height = Math.Min(620, workArea.Height); Dialog.MinWidth = Math.Min(620, workArea.Width); Dialog.MinHeight = Math.Min(460, workArea.Height);
            ConfigureDialog(owner);
            Grid root = new Grid { Margin = new Thickness(Ui.S.Lg) };
            root.ColumnDefinitions.Add(new ColumnDefinition());
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
            for (int i = 0; i < 5; i++) root.RowDefinitions.Add(new RowDefinition { Height = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            DockPanel header = new DockPanel { Margin = new Thickness(0, 0, 0, Ui.S.Md) };
            refresh = Button("刷新", async delegate { await RefreshAsync(); }); DockPanel.SetDock(refresh, Dock.Right); header.Children.Add(refresh);
            StackPanel heading = new StackPanel(); heading.Children.Add(Ui.T("启动项管理", 18, Ui.Fg));
            heading.Children.Add(Ui.T("当前账户与机器级自启；不加载其他账户的私人配置。", 12, Ui.Sub)); header.Children.Add(heading);
            Grid.SetColumnSpan(header, 2); root.Children.Add(header);
            Button add = Button("添加自启…", delegate { OpenEditor(null); });
            DockPanel.SetDock(add, Dock.Right); header.Children.Insert(0, add);
            StackPanel filters = new StackPanel { Margin = new Thickness(0, 0, 0, Ui.S.Sm) };
            DockPanel searchRow = new DockPanel();
            TextBlock label = Ui.T("搜索名称、发布者或路径", 12, Ui.Sub); label.VerticalAlignment = VerticalAlignment.Center; label.Margin = new Thickness(0, 0, Ui.S.Sm, 0); searchRow.Children.Add(label);
            Search.Background = Ui.SearchBg; Search.Foreground = Ui.Fg; Search.CaretBrush = Ui.Fg;
            Search.BorderBrush = Ui.Line; Search.Padding = new Thickness(Ui.S.Sm, Ui.S.Xs, Ui.S.Sm, Ui.S.Xs);
            AutomationProperties.SetName(Search, "搜索启动项名称、发布者或路径");
            Search.TextChanged += delegate { Rebuild(); }; searchRow.Children.Add(Search); filters.Children.Add(searchRow);
            WrapPanel filterRow = new WrapPanel { Margin = new Thickness(0, Ui.S.Sm, 0, 0) };
            tab = Combo("来源", new[] { "启动应用", "计划任务", "高级只读" });
            state = Combo("状态", new[] { "全部状态", "已启用", "已禁用", "只读／未知", "隐藏已禁用" });
            scope = Combo("范围", new[] { "当前用户与所有用户", "当前用户", "所有用户／机器级" });
            state.SelectedIndex = 4;
            state.ToolTip = "默认隐藏已禁用项；切换到“已禁用”或“全部状态”可查看并重新启用。不删除定义，未知状态仍显示。";
            AutomationProperties.SetHelpText(state, "隐藏已禁用只是显示筛选，不删除启动项。可切换已禁用或全部状态查看和重新启用。");
            filterRow.Children.Add(tab); filterRow.Children.Add(state); filterRow.Children.Add(scope);
            DuplicateOnly.Content = Ui.T("只看重复入口", 12, Ui.Fg); DuplicateOnly.Margin = new Thickness(0, 6, Ui.S.Sm, 0);
            AutomationProperties.SetName(DuplicateOnly, "只看重复入口"); DuplicateOnly.Checked += delegate { Rebuild(); }; DuplicateOnly.Unchecked += delegate { Rebuild(); }; filterRow.Children.Add(DuplicateOnly);
            filterRow.Children.Add(Button("Windows 启动设置", delegate { Launch("ms-settings:startupapps", ""); }));
            filters.Children.Add(filterRow); Grid.SetRow(filters, 1); Grid.SetColumnSpan(filters, 2); root.Children.Add(filters);
            List.Background = Ui.Bg; List.Foreground = Ui.Fg; List.BorderBrush = Ui.Line;
            List.SelectionMode = SelectionMode.Extended;
            Style itemStyle = new Style(typeof(ListViewItem));
            itemStyle.Setters.Add(new Setter(Control.BackgroundProperty, new Binding { Source = Ui.Bg }));
            itemStyle.Setters.Add(new Setter(Control.ForegroundProperty, new Binding { Source = Ui.Fg }));
            itemStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            ControlTemplate rowTemplate = new ControlTemplate(typeof(ListViewItem));
            FrameworkElementFactory rowBorder = new FrameworkElementFactory(typeof(Border));
            rowBorder.SetBinding(Border.BackgroundProperty, new Binding("Background") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            rowBorder.SetValue(Border.PaddingProperty, new Thickness(6, 2, 6, 2));
            FrameworkElementFactory rowPresenter = new FrameworkElementFactory(typeof(GridViewRowPresenter));
            rowPresenter.SetBinding(GridViewRowPresenter.ContentProperty, new Binding("Content") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            rowPresenter.SetBinding(GridViewRowPresenter.ColumnsProperty, new Binding("View.Columns") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(ListView), 1) });
            rowBorder.AppendChild(rowPresenter); rowTemplate.VisualTree = rowBorder;
            itemStyle.Setters.Add(new Setter(Control.TemplateProperty, rowTemplate));
            Trigger selectedStyle = new Trigger { Property = ListViewItem.IsSelectedProperty, Value = true };
            selectedStyle.Setters.Add(new Setter(Control.BackgroundProperty, new Binding { Source = Ui.AccentSoft }));
            selectedStyle.Setters.Add(new Setter(Control.ForegroundProperty, new Binding { Source = Ui.Fg }));
            itemStyle.Triggers.Add(selectedStyle);
            List.ItemContainerStyle = itemStyle;
            AutomationProperties.SetName(List, "启动项列表");
            VirtualizingPanel.SetIsVirtualizing(List, true); VirtualizingPanel.SetVirtualizationMode(List, VirtualizationMode.Recycling);
            ScrollViewer.SetCanContentScroll(List, true);
            GridView view = new GridView();
            Style headerStyle = new Style(typeof(GridViewColumnHeader));
            headerStyle.Setters.Add(new Setter(Control.BackgroundProperty, new Binding { Source = Ui.SearchBg }));
            headerStyle.Setters.Add(new Setter(Control.ForegroundProperty, new Binding { Source = Ui.Fg }));
            ControlTemplate headerTemplate = new ControlTemplate(typeof(GridViewColumnHeader));
            FrameworkElementFactory headerBorder = new FrameworkElementFactory(typeof(Border));
            headerBorder.SetBinding(Border.BackgroundProperty, new Binding("Background") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            headerBorder.SetValue(Border.PaddingProperty, new Thickness(6, 4, 6, 4));
            FrameworkElementFactory headerContent = new FrameworkElementFactory(typeof(ContentPresenter));
            headerBorder.AppendChild(headerContent); headerTemplate.VisualTree = headerBorder;
            headerStyle.Setters.Add(new Setter(Control.TemplateProperty, headerTemplate)); view.ColumnHeaderContainerStyle = headerStyle;
            Column(view, "名称", "Name", 215); Column(view, "来源", "Source", 135); Column(view, "范围", "Scope", 140); Column(view, "状态", "Status", 95);
            FrameworkElementFactory toggle = new FrameworkElementFactory(typeof(Button));
            toggle.SetValue(System.Windows.Controls.Button.TemplateProperty, UiButtons.Template(Ui.R.Sm));
            toggle.SetBinding(System.Windows.Controls.Button.BackgroundProperty, new Binding { Source = Ui.SearchBg });
            toggle.SetBinding(System.Windows.Controls.Button.BorderBrushProperty, new Binding { Source = Ui.Line });
            toggle.SetBinding(System.Windows.Controls.Button.ForegroundProperty, new Binding { Source = Ui.Fg });
            toggle.SetValue(System.Windows.Controls.Button.BorderThicknessProperty, new Thickness(1)); toggle.SetValue(System.Windows.Controls.Button.PaddingProperty, new Thickness(8, 4, 8, 4));
            toggle.SetValue(System.Windows.Controls.Button.MinHeightProperty, 32.0); toggle.SetValue(System.Windows.Controls.Button.ContentProperty, "切换");
            toggle.SetBinding(System.Windows.Controls.Button.IsEnabledProperty, new Binding("CanChange"));
            toggle.SetBinding(AutomationProperties.NameProperty, new Binding("Name") { StringFormat = "切换 {0} 的启动状态" });
            toggle.AddHandler(System.Windows.Controls.Button.ClickEvent, new RoutedEventHandler(async delegate(object sender, RoutedEventArgs e)
            {
                if (Busy) return;
                List.SelectedItem = ((FrameworkElement)sender).DataContext;
                await ChangeSelectedAsync();
            }));
            view.Columns.Add(new GridViewColumn { Header = "操作", Width = 78, CellTemplate = new DataTemplate { VisualTree = toggle } });
            List.View = view; List.SelectionChanged += delegate { deniedEntry = null; UpdateDetails(); };
            List.SizeChanged += delegate
            {
                double available = Math.Max(480, List.ActualWidth - 30);
                view.Columns[0].Width = available - 355;
                view.Columns[1].Width = 105; view.Columns[2].Width = 95; view.Columns[3].Width = 77; view.Columns[4].Width = 78;
            };
            Grid.SetRow(List, 2); root.Children.Add(List);
            StackPanel detailArea = new StackPanel { Margin = new Thickness(0, Ui.S.Sm, 0, 0) };
            details = Ui.T("选择一项查看路径、触发条件和权限说明。", 12, Ui.Sub); details.TextWrapping = TextWrapping.Wrap;
            ScrollViewer detailScroll = new ScrollViewer { Content = details, MaxHeight = 130, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            detailArea.Children.Add(detailScroll);
            WrapPanel actions = new WrapPanel { Margin = new Thickness(0, Ui.S.Sm, 0, 0) };
            change = Button("启用／禁用所选", async delegate { await ChangeSelectedAsync(); });
            undo = Button("撤销本次修改", async delegate { await UndoAsync(); });
            location = Button("打开文件位置", delegate { OpenLocation(); });
            actions.Children.Add(change); actions.Children.Add(undo); actions.Children.Add(location);
            actions.Children.Add(Button("复制详情", delegate { string error; if (!ClipboardService.TrySetText(details.Text, out error)) status.Text = error; }));
            system = Button("打开对应系统位置", delegate { OpenSystem(); }); actions.Children.Add(system);
            Button more = null;
            more = Button("更多…", delegate
            {
                ContextMenu menu = new ContextMenu();
                MenuItem batch = new MenuItem { Header = "禁用所选自启项…", IsEnabled = !Busy }; batch.Click += async delegate { await DisableManyAsync(); }; menu.Items.Add(batch);
                MenuItem stop = new MenuItem { Header = "停止后续批量操作", IsEnabled = Busy && modifying }; stop.Click += delegate { cancelBatch = true; }; menu.Items.Add(stop);
                menu.Items.Add(new Separator()); StartupManager.Entry selected = List.SelectedItem as StartupManager.Entry;
                MenuItem edit = new MenuItem { Header = "编辑归位策略…", IsEnabled = !Busy && selected != null && selected.ManagedPlan != null };
                edit.Click += delegate { OpenEditor(selected); }; menu.Items.Add(edit);
                MenuItem remove = new MenuItem { Header = "移除归位入口…", IsEnabled = !Busy && selected != null && selected.ManagedPlan != null };
                remove.Click += async delegate { await RemoveOwnedAsync(); }; menu.Items.Add(remove);
                StartupDuplicates.Group duplicates = StartupDuplicates.For(Inventory, selected);
                MenuItem recommend = new MenuItem { Header = "选中此程序推荐保留项（优先已启用、最新登记）", IsEnabled = !Busy && duplicates != null && duplicates.Recommended != null };
                recommend.Click += delegate { List.SelectedItems.Clear(); List.SelectedItem = duplicates.Recommended; List.ScrollIntoView(duplicates.Recommended); }; menu.Items.Add(recommend);
                MenuItem dedup = new MenuItem { Header = "保留所选归位入口并去重…", IsEnabled = !Busy && selected != null && selected.ManagedPlan != null
                    && duplicates != null && duplicates.Entries.Count(e => e.ManagedPlan != null) > 1 };
                dedup.Click += async delegate { await DeduplicateSelectedAsync(); }; menu.Items.Add(dedup);
                menu.PlacementTarget = more; menu.IsOpen = true;
            }); actions.Children.Add(more);
            detailArea.Children.Add(actions); Grid.SetRow(detailArea, 3); root.Children.Add(detailArea);
            Dialog.SizeChanged += delegate
            {
                bool wide = Dialog.ActualWidth >= 1000;
                root.ColumnDefinitions[1].Width = wide ? new GridLength(320) : new GridLength(0);
                Grid.SetColumn(detailArea, wide ? 1 : 0); Grid.SetRow(detailArea, wide ? 2 : 3);
                detailArea.Margin = wide ? new Thickness(Ui.S.Lg, 0, 0, 0) : new Thickness(0, Ui.S.Sm, 0, 0);
                detailScroll.MaxHeight = wide ? double.PositiveInfinity : 130;
            };
            status = Ui.T("尚未扫描。", 12, Ui.Sub); status.TextWrapping = TextWrapping.Wrap; status.Margin = new Thickness(0, Ui.S.Sm, 0, 0);
            AutomationProperties.SetName(status, "启动项扫描与操作状态"); Grid.SetRow(status, 4); Grid.SetColumnSpan(status, 2); root.Children.Add(status);
            listPage = root; pageHost.Content = root; Dialog.Content = pageHost;
            refreshBinding = new StartupRefreshBinding(Dialog, RefreshAsync, delegate { return Busy || editor != null || AppDialogs.Busy(Dialog); });
            Dialog.Loaded += delegate { Search.Focus(); refreshBinding.Request(); };
            Dialog.Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e)
            {
                if (Busy && modifying) { e.Cancel = true; status.Text = "正在修改／核对启动项，请等待结果后关闭；不重复执行。"; }
            };
            Dialog.Closed += delegate { closed = true; if (editor != null) editor.Detach(); refreshBinding.Dispose(); };
            Dialog.KeyDown += async delegate(object sender, KeyEventArgs e)
            {
                if (e.Handled) return;
                if (editor != null) return;
                if (e.Key == Key.Escape) { if (Search.Text.Length > 0) Search.Clear(); else Dialog.Close(); e.Handled = true; }
                else if (e.Key == Key.F5) { await RefreshAsync(); e.Handled = true; }
            };
            DialogChrome.Attach(Dialog); UpdateDetails();
        }
        internal void OpenEditor(StartupManager.Entry entry, AppItem app = null)
        {
            if (Busy || editor != null || AppDialogs.Busy(Dialog)) return;
            editor = new StartupSetupWindow(Dialog, new ManagedStartup.WindowsPlatform(), delegate { refreshBinding.Request(); },
                app, entry, null, delegate
                {
                    editor = null; pageHost.Content = listPage;
                    Search.Focus(); refreshBinding.Resume();
                });
            pageHost.Content = editor.Content; editor.Target.Focus();
        }
        static Button Button(string text, Action click)
        {
            Button button = new Button { Content = Ui.T(text, 12, Ui.Fg), Template = UiButtons.Template(Ui.R.Sm),
                Background = Ui.SearchBg, BorderBrush = Ui.Line, BorderThickness = new Thickness(1),
                Padding = new Thickness(Ui.S.Sm, Ui.S.Xs, Ui.S.Sm, Ui.S.Xs), MinHeight = 32, Margin = new Thickness(0, 0, Ui.S.Sm, 0), Cursor = Cursors.Hand };
            AutomationProperties.SetName(button, text);
            button.Click += delegate { try { click(); } catch (Exception ex) { Ui.LogError(ex, "启动项按钮"); } };
            return button;
        }
        void ConfigureDialog(Window owner)
        {
            Dialog.Background = Ui.Bg; Dialog.Foreground = Ui.Fg; Dialog.FontFamily = Ui.YaHei;
            Dialog.FontSize = 13; Dialog.UseLayoutRounding = true; Dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        ComboBox Combo(string label, string[] choices)
        {
            ComboBox combo = new ComboBox { ItemsSource = choices, SelectedIndex = 0, MinHeight = 32, Margin = new Thickness(0, 0, Ui.S.Sm, Ui.S.Xs),
                Background = Ui.SearchBg, Foreground = Ui.Fg, BorderBrush = Ui.Line };
            combo.Template = ComboTemplate();
            Style optionStyle = new Style(typeof(ComboBoxItem));
            optionStyle.Setters.Add(new Setter(Control.BackgroundProperty, new Binding { Source = Ui.Bg }));
            optionStyle.Setters.Add(new Setter(Control.ForegroundProperty, new Binding { Source = Ui.Fg }));
            optionStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 6, 8, 6)));
            Trigger highlight = new Trigger { Property = ComboBoxItem.IsHighlightedProperty, Value = true };
            highlight.Setters.Add(new Setter(Control.BackgroundProperty, new Binding { Source = Ui.Hover })); optionStyle.Triggers.Add(highlight);
            combo.ItemContainerStyle = optionStyle;
            AutomationProperties.SetName(combo, label); combo.SelectionChanged += delegate { Rebuild(); }; return combo;
        }
        internal static ControlTemplate ComboTemplate()
        {
            ControlTemplate template = new ControlTemplate(typeof(ComboBox));
            FrameworkElementFactory grid = new FrameworkElementFactory(typeof(Grid));
            FrameworkElementFactory toggle = new FrameworkElementFactory(typeof(System.Windows.Controls.Primitives.ToggleButton));
            toggle.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding("IsDropDownOpen") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent), Mode = BindingMode.TwoWay });
            toggle.SetBinding(Control.BackgroundProperty, new Binding { Source = Ui.SearchBg });
            ControlTemplate toggleTemplate = new ControlTemplate(typeof(System.Windows.Controls.Primitives.ToggleButton));
            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border), "ComboChrome");
            border.SetBinding(Border.BackgroundProperty, new Binding { Source = Ui.SearchBg }); border.SetBinding(Border.BorderBrushProperty, new Binding { Source = Ui.Line });
            border.SetValue(Border.BorderThicknessProperty, new Thickness(1)); border.SetValue(Border.CornerRadiusProperty, new CornerRadius(Ui.R.Sm));
            toggleTemplate.VisualTree = border; toggle.SetValue(Control.TemplateProperty, toggleTemplate); grid.AppendChild(toggle);
            Trigger focus = new Trigger { Property = UIElement.IsKeyboardFocusWithinProperty, Value = true };
            focus.Setters.Add(new Setter(Border.BorderBrushProperty, new Binding { Source = Ui.Accent }, "ComboChrome"));
            toggleTemplate.Triggers.Add(focus);
            FrameworkElementFactory label = new FrameworkElementFactory(typeof(TextBlock));
            label.SetBinding(TextBlock.TextProperty, new Binding("SelectionBoxItem") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            label.SetBinding(TextBlock.ForegroundProperty, new Binding { Source = Ui.Fg }); label.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 6, 24, 6));
            label.SetValue(UIElement.IsHitTestVisibleProperty, false); grid.AppendChild(label);
            FrameworkElementFactory arrow = new FrameworkElementFactory(typeof(TextBlock)); arrow.SetValue(TextBlock.TextProperty, "⌄");
            arrow.SetBinding(TextBlock.ForegroundProperty, new Binding { Source = Ui.Sub }); arrow.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
            arrow.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 6, 8, 0)); arrow.SetValue(UIElement.IsHitTestVisibleProperty, false); grid.AppendChild(arrow);
            FrameworkElementFactory popup = new FrameworkElementFactory(typeof(System.Windows.Controls.Primitives.Popup), "PART_Popup");
            popup.SetBinding(System.Windows.Controls.Primitives.Popup.IsOpenProperty, new Binding("IsDropDownOpen") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent), Mode = BindingMode.TwoWay });
            popup.SetValue(System.Windows.Controls.Primitives.Popup.PlacementProperty, System.Windows.Controls.Primitives.PlacementMode.Bottom);
            popup.SetValue(System.Windows.Controls.Primitives.Popup.AllowsTransparencyProperty, true);
            FrameworkElementFactory surface = new FrameworkElementFactory(typeof(Border));
            surface.SetBinding(Border.BackgroundProperty, new Binding { Source = Ui.Bg }); surface.SetBinding(Border.BorderBrushProperty, new Binding { Source = Ui.Line });
            surface.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            surface.SetBinding(FrameworkElement.MinWidthProperty, new Binding("ActualWidth") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            FrameworkElementFactory items = new FrameworkElementFactory(typeof(ItemsPresenter)); surface.AppendChild(items); popup.AppendChild(surface); grid.AppendChild(popup);
            template.VisualTree = grid; return template;
        }
        static void Column(GridView view, string title, string path, double width)
        {
            FrameworkElementFactory text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding(path)); text.SetBinding(TextBlock.ToolTipProperty, new Binding(path));
            text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            text.SetBinding(TextBlock.ForegroundProperty, new Binding { Source = Ui.Fg });
            view.Columns.Add(new GridViewColumn { Header = title, Width = width, CellTemplate = new DataTemplate { VisualTree = text } });
        }
        internal void Rebuild()
        {
            if (tab == null || state == null || scope == null || status == null) return;
            string[] ids = List.SelectedItems.Cast<StartupManager.Entry>().Select(e => e.Id).ToArray();
            ScrollViewer scroller = FindScroll(List);
            double offset = scroller == null ? 0 : scroller.VerticalOffset;
            List<StartupManager.Entry> rows = StartupManager.Filter(Inventory, tab.SelectedIndex, Search.Text, state.SelectedIndex, scope.SelectedIndex).ToList();
            if (DuplicateOnly.IsChecked == true)
            {
                HashSet<string> duplicateIds = new HashSet<string>(StartupDuplicates.Find(Inventory).SelectMany(g => g.Entries).Select(e => e.Id));
                rows = rows.Where(e => duplicateIds.Contains(e.Id)).ToList();
            }
            List.ItemsSource = rows; foreach (StartupManager.Entry row in rows.Where(e => ids.Contains(e.Id))) List.SelectedItems.Add(row);
            UpdateDetails();
            if (scroller != null) scroller.ScrollToVerticalOffset(offset);
            if (!Busy) status.Text = Summary();
        }
        static ScrollViewer FindScroll(DependencyObject element)
        {
            ScrollViewer viewer = element as ScrollViewer;
            if (viewer != null) return viewer;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            { viewer = FindScroll(VisualTreeHelper.GetChild(element, i)); if (viewer != null) return viewer; }
            return null;
        }
        void SetBusy(bool busy, string message)
        {
            Busy = busy; refresh.IsEnabled = !busy; tab.IsEnabled = state.IsEnabled = scope.IsEnabled = !busy;
            status.Text = message; UpdateDetails();
        }
        bool modifying;
        internal async Task RefreshAsync()
        {
            if (Busy || closed || editor != null || AppDialogs.Busy(Dialog)) return;
            SetBusy(true, "正在后台读取启动项…");
            try
            {
                StartupManager.Inventory inventory = await StartupManager.RunSta(platform.Scan);
                if (closed) return;
                // 通知补读不应清掉同一快照的主动授权入口；只有外部定义/状态改变才作废。
                StartupManager.Entry denied = deniedEntry;
                Inventory = inventory; deniedEntry = null; Rebuild();
                if (denied != null && Inventory.Entries.Any(e => StartupManager.SameSnapshot(denied, e)))
                { deniedEntry = denied; UpdateDetails(); }
                status.Text = Summary();
            }
            catch (Exception ex) { if (!closed) status.Text = "读取失败，保留上次结果：" + ex.GetBaseException().Message; }
            finally { if (!closed) { Busy = false; refresh.IsEnabled = tab.IsEnabled = state.IsEnabled = scope.IsEnabled = true; UpdateDetails(); refreshBinding.Resume(); } }
        }
        string Summary()
        {
            return "已发现 " + Inventory.Entries.Count + " 项 · 配置为启用 " + Inventory.Entries.Count(e => e.State == StartupManager.State.Enabled)
                + " 项（含高级只读） · 商店应用请在 Windows 启动设置管理。"
                + (state.SelectedIndex == 4 ? "\n当前隐藏已禁用项；切换“已禁用”或“全部状态”可查看、重新启用。" : "")
                + (StartupDuplicates.Find(Inventory).Count == 0 ? "" : "\n发现 " + StartupDuplicates.Find(Inventory).Count + " 组同目标重复候选（含禁用）；只看重复入口后从更多核对去重。")
                + (lastDedupMessage.Length == 0 ? "" : "\n上次去重：" + lastDedupMessage)
                + (lastChangeMessage.Length == 0 ? "" : "\n上次修改：" + lastChangeMessage)
                + (Inventory.Warnings.Count == 0 ? "" : "\n部分来源未完整读取：" + string.Join("；", Inventory.Warnings.Take(4)) + (Inventory.Warnings.Count > 4 ? "；另有 " + (Inventory.Warnings.Count - 4) + " 项读取提示" : ""));
        }
        void UpdateDetails()
        {
            if (details == null) return;
            StartupManager.Entry e = List.SelectedItem as StartupManager.Entry;
            change.IsEnabled = !Busy && e != null && e.CanChange && e.State != StartupManager.State.Unknown;
            undo.IsEnabled = !Busy && (receipt != null || batchReceipts.Count > 0);
            location.IsEnabled = e != null && !string.IsNullOrEmpty(e.Executable);
            system.IsEnabled = e != null;
            bool needsAuthorization = deniedEntry != null && StartupManager.SameSnapshot(deniedEntry, e);
            string action = needsAuthorization ? "授权" + (deniedEnabled ? "启用" : "禁用") + "此入口…" : e != null && e.State == StartupManager.State.Enabled ? "禁用所选" : "启用所选";
            change.Content = Ui.T(action, 12, Ui.Fg); AutomationProperties.SetName(change, action);
            if (e == null) { details.Text = "选择一项查看路径、触发条件和权限说明。"; return; }
            details.Text = e.Name + " · " + e.Source + " · " + e.Scope + " · " + e.Status
                + "\n入口来源：" + e.Ownership
                + (e.ManagedPlan == null ? "" : "\n运行情况：" + e.ExecutionStatus)
                + (e.Publisher.Length == 0 ? "" : "\n安装登记发布者：" + e.Publisher + "（不是签名验证）")
                + "\n命令：" + e.Command + "\n来源：" + e.Location + (e.ValueName.Length == 0 ? "" : "\\" + e.ValueName)
                + (e.Wow32 ? "（32 位注册表视图）" : "")
                + (e.Trigger.Length == 0 ? "" : "\n触发：" + e.Trigger)
                + "\n权限：" + (e.CanChange ? e.AllUsers ? "机器级修改可能需要管理员授权。" : "按当前账户权限修改；受保护项目需授权。" : "仅可查看。")
                + (e.Limitation.Length == 0 ? "" : "\n" + e.Limitation)
                + (StartupManager.OtherEnabled(Inventory, e) == 0 ? "" : "\n同一程序还有 " + StartupManager.OtherEnabled(Inventory, e) + " 条已启用入口，关闭本条不会关闭其他入口。")
                + "\n不删除定义、不结束进程；开关只影响下一次自动启动。";
            StartupDuplicates.Group group = StartupDuplicates.For(Inventory, e);
            if (group != null) details.Text += "\n重复候选共 " + group.Entries.Count + " 条（含禁用），不同参数／触发策略须核对。归位任务可从更多保留所选并去重，原有入口不会自动删除。"
                + (group.Recommended == null ? "" : "\n推荐保留：" + StartupDuplicates.Policy(group.Recommended));
        }
        internal async Task DeduplicateSelectedAsync(bool confirm = true)
        {
            StartupManager.Entry keep = List.SelectedItem as StartupManager.Entry;
            if (Busy || closed || keep == null || keep.ManagedPlan == null) return;
            StartupDuplicates.Group group = StartupDuplicates.For(Inventory, keep);
            if (group == null) { status.Text = "此目标没有重复入口。"; return; }
            StartupManager.Entry[] victims = group.Entries.Where(e => e.ManagedPlan != null && e.Id != keep.Id).Select(e => e.Copy()).ToArray();
            if (victims.Length == 0) { status.Text = "重复项都是原有／未知入口，请逐条核对开关；不会自动删除。"; return; }
            keep = keep.Copy();
            if (confirm && !await AppDialogs.ConfirmAsync(Dialog, "核对自启去重", "保留以下策略与启用状态：\n" + StartupDuplicates.Policy(keep)
                + "\n\n备份后移除以下 " + victims.Length + " 条归位任务（不同方式不会合并）：\n" + string.Join("\n", victims.Select(StartupDuplicates.Policy))
                + "\n\n软件／系统原有入口不改动；不结束程序。任务XML保存到config/startup-backups，可在任务计划程序导入恢复。",
                "备份并去重")) return;
            SetBusy(true, "正在后台核对、备份并去除重复任务…"); modifying = true;
            try
            {
                string backupRoot = duplicateBackupRoot();
                StartupDuplicates.Result result = await StartupManager.RunSta(delegate { return StartupDuplicates.RemoveExtras(duplicatePlatform, keep, victims, backupRoot); });
                Inventory.Entries.RemoveAll(e => result.Removed.Contains(e.Id));
                if (result.Removed.Count > 0) { receipt = null; batchReceipts.Clear(); if (onChanged != null) onChanged(); }
                lastDedupMessage = result.Message; Rebuild(); status.Text = result.Message;
            }
            catch (Exception ex) { status.Text = "去重未确认，请刷新核对，不重做：" + ex.GetBaseException().Message; }
            finally { modifying = false; Busy = false; refresh.IsEnabled = tab.IsEnabled = state.IsEnabled = scope.IsEnabled = true; UpdateDetails(); refreshBinding.Resume(); }
        }
        internal async Task ChangeSelectedAsync(bool confirm = true)
        {
            StartupManager.Entry e = List.SelectedItem as StartupManager.Entry;
            if (Busy || closed || AppDialogs.Busy(Dialog) || e == null || !e.CanChange || e.State == StartupManager.State.Unknown) return;
            bool elevated = deniedEntry != null && StartupManager.SameSnapshot(deniedEntry, e);
            bool enabled = elevated ? deniedEnabled : e.State != StartupManager.State.Enabled;
            StartupManager.Entry expected = (elevated ? deniedEntry : e).Copy();
            if (confirm && (e.NeedsConfirmation || elevated) && !await AppDialogs.ConfirmAsync(Dialog, "确认启动项修改",
                (enabled ? "启用" : "禁用") + "「" + e.Name + "」？\n" + e.Scope + "；只修改此入口，不结束当前进程。\n" + e.Limitation
                + (elevated ? "\n随后由 Windows 请求管理员授权。" : ""),
                (elevated ? "授权" : "") + (enabled ? "启用" : "禁用") + "此入口")) { refreshBinding.Resume(); return; }
            SetBusy(true, elevated ? "等待指定项目授权与结果核对…" : "正在核对并修改所选启动项…");
            modifying = true;
            try
            {
                StartupManager.Result result = elevated ? await authorize(expected, enabled)
                    : await StartupManager.RunSta(delegate { return StartupManager.Change(platform, expected, enabled); });
                if (!closed) ApplyResult(result, e, enabled, false);
            }
            catch (Exception ex) { if (!closed) status.Text = lastChangeMessage = "结果未确认，请刷新核对：" + ex.GetBaseException().Message; }
            finally { modifying = false; if (!closed) { Busy = false; refresh.IsEnabled = tab.IsEnabled = state.IsEnabled = scope.IsEnabled = true; UpdateDetails(); refreshBinding.Resume(); } }
        }
        internal async Task UndoAsync()
        {
            if (!Busy && !closed && batchReceipts.Count > 0)
            {
                SetBusy(true, "正在核对并撤销本次批量修改…"); modifying = true;
                try
                {
                    StartupManager.Receipt[] saved = batchReceipts.ToArray();
                    StartupManager.Result[] results = await StartupManager.RunSta(delegate { return saved.Reverse().Select(r => StartupManager.Undo(platform, r)).ToArray(); });
                    batchReceipts.Clear();
                    status.Text = "批量撤销：成功 " + results.Count(r => r.Success) + "，停止／失败 " + results.Count(r => !r.Success) + "。外部变化不覆盖。";
                }
                finally { modifying = false; Busy = false; refresh.IsEnabled = tab.IsEnabled = state.IsEnabled = scope.IsEnabled = true; UpdateDetails(); refreshBinding.Request(); }
                return;
            }
            if (Busy || closed || receipt == null) return;
            StartupManager.Receipt previous = receipt;
            SetBusy(true, "正在核对并撤销本次修改…");
            modifying = true;
            try
            {
                StartupManager.Result result = await StartupManager.RunSta(delegate { return StartupManager.Undo(platform, previous); });
                if (closed) return;
                if (result.AccessDenied)
                {
                    Busy = false;
                    if (await AppDialogs.ConfirmAsync(Dialog, "撤销启动项修改", "撤销此项目需要管理员授权，是否继续？"))
                    { SetBusy(true, "等待撤销授权…"); result = await authorize(previous.After.Copy(), previous.BeforeEnabled); }
                }
                if (!closed) ApplyResult(result, previous.After, previous.BeforeEnabled, true);
            }
            catch (Exception ex) { if (!closed) status.Text = "撤销未确认，请刷新核对：" + ex.GetBaseException().Message; }
            finally { modifying = false; if (!closed) { Busy = false; refresh.IsEnabled = tab.IsEnabled = state.IsEnabled = scope.IsEnabled = true; UpdateDetails(); refreshBinding.Resume(); } }
        }
        internal async Task DisableManyAsync(bool confirm = true)
        {
            if (Busy || closed) return;
            StartupManager.Entry[] selected = List.SelectedItems.Cast<StartupManager.Entry>().Select(e => e.Copy()).ToArray();
            if (selected.Length == 0 || selected.Length > 200) { status.Text = "请选择1至200项；不默认全选。"; return; }
            if (confirm && !await AppDialogs.ConfirmAsync(Dialog, "批量禁用", "禁用所选 " + selected.Length + " 条入口？不结束进程、不删除定义。\n"
                + string.Join("\n", selected.Select(e => e.Name + " · " + e.Scope + (e.NeedsConfirmation ? " · " + e.Limitation : ""))),
                "禁用所选")) return;
            cancelBatch = false; SetBusy(true, "逐项核对禁用；可停止后续项目…"); modifying = true;
            try
            {
                StartupManager.Batch batch = await StartupManager.RunSta(delegate { return StartupManager.ChangeMany(platform, selected, false, delegate { return cancelBatch; }); });
                batchReceipts.Clear(); batchReceipts.AddRange(batch.Receipts); receipt = null;
                foreach (StartupManager.Result r in batch.Results)
                    if (r.Current != null) { int i = Inventory.Entries.FindIndex(e => e.Id == r.Current.Id); if (i >= 0) Inventory.Entries[i] = r.Current; }
                Rebuild(); status.Text = "批量完成：成功 " + batch.Results.Count(r => r.Success) + "，失败／未确认 " + batch.Results.Count(r => !r.Success) + "，只读跳过 " + batch.Skipped
                    + "。\n" + string.Join("；", batch.Results.Where(r => !r.Success).Select(r => (r.Current == null ? "" : r.Current.Name + "：") + r.Message));
            }
            finally { modifying = false; Busy = false; refresh.IsEnabled = tab.IsEnabled = state.IsEnabled = scope.IsEnabled = true; UpdateDetails(); refreshBinding.Resume(); }
        }
        async Task RemoveOwnedAsync()
        {
            StartupManager.Entry e = List.SelectedItem as StartupManager.Entry;
            if (Busy || e == null || e.ManagedPlan == null) { status.Text = "仅可移除可核对的归位自有入口；原有入口只禁用。"; return; }
            if (!await AppDialogs.ConfirmAsync(Dialog, "移除自启", "移除归位创建的「" + e.Name + "」？不结束目标程序，守护在下次核对时停止。", "移除入口")) return;
            SetBusy(true, "正在核对并移除自有入口…"); modifying = true;
            try
            {
                StartupManager.Result r = await StartupManager.RunSta(delegate { return ManagedStartup.Remove(new ManagedStartup.WindowsPlatform(), e.Copy()); });
                if (r.AccessDenied && await AppDialogs.ConfirmAsync(Dialog, "授权移除", "移除此归位入口需要管理员授权，是否继续？"))
                    r = await StartupManager.RunSta(delegate { return StartupElevation.Change(Process.GetCurrentProcess().MainModule.FileName, e.Copy(), false, null, true); });
                if (r.Success) { Inventory.Entries.RemoveAll(item => item.Id == e.Id); receipt = null; batchReceipts.Clear(); Rebuild(); }
                if (r.Changed || r.Unconfirmed) StartupStateHub.Publish();
                status.Text = r.Message;
            }
            finally { modifying = false; Busy = false; refresh.IsEnabled = tab.IsEnabled = state.IsEnabled = scope.IsEnabled = true; UpdateDetails(); refreshBinding.Resume(); }
        }
        void ApplyResult(StartupManager.Result result, StartupManager.Entry e, bool enabled, bool isUndo)
        {
            deniedEntry = null;
            // 辅助进程的静态通知无法跨进程传回；未确认结果同样需要各入口补读。
            if (result.Changed || result.Unconfirmed) StartupStateHub.Publish();
            if (result.Success)
            {
                if (result.Current != null) result.Current.Publisher = e.Publisher;
                if (result.Current != null)
                {
                    int index = Inventory.Entries.FindIndex(item => item.Id == e.Id);
                    if (index >= 0) Inventory.Entries[index] = result.Current;
                }
                receipt = isUndo ? null : result.Receipt ?? receipt;
                if (result.Changed) batchReceipts.Clear();
                Rebuild(); if (onChanged != null) onChanged();
            }
            else if (result.AccessDenied && !isUndo) { deniedEntry = e.Copy(); deniedEnabled = enabled; }
            if (result.Unconfirmed) { receipt = null; e.CanChange = false; e.Limitation = "本次修改结果未确认，请刷新后核对。"; }
            lastChangeMessage = result.Message + (result.AccessDenied ? " 尚未完成修改；请点击“授权" + (enabled ? "启用" : "禁用") + "此入口…”并在 Windows 提示中确认。" : "")
                + (result.Success && StartupManager.OtherEnabled(Inventory, result.Current ?? e) > 0 ? " 同一程序仍有其他已启用入口。" : "");
            status.Text = lastChangeMessage;
        }
        void OpenLocation()
        {
            StartupManager.Entry e = List.SelectedItem as StartupManager.Entry;
            if (e == null || e.Executable.Length == 0) return;
            if (!File.Exists(e.Executable)) { status.Text = "目标文件不存在或不可读，未打开文件位置。"; return; }
            Launch(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "/select,\"" + e.Executable + "\"");
        }
        void OpenSystem()
        {
            StartupManager.Entry e = List.SelectedItem as StartupManager.Entry;
            if (e == null) return;
            if (e.Kind == StartupManager.Kind.Task) Launch(SystemTool("mmc.exe"), "\"" + SystemTool("taskschd.msc") + "\"");
            else if (e.Kind == StartupManager.Kind.Service) Launch(SystemTool("mmc.exe"), "\"" + SystemTool("services.msc") + "\"");
            else if (e.Kind == StartupManager.Kind.Driver) Launch(SystemTool("msinfo32.exe"), "");
            else if (e.Kind == StartupManager.Kind.StartupFolder) Launch(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + e.Location + "\"");
            else if (e.Kind == StartupManager.Kind.RunOnce) Launch(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "regedit.exe"), "");
            else Launch("ms-settings:startupapps", "");
        }
        static string SystemTool(string name) { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), name); }
        void Launch(string file, string args)
        {
            try { Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true }); }
            catch (Exception ex) { status.Text = "系统位置未能打开：" + ex.Message; }
        }
    }
}
