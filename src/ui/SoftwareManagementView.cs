using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Clover
{
    sealed partial class SoftwareManagementView
    {
        const double SplitWidth = 780, WorkspaceWidth = 1120, CompactWidth = 760;
        internal readonly Grid Root = new Grid { Visibility = Visibility.Collapsed, Margin = new Thickness(Ui.S.Lg, 6, Ui.S.Lg, 6) };
        internal readonly ListBox List = new ListBox();
        readonly PanelWindow owner;
        readonly string baseDir;
        readonly Func<AppItem[], SoftwareInventory.Snapshot> scan;
        readonly StartupManager.IPlatform startupPlatform;
        readonly Grid content = new Grid { MaxWidth = CompactWidth };
        readonly ColumnDefinition listColumn = new ColumnDefinition();
        readonly ColumnDefinition detailColumn = new ColumnDefinition { Width = new GridLength(0) };
        readonly Grid listRegion = new Grid();
        readonly Border detailPane;
        readonly ContentControl detailHeading = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        readonly ScrollViewer detailScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        readonly TextBlock scanStatus, operationStatus, emptyTitle, emptyHint;
        readonly StackPanel emptyResults;
        readonly Button register, refresh, scopeButton, resetType;
        readonly ComboBox typeFilter;
        readonly ContentControl detailBody = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        List<SoftwareRow> inventoryRows = new List<SoftwareRow>();
        SoftwareInventory.Snapshot snapshot;
        SoftwareInventory.Instance detail;
        bool disposed, active, scanning, dirty = true, writing, picking;
        bool wide, synchronizingList, directDetail, revealOnListReturn;
        string query = "", selectedId, registeredPath;
        SoftwareRow detailRow;
        double directReturnOffset, compactListOffset;
        bool otherInstallations;
        string mainQuery = "", mainSelection;
        double mainOffset;
        int mainType;
        int scrollRequest;

        internal SoftwareManagementView(PanelWindow owner, string baseDir, Func<AppItem[], SoftwareInventory.Snapshot> scan,
            StartupManager.IPlatform startupPlatform = null)
        {
            this.owner = owner; this.baseDir = baseDir; this.scan = scan;
            this.startupPlatform = startupPlatform ?? new WindowsStartupPlatform();
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            content.RowDefinitions.Add(new RowDefinition());
            var shell = new Border
            {
                Background = Ui.GlassStrip,
                BorderBrush = Ui.Edge,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(Ui.R.Md),
                IsHitTestVisible = false
            };
            Grid.SetRowSpan(shell, 2);
            content.Children.Add(shell);
            Root.Children.Add(content);

            var toolbar = new StackPanel();
            var topGrid = new Grid();
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var toolRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            typeFilter = MakeTypeFilter();
            register = ActionButton("登记便携程序…", PickPortable);
            register.Background = Ui.AccentSoft;
            register.BorderBrush = Ui.Line;
            register.MouseLeave += delegate { register.Background = Ui.AccentSoft; };
            refresh = ActionButton("刷新", RequestScan);
            scopeButton = ActionButton("查其他已安装软件", ToggleInstallScope);
            refresh.ToolTip = "重新读取软件来源（F5）";
            scopeButton.ToolTip = "单独浏览未加入『全部』的安装。输入关键词也能直接找到。";
            typeFilter.Margin = new Thickness(0, 0, Ui.S.Sm, 0);
            toolRow.Children.Add(typeFilter); toolRow.Children.Add(refresh); toolRow.Children.Add(register); toolRow.Children.Add(scopeButton);
            Grid.SetColumn(toolRow, 0);
            topGrid.Children.Add(toolRow);

            scanStatus = Paragraph("");
            scanStatus.FontSize = 11;
            scanStatus.VerticalAlignment = VerticalAlignment.Center;
            scanStatus.HorizontalAlignment = HorizontalAlignment.Right;
            AutomationProperties.SetLiveSetting(scanStatus, AutomationLiveSetting.Polite);
            var statusPill = new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(6, 2, 2, 2),
                Margin = new Thickness(Ui.S.Sm, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = scanStatus
            };
            Grid.SetColumn(statusPill, 1);
            topGrid.Children.Add(statusPill);

            toolbar.Children.Add(topGrid);
            operationStatus = Paragraph("");
            operationStatus.Margin = new Thickness(0, Ui.S.Xs, 0, 0);
            operationStatus.Visibility = Visibility.Collapsed;
            AutomationProperties.SetLiveSetting(operationStatus, AutomationLiveSetting.Polite);
            toolbar.Children.Add(operationStatus);
            content.Children.Add(new Border
            {
                Background = Brushes.Transparent,
                BorderBrush = Ui.Line,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(Ui.S.Md, Ui.S.Sm, Ui.S.Md, Ui.S.Sm),
                Child = toolbar
            });

            ConfigureList();
            List.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = Ui.ThinScrollBarStyle();
            detailScroll.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = Ui.ThinScrollBarStyle();
            listRegion.Children.Add(List);
            emptyResults = new StackPanel { Margin = new Thickness(Ui.S.Lg), VerticalAlignment = VerticalAlignment.Top };
            emptyTitle = Ui.T("", 13, Ui.Fg, FontWeights.SemiBold);
            emptyHint = Paragraph("");
            emptyHint.Margin = new Thickness(0, Ui.S.Xs, 0, Ui.S.Sm);
            resetType = ActionButton("查看全部类型", delegate
            {
                if (Busy) return;
                owner.FocusSoftwareSearch(false);
                typeFilter.SelectedIndex = 0;
            });
            resetType.HorizontalAlignment = HorizontalAlignment.Left;
            emptyResults.Children.Add(emptyTitle);
            emptyResults.Children.Add(emptyHint);
            emptyResults.Children.Add(resetType);
            listRegion.Children.Add(emptyResults);
            var workspace = new Grid();
            workspace.ColumnDefinitions.Add(listColumn);
            workspace.ColumnDefinitions.Add(detailColumn);
            var listSurface = new Border
            {
                Background = Brushes.Transparent,
                BorderBrush = Ui.Line,
                BorderThickness = new Thickness(0, 0, 1, 0),
                Padding = new Thickness(Ui.S.Xs),
                Child = listRegion
            };
            listSurface.SetBinding(UIElement.VisibilityProperty,
                new System.Windows.Data.Binding("Visibility") { Source = listRegion });
            Grid.SetColumn(listSurface, 0);
            workspace.Children.Add(listSurface);
            var detailFrame = new StackPanel();
            detailFrame.Children.Add(detailHeading);
            detailFrame.Children.Add(detailBody);
            detailPane = new Border { VerticalAlignment = VerticalAlignment.Top,
                BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(0),
                Background = Ui.SoftwareDetailSurface, Child = detailFrame };
            detailScroll.Content = detailPane;
            detailScroll.Visibility = Visibility.Collapsed;
            workspace.Children.Add(detailScroll);
            Grid.SetRow(workspace, 1); content.Children.Add(workspace);
            Root.SizeChanged += OnLayoutWidthChanged;
            List.SelectionChanged += OnListSelectionChanged;
            List.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (!e.Handled && e.Key == Key.Enter && (ReferenceEquals(e.OriginalSource, List) || e.OriginalSource is ListBoxItem))
                    e.Handled = OpenSelected();
            };
            typeFilter.SelectionChanged += delegate { OnFilterChanged(); };
            StartupStateHub.Changed += OnStartupStateChanged;
            UpdateStatus();
        }

        internal bool Busy { get { return writing || picking; } }
        internal bool ShowingDetail { get { return detail != null; } }
        internal bool ShowingCompactDetail { get { return !wide && ShowingDetail; } }
        internal bool OtherInstallations { get { return otherInstallations; } }
        internal string Query { get { return query; } }
        bool HasQuery { get { return !string.IsNullOrWhiteSpace(query); } }
        internal bool Scanning { get { return scanning; } }
        internal bool SnapshotCurrent { get { return !dirty && !scanning; } }
        internal SoftwareInventory.Instance Current { get { return detail; } }
        internal SoftwareInventory.Snapshot Snapshot { get { return snapshot; } }

        internal void Enter()
        {
            active = true;
            RefreshRows();
            if (dirty) RequestScan();
            else
            {
                Activate();
                if (wide && ShowingDetail) RestoreListAfterLayout(null, reveal: true);
            }
        }

        internal void Leave() { active = false; scrollRequest++; CancelDetailRead(); }
        internal void Dispose() { disposed = true; active = false; CancelDetailRead(); StartupStateHub.Changed -= OnStartupStateChanged; }

        internal void CatalogChanged()
        {
            dirty = true;
            if (active && !Busy) RefreshRows();
            if (active && !Busy) RequestScan();
        }

        internal void SetQuery(string value)
        {
            value = value ?? "";
            if (value == query) return;
            query = value;
            if (ShowingCompactDetail)
            {
                if (!directDetail) selectedId = detailRow.Key;
                ClearDetail();
            }
            OnFilterChanged();
        }

        void OnFilterChanged()
        {
            if (synchronizingList) return;
            if (detailRow != null && !directDetail) selectedId = detailRow.Key;
            directDetail = false;
            Rebuild(false);
            owner.SyncSoftwareSearch();
        }

        void ToggleInstallScope() { ToggleInstallScope(false); }

        void ToggleInstallScope(bool focusList)
        {
            if (Busy) return;
            if (!otherInstallations)
            {
                mainQuery = query;
                mainType = typeFilter.SelectedIndex;
                mainSelection = selectedId;
                mainOffset = ShowingCompactDetail ? compactListOffset : ListOffset();
            }
            ClearDetail();
            otherInstallations = !otherInstallations;
            query = otherInstallations ? "" : mainQuery;
            selectedId = otherInstallations ? null : mainSelection;
            synchronizingList = true;
            try { typeFilter.SelectedIndex = otherInstallations ? 0 : mainType; }
            finally { synchronizingList = false; }
            typeFilter.Visibility = register.Visibility = otherInstallations ? Visibility.Collapsed : Visibility.Visible;
            string text = otherInstallations ? "返回『全部』的软件" : "查其他已安装软件";
            var label = scopeButton.Content as TextBlock;
            if (label != null) label.Text = text;
            else scopeButton.Content = text;
            AutomationProperties.SetName(scopeButton, text);
            scopeButton.ToolTip = otherInstallations ? "恢复原来的清单和筛选" : "单独浏览未加入『全部』的安装。输入关键词也能直接找到。";
            Rebuild(true, focusList, otherInstallations ? 0 : mainOffset);
            owner.SyncSoftwareSearch();
        }

        internal bool DismissTypeFilter()
        {
            if (!typeFilter.IsDropDownOpen) return false;
            typeFilter.IsDropDownOpen = false;
            return true;
        }

        // Enter the dispatcher context even when called directly before a dispatcher loop.
        internal void RequestScan() { owner.Dispatcher.Invoke(new Action(ScanAsync)); }

        async void ScanAsync()
        {
            if (disposed) return;
            dirty = true;
            if (scanning || !active || Busy) return;
            scanning = true;
            UpdateBusyControls();
            UpdateDetailActions();
            try
            {
                while (active && dirty && !disposed && !Busy)
                {
                    dirty = false;
                    UpdateStatus();
                    var previous = snapshot;
                    try
                    {
                        AppItem[] tiles = owner.CaptureSoftwareTiles();
                        SoftwareInventory.Snapshot next = await StartupManager.RunSta(() => scan(tiles));
                        if (disposed) return;
                        ApplySnapshot(next, previous);
                    }
                    catch (Exception ex)
                    {
                        if (disposed) return;
                        Ui.LogError(ex, "读取软件清单");
                        var failed = new SoftwareInventory.Snapshot(); failed.Warn("软件清单");
                        ApplySnapshot(failed, previous);
                    }
                }
            }
            finally
            {
                scanning = false;
                if (!disposed)
                {
                    UpdateBusyControls(); UpdateStatus();
                    if (!dirty) ResumeDossier();
                }
            }
        }

        void ApplySnapshot(SoftwareInventory.Snapshot next, SoftwareInventory.Snapshot previous)
        {
            next.KeepPrevious(previous);
            snapshot = next;
            RefreshRows(true);
            var registered = registeredPath == null ? null
                : next.Items.Find(item => SoftwareInventory.Equal(item.PortablePath, registeredPath) && !item.Stale);
            if (registered == null || !active) return;
            registeredPath = null;
            var registeredRow = inventoryRows.Find(r => ReferenceEquals(r.Item, registered));
            if (registeredRow != null) OpenDirect(registeredRow);
        }

        void RefreshRows(bool freshSnapshot = false)
        {
            inventoryRows = ProjectRows();
            if (detailRow != null)
            {
                var live = inventoryRows.Find(r => SoftwareInventory.Equal(r.Key, detailRow.Key))
                    ?? (detailRow.App == null ? inventoryRows.Find(r => SoftwareInventory.Equal(r.Item.Id, detail.Id)) : null);
                if (live == null && LaunchEntries.IsCustom(detailRow.App))
                {
                    live = inventoryRows.Find(r => r.App != null && !LaunchEntries.IsCustom(r.App)
                        && LaunchEntries.IsOwner(r.App, detailRow.App.EntryOwner));
                    if (live != null && FilterRank(live, HasQuery) >= SearchRanking.NoMatch) directDetail = true;
                }
                if (live == null) ClearDetail();
                else
                {
                    if (SoftwareInventory.Equal(selectedId, detailRow.Key)) selectedId = live.Key;
                    if (freshSnapshot || !SoftwareInventory.Equal(detail.Id, live.Item.Id)) UpdateCurrentDetail(live.Item);
                    detailRow = live;
                }
            }
            Rebuild(true);
        }

        void Rebuild(bool preserveScroll, bool restoreFocus = false, double? requestedOffset = null, bool focusDetail = false)
        {
            double offset = requestedOffset ?? (preserveScroll ? ListOffset() : 0);
            bool keepDetailFocus = focusDetail || IsDetailFocused();
            bool keepListFocus = restoreFocus || List.IsKeyboardFocusWithin;
            bool selectionWasVisible = preserveScroll && !requestedOffset.HasValue && VisibleSelection() != null;
            int previousIndex = List.SelectedIndex;
            var rows = FilteredRows();
            var selected = detailRow == null ? null : rows.Find(row => SoftwareInventory.Equal(row.Key, detailRow.Key));
            if (selected == null && detailRow != null)
            {
                if (directDetail)
                {
                    selected = new SoftwareRow(detail, detailRow.App, true, detailRow.OtherInstallation);
                    rows.Insert(0, selected);
                }
                else ClearDetail();
            }

            synchronizingList = true;
            try
            {
                List.ItemsSource = rows;
                List.SelectedItem = selected ?? rows.Find(row => SoftwareInventory.Equal(row.Key, selectedId));
            }
            finally { synchronizingList = false; }
            RenderDetail(preserveScroll);
            if (ShowingCompactDetail)
            {
                compactListOffset = offset;
                revealOnListReturn |= !preserveScroll || List.SelectedIndex != previousIndex;
            }
            RestoreListAfterLayout(offset, keepListFocus, keepDetailFocus, detail != null || selectionWasVisible);
            UpdateStatus();
        }

        void UpdateStatus()
        {
            int shown = 0;
            SoftwareRow outside = null;
            foreach (SoftwareRow row in List.Items)
            {
                if (row.OutsideResults) outside = row;
                else shown++;
            }
            bool searching = HasQuery, typeFiltered = typeFilter.SelectedIndex > 0;
            bool filtered = searching || typeFiltered;
            string scope = searching ? "已发现的软件" : otherInstallations ? "其他已安装软件"
                : typeFilter.SelectedIndex == (int)InstallType.Portable ? "便携程序" : "来自『全部』";
            bool defaultScope = !searching && !otherInstallations && typeFilter.SelectedIndex == 0;
            string countText = filtered ? shown + " 个结果" : shown == 0 ? "暂无应用" : shown + " 个应用";
            scanStatus.Text = defaultScope ? countText : scope + " · " + countText;
            if (scanning) scanStatus.Text += " · 正在读取详情…";
            else if (snapshot != null && snapshot.Warnings.Count > 0)
                scanStatus.Text += snapshot.CompleteSources == 0 ? " · 详情读取失败"
                    : snapshot.Warnings.All(w => w == "Windows 包登记（部分程序位置读取受限）") ? " · ⚠ 部分路径受限"
                    : " · 部分详情受限";
            if (outside != null) scanStatus.Text += " · 正在查看清单外的详情";
            scanStatus.Visibility = Visibility.Visible;
            scanStatus.ToolTip = snapshot == null || snapshot.Warnings.Count == 0 ? null : string.Join("\n", snapshot.Warnings);
            emptyResults.Visibility = shown == 0 && outside == null && filtered ? Visibility.Visible : Visibility.Collapsed;
            if (emptyResults.Visibility == Visibility.Visible)
            {
                emptyTitle.Text = scanning ? "正在读取软件记录…" : "没有匹配的应用";
                emptyHint.Text = typeFiltered ? "可以取消安装类型筛选，继续查找。" : scanning
                    ? "软件记录读到后，结果会自动更新。" : "试试更短的名称、拼音首字母，或程序路径。";
                emptyHint.Visibility = Visibility.Visible;
                resetType.Visibility = typeFiltered ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        ScrollViewer FindScroller()
        {
            List.ApplyTemplate();
            return (List.Template == null ? null : List.Template.FindName("PART_ScrollViewer", List) as ScrollViewer) ?? FindScrollChild(List);
        }

        static ScrollViewer FindScrollChild(DependencyObject element)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            {
                var child = VisualTreeHelper.GetChild(element, i);
                var viewer = child as ScrollViewer ?? FindScrollChild(child);
                if (viewer != null) return viewer;
            }
            return null;
        }

        double ListOffset()
        {
            if (ShowingCompactDetail && listRegion.Visibility == Visibility.Collapsed) return compactListOffset;
            var scroll = FindScroller();
            return scroll == null ? 0 : scroll.VerticalOffset;
        }

        void RestoreListAfterLayout(double? offset, bool focusList = false, bool focusDetail = false, bool reveal = false)
        {
            int request = ++scrollRequest;
            owner.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate
            {
                if (disposed || !active || request != scrollRequest) return;
                if (List.IsVisible)
                {
                    // Put the viewport back first. Then ensure its selection is visible without touching later manual scrolling.
                    if (offset.HasValue)
                    {
                        var viewer = FindScroller();
                        if (viewer != null) viewer.ScrollToVerticalOffset(offset.Value);
                        List.UpdateLayout();
                    }
                    if (reveal) RevealSelectedRow();
                }
                if (focusDetail && back != null && back.IsVisible) back.Focus();
                else if (focusList || focusDetail) FocusList(false);
            }));
        }

        void RevealSelectedRow()
        {
            if (List.SelectedItem == null) return;
            List.ScrollIntoView(List.SelectedItem);
            List.UpdateLayout();
        }

        void FocusList(bool reveal)
        {
            if (!List.IsVisible) return;
            if (reveal) RevealSelectedRow();
            var selected = VisibleSelection();
            if (selected != null) selected.Focus();
            else List.Focus();
        }

        ListBoxItem VisibleSelection()
        {
            if (!List.IsVisible || List.SelectedIndex < 0) return null;
            var container = List.ItemContainerGenerator.ContainerFromIndex(List.SelectedIndex) as ListBoxItem;
            var viewer = container == null ? null : FindScroller();
            if (viewer == null || !container.IsVisible || !viewer.IsAncestorOf(container)) return null;
            double y = container.TranslatePoint(new Point(0, container.ActualHeight / 2), viewer).Y;
            return y >= 0 && y < viewer.ViewportHeight ? container : null;
        }

        internal bool FocusSearchResults()
        {
            if (Busy || List.Items.Count == 0) return false;
            if (ShowingCompactDetail) Back();
            if (List.Items.Count == 0) return true;
            if (HasQuery) SelectFirstMatch();
            else if (List.SelectedItem == null) List.SelectedIndex = 0;
            scrollRequest++;
            FocusList(true);
            return true;
        }

        internal bool OpenSearchResult()
        {
            if (Busy) return false;
            if (HasQuery)
            {
                if (!SelectFirstMatch()) return false;
            }
            else if (List.SelectedItem == null && List.Items.Count == 1) List.SelectedIndex = 0;
            return OpenSelected();
        }

        bool SelectFirstMatch()
        {
            var first = List.Items.OfType<SoftwareRow>().FirstOrDefault(row => !row.OutsideResults);
            if (first == null) return false;
            List.SelectedItem = first;
            return true;
        }

        void OnListSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (synchronizingList || e.OriginalSource != List) return;
            var row = List.SelectedItem as SoftwareRow;
            if (Busy)
            {
                synchronizingList = true;
                try { List.SelectedItem = e.RemovedItems.Count > 0 ? e.RemovedItems[0] : null; }
                finally { synchronizingList = false; }
                return;
            }
            bool removeOutside = e.RemovedItems.OfType<SoftwareRow>().Any(previous => previous.OutsideResults);
            if (row == null)
            {
                selectedId = null;
                if (detail == null) return;
                ClearDetail();
                if (removeOutside) Rebuild(true);
                else RenderDetail(false);
                owner.SyncSoftwareSearch();
                return;
            }
            if (detailRow != null && SoftwareInventory.Equal(row.Key, detailRow.Key)) return;
            directDetail = false;
            selectedId = row.Key;
            if (wide) Inspect(row);
            if (removeOutside) Rebuild(true);
            else RestoreListAfterLayout(null, reveal: true);
        }

        internal bool OpenSelected()
        {
            var row = List.SelectedItem as SoftwareRow;
            if (row == null || Busy) return false;
            if (!row.OutsideResults && !directDetail) selectedId = row.Key;
            Inspect(row);
            RestoreListAfterLayout(null, focusDetail: true, reveal: wide);
            return true;
        }

        internal bool ShowTile(string path)
        {
            if (Busy) return false;
            if (otherInstallations) ToggleInstallScope();
            var row = inventoryRows.Find(r => r.App != null && SoftwareInventory.Equal(path, r.App.Path));
            if (row == null) return false;
            OpenDirect(row);
            return true;
        }

        void OpenDirect(SoftwareRow row)
        {
            if (Busy) return;
            if (!directDetail) directReturnOffset = ListOffset();
            directDetail = true;
            if (detailRow == null || !SoftwareInventory.Equal(detailRow.Key, row.Key)) ResetDetail();
            detailRow = row;
            detail = row.Item;
            detailScroll.ScrollToTop();
            Rebuild(true, focusDetail: true);
            owner.SyncSoftwareSearch();
        }

        void Inspect(SoftwareRow row)
        {
            if (detailRow != null && SoftwareInventory.Equal(detailRow.Key, row.Key)) return;
            ResetDetail();
            detailRow = row;
            detail = row.Item;
            RenderDetail(false);
            owner.SyncSoftwareSearch();
        }

        void OnLayoutWidthChanged(object sender, SizeChangedEventArgs e)
        {
            // Use the space left after the panel's chrome and padding.
            if (e.NewSize.Width <= 0) return;
            bool next = e.NewSize.Width >= SplitWidth;
            if (next) listColumn.Width = new GridLength(Math.Min(324, Math.Max(250, Math.Min(WorkspaceWidth, e.NewSize.Width) * .29)));
            if (next == wide) return;
            bool listFocused = List.IsKeyboardFocusWithin;
            double offset = ListOffset();
            wide = next;
            content.MaxWidth = wide ? WorkspaceWidth : CompactWidth;
            if (!wide) listColumn.Width = new GridLength(1, GridUnitType.Star);
            detailColumn.Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            Grid.SetColumn(detailScroll, wide ? 1 : 0);
            detailScroll.Margin = wide ? new Thickness(Ui.S.Md, 0, 0, 0) : new Thickness(0);
            if (detail == null) RenderDetail(true);
            else UpdatePresentation();
            RestoreListAfterLayout(offset, listFocused && !ShowingCompactDetail, listFocused && ShowingCompactDetail, wide && ShowingDetail);
            owner.SyncSoftwareSearch();
        }

        void UpdatePresentation()
        {
            if (ShowingCompactDetail && listRegion.Visibility == Visibility.Visible)
            {
                compactListOffset = ListOffset();
                revealOnListReturn = false;
            }
            listRegion.Visibility = ShowingCompactDetail ? Visibility.Collapsed : Visibility.Visible;
            detailScroll.Visibility = wide || ShowingDetail ? Visibility.Visible : Visibility.Collapsed;
            UpdateBackButton();
        }

        internal void Back()
        {
            if (Busy) return;
            if (!ShowingDetail) { if (otherInstallations) ToggleInstallScope(true); return; }
            var row = List.SelectedItem as SoftwareRow;
            bool detour = directDetail || row != null && row.OutsideResults;
            double offset = directDetail ? directReturnOffset : ShowingCompactDetail ? compactListOffset : ListOffset();
            bool reveal = ShowingCompactDetail && revealOnListReturn;
            ClearDetail();
            if (detour) Rebuild(true, true, offset);
            else { RenderDetail(false); RestoreListAfterLayout(offset, focusList: true, reveal: reveal); }
            owner.SyncSoftwareSearch();
        }

        void ClearDetail()
        {
            detail = null;
            detailRow = null;
            directDetail = false;
            ResetDetail();
        }

        internal void Activate()
        {
            if (active && ShowingDetail) ResumeDossier();
        }

        void OnStartupStateChanged()
        {
            if (!owner.Dispatcher.HasShutdownStarted)
                owner.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate { if (!disposed) Activate(); }));
        }

        void PickPortable()
        {
            if (Busy || disposed) return;
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择要登记的便携程序", Filter = "Windows 程序 (*.exe)|*.exe", DefaultExt = ".exe", CheckFileExists = true,
            };
            string path = null;
            picking = true;
            UpdateBusyControls();
            try { if (dialog.ShowDialog(owner) == true) path = dialog.FileName; }
            catch (Exception ex) { SetNotice("打开文件选择器失败：" + ex.Message); }
            finally { picking = false; UpdateBusyControls(); }
            if (path != null) RegisterPortable(path);
        }

        internal void RegisterPortable(string path) { owner.Dispatcher.Invoke(new Action(() => RegisterPortableAsync(path))); }

        async void RegisterPortableAsync(string path)
        {
            if (Busy || disposed) return;
            SetWriting(true);
            SetNotice("正在核对所选程序…");
            try
            {
                var saved = await Task.Run(delegate
                {
                    bool duplicate;
                    var entry = SoftwarePortable.Register(baseDir, path, out duplicate);
                    return Tuple.Create(entry, duplicate);
                });
                if (disposed) return;
                registeredPath = saved.Item1.Path;
                SetNotice(saved.Item2 ? "已登记过「" + saved.Item1.Name + "」" : "已从原位置登记「" + saved.Item1.Name + "」");
                dirty = true;
            }
            catch (Exception ex) { if (!disposed) SetNotice("登记未完成：" + ex.GetBaseException().Message); }
            finally
            {
                SetWriting(false);
                if (!disposed && dirty) RequestScan();
            }
        }

        void SetWriting(bool value) { writing = value; if (!disposed) UpdateBusyControls(); }

        void CompleteWrite()
        {
            SetWriting(false);
            if (disposed) return;
            if (dirty) RequestScan();
            else ResumeDossier();
        }

        void UpdateBusyControls()
        {
            register.IsEnabled = typeFilter.IsEnabled = !Busy;
            refresh.IsEnabled = !Busy && !scanning;
            scopeButton.IsEnabled = resetType.IsEnabled = !Busy;
            UpdateDetailActions();
            owner.SyncSoftwareSearch();
        }

        internal void SetNotice(string message)
        {
            operationStatus.Text = message;
            operationStatus.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        Button ActionButton(string title, Action action, bool primary = false)
        {
            return owner.MakeSoftwareButton(title, action, primary);
        }

        static TextBlock Paragraph(string text)
        {
            var block = Ui.T(text, 12, Ui.Sub);
            block.TextWrapping = TextWrapping.Wrap;
            block.Margin = new Thickness(0, 0, 0, Ui.S.Sm);
            if (string.IsNullOrEmpty(text)) block.Visibility = Visibility.Collapsed;
            return block;
        }
    }
}
