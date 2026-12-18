using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>分类导航、内容层切换与键盘选中协调。</summary>
    partial class PanelWindow
    {
        /// <summary>键盘选中的应用磁贴（null 表示没有选中）。</summary>
        Border selectedTile;
        /// <summary>键盘选中项在 renderedApps 中的下标，-1 表示没有选中。</summary>
        int selectedIndex = -1;

        // ---- 磁贴 ↔ 应用下标的显式映射 ----
        //
        // ── 为什么需要它（这是一次真实修复，不是重构洁癖）──
        //
        // 以前 `tilePanel.Children[i]` 被当成 `renderedApps[i]` 的磁贴，这个约定
        // 没有写在任何类型里，只存在于三处代码的假设中：
        //   · SelectTile            用 Children[index] 取磁贴
        //   · DropTile              用 Children[i] 的几何求落点，再把 i 当应用下标
        //   · 拖动排序用 Children[i] 做落点与换位
        // 另外旧清理逻辑曾遍历 Children 靠 `as Border` 过滤，空状态时
        // Children[0] 是 StackPanel 而不是磁贴（注释里已记过这个坑）。
        //
        // 一旦往 Children 里插入任何**非磁贴元素**（低价值段的节标题、
        // 展开/收起行），三处会同时错位：选中高亮到错误磁贴、拖拽落点整体偏移、
        // 排序错位。所以折叠功能的前置条件就是先把映射显式化。
        //
        // 修法：Children 退回**纯渲染容器**的角色，谁想往里塞什么都行；
        // 所有索引依赖改走下面两个字段。
        //
        // **不变式（必须始终成立）**：
        //   renderedTiles.Count == renderedApps.Count
        //   且 renderedTiles[i] 就是 renderedApps[i] 的磁贴。

        /// <summary>与 renderedApps 一一对应的磁贴。索引即应用索引，与 Children 无关。</summary>
        readonly List<Border> renderedTiles = new List<Border>();

        /// <summary>磁贴 → 应用下标。拖动/选中用它反查，不再用 Children.IndexOf。</summary>
        readonly Dictionary<Border, int> tileAppIndex = new Dictionary<Border, int>();

        sealed class TileIconState
        {
            public AppItem App;
            public Grid Box;
            public FrameworkElement Visual;
            public TransformGroup Transform;
            public int Generation;
            public bool WantsImage;
            public bool RequestPending;
            public bool Unavailable;
        }

        /// <summary>
        /// 每块磁贴的图标挂载状态。磁贴本身始终存在以保持键盘/拖拽索引稳定，
        /// 真实 Image 只在视口前后一屏内挂载，远处恢复首字占位以释放位图引用。
        /// </summary>
        readonly Dictionary<Grid, TileIconState> tileIconStates =
            new Dictionary<Grid, TileIconState>();
        readonly Dictionary<Border, TileIconState> tileIconStatesByTile =
            new Dictionary<Border, TileIconState>();

        bool viewportIconRefreshScheduled;

        /// <summary>磁贴控件复用池（按路径缓存已建好的 Border 与图标状态，常用 ↔ 全部切换零重建零闪烁）。</summary>
        sealed class PooledTile { public AppItem App; public Border Tile; public Grid IconBox; public TileIconState IconState; }
        readonly Dictionary<string, PooledTile> tileControlPool = new Dictionary<string, PooledTile>(StringComparer.OrdinalIgnoreCase);

        /// <summary>每批创建的磁贴数；首屏一批覆盖 36 块（满一屏），避免切换「全部」时一行一行蹦出。</summary>
        const int TileRenderBatchSize = 36;

        /// <summary>每次重渲染递增。旧批次和旧图标回调看到不同代次就立即退出。</summary>
        int tileRenderGeneration;

        /// <summary>当前代次是否仍在分批创建磁贴。</summary>
        bool tileRenderPending;

        /// <summary>本代次最终要渲染的应用快照；renderedApps 只放已经创建好的磁贴。</summary>
        List<AppItem> pendingRenderApps;

        /// <summary>正常段结束下标；低价值节标题必须恰好插在这里。</summary>
        int pendingNormalCount;

        int pendingLowCount;
        bool pendingCollapseLow;
        string pendingQuery = "";
        bool pendingSearching;
        int usageRevision;

        /// <summary>
        /// 悬停时图标放大的比例（纯视觉，不改布局）。
        ///
        /// 1.12 → 1.25：参考 GlassBoard 的 Dock 悬停（它用 1.0→1.6）。
        /// 磁贴是 96px 宽的网格项，不像 Dock 条那样有"把邻居挤开"的空间，
        /// 1.6 会明显盖住相邻磁贴的图标。1.25 是"看得出放大但不越界"的平衡点。
        /// </summary>
        const double IconHoverScale = 1.06;

        /// <summary>
        /// 悬停时图标**上浮**的像素数。
        ///
        /// 这是 Dock 最标志性的移动效果（GlassBoard 用 -5px × MotionLevel）。
        /// 配合放大一起做，才像"图标被拎起来了"；
        /// 只放大不上浮会显得"在原地胀大"，比较闷。
        ///
        /// 用负值是往上（WPF 的 Y 轴向下为正）。
        /// </summary>
        const double IconLiftPx = 1.0;

        /// <summary>
        /// 按下态只移动 1px，并控制在 80ms 内。启动应用属于高频操作，
        /// 不使用会抢注意力的弹跳动画。
        /// </summary>
        const double IconPressPx = 1.0;

        /// <summary>
        /// 拖拽松手后的落入动画时长（毫秒）。
        ///
        /// 高频 MouseMove 路径不做动画；只有松手这一刻用 200ms EaseOut
        /// 表达“放到该位置”，既保留空间反馈，也不拖慢上下跨行移动。
        /// </summary>
        const int DragDropMs = 200;

        /// <summary>磁贴图标边长。
        ///
        /// 32 → 36：原先图标只占磁贴宽度 33%，偏小、显得空旷；
        /// Windows 开始菜单的图标占比约 40%，36/96 = 38% 更接近那个观感。
        /// 磁贴本身尺寸不变（96x90），所以排版、拖动换位、滚动记忆都不受影响。
        ///
        /// public：验收测试直接引用它来认图标，而不是再硬编码一个 32 ——
        /// 否则每次调尺寸都要同步改测试，很容易漏。
        /// </summary>
        public const double IconSizePx = 36;

        /// <summary>磁贴尺寸（供验收测试引用，避免硬编码漂移）。</summary>
        public const double TileWidthPx = 96;
        public const double TileHeightPx = 90;

        /// <summary>
        /// 图标悬停动画，**冻结后跨所有磁贴复用**。
        ///
        /// 为什么不每块磁贴新建：一次渲染 100+ 块磁贴，每块各建 2 个动画对象
        /// 会让托管堆持续增长（这个项目踩过同样的坑，见 ShowPanel 里复用
        /// showAnim/hideAnim 的注释）。冻结的动画是不可变的，可以安全共享。
        /// </summary>
        static readonly DoubleAnimation IconZoomIn = FrozenScale(1.0, IconHoverScale, 120);
        static readonly DoubleAnimation IconZoomOut = FrozenScale(IconHoverScale, 1.0, 120);

        /// <summary>悬停上浮 / 复位（起点终点都明确，可冻结共享）。</summary>
        static readonly DoubleAnimation IconLiftUp = FrozenShift(0.0, -IconLiftPx, 160);
        static readonly DoubleAnimation IconLiftDown = FrozenShift(-IconLiftPx, 0.0, 160);

        /// <summary>
        /// 按下反馈。松手/离开时仍沿用悬停复位动画。
        /// </summary>
        static readonly DoubleAnimation IconPress = FrozenShift(-IconLiftPx, IconPressPx, 80);

        /// <summary>
        /// 位移动画（起点终点明确，可冻结共享）。
        ///
        /// 与 FrozenScale 分开是因为缓动不同：
        /// 缩放和上浮都用 EaseOut（快起慢收，跟手），
        /// 但位移的"回位"用 EaseOut 也合适 —— 所以共用 FrozenCubic。
        /// </summary>
        static DoubleAnimation FrozenShift(double from, double to, int ms)
        {
            DoubleAnimation a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms));
            a.From = from;
            a.EasingFunction = FrozenCubic();
            a.Freeze();
            return a;
        }

        /// <summary>
        /// 缩放动画。**起点与终点都明确**，所以可以冻结后跨所有磁贴共享。
        ///
        /// 加 EaseOut 缓动：线性缩放在鼠标划过密集磁贴时显得"一顿一顿"，
        /// 快起慢收则跟手感更顺。（不用 BackEase/ElasticEase —— 回弹会显得轻浮，
        /// 且高频划过时容易晕。）
        /// </summary>
        static DoubleAnimation FrozenScale(double from, double to, int ms)
        {
            DoubleAnimation a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms));
            a.From = from;
            a.EasingFunction = FrozenCubic();
            a.Freeze();
            return a;
        }

        /// <summary>共享一个冻结的缓动对象（缓动本身不可变，可安全复用）。</summary>
        static CubicEase frozenEase;
        static CubicEase FrozenCubic()
        {
            if (frozenEase == null)
            {
                CubicEase e = new CubicEase();
                e.EasingMode = EasingMode.EaseOut;
                e.Freeze();
                frozenEase = e;
            }
            return frozenEase;
        }

        /// <summary>
        /// 设置键盘选中项。index 越界或 -1 表示清空选中。
        /// scrollIntoView 为 true 时把磁贴滚进可视区域（方向键导航用）。
        /// </summary>
        void SelectTile(int index, bool scrollIntoView)
        {
            try
            {
                if (tilePanel == null) return;

                // 先恢复旧选中项的外观
                if (selectedTile != null)
                {
                    selectedTile.Background = Brushes.Transparent;
                    selectedTile.BorderBrush = Brushes.Transparent;
                }
                selectedTile = null;
                selectedIndex = -1;

                // 下标语义是**应用下标**（renderedApps 的下标），不是 Children 的下标。
                // 空状态时 renderedTiles 为空，越界检查在这里自然返回 —— 不会像以前
                // 那样把 Children[0] 的 StackPanel 当磁贴。
                if (index < 0 || index >= renderedTiles.Count) return;
                if (renderedApps == null || index >= renderedApps.Count) return;
                Border tile = renderedTiles[index];
                if (tile == null) return;

                selectedTile = tile;
                selectedIndex = index;
                tile.Background = Ui.AccentSoft;
                tile.BorderBrush = Ui.Accent;
                tile.BorderThickness = new Thickness(2);

                if (scrollIntoView) tile.BringIntoView();
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "设置磁贴选中");
            }
        }

        /// <summary>方向键导航。返回 true 表示已处理（调用方应把事件标记为 Handled）。</summary>
        bool MoveSelection(Key key)
        {
            if (tilePanel == null || tilePanel.Visibility != Visibility.Visible
                || renderedTiles.Count == 0) return false;
            if (key != Key.Left && key != Key.Right && key != Key.Up && key != Key.Down
                && key != Key.Home && key != Key.End) return false;

            int index = selectedIndex;
            if (key == Key.Home || index < 0 || index >= renderedTiles.Count) index = 0;
            if (key == Key.End) index = renderedTiles.Count - 1;
            else if (key != Key.Home && selectedIndex >= 0 && selectedIndex < renderedTiles.Count)
            {
                // 按布局后的中心坐标选位，分组标题和不满行不参与应用下标推算。
                Border origin = renderedTiles[selectedIndex];
                Point center = origin.TranslatePoint(new Point(origin.ActualWidth / 2,
                    origin.ActualHeight / 2), tilePanel);
                bool vertical = key == Key.Up || key == Key.Down;
                double nearestRow = double.MaxValue, nearestColumn = double.MaxValue;
                for (int i = 0; i < renderedTiles.Count; i++)
                {
                    Border candidate = renderedTiles[i];
                    if (i == selectedIndex || candidate.Visibility != Visibility.Visible
                        || candidate.ActualWidth <= 0 || candidate.ActualHeight <= 0) continue;
                    Point point = candidate.TranslatePoint(new Point(candidate.ActualWidth / 2,
                        candidate.ActualHeight / 2), tilePanel);
                    double dx = point.X - center.X, dy = point.Y - center.Y;
                    double forward = key == Key.Up ? -dy : key == Key.Down ? dy
                        : key == Key.Left ? -dx : dx;
                    if (forward <= 1 || (!vertical && Math.Abs(dy) > 1)) continue;
                    double sideways = vertical ? Math.Abs(dx) : 0;
                    if (forward < nearestRow - 1
                        || (Math.Abs(forward - nearestRow) <= 1 && sideways < nearestColumn))
                    {
                        nearestRow = forward; nearestColumn = sideways; index = i;
                    }
                }
            }
            SelectTile(index, true);
            return true;
        }

        /// <summary>回车只启动当前可见列表中明确选中的应用。</summary>
        bool LaunchSelected()
        {
            try
            {
                if (tilePanel == null || tilePanel.Visibility != Visibility.Visible
                    || renderedApps == null || renderedApps.Count == 0
                    || (searchBox != null && !string.IsNullOrWhiteSpace(searchBox.Text))) return false;
                int i = selectedIndex;
                if (i < 0 || i >= renderedApps.Count || selectedTile == null) return false;
                Launch(renderedApps[i]);
                return true;
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "回车启动选中应用");
                return false;
            }
        }

        void RebuildNav()
        {
            navStack.Children.Clear();
            navCats.Clear();
            navItems.Clear();
            navBars.Clear();
            navNames.Clear();
            navCounts.Clear();

            var cats = new List<string> { "常用", "", SoftwareCategory, VirtualDesktopCategory };

            // 用户自定义标签（+ 号建的），排在内置「虚拟桌面」之后
            if (customTabs != null)
            {
                foreach (NavTabs.Tab t in customTabs.Items)
                {
                    if (t == null || string.IsNullOrEmpty(t.Name)) continue;
                    // 旧版本的「桌面 / 虚拟桌面」会在首次进入桌面收纳时安全迁移。
                    // 检查完成前先隐藏别名，避免导航同时出现“桌面”和“桌面收纳”；
                    // 若检测到两边都有文件，迁移会保留旧项并在检查后重新显示。
                    if (!legacyDeskMigrationChecked && IsLegacyDesktopName(t.Name)) continue;
                    if (cats.Contains(t.Name)) continue;
                    cats.Add(t.Name);
                }
            }

            foreach (string cat in cats)
            {
                string c = cat;
                // 显示名
                string label = DisplayCategoryName(c);

                // 分类项：横向胶囊按钮
                Button item = new Button();
                item.Height = 30;
                item.Margin = new Thickness(0, 2, 4, 2);
                item.Padding = new Thickness(10, 0, 10, 0);
                item.Background = Brushes.Transparent;
                item.BorderBrush = Brushes.Transparent;
                item.BorderThickness = new Thickness(0);
                item.Template = MakeButtonTemplate(item.Height / 2);
                item.Cursor = Cursors.Hand;

                Grid g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition());
                g.ColumnDefinitions.Add(new ColumnDefinition());
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                // 左侧竖条已废弃，但保留元素（宽度 0）——
                // navBars 列表被 UpdateNav 直接索引，删掉会破坏下标对应。
                g.ColumnDefinitions[0].Width = new GridLength(0);
                g.ColumnDefinitions[1].Width = GridLength.Auto;

                Border bar = new Border();
                bar.Width = 0;
                bar.Height = 0;
                bar.Visibility = Visibility.Collapsed;
                Grid.SetColumn(bar, 0);
                g.Children.Add(bar);

                TextBlock name = new TextBlock();
                name.Text = label;
                name.FontFamily = Ui.YaHei;
                name.FontSize = 12.5;
                name.FontWeight = FontWeights.Medium;
                name.Foreground = Ui.Fg;
                name.VerticalAlignment = VerticalAlignment.Center;
                // 模板不转发 Button.Padding；名称自己留出间距，固定字重避免切换时旁边标签左右抖动。
                name.Margin = new Thickness(12, 0, 12, 0);
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                Grid.SetColumn(name, 1);
                g.Children.Add(name);

                TextBlock cnt = new TextBlock();
                // 数量统一放在右下角，保留元素仅为了维持既有导航映射。
                cnt.Text = "";
                cnt.Visibility = Visibility.Collapsed;
                cnt.FontFamily = Ui.YaHei;
                cnt.FontSize = 10.5;
                cnt.Foreground = Ui.Sub;
                cnt.VerticalAlignment = VerticalAlignment.Center;
                cnt.Margin = new Thickness(5, 0, 0, 0);
                Grid.SetColumn(cnt, 2);
                g.Children.Add(cnt);

                item.Content = g;
                item.SnapsToDevicePixels = true;
                AutomationProperties.SetName(item, label + "标签");
                item.MouseEnter += delegate
                {
                    if (current != c && !item.IsKeyboardFocused) item.Background = Ui.Hover;
                };
                item.MouseLeave += delegate
                {
                    if (current != c && !item.IsKeyboardFocused) item.Background = Brushes.Transparent;
                };
                item.Click += delegate
                {
                    if (current == c) return;
                    // 先把当前分类的滚动位置存下来（必须在改 current 之前）
                    SaveScrollOffset();
                    SwitchCategory(c);
                    if (c == SoftwareCategory) FocusSoftwareSearch(true);
                };
                if (IsDeskTab(c))
                {
                    DispatcherTimer reveal = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                    reveal.Tick += delegate
                    {
                        reveal.Stop();
                        if (current != c) SwitchCategory(c);
                        dragOverPanel = true;
                    };
                    item.AllowDrop = true;
                    item.DragEnter += delegate(object sender, DragEventArgs e)
                    {
                        string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
                        if (paths == null || paths.Length == 0 || HasInternalDesktopDrag(e)) return;
                        foreach (string path in paths) if (!DeskImporter.IsFromDesktop(path)) return;
                        if (!reveal.IsEnabled) reveal.Start();
                    };
                    item.DragLeave += delegate { reveal.Stop(); };
                    item.Drop += delegate { reveal.Stop(); };
                    item.Unloaded += delegate { reveal.Stop(); };
                }
                item.GotKeyboardFocus += delegate
                {
                    if (current != c) item.Background = Ui.AccentSoft;
                };
                item.LostKeyboardFocus += delegate
                {
                    if (current != c) item.Background = Brushes.Transparent;
                };

                // 右键：只有额外自定义桌面能改名/删除；内置四个不给菜单
                if (NavTabs.IsReserved(c) || c == "")
                {
                    item.ToolTip = null;
                }
                else
                {
                    item.ToolTip = "右键：重命名 / 删除";
                    item.MouseRightButtonUp += delegate(object s2, MouseButtonEventArgs e2)
                    {
                        e2.Handled = true;
                        ShowTabMenu(c, item);
                    };
                }

                navStack.Children.Add(item);
                navCats.Add(c);
                navItems.Add(item);
                navBars.Add(bar);
                navNames.Add(name);
                navCounts.Add(cnt);
            }

            UpdateNav();
        }

    }
}
