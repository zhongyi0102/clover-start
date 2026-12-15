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
        /// <summary>
        /// 保持导航数量隐藏，不销毁并重建整条导航栏。
        /// 保留既有刷新调用；应用数量只由右下角统计呈现。
        /// </summary>
        void RefreshNavCountsInPlace()
        {
            try
            {
                for (int i = 0; i < navCats.Count && i < navCounts.Count; i++)
                {
                    TextBlock countText = navCounts[i];
                    if (countText == null) continue;

                    countText.Text = "";
                    countText.Visibility = Visibility.Collapsed;
                }
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "就地刷新标签数量");
            }
        }


        static string DisplayCategoryName(string category)
        {
            if (string.IsNullOrEmpty(category)) return "全部";
            if (category == SoftwareCategory) return "软件管理";
            if (category == "软件管理") return "软件管理（收纳）";
            if (category == VirtualDesktopCategory) return "桌面收纳";
            return category;
        }

        Canvas navIndicatorLayer;
        Border navIndicator;
        TranslateTransform navIndicatorShift;
        bool navIndicatorPlaced;
        long lastNavWheelTick;

        void OnNavPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (navCats.Count < 2 || IsPanelSheetOpen) return;
            long now = Environment.TickCount;
            if (Math.Abs(now - lastNavWheelTick) < 120) { e.Handled = true; return; }
            lastNavWheelTick = now;
            int idx = navCats.IndexOf(current);
            if (idx < 0) idx = 0;
            int nextIdx = e.Delta < 0
                ? (idx + 1) % navCats.Count
                : (idx - 1 + navCats.Count) % navCats.Count;
            if (nextIdx != idx) SwitchCategory(navCats[nextIdx]);
            e.Handled = true;
        }

        void SyncNavIndicator(bool animate)
        {
            if (navIndicator == null || navIndicatorLayer == null || navIndicatorShift == null) return;
            int idx = navCats.IndexOf(current);
            if (idx < 0 || idx >= navItems.Count) { navIndicator.Visibility = Visibility.Collapsed; return; }
            Button target = navItems[idx];
            if (target.ActualWidth <= 0 || target.ActualHeight <= 0 || !target.IsLoaded || !navIndicatorLayer.IsLoaded)
                return;
            Point pos;
            try { pos = target.TranslatePoint(new Point(0, 0), navIndicatorLayer); }
            catch { return; }

            navIndicator.Background = Ui.Accent;
            navIndicator.Visibility = Visibility.Visible;
            double w = target.ActualWidth;
            double h = target.ActualHeight;
            navIndicator.CornerRadius = new CornerRadius(h / 2);

            if (!animate || !navIndicatorPlaced || Ui.ReducedMotion)
            {
                navIndicatorShift.BeginAnimation(TranslateTransform.XProperty, null);
                navIndicatorShift.BeginAnimation(TranslateTransform.YProperty, null);
                navIndicator.BeginAnimation(WidthProperty, null);
                navIndicator.BeginAnimation(HeightProperty, null);
                navIndicatorShift.X = pos.X;
                navIndicatorShift.Y = pos.Y;
                navIndicator.Width = w;
                navIndicator.Height = h;
                navIndicatorPlaced = true;
                return;
            }

            TimeSpan dur = TimeSpan.FromMilliseconds(170);
            CubicEase ease = FrozenCubic();
            navIndicatorShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(pos.X, dur) { EasingFunction = ease });
            navIndicatorShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(pos.Y, dur) { EasingFunction = ease });
            navIndicator.BeginAnimation(WidthProperty, new DoubleAnimation(w, dur) { EasingFunction = ease });
            navIndicator.BeginAnimation(HeightProperty, new DoubleAnimation(h, dur) { EasingFunction = ease });
        }

        void UpdateNav()
        {
            if (rescanAppsButton != null)
                rescanAppsButton.Visibility = current == SoftwareCategory || IsDeskTab(current)
                    ? Visibility.Collapsed : Visibility.Visible;
            for (int i = 0; i < navItems.Count; i++)
            {
                bool sel = navCats[i] == current;
                // 选中底色改由底层滑动胶囊 navIndicator 承担，按钮本身保持透明以免出现双层重影。
                navItems[i].Background = Brushes.Transparent;
                navBars[i].Visibility = Visibility.Collapsed;   // 竖条已废弃
                navNames[i].Foreground = sel ? Brushes.White : Ui.Fg;
                navNames[i].FontWeight = FontWeights.Medium;
                if (i < navCounts.Count && navCounts[i] != null)
                {
                    navCounts[i].Foreground = sel ? Brushes.White : Ui.Sub;
                    navCounts[i].Opacity = sel ? 0.85 : 1.0;
                }
            }
            SyncNavIndicator(true);
        }

        /// <summary>让搜索语义与底部快捷提示随当前页面变化。</summary>
        void UpdateContextChrome()
        {
            try
            {
                string searchName;
                string hint;
                string footer;
                if (current == SoftwareCategory)
                {
                    searchName = "搜索软件清单";
                    hint = SoftwareSearchHint;
                    footer = "Enter 查看详情 · F5 刷新软件清单";
                }
                else if (IsDeskTab(current))
                {
                    searchName = "搜索桌面收纳";
                    hint = "搜索桌面收纳中的文件…";
                    footer = "桌面拖入移动，Ctrl 复制 · 自由摆放 · Ctrl+Z 撤销摆放";
                }
                else
                {
                    searchName = "搜索应用";
                    hint = "搜索应用（支持拼音 / 首字母）…";
                    footer = "双击启动 · 拖动排序 · 方向键选择 · Enter 启动选中项";
                }

                if (searchHint != null) searchHint.Text = hint;
                if (searchBox != null) AutomationProperties.SetName(searchBox, searchName);
                if (footerHint != null) footerHint.Text = footer;
                SyncSoftwareSearch();
            }
            catch (Exception ex) { Ui.LogError(ex, "更新页面提示"); }
        }

        /// <summary>当前已渲染内容的签名，用于判断是否真的需要重建磁贴。</summary>
        string renderedSig = "";

        /// <summary>同一时间只显示当前内容层。</summary>
        enum ContentLayer
        {
            /// <summary>应用磁贴（常用 / 全部）。</summary>
            Tiles,
            /// <summary>全局搜索结果列表。</summary>
            SearchResults,
            Software,
            /// <summary>虚拟桌面图标层（自定义标签）。</summary>
            Desks,
        }

        /// <summary>切换页面并恢复各页自己的浏览状态。</summary>
        static readonly DoubleAnimation TabFadeIn = FrozenOpacity(0.84, 1.0, 120);

        static DoubleAnimation FrozenOpacity(double from, double to, int ms)
        {
            DoubleAnimation a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms));
            a.From = from;
            a.EasingFunction = FrozenCubic();
            a.Freeze();
            return a;
        }

        void SwitchCategory(string cat, bool preserveReturn = false)
        {
            try
            {
                string next = cat ?? "";
                string previous = current;
                if (DeskTransferPending) { ShowToast("正在转移桌面内容，请完成后再切换页面"); return; }
                if (current == next && next == SoftwareCategory) return;
                if (softwareView != null)
                {
                    if (softwareView.Busy) { ShowToast("正在处理软件管理操作，请等待结果"); return; }
                    if (current == SoftwareCategory) softwareView.Leave();
                }
                if (current != SoftwareCategory) SaveScrollOffset();
                if (current != next && deskView != null) deskView.InvalidateItemMenu();
                if (!preserveReturn && current != next) returnCategory = null;
                ClosePanelSheet();

                // ---- 2. 清空搜索框（跨标签不共用搜索词）----
                //   searchSuppress 防止 TextChanged 触发一次多余渲染
                if (searchBox != null && searchBox.Text.Length > 0)
                {
                    searchSuppress = true;
                    try { searchBox.Text = ""; }
                    finally { searchSuppress = false; }
                    if (searchHint != null) searchHint.Visibility = Visibility.Visible;
                }

                // ---- 3. 切换 + 渲染 ----
                current = next;
                if (footerCount != null)
                {
                    footerCount.Text = "";
                    footerCount.ToolTip = null;
                }
                if (next != SoftwareCategory && contentScroll != null && !scrollOffsets.ContainsKey(next))
                {
                    // 先归零再换内容。否则新页面的 ExtentHeight 变化会触发 ScrollChanged，
                    // 把上一页的旧偏移误记到 next 名下，顶部操作只剩一条边。
                    suppressScrollRecord = true;
                    try
                    {
                        StopSmoothScroll(false);
                        contentScroll.ScrollToVerticalOffset(0);
                        contentScroll.UpdateLayout();
                        scrollOffsets[next] = 0;
                    }
                    finally { suppressScrollRecord = false; }
                }
                if (contentScroll != null)
                    contentScroll.HorizontalScrollBarVisibility = IsDeskTab(next)
                        ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
                SaveLastCategory();
                UpdateNav();
                UpdateContextChrome();
                UpdateReturnBackBanner();

                RenderApps();
                if (previous != next && !Ui.ReducedMotion && IsVisible)
                {
                    UIElement target = next == SoftwareCategory
                        ? (softwareView != null ? (UIElement)softwareView.Root : null)
                        : (UIElement)contentScroll;
                    if (target != null) target.BeginAnimation(OpacityProperty, TabFadeIn);
                }
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "切换分类");
            }
        }

        void ShowContentLayer(ContentLayer layer)

        {
            try
            {
                if (tilePanel != null)
                    tilePanel.Visibility = layer == ContentLayer.Tiles
                        ? Visibility.Visible : Visibility.Collapsed;
                if (layer != ContentLayer.Tiles) HideStickyAlphaBar();

                if (searchResultPanel != null)
                    searchResultPanel.Visibility = layer == ContentLayer.SearchResults
                        ? Visibility.Visible : Visibility.Collapsed;

                if (contentScroll != null)
                    contentScroll.Visibility = layer == ContentLayer.Software ? Visibility.Collapsed : Visibility.Visible;
                if (softwareView != null)
                    softwareView.Root.Visibility = layer == ContentLayer.Software ? Visibility.Visible : Visibility.Collapsed;

                if (deskPanel != null)
                    deskPanel.Visibility = layer == ContentLayer.Desks
                        ? Visibility.Visible : Visibility.Collapsed;

                if (deskCanvas != null)
                    deskCanvas.Visibility = layer == ContentLayer.Desks
                        ? Visibility.Visible : Visibility.Collapsed;

                if (deskOverlay != null)
                    deskOverlay.Visibility = layer == ContentLayer.Desks
                        ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "切换内容层");
            }
        }

        /// <summary>
        /// 判定一个应用是否低价值。**手动标记优先于自动规则**：
        ///   · 在 LowValueUnmarked 里 → 一律不低价值（最高优先）
        ///   · 在 LowValueMarked 里   → 一律低价值
        ///   · 否则走 LowValueRules.Explain 自动判定
        ///
        /// 返回带原因的结构，供 ToolTip / 低价值清单窗口显示"为什么"。
        /// </summary>
        LowValueVerdict ExplainLowValue(AppItem a)
        {
            try
            {
                if (a == null || string.IsNullOrEmpty(a.Path)) return LowValueVerdict.NotLow;

                if (settings != null)
                {
                    if (settings.LowValueUnmarked != null)
                    {
                        foreach (string p in settings.LowValueUnmarked)
                            if (string.Equals(p, a.Path, StringComparison.OrdinalIgnoreCase))
                                return LowValueVerdict.NotLow;
                    }

                    if (settings.LowValueMarked != null)
                    {
                        foreach (string p in settings.LowValueMarked)
                            if (string.Equals(p, a.Path, StringComparison.OrdinalIgnoreCase))
                                return new LowValueVerdict(true, LowValueReason.ManualMarked, "已手动标记");
                    }
                }

                return a.Role == AppRole.LowValue
                    ? new LowValueVerdict(true, LowValueReason.ManualMarked, a.RoleDetail ?? "低价值")
                    : LowValueVerdict.NotLow;
            }
            catch { return LowValueVerdict.NotLow; }
        }


        /// <summary>
        /// 启动时校正分类：last-category.json 里可能记着已被删除的标签
        /// （办公 / 开发 / 桌面 / 壁纸 / 收藏夹 / 隐藏的项目 等）。
        ///
        /// 遇到不存在的分类一律回退到「常用」，不能报错也不能显示空白。
        /// 在 BuildUi 之后、首次渲染之前调用。
        /// </summary>
        // ========== 测试辅助（生产代码不调）==========
        //
        // AcceptanceTest 要验证标签行为，但 RebuildNav / current / LoadLastCategory
        // 都是 private。加这几个 internal 方法让测试能驱动它们，
        // 比反射稳（反射遇到重命名就静默失效）。

        /// <summary>测试用：临时替换自定义桌面，验证导航换行；不写磁盘。</summary>
        internal void TestSetCustomTabs(IEnumerable<string> names)
        {
            try
            {
                if (customTabs == null) return;
                customTabs.Items.Clear();
                if (names != null)
                {
                    foreach (string raw in names)
                    {
                        string name = NavTabs.SanitizeName(raw);
                        if (name.Length == 0 || NavTabs.IsReserved(name)) continue;
                        if (customTabs.FindIndex(name) >= 0) continue;
                        if (customTabs.Items.Count >= NavTabs.MaxTabs) break;
                        customTabs.Items.Add(new NavTabs.Tab(name));
                    }
                }
                RebuildNav();
            }
            catch (Exception ex) { Ui.LogError(ex, "测试：设置自定义桌面"); }
        }

        /// <summary>测试用：切到某个分类。</summary>
        internal void TestSwitchCategory(string cat)
        {
            try
            {
                // 走生产路径，保证测试覆盖与真实切换一致
                SwitchCategory(cat);
            }
            catch (Exception ex) { Ui.LogError(ex, "测试：切换分类"); }
        }

        /// <summary>测试用：写入 last-category.json 并重读。</summary>
        internal void TestSetLastCategory(string cat)
        {
            try
            {
                if (string.IsNullOrEmpty(lastCatPath)) return;
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["category"] = cat ?? "";
                System.Web.Script.Serialization.JavaScriptSerializer ser =
                    new System.Web.Script.Serialization.JavaScriptSerializer();
                JsonIO.WriteAtomic(lastCatPath, ser.Serialize(d));
            }
            catch (Exception ex) { Ui.LogError(ex, "测试：写 last-category"); }
        }

        /// <summary>测试用：重读 last-category.json 并校正分类。</summary>
        internal void TestReloadLastCategory()
        {
            try
            {
                // 模拟「last-category.json 记着一个已不存在的标签」：
                // 直接把 current 设成那个值，再走 NormalizeCurrentCategory。
                // （不去调 LoadLastCategory —— 它遇到未知分类是「什么都不做」，
                //   current 保持调用前的值，那样测不出回退。）
                current = "不存在的分类XYZ";
                NormalizeCurrentCategory();
                UpdateNav();
            }
            catch (Exception ex) { Ui.LogError(ex, "测试：重读 last-category"); }
        }


        /// <summary>测试用：桌面页是否可见。</summary>
        internal bool TestDeskPanelVisible()
        {
            try { return deskPanel != null && deskPanel.Visibility == Visibility.Visible; }
            catch { return false; }
        }

        /// <summary>测试用：读当前分类。</summary>
        internal string TestCurrentCategory()
        {
            try { return current ?? ""; }
            catch { return ""; }
        }

        void NormalizeCurrentCategory()
        {
            try
            {
                if (current == "常用" || current == "" || current == SoftwareCategory) return;

                // 默认内置「虚拟桌面」永远合法；目录不在就自动重建。
                if (current == VirtualDesktopCategory)
                {
                    try
                    {
                        EnsureVirtualDesks();
                        if (virtualDesks != null) virtualDesks.EnsureDesk(VirtualDesktopCategory);
                    }
                    catch { }
                    return;
                }

                // 自定义标签（虚拟桌面）：只要还在 nav-tabs.json 里就算合法。
                //
                // 不能把它当成「已不存在的分类」：它不对应 catalog 分类，
                // 对应的是磁盘文件夹。目录不在就自动建，不要回退到「常用」。
                if (customTabs != null && customTabs.FindIndex(current) >= 0)
                {
                    // 目录丢了（被手删 / 换盘）→ 重建空目录，标签仍然有效
                    try
                    {
                        if (virtualDesks == null)
                        {
                            virtualDesks = new VirtualDesks(baseDir);
                            virtualDesks.Load();
                        }
                        if (string.IsNullOrEmpty(virtualDesks.Root))
                            virtualDesks.Root = VirtualDesks.DefaultRoot(baseDir);

                        virtualDesks.EnsureDesk(current);
                    }
                    catch { }
                    return;
                }

                Ui.Log("分类「" + current + "」已不存在，回退到常用");
                current = "常用";
                SaveLastCategory();
            }
            catch { }
        }


        /// <summary>当前磁贴区的列数（拖动落点计算用）。</summary>
        int tileColumns = 1;


        /// <summary>桌面移除提示条。</summary>
        UndoBar undoBarForDesktop;
        /// <summary>
        /// 单个隐藏后的轻提示：「已隐藏：xxx　[撤销]」。
        ///
        /// 复用 UndoBar（不抢焦点、5 秒消失、点按钮后焦点回到列表）。
        /// 撤销 = 取消隐藏。
        /// </summary>
        void ShowHiddenTip(AppItem a)
        {
            try
            {
                if (a == null) return;

                UndoBar generalBar = EnsureGeneralUndoBar();
                if (generalBar == null) return;

                AppItem captured = a;
                generalBar.Show("已隐藏：" + (a.Name ?? ""), delegate
                {
                    try { SetAppHidden(captured, false); }
                    catch (Exception ex) { Ui.LogError(ex, "撤销隐藏"); }
                });
            }
            catch (Exception ex) { Ui.LogError(ex, "显示隐藏提示"); }
        }

        /// <summary>磁贴右键菜单里「常用」相关的动作。</summary>
        internal enum CommonMenuAction
        {
            /// <summary>不显示任何常用相关项。</summary>
            None = 0,
            /// <summary>「从最近常用移除」——保留历史，直到下次真实启动前不再显示。</summary>
            DismissRecent
        }

    }
}
