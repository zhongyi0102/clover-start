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
    sealed partial class StartupManagerWindow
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
        internal readonly TextBox Search = new Wpf.Ui.Controls.TextBox();
        internal readonly ListView List = new ListView();
        internal readonly CheckBox DuplicateOnly = new CheckBox();
        internal string OperationStatus { get { return operationStatus; } }
        string operationStatus = "尚未扫描。";
        readonly ComboBox tab, state, scope;
        readonly List<Button> tabButtons = new List<Button>();
        readonly List<Border> tabUnderlines = new List<Border>();
        internal ComboBox StateFilter { get { return state; } }
        internal ComboBox SourceFilter { get { return tab; } }
        readonly TextBlock status;
        readonly Button refresh;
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
        internal static void Open(Window owner, Action onChanged, string initialQuery = null)
        {
            if (instance != null && !instance.closed)
            {
                AppWindows.RestoreAndActivate(instance.Dialog);
                if (!string.IsNullOrWhiteSpace(initialQuery)) instance.ApplyDeepLinkQuery(initialQuery);
                return;
            }
            instance = new StartupManagerWindow(owner, new WindowsStartupPlatform(), onChanged, null);
            StartupManagerWindow opened = instance;
            opened.Dialog.Closed += delegate { if (instance == opened) instance = null; };
            if (!string.IsNullOrWhiteSpace(initialQuery)) opened.ApplyDeepLinkQuery(initialQuery);
            AppWindows.ShowWorkspace("startup-manager", opened.Dialog);
        }
        void ApplyDeepLinkQuery(string query)
        {
            if (state != null) state.SelectedIndex = 0;
            if (Search != null) { Search.Text = query.Trim(); Search.CaretIndex = Search.Text.Length; }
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
            Dialog.Title = "归位 · 启动项管理"; Dialog.Width = Math.Min(1000, workArea.Width); Dialog.Height = Math.Min(640, workArea.Height); Dialog.MinWidth = Math.Min(620, workArea.Width); Dialog.MinHeight = Math.Min(460, workArea.Height);
            ConfigureDialog(owner);
            Grid root = new Grid { Margin = new Thickness(Ui.S.Lg, Ui.S.Md, Ui.S.Lg, Ui.S.Md) };
            root.ColumnDefinitions.Add(new ColumnDefinition());
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
            for (int i = 0; i < 4; i++) root.RowDefinitions.Add(new RowDefinition { Height = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });

            // Row 0：左侧分类标签页（与设置窗口一致的下划线样式）+ 右侧操作按钮，去掉重复大标题
            DockPanel headerRow = new DockPanel { Margin = new Thickness(0, 0, 0, Ui.S.Sm) };

            StackPanel topActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            Button add = Button("添加自启…", delegate { OpenEditor(null); });
            add.Background = Ui.Accent; add.BorderBrush = Ui.Accent; add.Content = Ui.T("添加自启…", 12, Brushes.White, FontWeights.SemiBold);
            refresh = Button("刷新", async delegate { await RefreshAsync(); });
            Button moreTop = null;
            moreTop = Button("⋯", delegate { OpenMoreMenu(moreTop); });
            moreTop.Margin = new Thickness(0);
            moreTop.MinWidth = 32;
            moreTop.ToolTip = "更多操作";
            topActions.Children.Add(add);
            topActions.Children.Add(refresh);
            topActions.Children.Add(moreTop);
            DockPanel.SetDock(topActions, Dock.Right);
            headerRow.Children.Add(topActions);

            tab = Combo("来源", new[] { "启动应用", "计划任务", "高级只读" });
            tab.SelectionChanged += delegate { UpdateTabVisuals(); };
            StackPanel tabStrip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
            string[] tabLabels = { "启动应用", "计划任务", "高级只读" };
            for (int i = 0; i < tabLabels.Length; i++)
            {
                int index = i;
                StackPanel tabInner = new StackPanel();
                TextBlock tabText = Ui.T(tabLabels[i], 13.5, Ui.Sub);
                tabText.Margin = new Thickness(4, 4, 4, 6);
                Border underline = new Border { Height = 2.5, CornerRadius = new CornerRadius(1.25), Background = Ui.Accent, Visibility = Visibility.Hidden };
                tabInner.Children.Add(tabText);
                tabInner.Children.Add(underline);

                Button tabBtn = new Button
                {
                    Content = tabInner,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(6, 0, 6, 0),
                    Margin = new Thickness(0, 0, Ui.S.Sm, 0),
                    Cursor = Cursors.Hand,
                    Template = TabButtonTemplate()
                };
                AutomationProperties.SetName(tabBtn, tabLabels[i]);
                tabBtn.Click += delegate { if (!Busy) tab.SelectedIndex = index; };
                tabButtons.Add(tabBtn);
                tabUnderlines.Add(underline);
                tabStrip.Children.Add(tabBtn);
            }
            headerRow.Children.Add(tabStrip);
            Grid.SetColumnSpan(headerRow, 2); root.Children.Add(headerRow);

            // Row 1：左侧搜索框自适应拉满 + 右侧统一胶囊风格筛选器（零多余空白）
            DockPanel toolRow = new DockPanel { Margin = new Thickness(0, 0, 0, Ui.S.Sm) };

            StackPanel filterPills = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            state = Combo("状态", new[] { "全部状态", "已启用", "已禁用", "只读／未知", "隐藏已禁用" });
            scope = Combo("范围", new[] { "全部范围", "当前用户", "所有用户" });
            state.SelectedIndex = 4;
            state.ToolTip = "默认隐藏已禁用项；切换到“已禁用”或“全部状态”可查看并重新启用。不删除定义，未知状态仍显示。";
            AutomationProperties.SetHelpText(state, "隐藏已禁用只是显示筛选，不删除启动项。可切换已禁用或全部状态查看和重新启用。");
            state.Margin = new Thickness(0, 0, Ui.S.Xs, 0);
            scope.Margin = new Thickness(0, 0, Ui.S.Xs, 0);
            DuplicateOnly.Content = "只看重复入口";
            DuplicateOnly.MinHeight = 32;
            DuplicateOnly.VerticalAlignment = VerticalAlignment.Center;
            DuplicateOnly.Cursor = Cursors.Hand;
            DuplicateOnly.Template = ChipCheckTemplate();
            AutomationProperties.SetName(DuplicateOnly, "只看重复入口");
            DuplicateOnly.Checked += delegate { Rebuild(); }; DuplicateOnly.Unchecked += delegate { Rebuild(); };
            filterPills.Children.Add(state);
            filterPills.Children.Add(scope);
            filterPills.Children.Add(DuplicateOnly);
            DockPanel.SetDock(filterPills, Dock.Right);
            toolRow.Children.Add(filterPills);

            Grid searchBoxHost = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, Ui.S.Sm, 0) };
            Wpf.Ui.Controls.TextBox fluentSearch = Search as Wpf.Ui.Controls.TextBox;
            if (fluentSearch != null)
            {
                fluentSearch.PlaceholderText = "搜索名称、发布者或命令";
                fluentSearch.Icon = new Wpf.Ui.Controls.SymbolIcon { Symbol = Wpf.Ui.Controls.SymbolRegular.Search24 };
            }
            Search.MinHeight = 32;
            Search.Background = Ui.SearchBg; Search.Foreground = Ui.Fg; Search.CaretBrush = Ui.Fg;
            Search.BorderBrush = Ui.Line; Search.Padding = new Thickness(Ui.S.Sm, Ui.S.Xs, 54, Ui.S.Xs);
            AutomationProperties.SetName(Search, "搜索启动项名称、发布者或路径");
            searchBoxHost.Children.Add(Search);

            Border shortcutBadge = new Border
            {
                Background = Ui.Bg,
                BorderBrush = Ui.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                IsHitTestVisible = false,
                Child = Ui.T("Ctrl+F", 10.5, Ui.Sub)
            };
            searchBoxHost.Children.Add(shortcutBadge);
            Action updateShortcutHint = delegate { shortcutBadge.Visibility = (Search.Text.Length == 0 && !Search.IsKeyboardFocused) ? Visibility.Visible : Visibility.Collapsed; };
            Search.TextChanged += delegate { updateShortcutHint(); Rebuild(); };
            Search.GotKeyboardFocus += delegate { updateShortcutHint(); };
            Search.LostKeyboardFocus += delegate { updateShortcutHint(); };
            toolRow.Children.Add(searchBoxHost);

            Grid.SetRow(toolRow, 1); Grid.SetColumnSpan(toolRow, 2); root.Children.Add(toolRow);
            UpdateTabVisuals();

            Border tableCard = BuildTableCard();
            Grid.SetRow(tableCard, 2); Grid.SetColumnSpan(tableCard, 2); root.Children.Add(tableCard);

            // 底部单行状态条（参考 Argus 底部信息栏）
            DockPanel footer = new DockPanel { Margin = new Thickness(2, Ui.S.Sm, 2, 0) };
            TextBlock footerHint = Ui.T("禁用后可重新启用。更改“所有用户”的启动项需要管理员权限。", 11.5, Ui.Sub);
            footerHint.VerticalAlignment = VerticalAlignment.Center;
            footerHint.Margin = new Thickness(Ui.S.Md, 0, 0, 0);
            DockPanel.SetDock(footerHint, Dock.Right);
            footer.Children.Add(footerHint);

            status = Ui.T("尚未扫描。", 12, Ui.Sub);
            status.TextTrimming = TextTrimming.CharacterEllipsis;
            status.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetName(status, "启动项扫描与操作状态");
            footer.Children.Add(status);
            Grid.SetRow(footer, 3); Grid.SetColumnSpan(footer, 2); root.Children.Add(footer);

            listPage = root; pageHost.Content = root; Dialog.Content = pageHost;
            refreshBinding = new StartupRefreshBinding(Dialog, RefreshAsync, delegate { return Busy || editor != null || AppDialogs.Busy(Dialog); });
            Dialog.Loaded += delegate { Search.Focus(); refreshBinding.Request(); };
            Dialog.Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e)
            {
                if (Busy && modifying) { e.Cancel = true; SetStatus("正在修改／核对启动项，请等待结果后关闭；不重复执行。"); }
            };
            Dialog.Closed += delegate { closed = true; if (editor != null) editor.Detach(); refreshBinding.Dispose(); };
            Dialog.KeyDown += async delegate(object sender, KeyEventArgs e)
            {
                if (e.Handled) return;
                if (editor != null) return;
                if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { Search.Focus(); Search.SelectAll(); e.Handled = true; }
                else if (e.Key == Key.Escape) { if (Search.Text.Length > 0) Search.Clear(); else Dialog.Close(); e.Handled = true; }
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
        void UpdateTabVisuals()
        {
            int active = tab == null ? 0 : tab.SelectedIndex;
            for (int i = 0; i < tabButtons.Count; i++)
            {
                bool selected = i == active;
                StackPanel inner = tabButtons[i].Content as StackPanel;
                TextBlock label = inner != null && inner.Children.Count > 0 ? inner.Children[0] as TextBlock : null;
                if (label != null)
                {
                    label.Foreground = selected ? Ui.Fg : Ui.Sub;
                    label.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
                }
                tabUnderlines[i].Visibility = selected ? Visibility.Visible : Visibility.Hidden;
            }
        }
        static ControlTemplate TabButtonTemplate()
        {
            ControlTemplate template = new ControlTemplate(typeof(Button));
            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border), "TabBg");
            border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(Ui.R.Sm));
            border.SetBinding(Border.PaddingProperty, new Binding("Padding") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            FrameworkElementFactory content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(content);
            template.VisualTree = border;
            Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, new Binding { Source = Ui.Hover }, "TabBg"));
            template.Triggers.Add(hover);
            return template;
        }
        static ControlTemplate ChipCheckTemplate()
        {
            ControlTemplate template = new ControlTemplate(typeof(CheckBox));
            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border), "ChipBorder");
            border.SetBinding(Border.BackgroundProperty, new Binding { Source = Ui.SearchBg });
            border.SetBinding(Border.BorderBrushProperty, new Binding { Source = Ui.Line });
            border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(Ui.R.Sm));
            border.SetValue(Border.PaddingProperty, new Thickness(10, 5, 10, 5));
            FrameworkElementFactory text = new FrameworkElementFactory(typeof(TextBlock), "ChipText");
            text.SetBinding(TextBlock.TextProperty, new Binding("Content") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            text.SetValue(TextBlock.FontSizeProperty, 12.0);
            text.SetBinding(TextBlock.ForegroundProperty, new Binding { Source = Ui.Fg });
            text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(text);
            template.VisualTree = border;

            Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, new Binding { Source = Ui.Hover }, "ChipBorder"));
            template.Triggers.Add(hover);

            Trigger checkedState = new Trigger { Property = System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, Value = true };
            checkedState.Setters.Add(new Setter(Border.BackgroundProperty, new Binding { Source = Ui.AccentSoft }, "ChipBorder"));
            checkedState.Setters.Add(new Setter(Border.BorderBrushProperty, new Binding { Source = Ui.Accent }, "ChipBorder"));
            checkedState.Setters.Add(new Setter(TextBlock.ForegroundProperty, new Binding { Source = Ui.Accent }, "ChipText"));
            template.Triggers.Add(checkedState);
            return template;
        }
        internal static ControlTemplate ComboTemplate()
        {
            ControlTemplate template = new ControlTemplate(typeof(ComboBox));
            FrameworkElementFactory grid = new FrameworkElementFactory(typeof(Grid));
            FrameworkElementFactory toggle = new FrameworkElementFactory(typeof(System.Windows.Controls.Primitives.ToggleButton));
            toggle.SetValue(Control.OverridesDefaultStyleProperty, true);
            toggle.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
            toggle.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
            toggle.SetValue(FrameworkElement.CursorProperty, Cursors.Hand);
            toggle.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding("IsDropDownOpen") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent), Mode = BindingMode.TwoWay });
            ControlTemplate toggleTemplate = new ControlTemplate(typeof(System.Windows.Controls.Primitives.ToggleButton));
            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border), "ComboChrome");
            border.SetBinding(Border.BackgroundProperty, new Binding { Source = Ui.SearchBg }); border.SetBinding(Border.BorderBrushProperty, new Binding { Source = Ui.Line });
            border.SetValue(Border.BorderThicknessProperty, new Thickness(1)); border.SetValue(Border.CornerRadiusProperty, new CornerRadius(Ui.R.Sm));
            toggleTemplate.VisualTree = border; toggle.SetValue(Control.TemplateProperty, toggleTemplate); grid.AppendChild(toggle);
            Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, new Binding { Source = Ui.Hover }, "ComboChrome"));
            toggleTemplate.Triggers.Add(hover);
            Trigger focus = new Trigger { Property = UIElement.IsKeyboardFocusWithinProperty, Value = true };
            focus.Setters.Add(new Setter(Border.BorderBrushProperty, new Binding { Source = Ui.Accent }, "ComboChrome"));
            toggleTemplate.Triggers.Add(focus);
            FrameworkElementFactory label = new FrameworkElementFactory(typeof(TextBlock));
            label.SetBinding(TextBlock.TextProperty, new Binding("SelectionBoxItem") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            label.SetValue(TextBlock.FontSizeProperty, 12.0);
            label.SetBinding(TextBlock.ForegroundProperty, new Binding { Source = Ui.Fg }); label.SetValue(FrameworkElement.MarginProperty, new Thickness(10, 6, 26, 6));
            label.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            label.SetValue(UIElement.IsHitTestVisibleProperty, false); grid.AppendChild(label);
            FrameworkElementFactory arrow = new FrameworkElementFactory(typeof(TextBlock)); arrow.SetValue(TextBlock.TextProperty, "⌄");
            arrow.SetBinding(TextBlock.ForegroundProperty, new Binding { Source = Ui.Sub }); arrow.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
            arrow.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            arrow.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 9, 2)); arrow.SetValue(UIElement.IsHitTestVisibleProperty, false); grid.AppendChild(arrow);
            FrameworkElementFactory popup = new FrameworkElementFactory(typeof(System.Windows.Controls.Primitives.Popup), "PART_Popup");
            popup.SetBinding(System.Windows.Controls.Primitives.Popup.IsOpenProperty, new Binding("IsDropDownOpen") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent), Mode = BindingMode.TwoWay });
            popup.SetValue(System.Windows.Controls.Primitives.Popup.PlacementProperty, System.Windows.Controls.Primitives.PlacementMode.Bottom);
            popup.SetValue(System.Windows.Controls.Primitives.Popup.AllowsTransparencyProperty, true);
            FrameworkElementFactory surface = new FrameworkElementFactory(typeof(Border));
            surface.SetBinding(Border.BackgroundProperty, new Binding { Source = Ui.Bg }); surface.SetBinding(Border.BorderBrushProperty, new Binding { Source = Ui.Line });
            surface.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            surface.SetValue(Border.CornerRadiusProperty, new CornerRadius(Ui.R.Sm));
            surface.SetBinding(FrameworkElement.MinWidthProperty, new Binding("ActualWidth") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            FrameworkElementFactory items = new FrameworkElementFactory(typeof(ItemsPresenter)); surface.AppendChild(items); popup.AppendChild(surface); grid.AppendChild(popup);
            template.VisualTree = grid; return template;
        }
        void OpenMoreMenu(UIElement target)
        {
            ContextMenu menu = new ContextMenu();
            MenuItem undoItem = new MenuItem { Header = "撤销本次修改", IsEnabled = !Busy && (receipt != null || batchReceipts.Count > 0) };
            undoItem.Click += async delegate { await UndoAsync(); }; menu.Items.Add(undoItem);
            MenuItem batch = new MenuItem { Header = "禁用所选自启项…", IsEnabled = !Busy && List.SelectedItems.Count > 0 };
            batch.Click += async delegate { await DisableManyAsync(); }; menu.Items.Add(batch);
            MenuItem stop = new MenuItem { Header = "停止后续批量操作", IsEnabled = Busy && modifying };
            stop.Click += delegate { cancelBatch = true; }; menu.Items.Add(stop);
            menu.Items.Add(new Separator());
            StartupManager.Entry selected = List.SelectedItem as StartupManager.Entry;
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
            menu.Items.Add(new Separator());
            MenuItem winSettings = new MenuItem { Header = "打开 Windows 启动设置…" };
            winSettings.Click += delegate { Launch("ms-settings:startupapps", ""); }; menu.Items.Add(winSettings);
            menu.PlacementTarget = target; menu.IsOpen = true;
        }
        void SetStatus(string full, string compact = null)
        {
            operationStatus = full ?? "";
            string visible = compact ?? operationStatus;
            int newline = visible.IndexOf('\n');
            if (newline >= 0) visible = visible.Substring(0, newline);
            status.Text = visible;
            status.ToolTip = operationStatus;
        }
        internal void Rebuild()
        {
            if (tab == null || state == null || scope == null || status == null) return;
            string[] ids = List.SelectedItems.Cast<StartupManager.Entry>().Select(e => e.Id).ToArray();
            ScrollViewer scroller = FindScroll(List);
            double offset = scroller == null ? 0 : scroller.VerticalOffset;
            List<StartupDuplicates.Group> dupGroups = StartupDuplicates.Find(Inventory);
            int activeDupGroups = dupGroups.Count(g => g.Entries.Count(e => e.State == StartupManager.State.Enabled) >= 2);
            DuplicateOnly.Content = activeDupGroups > 0 ? "重复入口 · " + activeDupGroups : "只看重复入口";
            DuplicateOnly.ToolTip = activeDupGroups > 0
                ? "发现 " + activeDupGroups + " 组同目标重复启用的自启项，点击跨来源合并查看"
                : "只显示指向同一程序的重复启动项（当前无重复启用的项目）";
            IEnumerable<StartupManager.Entry> filtered;
            if (DuplicateOnly.IsChecked == true)
            {
                // 重复项可能跨「启动应用」与「计划任务」，勾选时合并展示成对入口，并按同一目标聚在一起方便对比。
                HashSet<string> duplicateIds = new HashSet<string>(dupGroups.SelectMany(g => g.Entries).Select(e => e.Id));
                filtered = StartupManager.Filter(Inventory, 0, Search.Text, state.SelectedIndex, scope.SelectedIndex)
                    .Concat(StartupManager.Filter(Inventory, 1, Search.Text, state.SelectedIndex, scope.SelectedIndex))
                    .Where(e => duplicateIds.Contains(e.Id))
                    .GroupBy(e => e.Id).Select(g => g.First());
            }
            else
            {
                filtered = StartupManager.Filter(Inventory, tab.SelectedIndex, Search.Text, state.SelectedIndex, scope.SelectedIndex);
            }
            List<StartupManager.Entry> rows = DuplicateOnly.IsChecked == true
                ? filtered.OrderBy(e => StartupDuplicates.TargetKey(e.Executable), StringComparer.OrdinalIgnoreCase)
                    .ThenByDescending(e => e.State == StartupManager.State.Enabled)
                    .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList()
                : SortRows(filtered);
            List.ItemsSource = rows; foreach (StartupManager.Entry row in rows.Where(e => ids.Contains(e.Id))) List.SelectedItems.Add(row);
            UpdateDetails();
            if (scroller != null) scroller.ScrollToVerticalOffset(offset);
            if (!Busy) SetStatus(Summary(), CompactSummary());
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
            SetStatus(message); UpdateDetails();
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
                SetStatus(Summary(), CompactSummary());
            }
            catch (Exception ex) { if (!closed) SetStatus("读取失败，保留上次结果：" + ex.GetBaseException().Message); }
            finally { if (!closed) { Busy = false; refresh.IsEnabled = tab.IsEnabled = state.IsEnabled = scope.IsEnabled = true; UpdateDetails(); refreshBinding.Resume(); } }
        }
        string CompactSummary()
        {
            List<StartupManager.Entry> tabEntries = StartupManager.Filter(Inventory, tab.SelectedIndex, "", 0, scope.SelectedIndex).ToList();
            int enabledCount = tabEntries.Count(e => e.State == StartupManager.State.Enabled);
            string baseText = "已启用 " + enabledCount + " / 共 " + tabEntries.Count + " 项";
            if (!string.IsNullOrEmpty(lastChangeMessage)) return baseText + " · " + lastChangeMessage;
            return baseText;
        }
        string Summary()
        {
            int enabledCount = Inventory.Entries.Count(e => e.State == StartupManager.State.Enabled);
            return "已启用 " + enabledCount + " / 共 " + Inventory.Entries.Count + " 项"
                + (state.SelectedIndex == 4 ? " · 当前隐藏已禁用项（切换“已禁用”或“全部状态”可查看、重新启用）" : "")
                + (StartupDuplicates.Find(Inventory).Count == 0 ? "" : "\n发现 " + StartupDuplicates.Find(Inventory).Count + " 组同目标重复候选（含禁用）；只看重复入口后从更多核对去重。")
                + (lastDedupMessage.Length == 0 ? "" : "\n上次去重：" + lastDedupMessage)
                + (lastChangeMessage.Length == 0 ? "" : "\n上次修改：" + lastChangeMessage)
                + (Inventory.Warnings.Count == 0 ? "" : "\n部分来源未完整读取：" + string.Join("；", Inventory.Warnings.Take(4)) + (Inventory.Warnings.Count > 4 ? "；另有 " + (Inventory.Warnings.Count - 4) + " 项读取提示" : ""));
        }
        string FormatDetails(StartupManager.Entry e)
        {
            if (e == null) return "";
            string text = e.Name + " · " + e.LocationLabel + " · " + e.Status
                + "\n入口来源：" + e.Ownership
                + (e.ManagedPlan == null ? "" : "\n运行情况：" + e.ExecutionStatus)
                + (e.Publisher.Length == 0 ? "" : "\n发布者：" + e.Publisher)
                + "\n命令：" + e.Command
                + "\n注册/存储位置：" + e.Location + (e.ValueName.Length == 0 ? "" : "\\" + e.ValueName)
                + (e.Wow32 ? "（32 位注册表视图）" : "")
                + (e.Trigger.Length == 0 ? "" : "\n触发条件：" + e.Trigger)
                + (e.Limitation.Length == 0 ? "" : "\n说明：" + e.Limitation)
                + (StartupManager.OtherEnabled(Inventory, e) == 0 ? "" : "\n同一程序还有 " + StartupManager.OtherEnabled(Inventory, e) + " 条已启用入口。");
            StartupDuplicates.Group group = StartupDuplicates.For(Inventory, e);
            if (group != null) text += "\n重复候选共 " + group.Entries.Count + " 条（含禁用）"
                + (group.Recommended == null ? "" : "，推荐保留：" + StartupDuplicates.Policy(group.Recommended));
            return text;
        }
        void UpdateDetails() { }
        async Task ShowPropertiesAsync(StartupManager.Entry e)
        {
            if (e == null || closed || AppDialogs.Busy(Dialog)) return;
            string detailText = FormatDetails(e);
            if (await AppDialogs.ConfirmAsync(Dialog, e.Name + " · 属性", detailText, "复制全部"))
            {
                string error;
                if (!ClipboardService.TrySetText(detailText, out error)) SetStatus(error);
                else SetStatus("已复制「" + e.Name + "」的详细信息。");
            }
        }
        internal async Task DeduplicateSelectedAsync(bool confirm = true)
        {
            StartupManager.Entry keep = List.SelectedItem as StartupManager.Entry;
            if (Busy || closed || keep == null || keep.ManagedPlan == null) return;
            StartupDuplicates.Group group = StartupDuplicates.For(Inventory, keep);
            if (group == null) { SetStatus("此目标没有重复入口。"); return; }
            StartupManager.Entry[] victims = group.Entries.Where(e => e.ManagedPlan != null && e.Id != keep.Id).Select(e => e.Copy()).ToArray();
            if (victims.Length == 0) { SetStatus("重复项都是原有／未知入口，请逐条核对开关；不会自动删除。"); return; }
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
                lastDedupMessage = result.Message; Rebuild(); SetStatus(result.Message);
            }
            catch (Exception ex) { SetStatus("去重未确认，请刷新核对，不重做：" + ex.GetBaseException().Message); }
            finally { modifying = false; Busy = false; refresh.IsEnabled = tab.IsEnabled = state.IsEnabled = scope.IsEnabled = true; UpdateDetails(); refreshBinding.Resume(); }
        }
        internal async Task ChangeSelectedAsync(bool confirm = true)
        {
            StartupManager.Entry e = List.SelectedItem as StartupManager.Entry;
            if (Busy || closed || AppDialogs.Busy(Dialog) || e == null || !e.CanChange || e.State == StartupManager.State.Unknown) return;
            bool elevated = deniedEntry != null && StartupManager.SameSnapshot(deniedEntry, e);
            bool enabled = elevated ? deniedEnabled : e.State != StartupManager.State.Enabled;
            StartupManager.Entry expected = (elevated ? deniedEntry : e).Copy();
            if (confirm && ((e.AllUsers && e.NeedsConfirmation) || elevated) && !await AppDialogs.ConfirmAsync(Dialog, "确认启动项修改",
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
            catch (Exception ex) { if (!closed) { lastChangeMessage = "结果未确认，请刷新核对：" + ex.GetBaseException().Message; SetStatus(lastChangeMessage); } }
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
                    SetStatus("批量撤销：成功 " + results.Count(r => r.Success) + "，停止／失败 " + results.Count(r => !r.Success) + "。外部变化不覆盖。");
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
            catch (Exception ex) { if (!closed) SetStatus("撤销未确认，请刷新核对：" + ex.GetBaseException().Message); }
            finally { modifying = false; if (!closed) { Busy = false; refresh.IsEnabled = tab.IsEnabled = state.IsEnabled = scope.IsEnabled = true; UpdateDetails(); refreshBinding.Resume(); } }
        }
        internal async Task DisableManyAsync(bool confirm = true)
        {
            if (Busy || closed) return;
            StartupManager.Entry[] selected = List.SelectedItems.Cast<StartupManager.Entry>().Select(e => e.Copy()).ToArray();
            if (selected.Length == 0 || selected.Length > 200) { SetStatus("请选择1至200项；不默认全选。"); return; }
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
                Rebuild(); SetStatus("批量完成：成功 " + batch.Results.Count(r => r.Success) + "，失败／未确认 " + batch.Results.Count(r => !r.Success) + "，只读跳过 " + batch.Skipped
                    + "。\n" + string.Join("；", batch.Results.Where(r => !r.Success).Select(r => (r.Current == null ? "" : r.Current.Name + "：") + r.Message)));
            }
            finally { modifying = false; Busy = false; refresh.IsEnabled = tab.IsEnabled = state.IsEnabled = scope.IsEnabled = true; UpdateDetails(); refreshBinding.Resume(); }
        }
        async Task RemoveOwnedAsync()
        {
            StartupManager.Entry e = List.SelectedItem as StartupManager.Entry;
            if (Busy || e == null || e.ManagedPlan == null) { SetStatus("仅可移除可核对的归位自有入口；原有入口只禁用。"); return; }
            if (!await AppDialogs.ConfirmAsync(Dialog, "移除自启", "移除归位创建的「" + e.Name + "」？不结束目标程序，守护在下次核对时停止。", "移除入口")) return;
            SetBusy(true, "正在核对并移除自有入口…"); modifying = true;
            try
            {
                StartupManager.Result r = await StartupManager.RunSta(delegate { return ManagedStartup.Remove(new ManagedStartup.WindowsPlatform(), e.Copy()); });
                if (r.AccessDenied && await AppDialogs.ConfirmAsync(Dialog, "授权移除", "移除此归位入口需要管理员授权，是否继续？"))
                    r = await StartupManager.RunSta(delegate { return StartupElevation.Change(Process.GetCurrentProcess().MainModule.FileName, e.Copy(), false, null, true); });
                if (r.Success) { Inventory.Entries.RemoveAll(item => item.Id == e.Id); receipt = null; batchReceipts.Clear(); Rebuild(); }
                if (r.Changed || r.Unconfirmed) StartupStateHub.Publish();
                SetStatus(r.Message);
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
            SetStatus(lastChangeMessage);
        }
        void OpenLocation()
        {
            StartupManager.Entry e = List.SelectedItem as StartupManager.Entry;
            if (e == null || e.Executable.Length == 0) return;
            if (!File.Exists(e.Executable)) { SetStatus("目标文件不存在或不可读，未打开文件位置。"); return; }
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
            catch (Exception ex) { SetStatus("系统位置未能打开：" + ex.Message); }
        }
    }
}
