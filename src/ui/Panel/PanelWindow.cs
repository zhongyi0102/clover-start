using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>
    /// 主面板。为便于排查，按职责拆成 partial 文件：
    ///   PanelWindow.cs         窗口生命周期、显示/隐藏、布局存取、启动应用
    ///   PanelWindow.Ui.cs      控件搭建（BuildUi 及通用小控件）
    ///   PanelWindow.Nav.cs     分类切换、键盘导航与内容层协调
    ///   PanelWindow.Search.cs  搜索防抖与搜索状态
    ///   PanelWindow.Tiles.cs   应用磁贴渲染、图标与右键菜单
    ///   PanelWindow.TileDrag.cs 磁贴拖拽排序与动画
    ///   PanelWindow.Desks.cs   桌面收纳与自定义桌面
    ///   PanelWindow.Tasks.cs   左侧“任务栏”列表（当前打开的窗口）
    ///   PanelWindow.Data.cs    目录/配置加载、刷新、对外接口
    /// </summary>
    partial class PanelWindow : Window
    {
        string baseDir;
        TriggerWindow trigger;
        AppWatcher watcher;

        /// <summary>文件监听器（TriggerWindow 打开桌面设置时需要它来切换监听）。</summary>
        internal AppWatcher Watcher
        {
            get { return watcher; }
        }
        Settings settings;
        Catalog catalog;
        AppClassification appClassification;
        string current = "";
        DateTime suppressDeactivate = DateTime.MinValue;
        /// <summary>程序内部清空搜索框时置 true，避免触发一次多余的全量重渲染。</summary>
        bool searchSuppress;
        /// <summary>应用/文件搜索 100ms 防抖；桌面画布仍就地即时过滤。</summary>
        DispatcherTimer searchDebounce;
        int searchGeneration;
        int searchDebounceGeneration;
        /// <summary>面板是否至少被真正激活过一次；从未激活时不要自动收起。</summary>
        bool everActivated;
        string layoutPath;
        /// <summary>上次浏览的分类（重启后恢复到它，见 config\last-category.json）。</summary>
        string lastCatPath;
        Border searchBorder;
        Button minBtn;
        Button closeBtn;
        UsageStore usage;
        List<string> hiddenCats;
        bool taskMenuOpen;
        MiniTaskbarWindow miniBar;
        Func<MiniTaskbarWindow> miniBarFactory;
        bool showingCommon;
        Dictionary<string, List<string>> customOrders = new Dictionary<string, List<string>>();
        List<AppItem> renderedApps = new List<AppItem>();
        string orderPath;
        Border rootBorder;
        Button maxBtn;
        bool expanded;
        /// <summary>
        /// 面板外边距（root 的 Margin），供 PositionPanel 算展开/还原尺寸。
        ///
        /// 注意：缩放命中测试**不再用它** —— 那套判定已改成屏幕坐标
        /// 直接和 GetWindowRect 比较，见 OnResizeHitTest。
        /// </summary>
        double edgeMargin = 16;
        // 旧任务列表代码仍保留在 PanelWindow.Tasks.cs 供以后复用，但当前界面没有入口，
        // 因此不创建 taskStack，也不枚举系统窗口。
        StackPanel taskStack = null;

        /// <summary>同一应用在 2 秒内的重复启动请求会被拦截并提示。</summary>
        readonly LaunchThrottle launchThrottle = new LaunchThrottle(2000);
        readonly HashSet<string> pendingEntryLaunches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ---- 拖放检测（防止拖拽中途被自动收起）----
        //
        // 问题：从资源管理器/桌面拖文件到面板时，焦点离开面板 → Deactivated
        // → 250ms 后 HidePanel()，拖放目标消失。
        //
        // 对策（B 为主 + A 收尾）：
        //   · B：Deactivated 时若左键仍按住，改用 80ms 轮询，等松手再判断
        //   · A：DragEnter/DragOver 置 dragOverPanel，Drop/DragLeave 清除
        //
        // 为什么要 B：Deactivated 发生在 DragEnter **之前**，
        // 那时 dragOverPanel 还是 false，光靠 A 挡不住。
        DispatcherTimer dragWatchTimer;

        /// <summary>拖拽正在面板上方（DragEnter 置位，Drop/DragLeave 清除）。</summary>
        bool dragOverPanel;

        /// <summary>轮询起点，用于兜底超时。</summary>
        DateTime dragWatchStart;

        /// <summary>兜底：轮询最多持续这么久，避免标志卡死导致面板再也不收。</summary>
        static readonly TimeSpan DragWatchLimit = TimeSpan.FromSeconds(30);

        /// <summary>
        /// 拖拽经过时的整面板虚线高亮层 —— **已移除**。
        ///
        /// 保留字段声明会误导后来者以为它还在用。高亮现在统一由
        /// `deskDropHint` 承担，见 SetDropHighlight。
        /// </summary>
        // Border dropHighlight;   // 已移除：见 SetDropHighlight 的说明

        WrapPanel navStack;

        /// <summary>用户自定义标签（+ 号新建的），持久化在 config\nav-tabs.json。</summary>
        NavTabs customTabs;

        /// <summary>旧标签迁移冲突提示（面板首次显示时弹一次）。</summary>
        string deskMigrationNotice;
        DeskMigrationNotice deskMigrationNoticeStore;
        /// <summary>旧桌面别名是否已完成迁移检查；检查前先不把旧别名画进导航。</summary>
        bool legacyDeskMigrationChecked;
        /// <summary>虚拟桌面存储与安全迁移是否已完整初始化。</summary>
        bool virtualDesksReady;

        // ---- 虚拟桌面（自定义标签）----
        Canvas deskCanvas;
        Canvas deskOverlay;
        VirtualDesks virtualDesks;
        DesktopView deskView;
        PinnedFilesView pinnedFilesView;
        WrapPanel tilePanel;
        WrapPanel deskToolRow;         // 「桌面文件」页顶部按钮行（窄窗口自动换行）
        TextBlock deskNotice;          // 该页的提示行
        Grid deskPanel;                // 该页整体容器（按钮 + 提示 + 画布）

        /// <summary>
        /// 「拖入被跳过项」的提示条。懒创建，挂在跨标签的 `toastHost` 上。
        ///
        /// 单独一个实例而不是复用 `undoBarForDesktop`：两者可能几乎同时显示
        /// （拖入被跳过 + 桌面快捷方式被移除），共用一个会把前一句顶掉。
        /// </summary>
        UndoBar dropTipBar;

        /// <summary>跨标签提示条宿主（footer 上方，不占布局空间）。</summary>
        StackPanel toastHost;

        /// <summary>
        /// 「桌面文件」页的空状态提示层。懒建在 `PanelWindow.Ui.cs` 的 BuildUi 里，
        /// 常驻，只切 Visibility。
        /// </summary>
        DropHint deskDropHint;

        TextBox searchBox;
        TextBlock searchHint;
        TextBlock footerHint;
        TextBlock footerCount;
        Button rescanAppsButton;

        /// <summary>
        /// 分类栏容器（顶部横条）。
        ///
        /// 布局从"左侧竖栏"改成"顶部横条"后，原来的 navColumn
        /// （ColumnDefinition，折叠时改宽度）已经不存在了 ——
        /// 横条折叠靠隐藏 navScroll，没有"宽度"这个概念。
        /// 字段名保留为 navGrid，是因为折叠、徽标、选中态等
        /// 二十多处逻辑都引用它；角色仍是"分类导航容器"。
        /// </summary>
        Grid navGrid;
        /// <summary>分类胶囊的容器（折叠时隐藏它）。</summary>
        ScrollViewer navScroll;
        /// <summary>侧栏收起/展开的切换按钮。</summary>
        Button navToggle;
        /// <summary>侧栏是否已收起。</summary>
        bool navCollapsed;

        /// <summary>磁贴区的滚动容器（记住滚动位置要用）。</summary>
        ScrollViewer contentScroll;

        /// <summary>
        /// 滚轮平滑滚动状态。只在滚动期间订阅渲染帧；新的滚轮输入会从
        /// 当前画面继续并累加目标位置，不创建常驻高频计时器。
        /// </summary>
        bool smoothScrollActive;
        double smoothScrollFrom;
        double smoothScrollTarget;
        long smoothScrollStartedAt;

        /// <summary>滚动停止后再维护视口图标，避免滚动帧里遍历/替换磁贴控件。</summary>
        DispatcherTimer viewportIconIdleTimer;

        /// <summary>
        /// 内容层宿主。应用磁贴随骨架一起创建；软件管理与桌面收纳的完整控件树
        /// 直到第一次进入对应页面才挂进来。
        /// </summary>
        Grid contentStack;

        /// <summary>首次显示后是否已安排内容加载。</summary>
        bool panelContentScheduled;
        /// <summary>每次安排/取消首屏工作都递增；迟到的 Dispatcher 回调不得接管新一轮显示。</summary>
        int panelContentLoadGeneration;
        /// <summary>背景设置是否已在首帧之后应用。</summary>
        bool deferredAppearanceApplied;
        /// <summary>窗口已关闭；后台图标与分批渲染回调看到它后立即退出。</summary>
        bool panelClosed;
        /// <summary>只统计当前可见周期；隐藏期间绝不累计。</summary>
        readonly VisibleLoadTimer firstContentTimer = new VisibleLoadTimer();
        int firstContentGeneration;
        bool firstContentEverReady;

        /// <summary>
        /// 各分类的滚动偏移（分类名 -> 垂直偏移）。
        /// 按分类分别记：切走再回来还在原处，而不是全局共用一个值。
        /// </summary>
        Dictionary<string, double> scrollOffsets = new Dictionary<string, double>();

        /// <summary>
        /// 程序自己要恢复滚动位置时置 true，避免那次位移被当成"用户滚动"记下来。
        /// 不设它的话：恢复动作本身会覆盖掉刚读到的值，多切几次就漂了。
        /// </summary>
        bool suppressScrollRecord;

        /// <summary>
        /// 毛玻璃背景（截桌面 → 缩 1/8 → 模糊 → 垫底）。
        /// 由 BuildUi 创建；软件渲染时内部自动禁用。
        /// </summary>
        GlassBackdrop glassBackdrop;

        /// <summary>视频背景层（Wallpaper Engine video 类）。</summary>
        VideoBackdrop videoBackdrop;

        /// <summary>背景暗度遮罩（叠在背景之上、内容之下）。</summary>
        Border darkOverlay;

        /// <summary>搜索结果列表容器（与 tilePanel 互斥显示）。</summary>
        StackPanel searchResultPanel;
        /// <summary>搜索结果的逻辑控制（目录内存匹配 + 系统索引后台补充）。</summary>
        SearchResultList searchResults;

        List<string> navCats = new List<string>();
        List<Button> navItems = new List<Button>();
        List<Border> navBars = new List<Border>();
        List<TextBlock> navNames = new List<TextBlock>();
        List<TextBlock> navCounts = new List<TextBlock>();

        Rect normalRect = Rect.Empty;
        Native.RECT normalRectPx;
        bool hasNormalRectPx;
        Native.RECT pendingTaskbarPositionPx;
        Native.RECT savedLayoutPx;
        bool hasSavedLayoutPx;

        /// <summary>用户手工指定的分类覆盖表（右键「移到分类」写入）。</summary>
        CategoryOverrides overrides;

        /// <summary>被隐藏的应用清单（右键「从面板隐藏」写入）。</summary>
        HiddenApps hiddenApps;

        /// <summary>分类的顺序与显示名（右键分类「重命名 / 上移下移」写入）。</summary>
        // Categories categories 字段已删除（分类系统下线，无调用方）

        /// <summary>
        /// 「隐藏的项目」虚拟分类的标识。
        /// 用不可见字符开头，确保和任何真实分类名都不会撞。
        /// </summary>
        public const string HiddenCategory = "\u0001hidden";

        /// <summary>
        /// 拖拽插入标记的覆盖层（Canvas，绝对定位）。
        ///
        /// 为什么用独立 Canvas 而不是往 tilePanel 里插元素：
        /// WrapPanel 会把任何子元素当成一个格子参与排版，
        /// 插进去会让磁贴位置跳动。Canvas 是绝对坐标，不影响布局。
        /// </summary>
        Canvas insertCanvas;
        Border insertMarker;

        /// <summary>当前拖动会插入到哪个下标（-1 = 无）。</summary>
        int insertIndex = -1;

        /// <summary>
        /// 是否需要在下次显示时定位。
        ///
        /// 构造函数里 TaskbarGeometry 还没探测完（StartCell = Rect.Empty），
        /// 那时算位置会走兜底分支、跑到工作区左下角。
        /// 所以把首次定位延后到 ShowPanel，用这个标记保证只做一次。
        /// </summary>
        bool needPosition;

        /// <summary>
        /// 拖动时跟随鼠标的"浮层"磁贴（幽灵）。
        ///
        /// 为什么需要它：原来的实现里，被拖的磁贴**留在原位**、只是变半透明，
        /// 用户拖动时看到的是"插入标记在动、磁贴在原地不动"，
        /// 完全不符合"图标跟着手走"的直觉。
        ///
        /// 做法：拖动开始时把磁贴的样子复制一份到 Canvas 上（绝对定位），
        /// 每帧跟着鼠标移动；原磁贴保持半透明当"占位幽灵"。
        /// 松手后浮层平滑飞到目标格，然后隐藏，并复用现有磁贴原地换位。
        /// </summary>
        Border dragGhost;
        /// <summary>浮层里的图标（缩放用）。</summary>
        ScaleTransform dragGhostScale;
        /// <summary>浮层当前的 X/Y（用 TranslateTransform，避免每帧改 Canvas.Left 触发重排）。</summary>
        TranslateTransform dragGhostPos;
        /// <summary>拖动开始时鼠标相对磁贴中心的偏移，保证浮层不跳。</summary>
        Point dragGrabOffset;

        public PanelWindow(string baseDir, TriggerWindow trigger, Settings settings)
        {
            AppWindows.Register(this, AppWindowKind.Overlay);
            this.baseDir = baseDir;
            this.trigger = trigger;
            this.settings = settings ?? Settings.Load(baseDir);
            this.overrides = CategoryOverrides.Load(baseDir);
            this.hiddenApps = HiddenApps.Load(baseDir);
            catalog = CatalogPreloader.TakeOrLoad(baseDir);
            usage = UsageStore.Load(baseDir);
            // 分类系统已下线：settings 里不再有 hiddenCategories，
            // 逐条隐藏走 hiddenApps（HiddenApps.Load 已在上面加载）。
            // HideCategories 仍保留（通用 API + 有测试），但传空列表 = 不过滤。
            hiddenCats = new List<string>();
            catalog.ApplyUsage(usage);
            ApplyAutomaticAppHiding();
            catalog.HideCategories(hiddenCats);
            layoutPath = Path.Combine(baseDir, "config", "layout.json");
            lastCatPath = Path.Combine(baseDir, "config", "last-category.json");
            orderPath = Path.Combine(baseDir, "config", "order.json");
            LoadCustomOrders();

            // 用户自定义标签：先加载，RebuildNav 会读它
            customTabs = new NavTabs(baseDir);
            customTabs.Load();

            LoadLastCategory();

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.CanResize;
            MinWidth = 640;
            MinHeight = 440;
            ShowInTaskbar = false;
            Topmost = true;
            Title = AppBrand.Text("四叶草面板");
            Width = 912;
            Height = 632;
            WindowStartupLocation = WindowStartupLocation.Manual;

            // 首次定位延后到 ShowPanel，不在这里做。
            //
            // 为什么：PositionPanel() 依赖 TaskbarGeometry.CloverRect()，
            // 而那个值来自 UIAutomation 异步探测 —— 构造函数执行时
            // StartCell 还是 Rect.Empty，于是走兜底分支，
            // 面板跑到工作区左下角（实测 @(88,530)），而不是按钮旁边。
            //
            // 延后到 ShowPanel 时几何已就绪，定位才准确。
            // 用 needPosition 标记"这次是首次显示"，避免每次打开都重定位
            // （用户拖过面板后位置存在 layout.json 里，不能被覆盖）。
            needPosition = !LoadLayout();
            try
            {
                BuildUi();
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "构建面板界面");
            }

            // 背景应用可能涉及图片解码、Wallpaper Engine 包解析或 MediaElement。
            // 留到窗口首帧之后再做：用户先看到完整骨架，背景随后无缝补上。
            Loaded += delegate { SchedulePanelContentLoad(); };
            Loaded += delegate { StartCommonExpiryTimer(); };
            IsVisibleChanged += delegate
            {
                if (!IsVisible)
                {
                    if (searchDebounce != null) searchDebounce.Stop();
                    if (searchResults != null) searchResults.Clear();
                    CancelVisibleContentLoad();
                    StopSmoothScroll(false);
                    if (softwareView != null) softwareView.Leave();
                }
            };
            Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e)
            {
                if (softwareView != null && softwareView.Busy) e.Cancel = true;
            };
            Closed += delegate
            {
                panelClosed = true;
                if (searchDebounce != null) searchDebounce.Stop();
                if (searchResults != null) searchResults.Shutdown();
                CancelTileDrag();
                CancelVisibleContentLoad();
                StopSmoothScroll(false);
                if (deskView != null) deskView.Dispose();
                if (softwareView != null) softwareView.Dispose();
                if (localDesktopWorkspace != null) localDesktopWorkspace.Dispose();
                try { if (viewportIconIdleTimer != null) viewportIconIdleTimer.Stop(); } catch { }
                if (commonExpiryTimer != null) commonExpiryTimer.Stop();
            };

            // 校正分类：last-category.json 里可能记着已删除的标签
            // （办公/开发/桌面/壁纸/收藏夹/隐藏的项目…），一律回退到「常用」。
            // 必须在 BuildUi 之后（navItems 已建好）调用。
            NormalizeCurrentCategory();

            // 任务栏几何从"估算"变成"精确"后，重新定位面板。
            //
            // 为什么需要：首次 PositionPanel() 时 UIA 探测还没回来，
            // StartCell 是估算值 (0, sh-48)，于是面板被放到估算位置；
            // 探测完成后真实按钮位置才可用（实测差 99px）。
            // 这里在回调里再定位一次，误差归零。
            //
            // 只对"从未精确定位过"的面板生效：用户手动拖过位置的话，
            // layout.json 里存的是他的选择，不能被自动定位覆盖。
            TaskbarGeometry.GeometryRefined = delegate
            {
                try
                {
                    if (!IsVisible) return;          // 没显示就不用管
                    if (!needPosition || expanded) return;
                    PositionPanel();
                    Ui.Log("几何精确化后重新定位面板");
                }
                catch { }
            };

            Deactivated += delegate(object s, EventArgs e)
            {
                Ui.Log("Deactivated active=" + IsActive + " everActivated=" + everActivated
                    + " suppress=" + (DateTime.Now < suppressDeactivate) + " menu=" + taskMenuOpen
                    + " lbtn=" + Native.IsLeftButtonDown() + " dragOver=" + dragOverPanel);
                if (taskMenuOpen) return;
                if (DateTime.Now < suppressDeactivate) return;
                if (trigger != null && trigger.IsActive) return;

                // ★ 左键仍按住 → 可能正在拖拽（从桌面/资源管理器拖文件进来），
                //   不能立刻走隐藏。改为短周期轮询，等松手再判断。
                if (Native.IsLeftButtonDown())
                {
                    Ui.Log("左键按住，启动拖放轮询");
                    StartDragWatch();
                    return;
                }

                ScheduleAutoHide();
            };
            Activated += delegate
            {
                everActivated = true;
                if (softwareView != null) softwareView.Activate();
                Ui.Log("Activated");
            };
            // ---- 背景自适应：尺寸或位置变化都要重取景 ----
            //
            // 「跟随桌面」截的是窗口底下的桌面；固定图/自定义/WE scene
            // 是按面板在屏幕上的相对位置从大图裁一块。
            // 只听 SizeChanged 的话，拖动面板（尺寸不变）时取景不更新。
            // 250ms 合并：拖动中背景静止，松手约 1/4 秒后跟上。
            // ---- 拖放接线（A 部分：只做事件与高亮，不处理 Drop 的移动逻辑）----
            //
            // 真正的拖入/拖出（移动文件、落点判断）留给第 2 步。
            // 这里的作用只有一个：在拖拽经过时置 dragOverPanel，
            // 防止 Deactivated 的自动收起把面板收走。
            // ---- 拖放接线（A 部分：只做事件与高亮，不处理 Drop 的移动逻辑）----
            //
            // 事件挂在**窗口**上，不挂 Content：挂 Content 时拖过不同子元素
            // 会连续冒泡出 Enter/Leave；挂窗口则整个客户区只有一个拖放目标。
            AllowDrop = true;
            DragEnter += delegate(object s, DragEventArgs e) { OnPanelDragEnter(e); };
            DragOver += delegate(object s, DragEventArgs e) { OnPanelDragOver(e); };
            DragLeave += delegate(object s, DragEventArgs e) { OnPanelDragLeave(e); };
            Drop += delegate(object s, DragEventArgs e) { OnPanelDrop(e); };
            SizeChanged += delegate { ScheduleBackdropReframe(); };
            LocationChanged += delegate { ScheduleBackdropReframe(); };

            KeyDown += OnSoftwareKey;
            KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Handled || current == SoftwareCategory) return;
                if (e.Key == Key.F5 && IsDeskTab(current))
                {
                    if (deskView != null && !DeskTransferPending) deskView.Load(current);
                    if (pinnedFilesView != null) pinnedFilesView.ForceRefresh();
                    UpdateDeskFooter();
                    e.Handled = true;
                    return;
                }
                if (e.Key != Key.Escape) return;
                if (dragSourceApp != null) CancelTileDrag();
                else if (IsDeskTab(current) && deskView != null)
                {
                    if (!deskView.IsInteracting && searchBox.Text.Length > 0) searchBox.Clear();
                    else if (pinnedFilesView != null && pinnedFilesView.IsSpecificPinnedCategory) HidePanel();
                    else if (!deskView.HandleKey(Key.Escape, Keyboard.Modifiers)) HidePanel();
                }
                else if (searchBox != null && searchBox.Text.Length > 0)
                {
                    searchBox.Clear();
                    searchBox.Focus();
                }
                else HidePanel();
                e.Handled = true;
            };
            PreviewMouseDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ChangedButton == MouseButton.XButton1 && NavigateBack()) e.Handled = true;
            };
            PreviewTextInput += delegate(object s, TextCompositionEventArgs e)
            {
                // Type-to-Search：在磁贴页直接敲字自动聚焦搜索框并填入，不用先点鼠标。
                if (IsPanelSheetOpen || current == SoftwareCategory || IsDeskTab(current)) return;
                if (searchBox == null || searchBox.IsKeyboardFocusWithin) return;
                if (Keyboard.FocusedElement is TextBox) return;
                if (string.IsNullOrEmpty(e.Text) || string.IsNullOrWhiteSpace(e.Text)) return;
                foreach (char ch in e.Text) if (char.IsControl(ch)) return;
                searchBox.Focus();
                searchBox.Text = (searchBox.Text ?? "") + e.Text;
                searchBox.CaretIndex = searchBox.Text.Length;
                e.Handled = true;
            };
            PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                Key inputKey = Ui.EffectiveKey(e);
                if (IsPanelSheetOpen)
                {
                    if (inputKey == Key.Escape) { ClosePanelSheet(); e.Handled = true; }
                    return;
                }
                if (Keyboard.Modifiers == ModifierKeys.Control)
                {
                    int targetTab = -1;
                    if (inputKey == Key.D1 || inputKey == Key.NumPad1) targetTab = 0;
                    else if (inputKey == Key.D2 || inputKey == Key.NumPad2) targetTab = 1;
                    else if (inputKey == Key.D3 || inputKey == Key.NumPad3) targetTab = 2;
                    else if (inputKey == Key.D4 || inputKey == Key.NumPad4) targetTab = 3;
                    else if (inputKey == Key.Tab && navCats.Count > 1)
                    {
                        int curIdx = navCats.IndexOf(current);
                        targetTab = (curIdx + 1 + navCats.Count) % navCats.Count;
                    }
                    if (targetTab >= 0 && targetTab < navCats.Count)
                    {
                        if (current != navCats[targetTab]) SwitchCategory(navCats[targetTab]);
                        e.Handled = true;
                        return;
                    }
                }
                else if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && inputKey == Key.Tab && navCats.Count > 1)
                {
                    int curIdx = navCats.IndexOf(current);
                    int targetTab = (curIdx - 1 + navCats.Count) % navCats.Count;
                    if (current != navCats[targetTab]) SwitchCategory(navCats[targetTab]);
                    e.Handled = true;
                    return;
                }
                else if (((Keyboard.Modifiers == ModifierKeys.Alt && inputKey == Key.Left) || inputKey == Key.BrowserBack) && NavigateBack())
                {
                    e.Handled = true;
                    return;
                }
                if (inputKey == Key.Escape && current == SoftwareCategory && returnCategory != null
                    && (searchBox == null || searchBox.Text.Length == 0) && NavigateBack())
                {
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.Escape || current == SoftwareCategory) return;
                // Buttons and footer links own their keyboard input.
                if (Keyboard.FocusedElement is Button || Keyboard.FocusedElement is System.Windows.Documents.Hyperlink) return;
                bool inSearchBox = searchBox != null && searchBox.IsKeyboardFocusWithin;
                if (IsDeskTab(current) && deskView != null)
                {
                    if (inSearchBox && inputKey == Key.Enter && pinnedFilesView != null && !pinnedFilesView.IsStoredOnly)
                    {
                        if (pinnedFilesView.OpenFirstVisible()) e.Handled = true;
                        return;
                    }
                    if (!inSearchBox && deskView.HandleKey(inputKey, Keyboard.Modifiers)) e.Handled = true;
                    return;
                }
                if (searchResultPanel != null && searchResultPanel.Visibility == Visibility.Visible)
                {
                    if (searchResults != null && searchResults.HandleKey(e.Key, inSearchBox))
                        e.Handled = true;
                    return;
                }

                // 搜索框里：方向键交给光标移动，只在上下/回车时接管，
                // 这样输入文字时按左右键不会跳磁贴选中。
                bool inSearch = searchBox != null && searchBox.IsKeyboardFocusWithin;
                if (!inSearch && Ui.IsContextMenuKey(inputKey, Keyboard.Modifiers))
                {
                    if (selectedTile != null && selectedIndex >= 0 && selectedIndex < renderedApps.Count)
                    {
                        ShowTileMenu(renderedApps[selectedIndex], selectedTile, true);
                        e.Handled = true;
                    }
                    return;
                }
                switch (e.Key)
                {
                    case Key.Right:
                    case Key.Left:
                        if (inSearch) return;
                        if (MoveSelection(e.Key)) e.Handled = true;
                        return;
                    case Key.Up:
                    case Key.Down:
                        if (MoveSelection(e.Key)) e.Handled = true;
                        return;
                    case Key.Home:
                    case Key.End:
                        if (inSearch) return;
                        if (MoveSelection(e.Key)) e.Handled = true;
                        return;
                    case Key.Enter:
                        if (LaunchSelected()) e.Handled = true;
                        return;
                }
            };
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            IntPtr h = new WindowInteropHelper(this).Handle;
            Native.SetWindowLong(h, -20, Native.GetWindowLong(h, -20) | 0x80);
            HwndSource.FromHwnd(h).AddHook(OnResizeHitTest);
        }

        /// <summary>
        /// 面板四边四角缩放。
        ///
        /// ── 为什么改用屏幕坐标 ──
        ///
        /// 旧实现用 `PointFromScreen` 得到**客户区坐标**，再和 `edgeMargin`
        /// （窗口外边距 16）比较 —— 坐标系错位：
        ///   · 真正的窗口边缘客户区坐标 ≈ 0，判断不成立 → HTCLIENT
        ///   · 只有「客户区坐标 ≈ 16」那一圈碰巧命中
        /// 实测结果就是「只有左边缘内 16px 能拖，右/上/下全废」。
        ///
        /// 现在直接用屏幕坐标和 GetWindowRect 比较，窗口最外圈 6px 就是缩放区，
        /// 和外观窗口用的是同一套判定。
        /// </summary>
        IntPtr OnResizeHitTest(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == 0x007E || msg == 0x02E0 || msg == 0x001A)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate
                {
                    if (!panelClosed && IsVisible) RefitPanelToScreen();
                }));
            }
            const int WM_NCHITTEST = 0x0084;
            if (msg != WM_NCHITTEST) return IntPtr.Zero;

            try
            {
                // 最大化/展开状态下不接管，交给系统（那里本来就没有可拖的边框）
                if (expanded) return IntPtr.Zero;

                long lp = lParam.ToInt64();
                int sx = (short)(lp & 0xFFFF);
                int sy = (short)((lp >> 16) & 0xFFFF);

                Native.RECT r;
                if (!Native.GetWindowRectPhysical(hwnd, out r)) return IntPtr.Zero;

                const int Band = 6;   // 缩放热区宽度（物理像素）

                bool left = sx <= r.Left + Band;
                bool right = sx >= r.Right - Band;
                bool top = sy <= r.Top + Band;
                bool bottom = sy >= r.Bottom - Band;

                // 点在窗口外时不接管
                if (sx < r.Left || sx > r.Right || sy < r.Top || sy > r.Bottom)
                    return IntPtr.Zero;

                int ht = 0;
                if (left && top) ht = Native.HTTOPLEFT;
                else if (right && top) ht = Native.HTTOPRIGHT;
                else if (left && bottom) ht = Native.HTBOTTOMLEFT;
                else if (right && bottom) ht = Native.HTBOTTOMRIGHT;
                else if (left) ht = Native.HTLEFT;
                else if (right) ht = Native.HTRIGHT;
                else if (top) ht = Native.HTTOP;
                else if (bottom) ht = Native.HTBOTTOM;

                if (ht == 0) return IntPtr.Zero;

                handled = true;
                return new IntPtr(ht);
            }
            catch { }

            return IntPtr.Zero;
        }
        void PositionPanel()
        {
            TaskbarGeometry.Snapshot layout = TaskbarGeometry.Current;
            Native.RECT wa = layout.WorkPx;
            Native.RECT clover = layout.CloverPx;
            try
            {
                IntPtr h = new WindowInteropHelper(this).Handle;
                Native.RECT actual;
                int panelW;
                int panelH;
                if (h != IntPtr.Zero && Native.GetWindowRectPhysical(h, out actual)
                    && actual.Right > actual.Left && actual.Bottom > actual.Top)
                {
                    panelW = actual.Right - actual.Left;
                    panelH = actual.Bottom - actual.Top;
                }
                else
                {
                    double systemScale = TaskbarGeometry.SystemScale();
                    panelW = Math.Max(1, (int)Math.Round(Width * systemScale));
                    panelH = Math.Max(1, (int)Math.Round(Height * systemScale));
                }

                int gap = Math.Max(1, (int)Math.Round(6 * layout.Scale));
                int outerMargin = Math.Max(0, (int)Math.Round(edgeMargin * layout.Scale));
                int bottomInset = Math.Max(0, (int)Math.Round(10 * layout.Scale));
                int x;
                int y;

                switch (layout.Edge)
                {
                    case TaskbarGeometry.Edge.Top:
                        x = clover.Left - outerMargin;
                        y = wa.Top + gap;
                        break;
                    case TaskbarGeometry.Edge.Left:
                        x = wa.Left + gap;
                        y = clover.Bottom + gap;
                        break;
                    case TaskbarGeometry.Edge.Right:
                        x = wa.Right - panelW - gap;
                        y = clover.Bottom + gap;
                        break;
                    default:
                        x = clover.Right + gap - outerMargin;
                        y = wa.Bottom - panelH + bottomInset;
                        break;
                }

                int minVisible = Math.Max(1, (int)Math.Round(120 * layout.Scale));
                if (x + minVisible > wa.Right) x = wa.Right - minVisible;
                if (x + panelW - minVisible < wa.Left) x = wa.Left - panelW + minVisible;
                if (y < wa.Top) y = wa.Top;
                if (y + minVisible > wa.Bottom) y = wa.Bottom - minVisible;

                pendingTaskbarPositionPx = new Native.RECT
                {
                    Left = x,
                    Top = y,
                    Right = x + panelW,
                    Bottom = y + panelH
                };
                TaskbarGeometry.PositionWindow(this, h, pendingTaskbarPositionPx, false);
                return;
            }
            catch { }

            // 原生信息也失败时保留 WPF 的安全主屏回退。
            Rect fallback = SystemParameters.WorkArea;
            Left = fallback.Left + 8;
            Top = fallback.Bottom - Height + 10;
        }

    }
}
