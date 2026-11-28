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
    class DesktopView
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
        bool menuOpen;
        bool deletePending;
        public bool IsInteracting { get { return dragging || bandSelecting || menuOpen || deletePending; } }
        bool TransferPending { get { return deletePending || desks.IsReadOnly || (owner != null && owner.DeskTransferPending); } }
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
            return string.IsNullOrEmpty(filterQuery) ? count : "找到 " + (files + folders) + " / " + items.Count + " 项";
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
        /// 文件夹不存在时自动创建（新建标签时目录可能还没建出来）。
        /// </summary>
        public void Load(string name)
        {
            try
            {
                InvalidateItemMenu();
                if (desks == null || string.IsNullOrEmpty(name)) return;

                string dir = desks.FolderOf(name);
                if (string.IsNullOrEmpty(dir)) return;

                try
                {
                    if (!Directory.Exists(dir))
                    {
                        if (desks.IsReadOnly || (owner != null && owner.DeskTransferPending))
                        {
                            canvas.Children.Clear(); items.Clear(); selected.Clear();
                            currentItem = rangeAnchor = null; deskName = name;
                            return;
                        }
                        Directory.CreateDirectory(dir);
                    }
                }
                catch (Exception ex)
                {
                    Ui.LogError(ex, "创建虚拟桌面文件夹");
                    return;
                }

                // ---- 列目录 ----
                List<string> files = new List<string>();
                try
                {
                    foreach (string f in Directory.GetFiles(dir)) files.Add(f);
                    foreach (string d in Directory.GetDirectories(dir)) files.Add(d);
                }
                catch (Exception ex)
                {
                    Ui.LogError(ex, "列虚拟桌面目录");
                    return;
                }

                files.Sort(StringComparer.OrdinalIgnoreCase);
                // 已存在于收纳目录的应用入口也不混入文档工作区；不删除磁盘内容。
                files.RemoveAll(path => DesktopContentRules.Classify(path) == DesktopContentKind.Application);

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
                PruneStalePositions();

                if (OnLayoutChanged != null) { try { OnLayoutChanged(); } catch { } }

                // 告诉宿主这个桌面有几项 —— 空桌面要显示「把文件拖到这里」
                if (OnItemCountChanged != null)
                {
                    try { OnItemCountChanged(items.Count); } catch { }
                }

                Ui.Log("虚拟桌面「" + name + "」载入 " + items.Count + " 项");
            }
            catch (Exception ex) { Ui.LogError(ex, "载入虚拟桌面"); }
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
                if (OnItemCountChanged != null) OnItemCountChanged(items.Count);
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

        void PruneStalePositions()
        {
            try
            {
                if (desks == null) return;

                HashSet<string> live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (Item it in items) live.Add(it.Name);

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
            iconSlot.Children.Add(FilesTabView.MakeFileOutline(it.IsFolder));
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
                if (it.IsFolder) FileListIcons.GetAsync(FileListIcons.Key("", true), complete);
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

        void HookInput()
        {
            try
            {
                canvas.Focusable = true;
                // 空白处：框选 / 清空选择
                canvas.MouseLeftButtonDown += OnCanvasDown;
                canvas.MouseMove += OnCanvasMove;
                canvas.MouseLeftButtonUp += OnCanvasUp;
                canvas.LostMouseCapture += OnCaptureLost;

                canvas.MouseRightButtonUp += OnCanvasRightUp;

                canvas.PreviewKeyDown += OnKey;
            }
            catch (Exception ex) { Ui.LogError(ex, "挂接桌面视图输入"); }
        }

        void OnCaptureLost(object sender, MouseEventArgs e)
        {
            if (canvas.IsMouseCaptured) return;
            if (dragging && !dragOutStarted) { ClearDragPreview(); ResetDragState(); }
            if (bandSelecting) { bandSelecting = false; HideBand(); }
        }

        void OnCanvasDown(object s, MouseButtonEventArgs e)
        {
            try
            {
                if (TransferPending) { e.Handled = true; return; }
                Item hit = HitItem(e.GetPosition(canvas));

                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                bool ctrl2 = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

                // 上一次按下之后有没有真的拖动过。
                //
                // 这是防「拖动被误判成双击」的关键：用户拖图标时经常
                // 「按下 → 停顿 → 再拖」，两次按下若在系统双击时间内
                // （默认 500ms），WPF 会报 ClickCount=2。
                // 传 true 告诉判定函数「上一次已经在拖了，这次不是双击」。
                bool prevDragMoved = dragging && dragMoved;

                // 三条路径的统一判定（core 纯函数，可单测）：
                //   空白处 → 框选 / 图标双击 → 打开 / 其余 → 拖动准备
                DeskClickAction.Action act = DeskClickAction.Resolve(
                    hit != null, e.ClickCount, shift, ctrl2, prevDragMoved);

                if (act == DeskClickAction.Action.BandSelect)
                {
                    // 空白处 → 开始框选（先清空选择，除非按着 Ctrl）
                    if (!ctrl2) ClearSelection();

                    bandSelecting = true;
                    bandStart = e.GetPosition(canvas);
                    ShowBand(bandStart, bandStart);
                    canvas.CaptureMouse();
                    e.Handled = true;
                    return;
                }

                // ---- 双击打开 ----
                //
                // 类注释里一直写着「双击 打开」，但此前**从未实现**：
                // OnCanvasUp 的单击分支只保留选择、不执行动作，
                // OpenItem 也只挂在右键菜单上。所以双击 html/图片/文档
                // 全都没反应，只能右键 →「打开」。
                //
                // 用 ClickCount == 2 而不是自己记两次点击的时间差：
                // WPF 已按系统双击间隔（GetDoubleClickTime）算好了。
                if (act == DeskClickAction.Action.Open)
                {
                    // 双击时不再进入拖动流程 —— 否则第二次按下会捕获鼠标、
                    // 抬起时又走一遍 OnCanvasUp，选择状态被重算一次。
                    try { canvas.ReleaseMouseCapture(); } catch { }
                    ResetDragState();
                    OpenItem(hit);
                    e.Handled = true;
                    return;
                }

                // ---- 拖动准备 ----
                //
                // ★ 这里必须先 ResetDragState()：上一次按下可能因为
                //   「拖动被误判成双击」提前 return 过，dragging 等标志
                //   还残留着旧值。不清掉会让这次拖动的 dragStart /
                //   dragOrigins 混进上一次的数据，表现为「图标跳到别处」。
                ResetDragState();

                if (shift) SelectRange(hit);
                else if (ctrl2) ToggleSelect(hit);
                else if (!hit.IsSelected) SelectOnly(hit);
                else { currentItem = rangeAnchor = hit; deferredSelectOnly = true; }

                dragging = true;
                dragMoved = false;
                dragOutStarted = false;
                dragPreviewDx = 0;
                dragPreviewDy = 0;
                dragPressTime = DateTime.Now;
                dragAnchor = hit;
                dragStart = e.GetPosition(canvas);
                dragOrigins.Clear();

                foreach (Item it in items)
                {
                    if (it.IsSelected) dragOrigins[it.Name] = new Point(it.X, it.Y);
                }

                canvas.CaptureMouse();
                e.Handled = true;
            }
            catch (Exception ex) { Ui.LogError(ex, "桌面按下"); }
        }

        void OnCanvasMove(object s, MouseEventArgs e)
        {
            try
            {
                if (bandSelecting)
                {
                    ShowBand(bandStart, e.GetPosition(canvas));
                    return;
                }

                if (!dragging) return;

                Point p = e.GetPosition(canvas);
                double dx = p.X - dragStart.X;
                double dy = p.Y - dragStart.Y;

                double minDx = SystemParameters.MinimumHorizontalDragDistance;
                double minDy = SystemParameters.MinimumVerticalDragDistance;
                if (!dragMoved && (Math.Abs(dx) >= minDx || Math.Abs(dy) >= minDy))
                    dragMoved = true;
                if (!dragMoved) return;

                // ---- 面板内自由摆放 → 拖出 ----
                //
                // ★ 判据是「指针真的离开面板窗口」，不是「离开原格子」。
                //
                // 旧实现（B 方案）用「离开按下时的格子超过半格」，
                // 结果面板内根本没法自由摆放：想挪图标到旁边，一动就被
                // 系统拖放接管，用户感知就是"拖不动"。
                //
                // 现在的行为与 Windows 桌面一致：
                //   · 面板内拖动 → 自由摆放（图标跟指针走，松手停在新位置）
                //   · 拖到面板外 → 转系统拖放（拖到桌面 / 资源管理器）
                bool leftWindow = HasPointerLeftWindow();

                if (!dragOutStarted && leftWindow)
                {
                    dragOutStarted = true;

                    // 保留当前预览偏移，让图标停在当前位置；系统拖放结束后再恢复。
                    dragPreviewDx = dx;
                    dragPreviewDy = dy;
                    ApplyDragPreview(dx, dy);
                    SetDraggedOpacity(0.55);

                    try { canvas.ReleaseMouseCapture(); } catch { }
                    BeginDragOut();

                    SetDraggedOpacity(1.0);
                    ClearDragPreview();
                    ResetDragState();
                    return;
                }
                // 面板内部仍是自由摆放，但只更新 RenderTransform：
                // 它在布局之后由合成层处理，不会像 Canvas.SetLeft/Top 一样每帧重排。
                dragPreviewDx = dx;
                dragPreviewDy = dy;
                ApplyDragPreview(dx, dy);
            }
            catch (Exception ex) { Ui.LogError(ex, "桌面拖动"); }
        }

        /// <summary>
        /// 指针是否已离开面板窗口（屏幕坐标）。
        ///
        /// 用 `GetCursorPos` 而不是 `e.GetPosition(canvas)`：后者在指针离开
        /// 画布后仍会给出相对坐标（可能超出边界），但拿不到窗口真实边界。
        /// 屏幕坐标 + 窗口矩形是最直接的判据。
        /// </summary>
        bool HasPointerLeftWindow()
        {
            try
            {
                if (owner == null) return false;

                Native.POINT p;
                if (!Native.GetCursorPos(out p)) return false;

                IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
                if (hwnd == IntPtr.Zero) return false;

                Native.RECT r;
                if (!Native.GetWindowRectPhysical(hwnd, out r)) return false;

                return DesktopDragGesture.HasLeftWindow(
                    p.X, p.Y, r.Left, r.Top, r.Right, r.Bottom);
            }
            catch { return false; }
        }

        /// <summary>只更新合成层位移，不触发布局重排。</summary>
        void ApplyDragPreview(double dx, double dy)
        {
            try
            {
                foreach (Item it in items)
                {
                    if (!it.IsSelected || it.DragTransform == null) continue;
                    it.DragTransform.X = dx;
                    it.DragTransform.Y = dy;
                }
            }
            catch { }
        }

        /// <summary>系统拖放期间淡化原位图标，表示它正在被拖走。</summary>
        void SetDraggedOpacity(double opacity)
        {
            try
            {
                foreach (Item it in items)
                {
                    if (!it.IsSelected || it.Host == null) continue;
                    it.Host.Opacity = opacity;
                }
            }
            catch { }
        }

        /// <summary>清除所有选中图标的合成层拖动预览。</summary>
        void ClearDragPreview()
        {
            try
            {
                foreach (Item it in items)
                {
                    if (it.DragTransform == null) continue;
                    it.DragTransform.X = 0;
                    it.DragTransform.Y = 0;
                }
            }
            catch { }
        }

        /// <summary>结束一次拖动，防止 DoDragDrop 返回后 MouseUp 再提交旧坐标。</summary>
        void ResetDragState()
        {
            dragging = false;
            dragMoved = false;
            dragOutStarted = false;
            dragPreviewDx = 0;
            dragPreviewDy = 0;
            dragAnchor = null;
            deferredSelectOnly = false;
            dragOrigins.Clear();
        }

        /// <summary>
        /// 发起系统拖拽（拖出面板）。
        ///
        /// ── 铁律：本方法绝不删除任何源文件 ──
        ///
        /// 早期版本在拖完后"补删源文件"，理由是 DoDragDrop 返回 Copy 时
        /// 认为对方只做了复制。实测发现：桌面根本没接收文件，
        /// 而源文件被我们删掉了 —— 用户文件凭空消失。
        ///
        /// 现在的策略：
        ///   · 给 DataObject 加 Preferred DropEffect = Move，让系统执行移动
        ///   · 拖完只核对源文件还在不在：
        ///       还在   → 保留图标，什么都不做
        ///       不在了 → 对方真的移走了，移除图标
        ///   · 桌面拒收时兜底是右键「放回桌面」，不在这里补救
        /// </summary>
        void BeginDragOut()
        {
            try
            {
                if (TransferPending) return;
                List<string> paths = new List<string>();
                List<string> names = new List<string>();
                List<long> sizes = new List<long>();
                foreach (Item it in items)
                {
                    if (!it.IsSelected || it.Host.Visibility != Visibility.Visible) continue;
                    if (!File.Exists(it.FullPath) && !Directory.Exists(it.FullPath)) continue;
                    paths.Add(it.FullPath);
                    names.Add(it.Name);
                    try { sizes.Add(it.IsFolder ? -1 : new FileInfo(it.FullPath).Length); }
                    catch { sizes.Add(-2); }
                }

                if (paths.Count == 0) return;

                DataObject data = new DataObject();
                data.SetData(DataFormats.FileDrop, paths.ToArray());
                data.SetData(DesktopDragGesture.InternalDataFormat, "1");

                // 告诉目标"这是移动"：桌面和资源管理器读到 Preferred DropEffect
                // 会自己执行移动。缺了这一项，系统不知道该复制还是移动。
                try
                {
                    System.IO.MemoryStream ms = new System.IO.MemoryStream();
                    System.IO.BinaryWriter bw = new System.IO.BinaryWriter(ms);
                    bw.Write((int)DragDropEffects.Move);
                    bw.Flush();
                    data.SetData("Preferred DropEffect", ms);
                }
                catch (Exception ex) { Ui.Log("设置 Preferred DropEffect 失败: " + ex.Message); }

                // DoDragDrop 返回后光标仍停在目标上。
                //
                // ★ 一次调用同时拿句柄和类型：原来这里是 RootWindowAtCursor()
                //   + KindAtCursor() 两次，每次都 GetCursorPos + WindowFromPoint，
                //   而这段正好在用户松手那一刻执行 —— 是拖出「松手后一顿」的
                //   来源之一。
                Ui.Log("拖出开始: 文件数=" + paths.Count + "（半格/0.3秒触发）");

                DragDropEffects eff = DragDrop.DoDragDrop(canvas, data,
                    DragDropEffects.Copy | DragDropEffects.Move);

                IntPtr targetHwnd;
                DropTarget.Kind kind = DropTarget.ResolveAtCursor(out targetHwnd);
                string targetDir = DropTargetPath.Resolve(kind, targetHwnd);

                // ---- 只核对，绝不删源 ----
                //
                // ★ 日志按批写一条，不再「每拖一个文件写一行」：
                //   Ui.Log 是 File.AppendAllText，每行都开关一次文件句柄。
                //   拖 20 个文件就是 20 次开关，松手瞬间明显卡顿。
                int goneCount = 0;
                List<string> goneNames = new List<string>();
                int unverified = 0;

                for (int i = 0; i < paths.Count; i++)
                {
                    string path = paths[i];
                    string name = names[i];

                    bool stillThere = false;
                    try { stillThere = File.Exists(path) || Directory.Exists(path); }
                    catch { }

                    if (stillThere) continue;   // 源还在 → 保留图标，不必逐条记日志

                    string targetPath = string.IsNullOrEmpty(targetDir)
                        ? "" : Path.Combine(targetDir, name);
                    bool targetVerified = VerifyMovedTarget(targetPath, sizes[i]);

                    desks.RemovePos(deskName, name);
                    goneCount++;
                    goneNames.Add(name);
                    if (!targetVerified) unverified++;
                }

                // 一条日志说明整批结果
                Ui.Log("拖出结束: effects=" + eff + " 落点=" + kind
                    + " 移走=" + goneCount + "/" + paths.Count
                    + " 保留=" + (paths.Count - goneCount)
                    + (unverified > 0 ? " 目标未核对=" + unverified : "")
                    + (string.IsNullOrEmpty(targetDir) ? " 目标路径未知" : " 目标目录=" + targetDir));

                if (goneCount > 0)
                {
                    if (OnLayoutChanged != null) { try { OnLayoutChanged(); } catch { } }

                    // ★ 增量移除，不做全量 Load()。
                    //
                    //   Load() 会 canvas.Children.Clear() 再重建所有图标
                    //   （每个图标都要取一次图标、做一次文本布局），
                    //   拖走 1 个文件却重建 20 个 —— 松手后那一顿就是它。
                    //   这里只把真正移走的图标从画布上摘掉。
                    RemoveGoneTiles(goneNames);

                    // 提示层要跟着「还有没有内容」更新，但不重建图标
                    if (OnItemCountChanged != null)
                    {
                        try { OnItemCountChanged(items.Count); } catch { }
                    }
                }
            }
            catch (Exception ex) { Ui.LogError(ex, "拖出面板"); }
        }

        /// <summary>
        /// 把已经移走的图标从画布上摘掉（增量，不重建其它图标）。
        ///
        /// 为什么单独一个方法：`Load()` 的重建代价与图标数量成正比，
        /// 而拖出通常只涉及 1~3 个 —— 增量移除是 O(k) 而不是 O(n)。
        /// </summary>
        void RemoveGoneTiles(List<string> goneNames)
        {
            try
            {
                if (goneNames == null || goneNames.Count == 0) return;

                HashSet<string> gone = new HashSet<string>(
                    goneNames, StringComparer.OrdinalIgnoreCase);

                List<Item> keep = new List<Item>();
                foreach (Item it in items)
                {
                    if (!gone.Contains(it.Name))
                    {
                        keep.Add(it);
                        continue;
                    }

                    // 从画布摘掉
                    try { if (it.Host != null) canvas.Children.Remove(it.Host); }
                    catch { }
                }

                items.Clear();
                items.AddRange(keep);

                // 选择集也要同步（否则后续操作会引用已消失的项）
                foreach (string n in goneNames)
                {
                    try { selected.Remove(n); } catch { }
                }
                UpdateCanvasExtent();
                if (OnSelectionChanged != null) OnSelectionChanged();
            }
            catch (Exception ex) { Ui.LogError(ex, "移除已拖出的图标"); }
        }
        /// <summary>
        /// 核对系统拖放后的目标：文件存在且大小一致；文件夹存在。
        /// expectedSize = -1 表示文件夹；-2 表示源大小读取失败，此时不宣称已核对。
        /// </summary>
        static bool VerifyMovedTarget(string targetPath, long expectedSize)
        {
            try
            {
                if (string.IsNullOrEmpty(targetPath)) return false;
                if (expectedSize == -1) return Directory.Exists(targetPath);
                if (expectedSize < 0) return false;
                return File.Exists(targetPath) && new FileInfo(targetPath).Length == expectedSize;
            }
            catch { return false; }
        }

        void OnCanvasUp(object s, MouseButtonEventArgs e)
        {
            try
            {
                if (bandSelecting)
                {
                    bandSelecting = false;
                    try { canvas.ReleaseMouseCapture(); } catch { }
                    ApplyBandSelection(bandStart, e.GetPosition(canvas));
                    HideBand();
                    e.Handled = true;
                    return;
                }

                if (dragging)
                {
                    dragging = false;
                    try { canvas.ReleaseMouseCapture(); } catch { }

                    if (dragMoved && !dragOutStarted)
                    {
                        layoutUndo = new Dictionary<string, Point>(dragOrigins, StringComparer.OrdinalIgnoreCase);
                        double safeDx = dragPreviewDx, safeDy = dragPreviewDy;
                        foreach (Point point in dragOrigins.Values)
                        {
                            safeDx = Math.Max(safeDx, -point.X);
                            safeDy = Math.Max(safeDy, -point.Y);
                        }
                        // RenderTransform 只负责预览；松手时一次性写入真实 Canvas 坐标。
                        foreach (Item it in items)
                        {
                            if (!it.IsSelected) continue;

                            Point origin;
                            if (!dragOrigins.TryGetValue(it.Name, out origin)) continue;

                            it.X = origin.X + safeDx;
                            it.Y = origin.Y + safeDy;
                            if (it.Host != null)
                            {
                                Canvas.SetLeft(it.Host, it.X);
                                Canvas.SetTop(it.Host, it.Y);
                            }
                            desks.SetPos(deskName, it.Name, it.X, it.Y);
                        }
                        UpdateCanvasExtent();
                        if (OnLayoutChanged != null) { try { OnLayoutChanged(); } catch { } }
                    }
                    else if (dragAnchor != null && !dragMoved)
                    {
                        if (deferredSelectOnly) SelectOnly(dragAnchor);
                        // 单击（没拖动）—— 保留选择，不执行额外动作。
                        //
                        // 双击由 WPF 的 MouseLeftButtonDown 的 ClickCount==2
                        // 单独处理（见 OnCanvasDown），不走这里 ——
                        // 否则"第二次按下→抬起"会被当成又一次单击。
                    }

                    ClearDragPreview();
                    ResetDragState();
                    e.Handled = true;
                }
            }
            catch (Exception ex) { Ui.LogError(ex, "桌面松手"); }
        }

        void OnCanvasRightUp(object s, MouseButtonEventArgs e)
        {
            try
            {
                if (TransferPending) { e.Handled = true; return; }
                Item hit = HitItem(e.GetPosition(canvas));

                if (hit != null)
                {
                    if (!hit.IsSelected) SelectOnly(hit);
                    ShowItemMenu(hit);
                }
                else
                {
                    ShowBlankMenu();
                }
                e.Handled = true;
            }
            catch (Exception ex) { Ui.LogError(ex, "桌面右键"); }
        }

        void OnKey(object s, KeyEventArgs e)
        {
            if (HandleKey(Ui.EffectiveKey(e), Keyboard.Modifiers)) e.Handled = true;
        }

        internal bool HandleKey(Key key, ModifierKeys modifiers)
        {
            try
            {
                if (TransferPending) return true;
                bool ctrl = (modifiers & ModifierKeys.Control) != 0;

                if (Ui.IsContextMenuKey(key, modifiers))
                {
                    if (IsVisibleItem(currentItem) && currentItem.IsSelected)
                    { ShowItemMenu(currentItem, true); return true; }
                    foreach (Item item in items)
                        if (item.IsSelected && item.Host.Visibility == Visibility.Visible)
                        { ShowItemMenu(item, true); return true; }
                    ShowBlankMenu(true);
                    return true;
                }

                if (ctrl && key == Key.A)
                {
                    SelectAllVisible();
                    return true;
                }
                if (ctrl && key == Key.Z)
                {
                    UndoLayout();
                    return true;
                }
                if (key == Key.Left || key == Key.Right || key == Key.Up || key == Key.Down)
                {
                    SelectNearest(key, (modifiers & ModifierKeys.Shift) != 0);
                    return true;
                }
                if (key == Key.F5) { Load(deskName); return true; }
                if (key == Key.Delete) { DeleteSelected(); return true; }
                if (key == Key.F2)
                {
                    foreach (Item item in items)
                        if (item.IsSelected && item.Host.Visibility == Visibility.Visible) { RenameItem(item); break; }
                    return true;
                }

                if (key == Key.Escape)
                {
                    if (dragging)
                    {
                        ClearDragPreview();
                        ResetDragState();
                        canvas.ReleaseMouseCapture();
                        return true;
                    }
                    if (bandSelecting) { bandSelecting = false; HideBand(); canvas.ReleaseMouseCapture(); return true; }
                    if (SelectedPaths().Count == 0) return false;
                    ClearSelection();
                    return true;
                }
                if (key == Key.Enter)
                {
                    if (IsVisibleItem(currentItem) && currentItem.IsSelected) { OpenItem(currentItem); return true; }
                    foreach (Item item in items)
                        if (item.IsSelected && item.Host.Visibility == Visibility.Visible) { OpenItem(item); return true; }
                }
            }
            catch { }
            return false;
        }

        void SelectNearest(Key direction, bool extend)
        {
            Item anchor = IsVisibleItem(currentItem) ? currentItem : null, next = null;
            if (anchor == null)
                foreach (Item item in items)
                    if (item.IsSelected && item.Host.Visibility == Visibility.Visible) { anchor = item; break; }
            double best = double.MaxValue;
            foreach (Item item in items)
            {
                if (item.Host.Visibility != Visibility.Visible || ReferenceEquals(item, anchor)) continue;
                if (anchor == null) { next = item; break; }
                double dx = item.X - anchor.X, dy = item.Y - anchor.Y;
                if ((direction == Key.Left && dx >= 0) || (direction == Key.Right && dx <= 0)
                    || (direction == Key.Up && dy >= 0) || (direction == Key.Down && dy <= 0)) continue;
                double primary = direction == Key.Left || direction == Key.Right ? Math.Abs(dx) : Math.Abs(dy);
                double cross = direction == Key.Left || direction == Key.Right ? Math.Abs(dy) : Math.Abs(dx);
                double score = primary + cross * 3;
                if (score < best) { best = score; next = item; }
            }
            if (next == null) return;
            if (extend)
            {
                if (!IsVisibleItem(rangeAnchor)) rangeAnchor = anchor ?? next;
                if (keyboardRange.Count == 0 || !ReferenceEquals(keyboardRange[keyboardRange.Count - 1], anchor))
                {
                    keyboardRange.Clear();
                    if (anchor != null) keyboardRange.Add(anchor);
                }
                int previous = keyboardRange.IndexOf(next);
                if (previous >= 0) keyboardRange.RemoveRange(previous + 1, keyboardRange.Count - previous - 1);
                else keyboardRange.Add(next);
                foreach (Item item in items) SetSelected(item, keyboardRange.Contains(item));
                currentItem = next;
            }
            else SelectOnly(next);
            next.Host.BringIntoView();
        }

        // ========== 命中与选择 ==========

        Item HitItem(Point p)
        {
            try
            {
                // 倒序：后加的在上层
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    Item it = items[i];
                    if (it.Host.Visibility != Visibility.Visible) continue;
                    if (p.X >= it.X && p.X <= it.X + CellW &&
                        p.Y >= it.Y && p.Y <= it.Y + CellH)
                        return it;
                }
            }
            catch { }
            return null;
        }

        void ClearSelection()
        {
            keyboardRange.Clear();
            InvalidateItemMenu();
            currentItem = rangeAnchor = null;
            foreach (Item it in items) SetSelected(it, false);
        }

        /// <summary>供桌面收纳页面外围空白复用，与画布内空白点击保持同一语义。</summary>
        internal void ClearSelectionFromBackground()
        {
            if (selected.Count == 0 && currentItem == null && rangeAnchor == null) return;
            ClearSelection();
        }

        void SelectOnly(Item one)
        {
            keyboardRange.Clear();
            foreach (Item it in items) SetSelected(it, ReferenceEquals(it, one));
            currentItem = rangeAnchor = one;
        }

        void ToggleSelect(Item one)
        {
            keyboardRange.Clear();
            SetSelected(one, !one.IsSelected);
            currentItem = one;
            rangeAnchor = one;
        }

        void SelectRange(Item to)
        {
            keyboardRange.Clear();
            try
            {
                int a = IsVisibleItem(rangeAnchor) ? items.IndexOf(rangeAnchor)
                    : items.FindIndex(delegate(Item x) { return x.IsSelected; });
                int b = items.IndexOf(to);
                if (a < 0 || b < 0) { SelectOnly(to); return; }

                int lo = Math.Min(a, b), hi = Math.Max(a, b);
                for (int i = 0; i < items.Count; i++)
                    SetSelected(items[i], i >= lo && i <= hi && items[i].Host.Visibility == Visibility.Visible);
                rangeAnchor = items[a];
                currentItem = to;
            }
            catch { SelectOnly(to); }
        }

        void SetSelected(Item it, bool on)
        {
            try
            {
                if (it == null) return;

                if (it.IsSelected == on) return;
                InvalidateItemMenu();
                it.IsSelected = on;
                if (on) selected.Add(it.Name);
                else selected.Remove(it.Name);

                if (it.Host != null)
                {
                    it.Host.Background = on ? Ui.AccentSoft : Brushes.Transparent;
                    it.Host.BorderBrush = on ? Ui.Accent : Brushes.Transparent;
                }
                if (OnSelectionChanged != null) OnSelectionChanged();
            }
            catch { }
        }

        // ========== 框选 ==========

        void ShowBand(Point a, Point b)
        {
            try
            {
                if (overlay == null) return;

                if (bandRect == null)
                {
                    bandRect = new System.Windows.Shapes.Rectangle();
                    bandRect.Fill = new SolidColorBrush(Color.FromArgb(40, 56, 140, 72));
                    bandRect.Stroke = Ui.Accent;
                    bandRect.StrokeThickness = 1;
                    bandRect.StrokeDashArray = new DoubleCollection(new double[] { 3, 2 });
                    bandRect.IsHitTestVisible = false;
                    overlay.Children.Add(bandRect);
                }

                double x = Math.Min(a.X, b.X);
                double y = Math.Min(a.Y, b.Y);
                double w = Math.Abs(b.X - a.X);
                double h = Math.Abs(b.Y - a.Y);

                Canvas.SetLeft(bandRect, x);
                Canvas.SetTop(bandRect, y);
                bandRect.Width = Math.Max(1, w);
                bandRect.Height = Math.Max(1, h);
                bandRect.Visibility = Visibility.Visible;
            }
            catch { }
        }

        void HideBand()
        {
            try
            {
                if (bandRect != null) bandRect.Visibility = Visibility.Collapsed;
            }
            catch { }
        }

        void ApplyBandSelection(Point a, Point b)
        {
            try
            {
                double x1 = Math.Min(a.X, b.X), x2 = Math.Max(a.X, b.X);
                double y1 = Math.Min(a.Y, b.Y), y2 = Math.Max(a.Y, b.Y);

                bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

                foreach (Item it in items)
                {
                    bool hit = !(it.X + CellW < x1 || it.X > x2 ||
                                 it.Y + CellH < y1 || it.Y > y2);
                    if (it.Host.Visibility != Visibility.Visible) { SetSelected(it, false); continue; }
                    if (hit) SetSelected(it, true);
                    else if (!ctrl) SetSelected(it, false);
                }
                if (currentItem == null || !currentItem.IsSelected)
                    currentItem = items.Find(item => item.IsSelected);
                rangeAnchor = currentItem;
            }
            catch { }
        }

        // ========== 菜单 ==========

        void ShowBlankMenu(bool keyboard = false)
        {
            if (TransferPending) return;
            try
            {
                InvalidateItemMenu();
                int ticket = itemMenuGeneration;
                Func<bool> valid = delegate { return ticket == itemMenuGeneration && !disposed; };
                ContextMenu cm = new ContextMenu();
                MenuItem undo = new MenuItem { Header = "撤销最近摆放", IsEnabled = layoutUndo != null };
                undo.Click += delegate { if (valid()) UndoLayout(); };
                cm.Items.Add(undo);

                MenuItem refresh = new MenuItem();
                refresh.Header = "刷新";
                refresh.Click += delegate { if (valid()) Load(deskName); };
                cm.Items.Add(refresh);

                MenuItem newFolder = new MenuItem();
                newFolder.Header = "新建文件夹";
                newFolder.Click += delegate { if (valid()) CreateNew(true); };
                cm.Items.Add(newFolder);

                MenuItem newText = new MenuItem();
                newText.Header = "新建文本文档";
                newText.Click += delegate { if (valid()) CreateNew(false); };
                cm.Items.Add(newText);

                MenuItem arrange = new MenuItem();
                arrange.Header = "自动排列图标";
                arrange.Click += delegate { if (valid()) ArrangeAll(); };
                cm.Items.Add(arrange);

                cm.PlacementTarget = canvas;
                menuOpen = true;
                cm.Closed += delegate { menuOpen = false; if (keyboard && canvas.IsVisible && valid()) canvas.Focus(); };
                cm.Placement = keyboard ? System.Windows.Controls.Primitives.PlacementMode.Bottom
                    : System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                activeItemMenu = cm;
                cm.IsOpen = true;
            }
            catch (Exception ex) { Ui.LogError(ex, "桌面空白菜单"); }
        }

        ContextMenu activeItemMenu;
        int itemMenuGeneration;

        bool IsVisibleItem(Item item)
        {
            return item != null && items.Contains(item) && item.Host != null
                && item.Host.Visibility == Visibility.Visible;
        }

        internal void InvalidateItemMenu()
        {
            unchecked { itemMenuGeneration++; }
            ContextMenu previous = activeItemMenu;
            activeItemMenu = null;
            menuOpen = false;
            if (previous != null) previous.IsOpen = false;
        }

        bool IsMenuTargetCurrent(int ticket, Item item, HashSet<string> selection)
        {
            if (ticket != itemMenuGeneration || disposed || !IsVisibleItem(item)
                || !selected.SetEquals(selection)) return false;
            if (!File.Exists(item.FullPath) && !Directory.Exists(item.FullPath)) return false;
            foreach (Item target in items)
                if (selection.Contains(target.Name) && !File.Exists(target.FullPath)
                    && !Directory.Exists(target.FullPath)) return false;
            return true;
        }

        void ShowItemMenu(Item it, bool keyboard = false)
        {
            try
            {
                if (!IsVisibleItem(it)) return;
                InvalidateItemMenu();
                currentItem = it;
                int ticket = itemMenuGeneration;
                HashSet<string> selection = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
                Func<bool> valid = delegate { return IsMenuTargetCurrent(ticket, it, selection); };

                ContextMenu cm = new ContextMenu();

                MenuItem open = new MenuItem();
                open.Header = "打开";
                open.Click += delegate { if (valid()) OpenItem(it); };
                cm.Items.Add(open);

                MenuItem reveal = new MenuItem();
                reveal.Header = "打开所在位置";
                reveal.Click += delegate { if (valid()) RevealItem(it); };
                cm.Items.Add(reveal);

                cm.Items.Add(new Separator());

                MenuItem rename = new MenuItem();
                rename.Header = "重命名";
                rename.Click += delegate { if (valid()) RenameItem(it); };
                cm.Items.Add(rename);

                MenuItem back = new MenuItem();
                back.Header = "放回桌面（" + SelectedPaths().Count + " 项）";
                back.Click += delegate { if (valid() && owner != null) owner.PutBackSelectedDesktopItems(); };
                cm.Items.Add(back);

                MenuItem del = new MenuItem();
                del.Header = "移到回收站";
                del.Click += delegate { if (valid()) DeleteSelected(); };
                cm.Items.Add(del);

                cm.Items.Add(new Separator());

                MenuItem props = new MenuItem();
                props.Header = "属性";
                props.Click += delegate { if (valid()) ShowProperties(it); };
                cm.Items.Add(props);

                cm.PlacementTarget = it.Host;
                menuOpen = true;
                cm.Closed += delegate { menuOpen = false; if (keyboard && canvas.IsVisible && valid()) canvas.Focus(); };
                cm.Placement = keyboard ? System.Windows.Controls.Primitives.PlacementMode.Bottom
                    : System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                activeItemMenu = cm;
                cm.IsOpen = true;
            }
            catch (Exception ex) { Ui.LogError(ex, "桌面图标菜单"); }
        }

        // ========== 操作（第 1 步：基础文件操作） ==========

        void OpenItem(Item it)
        {
            try
            {
                if (it == null) return;
                if (!File.Exists(it.FullPath) && !Directory.Exists(it.FullPath)) return;

                // ★ 用 UseShellExecute=true 走 Shell 的默认动词，**不要**用
                //   `explorer.exe "<path>"`。
                //
                // 旧写法的问题：`explorer.exe "C:\x\a.html"` 的语义是
                // "在资源管理器里打开/定位这个路径"，对文件夹有效，对**文件**
                // 不可靠 —— 实测双击 html 什么都不发生（浏览器不启动）。
                //
                // UseShellExecute=true 会按文件关联调默认程序：
                //   · .html/.htm → 默认浏览器
                //   · .txt/.pdf/… → 对应程序
                //   · 文件夹 → 资源管理器（Shell 对目录的默认动词就是 open，
                //     效果与旧写法一致）
                //
                // 这也与项目里其它打开文件的地方保持一致：
                //   FilesTabView.cs:2326 / PanelWindow.cs:1682 /
                //   SearchResultList.cs:392 / FilePreviewPopup.cs:378
                System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo(it.FullPath)
                    {
                        UseShellExecute = true
                    });
            }
            catch (Exception ex) { Ui.LogError(ex, "打开桌面项目"); }
        }

        void RevealItem(Item it)
        {
            try
            {
                if (it == null) return;
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + it.FullPath + "\"");
            }
            catch (Exception ex) { Ui.LogError(ex, "打开所在位置"); }
        }

        void CreateNew(bool folder)
        {
            try
            {
                if (TransferPending) return;
                string dir = desks == null ? null : desks.FolderOf(deskName);
                if (string.IsNullOrEmpty(dir)) return;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                if (folder)
                {
                    FileOps.OpResult r = FileOps.NewFolder(dir);
                    if (r != null && !r.Ok)
                    {
                        MessageBox.Show(owner, r.Message, AppBrand.Text("四叶草 · 新建文件夹"),
                            MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }
                }
                else
                {
                    // 新建文本文档：找一个不冲突的名字
                    string baseName = "新建文本文档";
                    string path = Path.Combine(dir, baseName + ".txt");
                    int n = 1;
                    while (File.Exists(path))
                    {
                        path = Path.Combine(dir, baseName + " (" + n + ").txt");
                        n++;
                        if (n > 999) break;
                    }
                    File.WriteAllText(path, "", new System.Text.UTF8Encoding(false));
                }

                Load(deskName);
            }
            catch (Exception ex) { Ui.LogError(ex, "新建项目"); }
        }

        void RenameItem(Item it)
        {
            try
            {
                if (it == null || TransferPending) return;

                string nn = TextPromptDialog.Ask(owner, "重命名", "新名称", it.Name);
                if (nn == null) return;
                nn = nn.Trim();
                if (nn.Length == 0 || nn == it.Name) return;

                FileOps.OpResult r = FileOps.Rename(it.FullPath, nn, null);
                if (r != null && !r.Ok)
                {
                    if (r.Items.Count > 0) Load(deskName);
                    MessageBox.Show(owner, r.Message, AppBrand.Text("四叶草 · 重命名"),
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                // 坐标跟着改名
                double x, y;
                if (desks.TryGetPos(deskName, it.Name, out x, out y))
                {
                    desks.RemovePos(deskName, it.Name);
                    desks.SetPos(deskName, nn, x, y);
                }

                Load(deskName);
            }
            catch (Exception ex) { Ui.LogError(ex, "重命名桌面项目"); }
        }

        async void DeleteSelected()
        {
            if (TransferPending || disposed || ErrorLog.ShuttingDown) return;
            deletePending = true;
            if (owner != null) owner.DeskTransferPending = true;
            try
            {
                if (OnSelectionChanged != null) OnSelectionChanged();
                string originalDesk = deskName;
                List<string> targets = SelectedPaths();
                if (targets.Count == 0) return;

                string msg = targets.Count == 1
                    ? ("确定删除「" + Path.GetFileName(targets[0]) + "」？\r\n\r\n文件会移到回收站。")
                    : ("确定删除这 " + targets.Count + " 项？\r\n\r\n文件会移到回收站。");

                if (!TextPromptDialog.Confirm(owner, "删除", msg, "删除", true)) return;

                if (disposed || ErrorLog.ShuttingDown) return;
                IntPtr handle = owner == null ? IntPtr.Zero
                    : new System.Windows.Interop.WindowInteropHelper(owner).Handle;
                FileOps.OpResult r = await FileOps.DeleteAsync(targets, null, handle, false,
                    delegate { return disposed || ErrorLog.ShuttingDown; });
                if (disposed || ErrorLog.ShuttingDown) return;

                // Don't reload or interrupt a different desk opened while Shell was busy.
                if (!string.Equals(originalDesk, deskName, StringComparison.OrdinalIgnoreCase)) return;
                Load(deskName);

                if (r != null && !r.Ok)
                {
                    MessageBox.Show(owner, r.Message, AppBrand.Text("四叶草 · 删除"),
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

            }
            catch (Exception ex) { Ui.LogError(ex, "删除桌面项目"); }
            finally
            {
                deletePending = false;
                if (owner != null) owner.DeskTransferPending = false;
                if (!disposed && !ErrorLog.ShuttingDown && OnSelectionChanged != null) OnSelectionChanged();
            }
        }

        /// <summary>
        /// 放回真实桌面（右键菜单，桌面拒收拖放时的兜底）。
        ///
        /// 这是程序自己移动用户文件，必须最保守：
        ///   1. 目标同名 → 自动改成「名称 (1)」，绝不覆盖
        ///   2. 移动后核对：目标存在且大小一致，才算成功
        ///   3. 核对失败 → 保留源文件、保留图标、报错
        ///   4. 只有核对通过才移除图标
        /// </summary>
        void PutBackToDesktop(Item it)
        {
            try
            {
                if (it == null) return;

                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (string.IsNullOrEmpty(desktop))
                {
                    MessageBox.Show(owner, "取不到桌面路径。", AppBrand.Text("四叶草 · 放回桌面"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                // 1. 目标同名时自动改名，绝不覆盖
                string target = DeskRemoval.MakeUniqueTarget(desktop, it.Name, it.IsFolder);

                // 2. 安全移动：先复制并核对目标，再删除源
                VerifiedFileMove.Result moved = VerifiedFileMove.Move(it.FullPath, target);
                if (!moved.Ok)
                {
                    Ui.Log("放回桌面失败: " + it.Name + " / " + moved.Message);
                    MessageBox.Show(owner,
                        "放回桌面失败：" + moved.Message + "\r\n\r\n"
                        + (moved.SourceStillExists
                            ? "文件仍在原处：" + it.FullPath
                            : "请检查目标：" + moved.Target),
                        AppBrand.Text("四叶草 · 放回桌面"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                // 3. 核对式移动成功后才移除图标
                desks.RemovePos(deskName, it.Name);
                if (OnLayoutChanged != null) { try { OnLayoutChanged(); } catch { } }
                Load(deskName);
                Ui.Log("放回桌面成功: " + it.Name + " -> " + target);
            }
            catch (Exception ex) { Ui.LogError(ex, "放回桌面"); }
        }
        void ShowProperties(Item it)
        {
            try
            {
                if (it == null) return;
                IntPtr hwnd = IntPtr.Zero;
                try
                {
                    if (owner != null)
                        hwnd = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
                }
                catch { }

                Native.ShowFileProperties(it.FullPath, hwnd);
            }
            catch (Exception ex) { Ui.LogError(ex, "显示属性"); }
        }

        /// <summary>
        /// 自动排列：按格子铺开（一次性整理，不改变自由摆放模式 ——
        /// 整理完用户仍可自由拖动）。
        /// </summary>
        /// <summary>
        /// 拖入文件后调用：重载列表，并让新出现的图标落在指定坐标。
        ///
        /// Load 会把"没有坐标的文件"自动排到空位；但拖入时用户已经
        /// 指明了位置（松手点），必须覆盖掉那个自动排布。
        /// </summary>
        public void ReloadAndPlace(string deskName, List<string> names, double dropX, double dropY)
        {
            try
            {
                // 先把坐标写进去，再 Load —— 这样 Load 不会再自动排位
                if (names != null && names.Count > 0)
                {
                    double x = Math.Max(PadX, dropX - CellW / 2);
                    double y = Math.Max(PadY, dropY - CellH / 2);

                    int i = 0;
                    List<Point> occupied = new List<Point>();
                    foreach (string n in names)
                    {
                        if (string.IsNullOrEmpty(n)) continue;

                        // 多个文件时按格子错开，避免叠在一起
                        double px = x + (i % 6) * CellW;
                        double py = y + (i / 6) * CellH;
                        while (!IsSlotFree(px, py) || occupied.Exists(point => Math.Abs(point.X - px) < CellW * 0.6
                            && Math.Abs(point.Y - py) < CellH * 0.6)) py += CellH;
                        occupied.Add(new Point(px, py));
                        desks.SetPos(deskName, n, px, py);
                        i++;
                    }
                }

                if (string.Equals(this.deskName, deskName, StringComparison.OrdinalIgnoreCase)) Load(deskName);
            }
            catch (Exception ex) { Ui.LogError(ex, "拖入后落位"); }
        }

        /// <summary>当前选中的完整路径（供「放回桌面」使用）。</summary>
        public List<string> SelectedPaths()
        {
            List<string> r = new List<string>();
            try
            {
                foreach (Item it in items)
                {
                    if (!it.IsSelected || it.Host.Visibility != Visibility.Visible) continue;
                    if (string.IsNullOrEmpty(it.FullPath)) continue;
                    r.Add(it.FullPath);
                }
            }
            catch { }
            return r;
        }

        internal void SelectAllVisible()
        {
            foreach (Item item in items) SetSelected(item, item.Host.Visibility == Visibility.Visible);
        }

        void UndoLayout()
        {
            if (layoutUndo == null || dragging || bandSelecting || TransferPending) return;
            foreach (Item item in items)
            {
                Point point;
                if (!layoutUndo.TryGetValue(item.Name, out point)) continue;
                item.X = point.X; item.Y = point.Y;
                desks.SetPos(deskName, item.Name, item.X, item.Y);
                Canvas.SetLeft(item.Host, item.X); Canvas.SetTop(item.Host, item.Y);
            }
            layoutUndo = null;
            UpdateCanvasExtent();
            if (OnLayoutChanged != null) OnLayoutChanged();
        }

        internal Border TestTile(string name)
        {
            foreach (Item item in items) if (item.Name == name) return item.Host;
            return null;
        }

        /// <summary>当前桌面名。</summary>
        public string CurrentDesk { get { return deskName; } }

        public void ArrangeAll()
        {
            try
            {
                if (TransferPending) return;
                layoutUndo = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
                foreach (Item item in items) layoutUndo[item.Name] = new Point(item.X, item.Y);
                double viewH = Math.Max(CellH, canvas.ActualHeight);

                double x = PadX, y = PadY;
                foreach (Item it in items)
                {
                    it.X = x;
                    it.Y = y;
                    Canvas.SetLeft(it.Host, x);
                    Canvas.SetTop(it.Host, y);
                    desks.SetPos(deskName, it.Name, x, y);

                    y += CellH;
                    if (y + CellH > viewH) { y = PadY; x += CellW; }
                }

                if (OnLayoutChanged != null) { try { OnLayoutChanged(); } catch { } }
                UpdateCanvasExtent();
            }
            catch (Exception ex) { Ui.LogError(ex, "自动排列"); }
        }

        /// <summary>供宿主查询：当前桌面有几个图标。</summary>
        public int Count { get { return items.Count; } }

        /// <summary>供宿主查询：当前选中的文件名。</summary>
        public List<string> SelectedNames
        {
            get
            {
                List<string> r = new List<string>();
                try
                {
                    foreach (Item it in items) if (it.IsSelected) r.Add(it.Name);
                }
                catch { }
                return r;
            }
        }
    }
}
