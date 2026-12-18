using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Clover
{
    partial class PanelWindow
    {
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
