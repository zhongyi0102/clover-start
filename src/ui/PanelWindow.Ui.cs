using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Clover
{
    /// <summary>面板界面搭建：整体骨架 + 通用小控件（图标按钮、字形）。</summary>
    partial class PanelWindow
    {
        void BuildUi()
        {
            Border root = new Border();
            root.CornerRadius = new CornerRadius(Ui.R.Lg);
            // 注意：毛玻璃开启时这个不透明度会被改成半透明（见 ApplyGlassTint）。
            // 纯色背景盖在毛玻璃图上会把图完全遮死 —— 第一版就踩了这个坑，
            // 开了毛玻璃只看到 13% 的边缘漏光。
            root.Background = Ui.Bg;
            // 外框用 Edge（更淡）而不是 Line：玻璃质感要求"外框最淡、内部稍实"。
            // 同一个颜色用在两处会让边界显得过重。
            root.BorderBrush = Ui.Edge;
            root.BorderThickness = new Thickness(1);
            root.Margin = new Thickness(16);
            // 投影交给 ApplyShadow()：深色主题下要加深，否则黑投影落在深底上几乎看不见。
            // 存进 rootBorder 供切主题时重设（见 ApplyTheme）。
            rootBorder = root;
            ApplyShadow();

            Grid grid = new Grid();
            // 布局：三行（原来是四行，快速启动区已删除）
            //   0 = header（搜索框 + 窗口按钮）
            //   1 = body（分类胶囊 + 内容区）
            //   2 = footer（提示 + 计数）
            //
            // 为什么删掉快速启动区：它和分类栏的「常用」页完全重复 ——
            // 同一批应用在同一屏里出现两次，占了 40px 高度却没有任何
            // 新信息。要快速启动就用「常用」分类（那里还有完整的
            // 右键菜单与拖拽排序）。
            grid.RowDefinitions.Add(new RowDefinition());   // 0 header
            grid.RowDefinitions.Add(new RowDefinition());   // 1 body
            grid.RowDefinitions.Add(new RowDefinition());   // 2 footer
            grid.RowDefinitions[0].Height = new GridLength(64);
            grid.RowDefinitions[1].Height = new GridLength(1, GridUnitType.Star);
            grid.RowDefinitions[2].Height = new GridLength(32);

            // ---------------- header ----------------
            Grid header = new Grid();
            header.Margin = new Thickness(Ui.S.Lg, 0, Ui.S.Md, 0);
            header.Background = Brushes.Transparent;
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions[0].Width = GridLength.Auto;          // logo
            header.ColumnDefinitions[1].Width = GridLength.Auto;          // 弹性留白
            // 第 2 列（搜索框）从 Auto 改成 Star：
            // Auto 会让搜索框停在 300px 的固定宽度，右侧全是空白；
            // Star 让它吃掉剩余空间，成为顶行的主角（目标图就是这样）。
            header.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            header.ColumnDefinitions[3].Width = GridLength.Auto;          // 快捷菜单按钮
            header.ColumnDefinitions[4].Width = GridLength.Auto;          // 窗口按钮

            Image logo = new Image();
            logo.Source = Ui.LoadCloverIcon(Path.Combine(baseDir, "res", "clover.png"));
            logo.Width = 28;
            logo.Height = 28;
            logo.VerticalAlignment = VerticalAlignment.Center;
            logo.Margin = new Thickness(0, 0, 12, 0);
            RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
            Grid.SetColumn(logo, 0);
            header.Children.Add(logo);

            TextBlock title = Ui.T(AppBrand.Text("四叶草"), 16, Ui.Fg, FontWeights.SemiBold);
            title.VerticalAlignment = VerticalAlignment.Center;
            title.Margin = new Thickness(0, 0, Ui.S.Md, 0);
            Grid.SetColumn(title, 1);
            header.Children.Add(title);

            searchBorder = new Border();
            // 300 → 自适应拉伸（目标样式：搜索框占顶部主要宽度）
            //
            // 原来写死 300px，在一排按钮旁边显得局促，像"附带的输入框"；
            // 目标图的搜索框是**主角**——占掉顶行大部分空间。
            // 改成不设宽度 + HorizontalAlignment.Stretch，由外层 Grid 的
            // Star 列分配；同时给 MinWidth 兜底，避免窗口很窄时被压没。
            searchBorder.MinWidth = 240;
            searchBorder.Height = 36;
            searchBorder.CornerRadius = new CornerRadius(searchBorder.Height / 2);
            searchBorder.Background = Ui.SearchBg;
            searchBorder.BorderBrush = Ui.Line;
            searchBorder.BorderThickness = new Thickness(1);
            searchBorder.VerticalAlignment = VerticalAlignment.Center;
            searchBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
            searchBorder.Margin = new Thickness(0, 0, Ui.S.Sm, 0);
            Grid.SetColumn(searchBorder, 2);

            Grid sg = new Grid();
            sg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            sg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            sg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            TextBlock sic = new TextBlock();
            sic.Text = "\uE721";
            sic.FontFamily = Ui.Mdl;
            sic.FontSize = 12;
            sic.Foreground = Ui.Sub;
            sic.HorizontalAlignment = HorizontalAlignment.Center;
            sic.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(sic, 0);
            sg.Children.Add(sic);

            Grid fg = new Grid();
            Grid.SetColumn(fg, 1);
            searchHint = new TextBlock();
            searchHint.Text = "搜索应用（支持拼音 / 首字母）…";
            searchHint.FontFamily = Ui.YaHei;
            searchHint.FontSize = 12.5;
            searchHint.Foreground = Ui.Sub;
            searchHint.VerticalAlignment = VerticalAlignment.Center;
            searchHint.Margin = new Thickness(2, 0, 0, 0);
            searchHint.TextTrimming = TextTrimming.CharacterEllipsis;
            searchHint.IsHitTestVisible = false;

            searchBox = new TextBox();
            searchBox.Background = Brushes.Transparent;
            searchBox.BorderThickness = new Thickness(0);
            searchBox.FontFamily = Ui.YaHei;
            searchBox.FontSize = 12.5;
            searchBox.Foreground = Ui.Fg;
            searchBox.VerticalContentAlignment = VerticalAlignment.Center;
            searchBox.Padding = new Thickness(0, 0, 8, 0);
            Button clearSearchBtn = new Button
            {
                Content = Ui.T("×", 13, Ui.Sub),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Width = 26,
                Height = 26,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                Visibility = Visibility.Collapsed,
                ToolTip = "清空搜索 (Esc)",
                Template = MakeButtonTemplate(13)
            };
            AutomationProperties.SetName(clearSearchBtn, "清空搜索");
            clearSearchBtn.MouseEnter += delegate { clearSearchBtn.Background = Ui.Hover; };
            clearSearchBtn.MouseLeave += delegate { clearSearchBtn.Background = Brushes.Transparent; };
            clearSearchBtn.Click += delegate { searchBox.Clear(); searchBox.Focus(); };
            Grid.SetColumn(clearSearchBtn, 2);

            searchBox.TextChanged += delegate
            {
                clearSearchBtn.Visibility = searchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                OnSearchChanged();
            };
            searchBox.PreviewKeyDown += OnSoftwareSearchKey;
            AutomationProperties.SetName(searchBox, "搜索应用");

            fg.Children.Add(searchHint);
            fg.Children.Add(searchBox);
            sg.Children.Add(fg);
            sg.Children.Add(clearSearchBtn);
            searchBorder.Child = sg;
            header.Children.Add(searchBorder);

            // 顶栏快捷设置菜单按钮（放在窗口按钮胶囊左侧，保持 winButtons 严格为 3 个原生窗口按钮）
            Button quickMenuBtn = MakeHeaderButton("\uE713", null);
            quickMenuBtn.ToolTip = "设置、外观与启动项管理";
            AutomationProperties.SetName(quickMenuBtn, "快捷设置菜单");
            Border quickMenuHost = new Border
            {
                Height = 36,
                Width = 36,
                CornerRadius = new CornerRadius(18),
                Background = Ui.SearchBg,
                BorderBrush = Ui.Line,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, Ui.S.Xs, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = quickMenuBtn
            };
            quickMenuBtn.Click += delegate
            {
                ContextMenu menu = new ContextMenu();
                MenuItem openSettings = new MenuItem { Header = "设置…" };
                openSettings.Click += delegate { HandoffToWorkspace(delegate { SettingsWindow.Open(trigger, settings, this, baseDir, SettingsWindow.Section.General); }); };
                menu.Items.Add(openSettings);

                MenuItem openAppearance = new MenuItem { Header = "外观与壁纸…" };
                openAppearance.Click += delegate { HandoffToWorkspace(delegate { AppearanceDialog.Show(this, baseDir, settings, this, null); }); };
                menu.Items.Add(openAppearance);

                MenuItem openStartup = new MenuItem { Header = "启动项管理…" };
                openStartup.Click += delegate { HandoffToWorkspace(delegate { StartupManagerWindow.Open(this, null); }); };
                menu.Items.Add(openStartup);

                MenuItem portableDirs = new MenuItem { Header = "便携软件扫描目录…" };
                portableDirs.Click += delegate { ShowPortableRootsSheet(); };
                menu.Items.Add(portableDirs);

                menu.Items.Add(new Separator());
                MenuItem singleClick = new MenuItem
                {
                    Header = "单击磁贴直接启动",
                    IsCheckable = true,
                    IsChecked = settings != null && settings.SingleClickLaunch,
                    ToolTip = "开启后单击磁贴即可启动应用；按住拖动仍可排序"
                };
                singleClick.Click += delegate
                {
                    if (settings == null) return;
                    settings.SingleClickLaunch = !settings.SingleClickLaunch;
                    settings.Save();
                    ShowToast(settings.SingleClickLaunch ? "已切换为单击启动磁贴" : "已恢复为双击启动磁贴");
                };
                menu.Items.Add(singleClick);

                menu.PlacementTarget = quickMenuHost;
                menu.IsOpen = true;
            };
            Grid.SetColumn(quickMenuHost, 3);
            header.Children.Add(quickMenuHost);

            StackPanel winButtons = new StackPanel();
            winButtons.Orientation = Orientation.Horizontal;
            winButtons.VerticalAlignment = VerticalAlignment.Center;
            // 三个窗口按钮收进与搜索框同材质的胶囊：
            // 直接浮在壁纸上时，浅色壁纸会把灰色字形吃掉（实测几乎看不见）；
            // 共用搜索框的底色和发丝边，顶栏也从“输入框 + 三个散点”变成一组完整控件。
            Border winButtonsHost = new Border();
            winButtonsHost.Height = 36;
            winButtonsHost.CornerRadius = new CornerRadius(winButtonsHost.Height / 2);
            winButtonsHost.Background = Ui.SearchBg;
            winButtonsHost.BorderBrush = Ui.Line;
            winButtonsHost.BorderThickness = new Thickness(1);
            winButtonsHost.Padding = new Thickness(2, 0, 2, 0);
            winButtonsHost.VerticalAlignment = VerticalAlignment.Center;
            winButtonsHost.Child = winButtons;
            Grid.SetColumn(winButtonsHost, 4);
            header.Children.Add(winButtonsHost);

            // 主面板的“最小化”不是系统任务栏最小化，而是收起到常驻四叶草；
            // 可再次点击四叶草或使用全局快捷键恢复。按 Windows 惯例放在最左侧。
            minBtn = MakeHeaderButton("\uE921", delegate { HidePanel(); });
            minBtn.ToolTip = AppBrand.Text("最小化到四叶草");
            AutomationProperties.SetName(minBtn, "最小化主面板");
            winButtons.Children.Add(minBtn);

            maxBtn = MakeHeaderButton("\uE922", delegate { ToggleExpand(); });
            maxBtn.ToolTip = "最大化 / 还原";
            AutomationProperties.SetName(maxBtn, "最大化或还原面板");
            winButtons.Children.Add(maxBtn);

            closeBtn = MakeHeaderButton("\uE711", delegate { HidePanel(); });
            closeBtn.ToolTip = "收起面板";
            AutomationProperties.SetName(closeBtn, "收起面板");
            winButtons.Children.Add(closeBtn);

            header.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                DependencyObject d = e.OriginalSource as DependencyObject;
                if (IsDescendantOf(d, searchBorder)
                    || IsDescendantOf(d, minBtn) || IsDescendantOf(d, maxBtn)
                    || IsDescendantOf(d, closeBtn)) return;
                try { DragMove(); } catch { }
            };

            Grid.SetRow(header, 0);
            grid.Children.Add(header);

            // ---------------- body ----------------
            //
            // 目标样式（参考用户给的启动台截图）：分类栏在**顶部**横向排列，
            // 不是左侧竖排。所以 body 从"三列"改成"三行"：
            //   行 0 = 分类胶囊条（原侧栏）
            //   行 1 = 分隔线
            //   行 2 = 内容区（磁贴 / 搜索结果）
            //
            // 为什么保留 navGrid 这个字段名：折叠、计数徽标、选中态等
            // 二十多处逻辑都引用它，改名等于全项目搜索替换，风险大于收益。
            // 结构变了但角色没变——它仍然是"分类导航容器"。
            Grid body = panelBody = new Grid();
            body.RowDefinitions.Add(new RowDefinition());
            body.RowDefinitions.Add(new RowDefinition());
            body.RowDefinitions.Add(new RowDefinition());
            body.RowDefinitions[0].Height = GridLength.Auto;                        // 分类条
            body.RowDefinitions[1].Height = GridLength.Auto;                      // 分隔线 + 多入口提醒条
            body.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);   // 内容
            Grid.SetRow(body, 1);   // 第 0 行 header、第 1 行 body、第 2 行 footer

            navGrid = new Grid();
            navGrid.ColumnDefinitions.Add(new ColumnDefinition());
            navGrid.ColumnDefinitions.Add(new ColumnDefinition());
            navGrid.ColumnDefinitions[0].Width = GridLength.Auto;   // 折叠按钮
            navGrid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);

            // 折叠切换按钮：横向条上放在最左，点击收起/展开整条分类栏。
            navToggle = MakeNavToggle();
            Grid.SetColumn(navToggle, 0);
            navGrid.Children.Add(navToggle);

            // 固定页 + 最多 10 个自定义桌面在 640px 最小宽度下放不进一行。
            // WrapPanel 让自定义桌面自然换到第二行，避免横向滚动和裁切。
            navStack = new WrapPanel();
            navStack.Orientation = Orientation.Horizontal;
            navStack.VerticalAlignment = VerticalAlignment.Center;
            navStack.HorizontalAlignment = HorizontalAlignment.Stretch;
            navStack.Margin = new Thickness(Ui.S.Xs, Ui.S.Xs, Ui.S.Xs, Ui.S.Xs);

            // ScrollViewer 只作为既有折叠逻辑的容器；内容按可用宽度换行。
            navScroll = new ScrollViewer();
            navScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            navScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            navScroll.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            navScroll.VerticalAlignment = VerticalAlignment.Center;
            navScroll.Content = navStack;
            // ScrollViewer 默认会给横向内容“无限宽”，WrapPanel 因此可能永远不换行。
            // 明确跟随可视宽度，窄窗口或自定义桌面较多时才会产生真实的第二行。
            navStack.SetBinding(FrameworkElement.WidthProperty,
                new System.Windows.Data.Binding("ActualWidth") { Source = navScroll });

            // 滑动高亮胶囊层（放在 navScroll 底层、不拦截点击，保持 WrapPanel 直接在 ScrollViewer 内）
            navIndicatorLayer = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
            navIndicatorShift = new TranslateTransform();
            navIndicator = new Border
            {
                CornerRadius = new CornerRadius(15),
                Background = Ui.Accent,
                Visibility = Visibility.Collapsed,
                RenderTransform = navIndicatorShift
            };
            navIndicatorLayer.Children.Add(navIndicator);
            Grid.SetColumn(navIndicatorLayer, 1);
            navGrid.Children.Add(navIndicatorLayer);

            navScroll.PreviewMouseWheel += OnNavPreviewMouseWheel;
            navStack.Loaded += delegate { SyncNavIndicator(false); };
            navStack.SizeChanged += delegate { SyncNavIndicator(false); };
            Grid.SetColumn(navScroll, 1);
            navGrid.Children.Add(navScroll);

            Grid.SetRow(navGrid, 0);
            body.Children.Add(navGrid);

            // 横向分隔线 + 同软件多入口提醒条 + 跨页返回条（无内容时折叠占 0px）
            StackPanel sepHost = new StackPanel();
            Border sep = new Border();
            sep.Height = 1;
            sep.Background = Ui.Line;
            sep.Margin = new Thickness(Ui.S.Md, 0, Ui.S.Md, 0);
            sepHost.Children.Add(sep);
            sepHost.Children.Add(BuildReturnBackBanner());
            sepHost.Children.Add(BuildEntryGroupBanner());
            stickyAlphaBarHost = new Border
            {
                Visibility = Visibility.Collapsed,
                Margin = new Thickness(Ui.S.Md, Ui.S.Xs, Ui.S.Md, 0)
            };
            sepHost.Children.Add(stickyAlphaBarHost);
            Grid.SetRow(sepHost, 1);
            body.Children.Add(sepHost);

            // 原侧栏任务列表在顶部横条布局中没有入口。不要为不可见功能创建
            // 控件树；taskStack 保持 null，旧能力即使被误调用也会立即返回。

            // 磁贴区滚动容器（存成字段，记住滚动位置要用）
            contentScroll = new ScrollViewer();
            contentScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            contentScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            contentScroll.Padding = new Thickness(10, 4, 8, 6);
            // 主面板不是 FluentWindow：不给样式会落回 17px 白轨经典滚动条。
            contentScroll.Resources[typeof(ScrollBar)] = Ui.ThinScrollBarStyle();
            // WPF 默认滚轮按“行”瞬移，磁贴页会呈现明显的一格一格跳动。
            // 保留系统滚轮距离语义，但由短促、可中断的像素滚动呈现。
            contentScroll.PreviewMouseWheel += OnContentPreviewMouseWheel;
            ResponsiveTilePanel responsiveTiles = new ResponsiveTilePanel();
            responsiveTiles.BeforeReflow = PreserveTileReflowAnchor;
            tilePanel = responsiveTiles;
            tilePanel.Orientation = Orientation.Horizontal;
            contentScroll.SizeChanged += delegate
            {
                CancelTileDrag();
                ScheduleViewportIconRefresh();
                if (automaticTextProtection != null) automaticTextProtection.Refresh();
            };

            // 搜索结果列表（与磁贴区互斥显示）。
            //
            // 为什么用独立容器而不是把结果塞进 tilePanel：
            // 搜索结果可能是文件/文件夹，不是 AppItem ——
            // 磁贴的启动、拖动换位、右键菜单那套逻辑完全不适用。
            // 混在一起会让"拖动换位"试图去拖动一个文件。
            searchResultPanel = new StackPanel();
            searchResultPanel.Orientation = Orientation.Vertical;
            searchResultPanel.Visibility = Visibility.Collapsed;
            // 宽窗口下结果行不铺满整屏：行太长时名称在最左、悬停底色拖到最右，
            // 视线要横跨 900px 才能对应上一行。限制可读宽度并靠左与导航对齐。
            searchResultPanel.MaxWidth = 760;
            searchResultPanel.HorizontalAlignment = HorizontalAlignment.Left;
            searchResultPanel.MouseLeftButtonDown += OnContentBlankMouseLeftButtonDown;
            searchResults = new SearchResultList(searchResultPanel);
            // 注入应用清单：搜索时要先在这 119 个已扫描应用里匹配（支持拼音），
            // 否则拼音搜索（weixin/wx）在界面上永远搜不到 —— 磁贴被隐藏了，
            // 而 SystemSearch 不包含已扫描清单。
            searchResults.CatalogProvider = delegate { return catalog == null ? null : catalog.Apps; };
            searchResults.PinnedFilesProvider = SearchPinnedFiles;
            searchResults.EntryVariantLaunched = LaunchVariant;
            searchResults.EntryVariantSelected = delegate(AppItem app, AppEntryVariant variant)
            {
                SetDefaultEntryVariant(app, variant);
                if (searchBox != null && searchBox.Text.Trim().Length > 0) searchResults.Search(searchBox.Text.Trim());
            };
            searchResults.RoleProvider = SearchRoleOf;
            searchResults.ClassificationChanged = ClassifySearchResult;
            searchResults.SoftwareDetailsAction = SoftwareDetailsForSearchResult;
            searchResults.ResultAllowed = delegate(SearchResult result)
            {
                if (result == null) return false;
                if (result.Source == "本地文件夹" || result.Source == "本地文件"
                    || (result.Source != null && result.Source.StartsWith("桌面收纳", StringComparison.Ordinal)))
                    return true;
                if (AppClassification.IsNonAppEntry(result.Name, result.Path)) return false;
                if (hiddenApps != null && hiddenApps.IsHidden(result.Path)) return false;
                AppItem matched = FindSearchApp(result);
                return matched == null || !matched.Hidden;
            };
            searchResults.UsageProvider = delegate(string path) { return usage == null ? 0 : usage.GetCount(path); };
            searchResults.LastUsedProvider = delegate(string path) { return usage == null ? 0 : usage.GetLast(path); };
            searchResults.ResultOpened = delegate(string path) { RecordAppUsage(path); };
            searchResults.Notice = delegate(string message)
            {
                if (footerHint != null) footerHint.Text = message ?? "";
            };
            searchResults.ResultsChanged = delegate
            {
                try { UpdateSearchFooter(); } catch { }
            };

            // 两者放进同一个 Grid，靠 Visibility 切换
            contentStack = new Grid();
            contentStack.Background = Brushes.Transparent;
            contentStack.MouseLeftButtonDown += OnContentBlankMouseLeftButtonDown;
            tilePanel.Background = Brushes.Transparent;
            tilePanel.Focusable = true;
            tilePanel.MouseLeftButtonDown += OnContentBlankMouseLeftButtonDown;
            tilePanel.AddHandler(UIElement.MouseDownEvent,
                new MouseButtonEventHandler(OnContentBlankMouseLeftButtonDown), true);
            contentStack.Children.Add(tilePanel);
            // 搜索结果放进一张半实底卡片：结果行是成段文字，直接铺在壁纸上时
            // 亮壁纸配浅色字（或反之）几乎读不出来。卡片随结果层一起显示/隐藏，
            // 结果行的父级不变，键盘导航与命中逻辑不受影响。
            Border searchCard = new Border();
            searchCard.CornerRadius = new CornerRadius(Ui.R.Md);
            searchCard.Background = Ui.SolidBg;
            searchCard.BorderBrush = Ui.Edge;
            searchCard.BorderThickness = new Thickness(1);
            searchCard.Padding = new Thickness(Ui.S.Xs);
            searchCard.Margin = new Thickness(Ui.S.Xs, Ui.S.Xs, Ui.S.Xs, Ui.S.Sm);
            searchCard.VerticalAlignment = VerticalAlignment.Top;
            searchCard.SetBinding(UIElement.VisibilityProperty,
                new System.Windows.Data.Binding("Visibility") { Source = searchResultPanel });
            searchCard.Child = searchResultPanel;
            contentStack.Children.Add(searchCard);
            // 靠左 + 宽度跟随内容区（MaxWidth 再封顶）：单纯 Left 会让 StackPanel 缩成文字宽度。
            searchResultPanel.SetBinding(FrameworkElement.WidthProperty,
                new System.Windows.Data.Binding("ActualWidth") { Source = contentStack });

            // 软件管理和桌面收纳在首次进入时创建控件。
            ShowTileLoadingState("正在准备内容…");

            // ---- 拖拽插入标记（参考 GlassBoard 的 insertMarker）----
            //
            // 拖动磁贴时，在"将要插入的位置"画一根竖条，
            // 让用户明确知道松手后会插到哪里。
            //
            // 为什么叠在 contentStack 而不是塞进 tilePanel：
            // tilePanel 是 WrapPanel，往里插非磁贴元素会被当成一个"格子"
            // 参与排版，导致磁贴位置跳动。用独立的 Canvas 覆盖层，
            // 用绝对坐标定位，完全不影响布局。
            insertCanvas = new Canvas();
            insertCanvas.IsHitTestVisible = false;   // 不挡鼠标
            insertCanvas.Visibility = Visibility.Collapsed;
            // ★ Canvas 在 Grid 里**不会自动撑满**（它不像 Grid/Border 那样
            // 有默认的 Stretch 行为），必须显式设对齐方式。
            // 不设的话 Canvas 尺寸是 0x0，里面的标记和浮层全被裁掉 ——
            // 实测拖动时只看到浮层（因为浮层用 TranslateTransform 移出了
            // Canvas 边界仍能渲染），但插入标记（用 Canvas.Left/Top 定位）
            // 完全不可见。
            insertCanvas.HorizontalAlignment = HorizontalAlignment.Stretch;
            insertCanvas.VerticalAlignment = VerticalAlignment.Stretch;

            insertMarker = new Border();
            insertMarker.Width = 3;
            // 圆角用「高度的一半」= 胶囊形（设计令牌体系里的合法档位之一）。
            // 3px 宽竖条配胶囊圆角，正是现代落点指示的做法（Notion / Linear 同款）。
            // 不能写死数值：令牌测试只认 Sm/Md/Lg/细条(2)/圆点(4)/胶囊(Height/2)，
            // 写 1.5 或 999 都会被判为"不在体系内"。
            insertMarker.CornerRadius = new CornerRadius(2);
            insertMarker.Background = Ui.Accent;
            insertMarker.Opacity = 0.9;
            insertMarker.Visibility = Visibility.Collapsed;
            insertCanvas.Children.Add(insertMarker);

            contentStack.Children.Add(insertCanvas);

            contentScroll.Content = contentStack;
            Grid.SetRow(contentScroll, 2);
            body.Children.Add(contentScroll);

            grid.Children.Add(body);

            // ---------------- footer ----------------
            Grid footer = new Grid();
            footer.Margin = new Thickness(Ui.S.Xl, 0, Ui.S.Xl, 0);
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footerHint = Ui.T("双击启动 · 拖动排序 · 方向键选择 · Enter 启动选中项", 11, Ui.Sub);
            footerHint.TextTrimming = TextTrimming.CharacterEllipsis;
            footerHint.Margin = new Thickness(0, 0, Ui.S.Sm, 0);
            footerHint.SetBinding(ToolTipProperty, new System.Windows.Data.Binding("Text") { Source = footerHint });
            footer.Children.Add(footerHint);
            rescanAppsButton = MakeDeskToolButton("重新扫描应用", "重新查找已安装的应用，保留分类和排序", Rescan);
            rescanAppsButton.Tag = "apps-rescan";
            rescanAppsButton.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(rescanAppsButton, 1);
            footer.Children.Add(rescanAppsButton);
            footerCount = Ui.T("", 11, Ui.Sub);
            footerCount.HorizontalAlignment = HorizontalAlignment.Right;
            footerCount.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(footerCount, 2);
            footer.Children.Add(footerCount);
            Border footerBar = new Border
            {
                Background = Brushes.Transparent,
                BorderBrush = Ui.Line,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(2, 4, 2, 2),
                Margin = new Thickness(Ui.S.Lg, 0, Ui.S.Lg, 4),
                Child = footer
            };
            footer.Margin = new Thickness(0);
            Grid.SetRow(footerBar, 2);
            grid.Children.Add(footerBar);

            // 面板内浮层抽屉宿主（跨全高度叠在最上层，默认折叠占 0px）
            Grid sheetHost = BuildPanelSheetHost();
            Grid.SetRowSpan(sheetHost, 3);
            grid.Children.Add(sheetHost);

            // 跨页面提示条叠在内容区底部，不占布局空间。
            toastHost = new StackPanel();
            toastHost.Orientation = Orientation.Vertical;
            toastHost.VerticalAlignment = VerticalAlignment.Bottom;
            toastHost.HorizontalAlignment = HorizontalAlignment.Stretch;
            toastHost.Margin = new Thickness(Ui.S.Xl, 0, Ui.S.Xl, Ui.S.Xs);
            // ★ 默认不吃命中，避免空容器（或哪怕只有 0 高度）挡住底下的
            //   分类栏折叠按钮 —— 实测过：空 StackPanel 在 Stretch 对齐下
            //   仍会参与命中测试，把 navToggle 的点击吃掉。
            //
            //   有提示条时由 ShowToast 把它打开；隐藏时再关掉。
            //   「不能一律关掉」是因为关掉会连子元素的命中一起废掉，
            //   提示条上的「撤销 / 保留」就点不动了。
            toastHost.IsHitTestVisible = false;
            Grid.SetRow(toastHost, 1);
            Panel.SetZIndex(toastHost, 10);       // 盖在内容之上
            grid.Children.Add(toastHost);

            // ---------------- 毛玻璃底 ----------------
            //
            // 结构：root 里套一个 Grid 容器，毛玻璃图插在这个容器的**最底层**，
            // 内容 grid 在它上面。
            //
            // 为什么不在 root 里直接插：root 只能有一个 Child。所以用一个
            // 内层 Grid 同时装「背景层」和「内容层」。
            Grid contentHost = new Grid();
            contentHost.Children.Add(grid);      // 先加内容（索引 0）
            root.Child = contentHost;

            // 毛玻璃的宿主是 contentHost（不是 root）：
            // Attach 会 Insert(0, 背景)，插到 contentHost 里才会「在内容之下」；
            // 插到 root 里会变成 root 的第二个 Child（非法，root 只能有一个）。
            // ---- 视频背景层（最底层，索引 0 之前）----
            videoBackdrop = new VideoBackdrop(this, contentHost);

            // ---- 背景暗度遮罩 ----
            //
            // 叠在"背景之上、内容之下"。用 Border 而不是画进背景图里：
            // 这样改暗度是改一个 Opacity 值，不用重算毛玻璃，能做到即时生效。
            darkOverlay = new Border();
            darkOverlay.Background = Brushes.Black;
            darkOverlay.Opacity = 0;
            darkOverlay.IsHitTestVisible = false;
            darkOverlay.CornerRadius = new CornerRadius(Ui.R.Lg);
            contentHost.Children.Add(darkOverlay);

            // ---- 拖放高亮层（已移除）----
            //
            // 这里原来有一个铺满 contentHost 的虚线 Border：
            //   BorderBrush = Ui.Accent, 2px, CornerRadius = Ui.R.Md? 否，是 Ui.R.Lg
            //   Margin = 6, IsHitTestVisible = false
            //   Background = Color.FromArgb(24, 56, 140, 72)   ← 硬编码绿，不跟主题
            //
            // 移除原因见 SetDropHighlight 的说明：
            //   · 在不接收文件的页（常用/全部）也会亮，属于误导
            //   · 硬编码底色在深色主题下与 Ui.Accent 打架
            //   · 有 DropHint 的页已有局部高亮，面板级是冗余
            //
            // 现在高亮统一由 DropHint 承担，没有全局层了。

            glassBackdrop = new GlassBackdrop(this, contentHost, Path.Combine(baseDir, "res"));
            glassBackdrop.OpacityPercent = 0;    // 默认关闭，由设置决定
            InitializeAutomaticAppearance(contentHost, grid);

            // ---------------- 双层投影 ----------------
            //
            // WPF 一个元素只能挂一个 Effect，所以用两层容器：
            //   外层 shadowHost → 远距投影（大模糊、大偏移、低不透明）
            //   内层 root       → 近距投影（小模糊、小偏移、较高不透明）
            //
            // 单层投影无论怎么调，要么像"贴在纸上"（太硬），要么像"糊了一团"（太软）。
            // 真实的光是两层：近距离锐利的接触阴影 + 远距离弥散的环境阴影。
            // 两层叠起来才有"面板浮在桌面上方"的立体感。
            //
            // Margin 的处理：root 本来有 16px 外边距（给投影留空间）。
            // 现在外层不设 Margin，root 保留 —— 外层尺寸自动等于 root 的边界，
            // 所以投影有足够空间展开，布局不变。
            Border shadowHost = new Border();
            shadowHost.Background = Brushes.Transparent;   // 只作投影载体，不画任何东西
            shadowHost.Effect = Ui.PanelShadowFar();
            shadowHost.Child = root;

            Content = shadowHost;

            // 弹出/收起动画用的位移变换，在这里就接好（而不是等第一次 ShowPanel）。
            // 好处：窗口一构造完就是可断言的状态，测试能直接检查是否接线。
            //
            // 注意：位移变换挂在**外层** shadowHost 上，不挂 root ——
            // 如果挂 root，它的投影会跟着一起位移，看起来像"影子在抖"。
            // 挂外层则整体（含两层投影）一起平移，观感统一。
            showShift = new TranslateTransform(0, 0);
            shadowHost.RenderTransform = showShift;

            // 滚动位置变化时记下来（按分类分别记），供下次切回该分类时恢复
            contentScroll.ScrollChanged += delegate(object s, ScrollChangedEventArgs e)
            {
                try
                {
                    if (!suppressScrollRecord && !tileRenderPending && current != SoftwareCategory &&
                        (e.VerticalChange != 0 || e.ExtentHeightChange != 0))
                        scrollOffsets[current] = contentScroll.VerticalOffset;
                    // Extent 变化通常来自内容刚建好，需要立即挂载首屏图标；
                    // 单纯滚动则等手停下再做，避免每帧遍历和替换磁贴控件。
                    if (e.ExtentHeightChange != 0)
                        ScheduleViewportIconRefresh();
                    else if (e.VerticalChange != 0)
                        ScheduleViewportIconRefreshAfterScroll();
                }
                catch { }
            };

            RebuildNav();
            UpdateContextChrome();

            // 恢复上次的侧栏收起状态（必须在 RebuildNav 之后：
            // 那一步会把分类项建出来，收起逻辑要作用于已存在的控件）
            ApplyNavCollapsedFromSettings();

        }

        /// <summary>首次进入「桌面收纳」时才创建画布与操作表面。</summary>
        void EnsureDeskSurface()
        {
            if (deskPanel != null || contentStack == null) return;

            deskPanel = new Grid();
            deskPanel.Background = Brushes.Transparent;
            deskPanel.MouseLeftButtonDown += OnContentBlankMouseLeftButtonDown;
            deskPanel.Visibility = Visibility.Collapsed;
            deskPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
            deskPanel.VerticalAlignment = VerticalAlignment.Stretch;
            deskPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            deskPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            deskPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            deskToolRow = new WrapPanel();
            deskToolRow.Background = Brushes.Transparent;
            deskToolRow.MouseLeftButtonDown += OnContentBlankMouseLeftButtonDown;
            deskToolRow.Orientation = Orientation.Horizontal;
            deskToolRow.Margin = new Thickness(0, 0, 0, Ui.S.Xs);
            Grid.SetRow(deskToolRow, 0);
            deskPanel.Children.Add(deskToolRow);

            deskNotice = Ui.T("", 11, Ui.Sub);
            deskNotice.TextWrapping = TextWrapping.Wrap;
            deskNotice.Margin = new Thickness(4, 2, 0, Ui.S.Sm);
            deskNotice.Visibility = Visibility.Collapsed;
            Grid.SetRow(deskNotice, 1);
            deskPanel.Children.Add(deskNotice);
            BuildDeskRecoverySurface();

            Grid deskContentGrid = new Grid();
            deskContentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            deskContentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            pinnedFilesView = new PinnedFilesView(this, baseDir);
            pinnedFilesView.OnCategoryChanged = delegate
            {
                SyncDeskCategoryVisibility();
                UpdateDeskFooter();
            };
            pinnedFilesView.OnNotice = SetDeskNotice;
            pinnedFilesView.OnExternalDragState = delegate(bool active)
            {
                dragOverPanel = active;
                if (active) StopDragWatch();
            };
            pinnedFilesView.OnItemOpened = delegate { HidePanel(); };
            pinnedFilesView.RunWithDialogGuard = RunModalGuard;
            pinnedFilesView.OnDropDesktopItems = HandlePinnedDesktopDrop;
            Grid.SetRow(pinnedFilesView.Root, 0);
            deskContentGrid.Children.Add(pinnedFilesView.Root);

            deskCanvas = new Canvas();
            deskCanvas.Background = Brushes.Transparent;
            deskCanvas.ClipToBounds = true;
            deskCanvas.MinHeight = 240;
            deskCanvas.HorizontalAlignment = HorizontalAlignment.Stretch;
            deskCanvas.VerticalAlignment = VerticalAlignment.Stretch;
            Grid.SetRow(deskCanvas, 1);
            deskContentGrid.Children.Add(deskCanvas);

            deskDropHint = new DropHint("把桌面内容拖到这里", "支持桌面文件、文件夹与快捷方式。默认移动，按住 Ctrl 复制。");
            Grid.SetRow(deskDropHint.Root, 1);
            Panel.SetZIndex(deskDropHint.Root, 5);
            deskContentGrid.Children.Add(deskDropHint.Root);

            Grid.SetRow(deskContentGrid, 2);
            deskPanel.Children.Add(deskContentGrid);
            SyncDeskCategoryVisibility();

            deskOverlay = new Canvas();
            deskOverlay.IsHitTestVisible = false;
            deskOverlay.Visibility = Visibility.Collapsed;
            deskOverlay.HorizontalAlignment = HorizontalAlignment.Stretch;
            deskOverlay.VerticalAlignment = VerticalAlignment.Stretch;

            InsertBeforeInteractionLayer(deskPanel);
            InsertBeforeInteractionLayer(deskOverlay);
        }

        /// <summary>
        /// 统一内容页的“点击空白取消选择”。只识别承载层本身与工具栏空隙，
        /// 文件行、应用磁贴、桌面图标、按钮和滚动条等子控件都不会误触发。
        /// </summary>
        void OnContentBlankMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            try
            {
                if (e == null || e.ChangedButton != MouseButton.Left) return;
                object hit = e.OriginalSource;

                if (searchResultPanel != null && searchResultPanel.Visibility == Visibility.Visible
                    && (ReferenceEquals(hit, searchResultPanel) || ReferenceEquals(hit, contentStack)))
                {
                    SelectTile(-1, false);
                    searchResults.ClearSelectionFromBackground();
                    e.Handled = true;
                    return;
                }

                bool applicationPage = (current == "常用" || current == "")
                    && tilePanel != null && tilePanel.Visibility == Visibility.Visible;
                if (applicationPage && IsApplicationBlankHit(hit as DependencyObject))
                {
                    SelectTile(-1, false);
                    e.Handled = true;
                    return;
                }

                if (IsDeskTab(current) && deskView != null
                    && (ReferenceEquals(hit, deskPanel) || ReferenceEquals(hit, deskToolRow)
                        || ReferenceEquals(hit, contentStack)))
                {
                    deskView.ClearSelectionFromBackground();
                    e.Handled = true;
                }
            }
            catch (Exception ex) { Ui.LogError(ex, "内容页点击空白处"); }
        }

        bool IsApplicationBlankHit(DependencyObject hit)
        {
            if (!(hit is Panel) && !(hit is Border)) return false;
            for (DependencyObject node = hit; node != null; node = VisualTreeHelper.GetParent(node))
            {
                Border border = node as Border;
                if (border != null && tileAppIndex.ContainsKey(border)) return false;
                if (node is Control || node is TextBlock) return false;
                if (ReferenceEquals(node, tilePanel) || ReferenceEquals(node, contentStack)) return true;
            }
            return false;
        }

        /// <summary>懒页面永远插在拖拽覆盖层下方。</summary>
        void InsertBeforeInteractionLayer(UIElement element)
        {
            if (contentStack == null || element == null) return;
            int index = insertCanvas == null ? contentStack.Children.Count
                : contentStack.Children.IndexOf(insertCanvas);
            if (index < 0) index = contentStack.Children.Count;
            contentStack.Children.Insert(index, element);
        }

        /// <summary>
        /// 按当前主题重设**双层**投影（切主题时调用）。
        ///
        /// 两层分别在：
        ///   · rootBorder（内层）→ 近距：勾出接触感
        ///   · shadowHost（外层）→ 远距：拉开与桌面的距离
        /// 只改其中一层会让两层不匹配（例如深色下近距变浓、远距还是浅色值），
        /// 所以必须同时重设。
        /// </summary>
        void ApplyShadow()
        {
            try
            {
                if (rootBorder != null) rootBorder.Effect = Ui.PanelShadowNear();
                SetShadowHostEffect(!expanded);
            }
            catch { }
        }

        /// <summary>
        /// 开关**外层**远距投影。
        ///
        /// 最大化时必须关掉：外层没有 Margin，投影会画到窗口边界之外，
        /// 在屏幕边缘看起来像"发黑"。还原后再打开。
        ///
        /// 内层（rootBorder）不用动 —— 它自己带 16px Margin（或最大化时的 0），
        /// 投影始终在窗口内部。
        /// </summary>
        void SetShadowHostEffect(bool on)
        {
            try
            {
                Border host = null;
                if (rootBorder != null) host = rootBorder.Parent as Border;
                if (host == null) host = Content as Border;
                if (host != null) host.Effect = on ? Ui.PanelShadowFar() : null;
            }
            catch { }
        }

        /// <summary>
        /// 主题变了以后由 TriggerWindow 调用。
        ///
        /// 面板上绝大多数颜色走 Ui 刷子（共享对象），改 .Color 就自动重绘了；
        /// 这里只需要补那些**构建时定死**的部分：投影效果。
        /// </summary>
        public void ApplyTheme()
        {
            try
            {
                ApplyShadow();

                // 毛玻璃也要重截：缓存键里含主题（深浅色影响图片透明度），
                // 不重截的话切主题后背景还是旧亮度，看起来像"没生效"。
                // 切主题后强调色变了（染色默认用强调色），外观参数要重新注入
                InjectGlassParams();
                ApplyGlassTint();
                if (glassBackdrop != null && settings != null && EffectiveGlassOpacity > 0)
                {
                    if (IsVisible) RefreshGlassSoon(120);
                }
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "面板应用主题");
            }
        }

        TextBlock MakeGlyph(string glyph)
        {
            TextBlock t = new TextBlock();
            t.Text = glyph;
            t.FontFamily = Ui.Mdl;
            t.FontSize = 12;
            t.Foreground = Ui.Sub;
            t.HorizontalAlignment = HorizontalAlignment.Center;
            t.VerticalAlignment = VerticalAlignment.Center;
            return t;
        }

        Button MakeHeaderButton(string glyph, Action action)
        {
            Button b = new Button();
            // 32×32 圆形按钮，放在 36 高的胶囊内（上下各留 1px 边框 + 1px 呼吸）。
            b.Width = 32;
            b.Height = 32;
            b.VerticalAlignment = VerticalAlignment.Center;
            b.Cursor = Cursors.Hand;
            b.Background = Brushes.Transparent;
            b.BorderBrush = Brushes.Transparent;
            b.BorderThickness = new Thickness(0);
            b.Padding = new Thickness(0);
            b.Margin = new Thickness(0);
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            b.VerticalContentAlignment = VerticalAlignment.Center;
            b.Template = MakeButtonTemplate(b.Height / 2);
            TextBlock glyphText = MakeGlyph(glyph);
            glyphText.FontSize = 11;
            glyphText.Foreground = Ui.Fg;   // 胶囊底上用主文字色，保证对比度
            b.Content = glyphText;
            b.Click += delegate { if (action != null) action(); };
            b.MouseEnter += delegate { if (!b.IsKeyboardFocused) b.Background = Ui.Hover; };
            b.MouseLeave += delegate { if (!b.IsKeyboardFocused) b.Background = Brushes.Transparent; };
            b.GotKeyboardFocus += delegate { b.Background = Ui.AccentSoft; };
            b.LostKeyboardFocus += delegate { b.Background = Brushes.Transparent; };
            return b;
        }

        internal static ControlTemplate MakeButtonTemplate(double radius)
        {
            return UiButtons.Template(radius);
        }

        /// <summary>
        /// 侧栏顶部的收起/展开按钮。
        ///
        /// 为什么单独做一个而不是靠双击分隔线：按钮更可发现，且状态一目了然
        /// （展开时显示 ◀、收起时显示 ▶）。
        /// </summary>
        Button MakeNavToggle()
        {
            Button b = new Button();
            b.Width = 32;
            b.Height = 32;
            b.HorizontalAlignment = HorizontalAlignment.Right;
            b.VerticalAlignment = VerticalAlignment.Top;
            b.Margin = new Thickness(0, Ui.S.Xs, Ui.S.Sm, 0);
            b.Cursor = Cursors.Hand;
            b.Background = Brushes.Transparent;
            b.BorderBrush = Brushes.Transparent;
            b.BorderThickness = new Thickness(0);
            b.Padding = new Thickness(0);
            b.Template = MakeButtonTemplate(Ui.R.Sm);
            b.ToolTip = "收起 / 展开分类栏";
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            b.VerticalContentAlignment = VerticalAlignment.Center;
            AutomationProperties.SetName(b, "收起或展开分类栏");
            b.Content = MakeGlyph("\uE76B");   // ChevronLeft
            b.Click += delegate { ToggleNavCollapsed(); };
            b.MouseEnter += delegate { if (!b.IsKeyboardFocused) b.Background = Ui.Hover; };
            b.MouseLeave += delegate { if (!b.IsKeyboardFocused) b.Background = Brushes.Transparent; };
            b.GotKeyboardFocus += delegate { b.Background = Ui.AccentSoft; };
            b.LostKeyboardFocus += delegate { b.Background = Brushes.Transparent; };
            return b;
        }

        /// <summary>侧栏展开宽度 / 收起宽度。</summary>
        public const double NavWidthExpanded = 160;
        public const double NavWidthCollapsed = 44;

        /// <summary>侧栏折叠按钮（验收测试用来检查它真的落在侧栏区域内）。</summary>
        public Button NavToggle { get { return navToggle; } }
        /// <summary>当前是否已收起。</summary>
        public bool NavIsCollapsed { get { return navCollapsed; } }
        /// <summary>
        /// 分类栏的"宽度"。
        ///
        /// 改成顶部横条后没有列宽了，这里返回导航区的实际宽度，
        /// 保留这个属性是为了不破坏既有测试与诊断代码。
        /// -1 表示尚未建立。
        /// </summary>
        public double NavColumnValue
        {
            get
            {
                if (navScroll == null) return -1;
                if (navCollapsed) return 0;
                return navScroll.ActualWidth > 0 ? navScroll.ActualWidth : NavWidthExpanded;
            }
        }
        /// <summary>供测试直接触发折叠（绕开鼠标点击）。</summary>
        public void ToggleNavNow() { ToggleNavCollapsed(); }

        /// <summary>
        /// 收起或展开分类栏。
        ///
        /// 布局从"左侧竖栏"改成"顶部横条"后，折叠不再是改列宽，
        /// 而是把整条分类胶囊藏起来（只留折叠按钮），把高度让给内容区。
        /// </summary>
        void ToggleNavCollapsed()
        {
            try
            {
                navCollapsed = !navCollapsed;

                // 收起时把分类条整体藏起来（保留容器，避免重建）
                if (navScroll != null) navScroll.Visibility =
                    navCollapsed ? Visibility.Collapsed : Visibility.Visible;
                // 切换箭头方向：横条用左右箭头语义（收起 = 往右折）
                if (navToggle != null)
                {
                    navToggle.Content = MakeGlyph(navCollapsed ? "\uE76C" : "\uE76B");
                }

                // 记住这个偏好：你在 dev-run 里反复重启时，不该每次都手动收起一遍
                if (settings != null)
                {
                    settings.NavCollapsed = navCollapsed;
                    settings.Save();
                }

                // 收起后内容区变高，重排一次让图标重新流动
                if (tilePanel != null) tilePanel.UpdateLayout();

                Ui.Log("分类栏 " + (navCollapsed ? "收起" : "展开"));
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "切换侧栏");
            }
        }

        /// <summary>
        /// 按设置应用侧栏的收起状态（构造时调一次，恢复上次的样子）。
        ///
        /// 与 ToggleNavCollapsed 分开：那个是"切换"（会写设置），
        /// 这个是"应用已知状态"（只读不写），混在一起会导致构造时白写一次盘。
        /// </summary>
        void ApplyNavCollapsedFromSettings()
        {
            try
            {
                if (settings == null || !settings.NavCollapsed) return;
                navCollapsed = true;

                // 顶部横条布局下没有"列宽"可调，收起 = 隐藏整条胶囊
                if (navScroll != null) navScroll.Visibility = Visibility.Collapsed;
                if (navToggle != null) navToggle.Content = MakeGlyph("\uE76C");

                Ui.Log("分类栏按上次设置收起");
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "恢复侧栏收起状态");
            }
        }

        static bool IsDescendantOf(DependencyObject d, DependencyObject parent)
        {
            while (d != null)
            {
                if (d == parent) return true;
                d = VisualTreeHelper.GetParent(d);
            }
            return false;
        }
    }
}
