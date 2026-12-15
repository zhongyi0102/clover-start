using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>
    /// 虚拟桌面的图标视图：大图标 + 名称、**自由摆放**、框选、多选。
    ///
    /// ── 为什么用 Canvas 而不是 WrapPanel ──
    ///
    /// 桌面图标的本质是「每个图标有独立坐标」，WrapPanel 会自动排列，
    /// 和「拖到哪停在哪」根本冲突。Canvas 天然支持绝对定位。
    ///
    /// ── 坐标存哪 ──
    ///
    /// `VirtualDesks` 里按「文件名 → (x,y)」。本控件只管画和改，
    /// 写盘由调用方（PanelWindow）在拖动结束/整理后统一 Save。
    ///
    /// ── 交互 ──
    ///
    ///   · 拖动图标   自由移动，松手写坐标
    ///   · 框选       空白处按下拖动出选框
    ///   · Ctrl 点选  切换单项
    ///   · Shift 连选 按列表顺序范围选择
    ///   · Ctrl+A     全选当前可见项
    ///   · 双击       打开
    ///   · 右键       空白 / 图标 两套菜单
    ///
    /// ── 已知边界 ──
    ///
    /// 面板内部拖动只改布局；离开窗口才交给系统拖放。
    /// Ctrl+Z 只撤销摆放，不撤销系统或跨目录文件移动。
    /// </summary>
    partial class DesktopView
    {
        // ---- 布局常量 ----
        /// <summary>图标格子的宽（含留白）。</summary>
        public const double CellW = 96;

        /// <summary>图标格子的高（含留白）。</summary>
        public const double CellH = 96;

        /// <summary>图标本体的边长。</summary>
        public const double IconSize = 48;

        /// <summary>内容区左上角留白，避免图标贴着边。</summary>
        public const double PadX = 8;
        public const double PadY = 8;

        // ---- 宿主 ----
        readonly PanelWindow owner;
        readonly Canvas canvas;
        readonly Canvas overlay;      // 框选矩形画在这层

        // ---- 数据 ----
        readonly VirtualDesks desks;
        string deskName;

        /// <summary>当前显示的条目（按名称排序，保持选择顺序稳定）。</summary>
        readonly List<Item> items = new List<Item>();

        /// <summary>当前选中（文件名集合）。</summary>
        readonly HashSet<string> selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Item currentItem;
        Item rangeAnchor;
        readonly List<Item> keyboardRange = new List<Item>();

        // ---- 拖动状态 ----
        bool dragging;
        Point dragStart;                  // 相对 canvas
        readonly Dictionary<string, Point> dragOrigins =
            new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
        Item dragAnchor;                  // 按下的那个图标
        bool dragMoved;
        bool deferredSelectOnly;
        double dragPreviewDx;
        double dragPreviewDy;

        /// <summary>按下时刻（用于「按住超时即拖出」判定）。</summary>
        DateTime dragPressTime;

        /// <summary>本次拖动已经转成系统拖出（防止重复发起）。</summary>
        bool dragOutStarted;

        // ---- 框选状态 ----
        bool bandSelecting;
        Point bandStart;
        System.Windows.Shapes.Rectangle bandRect;

        /// <summary>一个图标条目。</summary>
        class Item
        {
            public string Name = "";      // 文件名（含扩展名）
            public string FullPath = "";
            public bool IsFolder;
            public double X, Y;
            public Border Host;           // 整个格子（可点区域）
            public TranslateTransform DragTransform; // 拖动预览：不触发布局
            public bool IsSelected;
        }

        /// <summary>坐标变化后的回调（让宿主写盘）。</summary>
        public Action OnLayoutChanged;
        public Action OnSelectionChanged;
        string filterQuery = "";
        int unavailableEntries;
        bool menuOpen;
        bool deletePending;
        public bool IsInteracting { get { return dragging || bandSelecting || menuOpen || deletePending; } }
        bool TransferPending { get { return deletePending || desks.IsReadOnly || (owner != null && (owner.DeskTransferPending || owner.DeskLocationUnavailable)); } }
        FileSystemWatcher folderWatcher;
        string watchedFolder;
        bool reloadQueued;
        volatile bool disposed;
        Dictionary<string, Point> layoutUndo;

        /// <summary>
        /// 载入完成后回调：参数是当前桌面的项数（文件 + 文件夹）。
        ///
        /// 为什么需要它：空桌面提示层由 PanelWindow 持有，但它要知道
        /// 「这个桌面里有没有东西」—— 而这个信息只有 DesktopView 知道
        /// （列目录在 Load 里）。用回调传出去，避免 PanelWindow 再扫一遍磁盘。
        /// </summary>
        public Action<int> OnItemCountChanged;

        internal string VisibleCountText()
        {
            int files = 0, folders = 0;
            foreach (Item item in items)
            {
                if (item.Host == null || item.Host.Visibility != Visibility.Visible) continue;
                if (item.IsFolder) folders++; else files++;
            }
            string count = folders > 0 ? folders + " 个文件夹 · " + files + " 个文件" : files + " 个文件";
            if (!string.IsNullOrEmpty(filterQuery)) count = "找到 " + (files + folders) + " / " + items.Count + " 项";
            return unavailableEntries == 0 ? count : count + " · " + unavailableEntries + " 项仅在线或链接";
        }

        public DesktopView(PanelWindow owner, Canvas canvas, Canvas overlay,
            VirtualDesks desks, string deskName)
        {
            this.owner = owner;
            this.canvas = canvas;
            this.overlay = overlay;
            this.desks = desks;
            this.deskName = deskName;

            HookInput();
        }

        // ========== 载入 ==========

        /// <summary>
        /// 切换桌面；同页更新只增删变化的图标，保留已有控件与选择。
        ///
        /// 新登记的收纳可以初始化；已登记目录离线时显示原位置和恢复操作。
        /// </summary>
        public void Load(string name)
        {
            try
            {
                InvalidateItemMenu();
                if (desks == null || string.IsNullOrEmpty(name)) return;

                string dir = desks.FolderOf(name);
                if (string.IsNullOrEmpty(dir)) return;

                if (!desks.IsReadOnly && (owner == null || !owner.DeskTransferPending)) desks.EnsureDesk(name);
                string problem = desks.StorageProblem(name);
                if (problem != null)
                {
                    MarkUnavailable(name, dir, problem);
                    return;
                }

                // ---- 列目录 ----
                List<string> files = new List<string>();
                var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int skipped = 0;
                try
                {
                    foreach (string entry in Directory.GetFileSystemEntries(dir))
                    {
                        if (DeskStorage.SourceIssue(File.GetAttributes(entry)) == null) files.Add(entry);
                        else skipped++;
                        present.Add(Path.GetFileName(entry));
                    }
                }
                catch (Exception ex)
                {
                    Ui.LogError(ex, "列虚拟桌面目录");
                    MarkUnavailable(name, dir, "无法读取收纳内容：" + ex.Message);
                    return;
                }
                unavailableEntries = skipped;
                if (owner != null) owner.ReportDeskLocation(name, dir, null);

                files.Sort(StringComparer.OrdinalIgnoreCase);
                // 裸可执行文件不混入文档工作区；用户手动拖入的 .lnk 快捷方式允许展示。
                files.RemoveAll(path => !path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                    && DesktopContentRules.Classify(path) == DesktopContentKind.Application);

                bool sameDesk = string.Equals(deskName, name, StringComparison.OrdinalIgnoreCase);
                Dictionary<string, Item> previous = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
                if (sameDesk) foreach (Item existing in items) previous[existing.FullPath] = existing;
                else
                {
                    canvas.Children.Clear();
                    selected.Clear();
                    currentItem = rangeAnchor = null;
                    filterQuery = "";
                    layoutUndo = null;
                }
                deskName = name;
                items.Clear();
                dragOrigins.Clear();
                HideBand();

                // ---- 建条目 ----
                // 先预留全部已保存位置；新文件即使按名称排在旧文件前面，也不能占用旧位置。
                foreach (string path in files)
                {
                    double reservedX, reservedY;
                    string filename = Path.GetFileName(path);
                    if (desks.TryGetPos(name, filename, out reservedX, out reservedY))
                        items.Add(new Item { Name = filename, X = reservedX, Y = reservedY });
                }
                double nextFreeX = PadX;
                double nextFreeY = PadY;
                double viewH = Math.Max(1, canvas.ActualHeight);

                foreach (string path in files)
                {
                    items.RemoveAll(item => item.Host == null && item.Name == Path.GetFileName(path));
                    Item reused;
                    if (previous.TryGetValue(path, out reused))
                    {
                        previous.Remove(path);
                        double px, py;
                        if (desks.TryGetPos(name, reused.Name, out px, out py))
                        {
                            reused.X = px; reused.Y = py;
                            Canvas.SetLeft(reused.Host, px); Canvas.SetTop(reused.Host, py);
                        }
                        items.Add(reused);
                        continue;
                    }
                    Item it = new Item();
                    it.Name = Path.GetFileName(path);
                    it.FullPath = path;
                    try { it.IsFolder = Directory.Exists(path); } catch { it.IsFolder = false; }

                    double x, y;
                    if (desks.TryGetPos(name, it.Name, out x, out y))
                    {
                        it.X = x;
                        it.Y = y;
                    }
                    else
                    {
                        // 没有坐标的新文件：放到当前空位
                        FindFreeSlot(ref nextFreeX, ref nextFreeY, viewH);
                        it.X = nextFreeX;
                        it.Y = nextFreeY;
                        desks.SetPos(name, it.Name, it.X, it.Y);
                    }

                    items.Add(it);
                    canvas.Children.Add(BuildTile(it));
                }

                foreach (Item stale in previous.Values)
                {
                    canvas.Children.Remove(stale.Host);
                    selected.Remove(stale.Name);
                }
                ApplyFilter(filterQuery);
                UpdateCanvasExtent();
                WatchFolder(dir);
                if (OnSelectionChanged != null) OnSelectionChanged();

                // 清掉磁盘上已不存在的文件的坐标记录
                if (desks.StorageProblem(name) == null) PruneStalePositions(present);

                if (OnLayoutChanged != null) { try { OnLayoutChanged(); } catch { } }

                // 告诉宿主这个桌面有几项 —— 空桌面要显示「把文件拖到这里」
                if (OnItemCountChanged != null)
                {
                    try { OnItemCountChanged(items.Count + unavailableEntries); } catch { }
                }

                Ui.Log("虚拟桌面「" + name + "」载入 " + items.Count + " 项");
            }
            catch (Exception ex) { Ui.LogError(ex, "载入虚拟桌面"); }
        }

        void MarkUnavailable(string name, string path, string problem)
        {
            if (folderWatcher != null) { folderWatcher.Dispose(); folderWatcher = null; }
            watchedFolder = null;
            canvas.Children.Clear();
            items.Clear();
            unavailableEntries = 0;
            selected.Clear();
            currentItem = rangeAnchor = null;
            deskName = name;
            if (owner != null) owner.ReportDeskLocation(name, path, problem);
        }

        /// <summary>按文件名筛选当前桌面；保留坐标并清除不可见项的选择。</summary>
        public void ApplyFilter(string query)
        {
            try
            {
                InvalidateItemMenu();
                string q = (query ?? "").Trim();
                filterQuery = q;
                foreach (Item it in items)
                {
                    if (it == null || it.Host == null) continue;
                    bool visible = q.Length == 0 || Pinyin.Matches(it.Name, q);
                    it.Host.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                    if (!visible) SetSelected(it, false);
                }
                if (!IsVisibleItem(currentItem)) currentItem = null;
                if (!IsVisibleItem(rangeAnchor)) rangeAnchor = null;
                if (OnItemCountChanged != null) OnItemCountChanged(items.Count + unavailableEntries);
            }
            catch (Exception ex) { Ui.LogError(ex, "筛选桌面收纳"); }
        }

        /// <summary>找一个当前没被占用的格子（按列往下走，到底换列）。</summary>
        void FindFreeSlot(ref double x, ref double y, double viewH)
        {
            try
            {
                double maxY = Math.Max(CellH, viewH - CellH);

                for (int guard = 0; guard < 2000; guard++)
                {
                    if (IsSlotFree(x, y))
                    {
                        return;
                    }

                    y += CellH;
                    if (y > maxY) { y = PadY; x += CellW; }
                }
            }
            catch { }
        }

        bool IsSlotFree(double x, double y)
        {
            try
            {
                foreach (Item it in items)
                {
                    if (Math.Abs(it.X - x) < CellW * 0.6 && Math.Abs(it.Y - y) < CellH * 0.6)
                        return false;
                }
            }
            catch { }
            return true;
        }

        void PruneStalePositions(HashSet<string> live)
        {
            try
            {
                if (desks == null) return;

                VirtualDesks.Desk desk;
                if (!desks.Desks.TryGetValue(deskName, out desk) || desk == null) return;

                List<string> dead = new List<string>();
                foreach (string k in desk.Items.Keys)
                {
                    if (!live.Contains(k)) dead.Add(k);
                }
                foreach (string k in dead) desks.RemovePos(deskName, k);
            }
            catch { }
        }

        void UpdateCanvasExtent()
        {
            double width = 0, height = 240;
            foreach (Item item in items)
            {
                width = Math.Max(width, item.X + CellW + PadX);
                height = Math.Max(height, item.Y + CellH + PadY);
            }
            canvas.MinWidth = width;
            canvas.MinHeight = height;
        }

        void WatchFolder(string dir)
        {
            if (disposed || string.Equals(dir, watchedFolder, StringComparison.OrdinalIgnoreCase)) return;
            if (folderWatcher != null) folderWatcher.Dispose();
            folderWatcher = new FileSystemWatcher(dir);
            watchedFolder = dir;
            folderWatcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName;
            FileSystemEventHandler changed = delegate { QueueReload(); };
            folderWatcher.Created += changed;
            folderWatcher.Deleted += changed;
            folderWatcher.Renamed += delegate(object sender, RenamedEventArgs e)
            {
                canvas.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (disposed || !string.Equals(Path.GetDirectoryName(e.FullPath), watchedFolder,
                        StringComparison.OrdinalIgnoreCase)) return;
                    double x, y;
                    layoutUndo = null;
                    if (desks.TryGetPos(deskName, e.OldName, out x, out y))
                    {
                        desks.RemovePos(deskName, e.OldName);
                        desks.SetPos(deskName, e.Name, x, y);
                    }
                    QueueReload();
                }));
            };
            folderWatcher.EnableRaisingEvents = true;
            folderWatcher.Error += delegate { QueueReload(); };
        }

        void QueueReload()
        {
            if (disposed) return;
            canvas.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (disposed) return;
                InvalidateItemMenu();
                if (reloadQueued) return;
                reloadQueued = true;
                DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
                timer.Tick += delegate
                {
                    if (disposed) { timer.Stop(); reloadQueued = false; return; }
                    if (menuOpen) InvalidateItemMenu();
                    if (IsInteracting || (owner != null && owner.DeskTransferPending)) return;
                    timer.Stop(); reloadQueued = false;
                    Load(deskName);
                };
                timer.Start();
            }));
        }

        public void Dispose()
        {
            InvalidateItemMenu();
            disposed = true;
            if (folderWatcher != null) folderWatcher.Dispose();
            folderWatcher = null;
        }

        // ========== 建格子 ==========

        FrameworkElement BuildTile(Item it)
        {
            Border cell = new Border();
            cell.Width = CellW;
            cell.Height = CellH;
            cell.CornerRadius = new CornerRadius(Ui.R.Sm);
            cell.Background = Brushes.Transparent;
            cell.BorderBrush = Brushes.Transparent;
            cell.BorderThickness = new Thickness(1);
            cell.Cursor = Cursors.Hand;
            cell.Tag = it;

            StackPanel sp = new StackPanel();
            sp.Orientation = Orientation.Vertical;
            sp.VerticalAlignment = VerticalAlignment.Center;

            // 图标
            Grid iconSlot = new Grid { Width = IconSize, Height = IconSize, IsHitTestVisible = false };
            iconSlot.Children.Add(DesktopFileIcons.MakeOutline(it.IsFolder));
            Image img = new Image();
            img.Width = IconSize;
            img.Height = IconSize;
            img.Stretch = Stretch.Uniform;
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            img.Visibility = Visibility.Collapsed;
            iconSlot.Children.Add(img);
            WeakReference page = new WeakReference(this), target = new WeakReference(iconSlot), itemTarget = new WeakReference(it);
            var iconDispatcher = canvas.Dispatcher;
            Action<ImageSource> complete = delegate(ImageSource source)
            {
                if (source == null || iconDispatcher.HasShutdownStarted) return;
                iconDispatcher.BeginInvoke(new Action(delegate
                {
                    DesktopView view = page.Target as DesktopView;
                    Grid slot = target.Target as Grid;
                    Item currentItem = itemTarget.Target as Item;
                    if (view == null || view.disposed || slot == null || currentItem == null || !view.items.Contains(currentItem)) return;
                    Image image = (Image)slot.Children[1];
                    image.Source = source; image.Visibility = Visibility.Visible;
                    slot.Children[0].Visibility = Visibility.Collapsed;
                }), DispatcherPriority.Background);
            };
            try
            {
                if (it.IsFolder) DesktopFileIcons.GetFolderAsync(complete);
                else AppIcons.GetAsync(it.FullPath, complete);
            }
            catch { }
            sp.Children.Add(iconSlot);

            // 名称（最多两行，超出省略）
            TextBlock name = Ui.T(it.Name, 11, Ui.Fg);
            name.TextAlignment = TextAlignment.Center;
            name.TextWrapping = TextWrapping.Wrap;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.MaxHeight = 30;
            name.Margin = new Thickness(2, 4, 2, 0);
            name.ToolTip = it.Name;    // 悬停显示完整名称
            sp.Children.Add(name);

            cell.Child = sp;
            Canvas.SetLeft(cell, it.X);
            Canvas.SetTop(cell, it.Y);

            it.DragTransform = new TranslateTransform(0, 0);
            cell.RenderTransform = it.DragTransform;

            it.Host = cell;
            return cell;
        }

        // ========== 输入 ==========

    }
}
