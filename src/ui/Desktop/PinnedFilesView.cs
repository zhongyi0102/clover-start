using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Clover
{
    /// <summary>
    /// 长期使用的文件 / 文件夹分类管理视图。
    ///
    /// 交互心智：桌面保留给临时文件，长期高频使用的文件夹和文档按分类固定在这里
    /// （默认只保存路径引用，不移动或删除磁盘原文件；兼容「已收纳」分类查看物理收纳文件）。
    /// </summary>
    sealed partial class PinnedFilesView
    {
        readonly Window owner;
        readonly PinnedFilesStore store;
        readonly Grid root;
        readonly WrapPanel categoryBar;
        readonly Button viewToggleButton;
        readonly Border bodyHost;
        readonly ScrollViewer scroll;
        readonly StackPanel contentPanel;

        string activeCategory;
        string searchQuery = "";
        int storedCount;
        readonly Dictionary<string, bool> renderedAvailability = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        List<PinnedFilesStore.Item> visibleItems = new List<PinnedFilesStore.Item>();

        public FrameworkElement Root { get { return root; } }
        public string ActiveCategory { get { return activeCategory; } }
        public bool IsStoredOnly { get { return activeCategory == PinnedFilesStore.StoredCategory; } }
        public bool IsSpecificPinnedCategory
        {
            get
            {
                return activeCategory != PinnedFilesStore.AllCategory
                    && activeCategory != PinnedFilesStore.StoredCategory;
            }
        }
        public int VisiblePinnedCount { get; private set; }
        public int TotalPinnedCount { get { return store.Items.Count; } }
        public int ActiveCategoryTotalCount { get { return store.CountIn(activeCategory); } }
        public bool HasSearchQuery { get { return !string.IsNullOrEmpty(searchQuery); } }

        public Action OnCategoryChanged;
        public Action<string> OnNotice;
        public Action<bool> OnExternalDragState;
        public Action OnItemOpened;
        public Action<Action> RunWithDialogGuard;
        public Func<string[], string, bool, bool> OnDropDesktopItems;

        void WithDialogGuard(Action action)
        {
            if (action == null) return;
            if (RunWithDialogGuard != null) RunWithDialogGuard(action);
            else action();
        }

        /// <summary>桌面收纳搬运文件后，自动同步长期分类里指向原桌面路径的引用。</summary>
        public int RelinkMovedPaths(List<DeskCollector.MoveEntry> moved)
        {
            if (moved == null || moved.Count == 0) return 0;
            int updated = 0;
            foreach (DeskCollector.MoveEntry entry in moved)
            {
                if (entry == null || string.IsNullOrEmpty(entry.From) || string.IsNullOrEmpty(entry.To)) continue;
                if (store.RelinkItem(entry.From, entry.To)) updated++;
            }
            if (updated > 0) Rebuild();
            return updated;
        }

        /// <summary>收纳存放目录迁移后，同步更新落在旧根目录下的长期引用。</summary>
        public int RelinkPrefix(string oldRoot, string newRoot)
        {
            int updated = store.RelinkPrefix(oldRoot, newRoot);
            if (updated > 0) Rebuild();
            return updated;
        }

        /// <summary>轻量检测路径存在性变化：仅当磁盘文件被外部删除或恢复时才重绘。</summary>
        public void RefreshAvailability()
        {
            if (IsStoredOnly || store.Items.Count == 0) return;
            bool changed = renderedAvailability.Count != store.Items.Count;
            if (!changed)
            {
                foreach (PinnedFilesStore.Item it in store.Items)
                {
                    bool prev;
                    if (!renderedAvailability.TryGetValue(it.Path, out prev) || prev != IsPathAvailable(it.Path))
                    {
                        changed = true;
                        break;
                    }
                }
            }
            if (changed) RebuildItems();
        }

        /// <summary>搜索框按 Enter 时打开首个可见的长期文件/文件夹。</summary>
        public bool OpenFirstVisible()
        {
            if (IsStoredOnly || visibleItems == null || visibleItems.Count == 0) return false;
            OpenItem(visibleItems[0]);
            return true;
        }

        /// <summary>手动刷新（F5）：强制重检磁盘状态与视图。</summary>
        public void ForceRefresh()
        {
            Rebuild();
        }

        public List<string> CategoriesSnapshot()
        {
            return new List<string>(store.Categories);
        }

        public void PinExternal(IEnumerable<string> paths, string category)
        {
            if (paths == null) return;
            List<string> list = new List<string>();
            foreach (string p in paths) if (!string.IsNullOrWhiteSpace(p)) list.Add(p);
            if (list.Count == 0) return;
            string target = !string.IsNullOrEmpty(category) && store.ContainsCategory(category)
                ? category
                : (store.Categories.Count > 0 ? store.Categories[0] : "工作");
            int added = 0;
            foreach (string p in list)
                if (store.AddItem(p, target)) added++;
            Rebuild();
            if (OnCategoryChanged != null) OnCategoryChanged();
            Notify(added > 0
                ? "已固定 " + added + " 项到「" + target + "」（原文件位置不变）"
                : "已更新到「" + target + "」分类");
        }

        public PinnedFilesView(Window owner, string baseDir)
        {
            this.owner = owner;
            store = new PinnedFilesStore(baseDir);
            store.Load();
            activeCategory = string.IsNullOrEmpty(store.LastCategory) ? PinnedFilesStore.AllCategory : store.LastCategory;

            root = new Grid();
            root.Background = Brushes.Transparent;
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // ---- 顶部分类栏 + 右侧工具 ----
            Grid header = new Grid();
            header.Margin = new Thickness(0, 0, 0, Ui.S.Xs);
            header.Background = Brushes.Transparent;
            header.AllowDrop = true;
            header.DragEnter += OnBodyDragOver;
            header.DragOver += OnBodyDragOver;
            header.DragLeave += OnBodyDragLeave;
            header.Drop += OnBodyDrop;
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            categoryBar = new WrapPanel();
            categoryBar.Orientation = Orientation.Horizontal;
            categoryBar.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(categoryBar, 0);
            header.Children.Add(categoryBar);

            StackPanel actions = new StackPanel();
            actions.Orientation = Orientation.Horizontal;
            actions.VerticalAlignment = VerticalAlignment.Center;
            actions.Margin = new Thickness(Ui.S.Sm, 0, 0, 0);

            Button addBtn = MakeActionButton("+ 添加", "添加长期使用的文件或文件夹（不移动原文件）", ShowAddMenu);
            addBtn.Margin = new Thickness(0, 0, Ui.S.Xs, 0);
            actions.Children.Add(addBtn);

            viewToggleButton = MakeActionButton("", "切换网格 / 列表视图", ToggleViewMode);
            actions.Children.Add(viewToggleButton);

            Grid.SetColumn(actions, 1);
            header.Children.Add(actions);

            Grid.SetRow(header, 0);
            root.Children.Add(header);

            // ---- 内容区（支持直接拖入任意文件/文件夹固定）----
            contentPanel = new StackPanel();
            contentPanel.Orientation = Orientation.Vertical;

            scroll = new ScrollViewer();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            scroll.Resources[typeof(ScrollBar)] = Ui.ThinScrollBarStyle();
            scroll.Content = contentPanel;

            bodyHost = new Border();
            bodyHost.Background = Brushes.Transparent;
            bodyHost.BorderBrush = Brushes.Transparent;
            bodyHost.BorderThickness = new Thickness(1);
            bodyHost.CornerRadius = new CornerRadius(Ui.R.Md);
            bodyHost.AllowDrop = true;
            bodyHost.Child = scroll;
            bodyHost.DragEnter += OnBodyDragOver;
            bodyHost.DragOver += OnBodyDragOver;
            bodyHost.DragLeave += OnBodyDragLeave;
            bodyHost.Drop += OnBodyDrop;

            Grid.SetRow(bodyHost, 1);
            root.Children.Add(bodyHost);

            UpdateViewToggleLabel();
            Rebuild();
        }

        public void SetStoredCount(int count)
        {
            if (storedCount == count) return;
            storedCount = count;
            RebuildCategoryBar();
        }

        public void ApplyFilter(string query)
        {
            string next = (query ?? "").Trim();
            if (next == searchQuery) return;
            searchQuery = next;
            RebuildItems();
        }

        public void SelectCategory(string category)
        {
            if (string.IsNullOrEmpty(category)) category = PinnedFilesStore.AllCategory;
            if (category != PinnedFilesStore.AllCategory
                && category != PinnedFilesStore.StoredCategory
                && !store.ContainsCategory(category))
                category = PinnedFilesStore.AllCategory;

            activeCategory = category;
            store.LastCategory = category;
            store.Save();
            Rebuild();
            if (OnCategoryChanged != null) OnCategoryChanged();
        }

        public void Rebuild()
        {
            RebuildCategoryBar();
            RebuildItems();
        }

        void RebuildCategoryBar()
        {
            categoryBar.Children.Clear();

            AddCategoryPill(PinnedFilesStore.AllCategory, store.Items.Count, false);
            foreach (string cat in store.Categories)
                AddCategoryPill(cat, store.CountIn(cat), true);
            AddCategoryPill(PinnedFilesStore.StoredCategory, storedCount, false);

            Button addCat = new Button();
            addCat.Height = 28;
            addCat.Margin = new Thickness(0, 2, 0, 2);
            addCat.Padding = new Thickness(10, 0, 10, 0);
            addCat.Background = Brushes.Transparent;
            addCat.BorderBrush = Ui.Line;
            addCat.BorderThickness = new Thickness(1);
            addCat.Template = UiButtons.Template(addCat.Height / 2);
            addCat.Cursor = Cursors.Hand;
            addCat.ToolTip = "新建自定义文件分类";
            AutomationProperties.SetName(addCat, "新建文件分类");
            addCat.Content = Ui.T("+ 分类", 11.5, Ui.Sub);
            addCat.MouseEnter += delegate { addCat.Background = Ui.Hover; };
            addCat.MouseLeave += delegate { addCat.Background = Brushes.Transparent; };
            addCat.Click += delegate { CreateCategory(); };
            categoryBar.Children.Add(addCat);
        }

        void AddCategoryPill(string name, int count, bool editable)
        {
            bool active = string.Equals(activeCategory, name, StringComparison.OrdinalIgnoreCase);
            string label = count > 0 ? name + " " + count : name;

            Button pill = new Button();
            pill.Height = 28;
            pill.Margin = new Thickness(0, 2, 6, 2);
            pill.Padding = new Thickness(12, 0, 12, 0);
            pill.Background = active ? Ui.Accent : Ui.SearchBg;
            pill.BorderBrush = active ? Ui.Accent : Ui.Edge;
            pill.BorderThickness = new Thickness(1);
            pill.Template = UiButtons.Template(pill.Height / 2);
            pill.Cursor = Cursors.Hand;
            AutomationProperties.SetName(pill, name + "分类");

            TextBlock txt = Ui.T(label, 12, active ? Brushes.White : Ui.Fg,
                active ? FontWeights.SemiBold : FontWeights.Normal);
            pill.Content = txt;

            pill.MouseEnter += delegate { if (!active) pill.Background = Ui.Hover; };
            pill.MouseLeave += delegate { if (!active) pill.Background = Ui.SearchBg; };
            pill.Click += delegate { SelectCategory(name); };

            if (editable)
            {
                pill.ToolTip = "拖入文件可直接归类到「" + name + "」 · 右键重命名或删除";
                pill.AllowDrop = true;
                pill.DragEnter += delegate(object s, DragEventArgs e)
                {
                    if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
                    e.Effects = DragDropEffects.Link;
                    pill.Background = Ui.AccentSoft;
                    pill.BorderBrush = Ui.Accent;
                    e.Handled = true;
                };
                pill.DragOver += delegate(object s, DragEventArgs e)
                {
                    if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
                    e.Effects = DragDropEffects.Link;
                    e.Handled = true;
                };
                pill.DragLeave += delegate
                {
                    pill.Background = active ? Ui.Accent : Ui.SearchBg;
                    pill.BorderBrush = active ? Ui.Accent : Ui.Edge;
                };
                pill.Drop += delegate(object s, DragEventArgs e)
                {
                    pill.Background = active ? Ui.Accent : Ui.SearchBg;
                    pill.BorderBrush = active ? Ui.Accent : Ui.Edge;
                    string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
                    if (paths == null || paths.Length == 0) return;
                    bool copy = (e.KeyStates & DragDropKeyStates.ControlKey) != 0;
                    if (OnDropDesktopItems != null && OnDropDesktopItems(paths, name, copy))
                    {
                        e.Effects = DragDropEffects.None;
                        e.Handled = true;
                        return;
                    }
                    int changed = 0;
                    foreach (string p in paths)
                    {
                        if (string.IsNullOrWhiteSpace(p) || (!File.Exists(p) && !Directory.Exists(p))) continue;
                        if (store.MoveItem(p, name) || store.AddItem(p, name)) changed++;
                    }
                    if (changed > 0)
                    {
                        Rebuild();
                        if (OnNotice != null) OnNotice("已归类到「" + name + "」：" + changed + " 项");
                    }
                    e.Handled = true;
                };
                pill.MouseRightButtonUp += delegate(object s, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    ShowCategoryMenu(name, pill);
                };
            }

            categoryBar.Children.Add(pill);
        }

        void RebuildItems()
        {
            contentPanel.Children.Clear();
            renderedAvailability.Clear();
            foreach (PinnedFilesStore.Item it in store.Items)
                renderedAvailability[it.Path] = IsPathAvailable(it.Path);

            if (IsStoredOnly)
            {
                VisiblePinnedCount = 0;
                visibleItems = new List<PinnedFilesStore.Item>();
                bodyHost.Visibility = Visibility.Collapsed;
                return;
            }

            List<PinnedFilesStore.Item> list = store.Query(activeCategory, searchQuery);
            visibleItems = list;
            VisiblePinnedCount = list.Count;

            // 「全部」下还没有固定任何长期文件且未搜索时，保持顶部单行分类栏，
            // 把空间完整留给下方画布；点击任意分类（工作/资料/工具）立即展开完整卡片区。
            if (activeCategory == PinnedFilesStore.AllCategory && store.Items.Count == 0 && string.IsNullOrEmpty(searchQuery))
            {
                bodyHost.Visibility = Visibility.Collapsed;
                return;
            }

            bodyHost.Visibility = Visibility.Visible;
            scroll.MaxHeight = IsSpecificPinnedCategory ? double.PositiveInfinity : 280;

            if (list.Count == 0)
            {
                BuildEmptyState();
                return;
            }

            if (store.ViewMode == "list")
            {
                foreach (PinnedFilesStore.Item it in list)
                    contentPanel.Children.Add(MakeListRow(it));
            }
            else
            {
                WrapPanel grid = new WrapPanel();
                grid.Orientation = Orientation.Horizontal;
                foreach (PinnedFilesStore.Item it in list)
                    grid.Children.Add(MakeGridCard(it));
                contentPanel.Children.Add(grid);
            }
        }

        void BuildEmptyState()
        {
            Border card = new Border();
            card.CornerRadius = new CornerRadius(Ui.R.Md);
            card.Background = Ui.GlassStrip;
            card.BorderBrush = Ui.Edge;
            card.BorderThickness = new Thickness(1);
            card.Padding = new Thickness(Ui.S.Lg, Ui.S.Md, Ui.S.Lg, Ui.S.Md);
            card.Margin = new Thickness(0, 0, 0, Ui.S.Sm);

            StackPanel sp = new StackPanel();
            if (!string.IsNullOrEmpty(searchQuery))
            {
                sp.Children.Add(Ui.T("当前分类没有匹配「" + searchQuery + "」的长期文件", 12.5, Ui.Fg));
            }
            else
            {
                string title = IsSpecificPinnedCategory
                    ? "「" + activeCategory + "」分类还没有固定文件"
                    : "把长期使用的文件或文件夹拖到这里，或点右上角「+ 添加」";
                TextBlock t = Ui.T(title, 12.5, Ui.Fg, FontWeights.Medium);
                t.TextWrapping = TextWrapping.Wrap;
                sp.Children.Add(t);

                TextBlock sub = Ui.T("默认只保存快捷入口，不移动磁盘原文件；桌面继续留给临时文件。", 11.5, Ui.Sub);
                sub.TextWrapping = TextWrapping.Wrap;
                sub.Margin = new Thickness(0, 4, 0, 0);
                sp.Children.Add(sub);
            }
            card.Child = sp;
            contentPanel.Children.Add(card);
        }

        static bool IsPathAvailable(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try { return File.Exists(path) || Directory.Exists(path); }
            catch { return false; }
        }

        Border MakeGridCard(PinnedFilesStore.Item item)
        {
            bool missing = !IsPathAvailable(item.Path);
            Border card = new Border();
            card.Width = 96;
            card.Height = 90;
            card.CornerRadius = new CornerRadius(Ui.R.Sm);
            card.Margin = new Thickness(2);
            card.Padding = new Thickness(4, 6, 4, 4);
            card.Background = Brushes.Transparent;
            card.Opacity = missing ? 0.52 : 1.0;
            card.Cursor = Cursors.Hand;
            card.ToolTip = (missing ? "【路径已失效 — 右键可重新定位或移除】\n" : "")
                + item.Name + "\n分类：" + item.Category + "\n" + item.Path;

            StackPanel sp = new StackPanel();
            sp.VerticalAlignment = VerticalAlignment.Center;

            Grid iconBox = MakeItemIcon(item, 36);
            iconBox.Margin = new Thickness(0, 0, 0, 4);
            sp.Children.Add(iconBox);

            TextBlock name = Ui.T(item.Name, 11.5, missing ? Ui.Sub : Ui.Fg);
            name.TextAlignment = TextAlignment.Center;
            name.TextWrapping = TextWrapping.Wrap;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.MaxWidth = 86;
            name.MaxHeight = 30;
            name.LineHeight = 15;
            name.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            sp.Children.Add(name);

            Grid layer = new Grid();
            layer.Children.Add(sp);
            if (item.Pinned)
            {
                TextBlock pin = new TextBlock();
                pin.Text = "\uE718";
                pin.FontFamily = Ui.Mdl;
                pin.FontSize = 10;
                pin.Foreground = Ui.Accent;
                pin.HorizontalAlignment = HorizontalAlignment.Right;
                pin.VerticalAlignment = VerticalAlignment.Top;
                pin.Margin = new Thickness(0, 1, 2, 0);
                layer.Children.Add(pin);
            }

            card.Child = layer;
            WireItemEvents(card, item);
            return card;
        }

        Border MakeListRow(PinnedFilesStore.Item item)
        {
            bool missing = !IsPathAvailable(item.Path);
            Border row = new Border();
            row.Height = 38;
            row.CornerRadius = new CornerRadius(Ui.R.Sm);
            row.Margin = new Thickness(0, 1, 0, 1);
            row.Padding = new Thickness(Ui.S.Sm, 0, Ui.S.Sm, 0);
            row.Background = Brushes.Transparent;
            row.Opacity = missing ? 0.58 : 1.0;
            row.Cursor = Cursors.Hand;
            row.ToolTip = (missing ? "路径已失效（右键可重新定位或移除）\n" : "") + item.Path;

            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Grid iconBox = MakeItemIcon(item, 22);
            iconBox.Margin = new Thickness(0, 0, Ui.S.Sm, 0);
            Grid.SetColumn(iconBox, 0);
            g.Children.Add(iconBox);

            string titleText = (item.Pinned ? "★ " : "") + (missing ? item.Name + "（路径失效）" : item.Name);
            TextBlock name = Ui.T(titleText, 12.5, missing ? Ui.Sub : Ui.Fg,
                item.Pinned ? FontWeights.Medium : FontWeights.Normal);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(name, 1);
            g.Children.Add(name);

            string parent = "";
            try { parent = Path.GetDirectoryName(item.Path) ?? ""; } catch { }
            TextBlock dir = Ui.T(parent, 11, Ui.Sub);
            dir.TextTrimming = TextTrimming.CharacterEllipsis;
            dir.MaxWidth = 240;
            dir.Margin = new Thickness(Ui.S.Sm, 0, Ui.S.Sm, 0);
            Grid.SetColumn(dir, 2);
            g.Children.Add(dir);

            Border badge = new Border();
            badge.CornerRadius = new CornerRadius(Ui.R.Sm);
            badge.Background = Ui.AccentSoft;
            badge.Padding = new Thickness(8, 2, 8, 2);
            badge.VerticalAlignment = VerticalAlignment.Center;
            badge.Child = Ui.T(item.Category, 10.5, Ui.AccentText);
            Grid.SetColumn(badge, 3);
            g.Children.Add(badge);

            if (!missing)
            {
                Button revealBtn = new Button
                {
                    Width = 26,
                    Height = 26,
                    Margin = new Thickness(6, 0, 0, 0),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Template = UiButtons.Template(Ui.R.Sm),
                    Cursor = Cursors.Hand,
                    ToolTip = "打开所在文件夹",
                    Visibility = Visibility.Collapsed,
                    Content = new TextBlock
                    {
                        Text = "\uE838",
                        FontFamily = Ui.Mdl,
                        FontSize = 12,
                        Foreground = Ui.Sub,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                AutomationProperties.SetName(revealBtn, "打开所在文件夹");
                revealBtn.MouseEnter += delegate { revealBtn.Background = Ui.Hover; };
                revealBtn.MouseLeave += delegate { revealBtn.Background = Brushes.Transparent; };
                revealBtn.Click += delegate(object s, RoutedEventArgs e)
                {
                    e.Handled = true;
                    try { Process.Start("explorer.exe", "/select,\"" + item.Path + "\""); }
                    catch (Exception ex) { Ui.LogError(ex, "打开所在文件夹"); }
                };
                Grid.SetColumn(revealBtn, 4);
                g.Children.Add(revealBtn);
                row.MouseEnter += delegate { revealBtn.Visibility = Visibility.Visible; };
                row.MouseLeave += delegate { revealBtn.Visibility = Visibility.Collapsed; };
            }

            row.Child = g;
            WireItemEvents(row, item);
            return row;
        }

        Grid MakeItemIcon(PinnedFilesStore.Item item, double size)
        {
            Grid box = new Grid();
            box.Width = size;
            box.Height = size;
            box.HorizontalAlignment = HorizontalAlignment.Center;
            box.VerticalAlignment = VerticalAlignment.Center;

            bool folder = item.IsFolder || Directory.Exists(item.Path);
            box.Children.Add(DesktopFileIcons.MakeOutline(folder));

            if (folder)
            {
                DesktopFileIcons.GetFolderAsync(delegate(ImageSource img)
                {
                    if (img == null) return;
                    box.Dispatcher.BeginInvoke(new Action(delegate
                    {
                        SetIconImage(box, img, size);
                    }));
                });
            }
            else
            {
                try
                {
                    ImageSource img = IconCache.Get(item.Path);
                    if (img != null) SetIconImage(box, img, size);
                }
                catch { }
            }
            return box;
        }

        static void SetIconImage(Grid box, ImageSource img, double size)
        {
            box.Children.Clear();
            Image image = new Image();
            image.Source = img;
            image.Width = size;
            image.Height = size;
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            box.Children.Add(image);
        }

    }
}
