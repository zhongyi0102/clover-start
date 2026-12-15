using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Clover
{
    partial class PanelWindow
    {
        /// <summary>
        /// 把已排序好的列表切成「正常段 + 低价值段」。
        ///
        /// 逐项按真实标记稳定分区，保留两区内部人工顺序。
        /// 新应用即使位于旧人工排序末尾，也必须留在正常段。
        ///
        /// collapseLow = true 时低价值段**不渲染磁贴**（lowPart 留空、计数另算），
        /// 只保留一行可点击的展开行。
        /// </summary>
        static void SplitLowValueSegment(List<AppItem> list, bool collapseLow,
            out List<AppItem> normalPart, out List<AppItem> lowPart)
        {
            normalPart = new List<AppItem>();
            lowPart = new List<AppItem>();
            if (list == null) return;

            foreach (AppItem app in list)
            {
                if (app == null || app.Hidden || app.ExcludedEntry || app.Role == AppRole.Computer) continue;
                if (!app.LowValue) normalPart.Add(app);
                else if (!collapseLow) lowPart.Add(app);
            }
        }


        /// <summary>
        /// 低价值段的节标题：「低价值 N 项」+ 说明。
        ///
        /// 这是**普通 Border**，只 Children.Add、不进 renderedTiles ——
        /// 所以它既不可拖拽、也不是落点（DropTile 只遍历 renderedTiles），
        /// 键盘导航也跳过它（MoveSelection 只认 renderedApps.Count）。
        ///
        /// 占满一整行（Width 绑定到 WrapPanel 宽度）：
        /// 半行宽的话，WrapPanel 会把后面的磁贴挤到同一行的右侧，看起来像"标题旁边挂了个应用"。
        /// </summary>
        Border MakeLowValueSectionHeader(int lowCount)
        {
            Border b = new Border();
            b.Tag = TileSectionLowValueTag;
            b.Margin = new Thickness(2, Ui.S.Md, 2, Ui.S.Xs);
            b.Padding = new Thickness(0, 0, 0, Ui.S.Xs);
            b.BorderBrush = Ui.Line;
            b.BorderThickness = new Thickness(0, 0, 0, 1);   // 下边一条细线，像分组分隔
            b.Background = Brushes.Transparent;
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            g.ColumnDefinitions[1].Width = GridLength.Auto;

            TextBlock title = Ui.T("低价值 " + lowCount + " 项", 11, Ui.Sub, FontWeights.SemiBold);
            title.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(title);

            // 右侧的「收起」入口：与底部统计的低价值链接打开同一个清单窗口之外，
            // 这里只做收起动作（列表里能批量取消标记，语义不同，不混在一起）
            Button toggle = MakeDeskToolButton("收起", "收起低价值段，只留一行入口", delegate { SetCollapseLowValue(true); });
            AutomationProperties.SetName(toggle, "收起低价值");
            Grid.SetColumn(toggle, 1);
            g.Children.Add(toggle);

            b.Child = g;
            return b;
        }


        /// <summary>
        /// 收起态的单行入口：「低价值 N 项（点击展开）」。
        ///
        /// 同样只 Children.Add、不进 renderedTiles —— 它不是磁贴，不参与拖拽与键盘导航。
        /// 键盘导航跳过它是合理的：收起时那些项本来就不在 renderedApps 里。
        /// </summary>
        Button MakeLowValueCollapsedRow(int lowCount)
        {
            Button b = new Button();
            b.Tag = TileSectionLowValueCollapsedTag;
            b.Margin = new Thickness(2, Ui.S.Md, 2, Ui.S.Xs);
            b.Padding = new Thickness(Ui.S.Sm, Ui.S.Sm, Ui.S.Sm, Ui.S.Sm);
            b.Template = UiButtons.Template(Ui.R.Sm);
            b.Background = Ui.SearchBg;
            b.Cursor = System.Windows.Input.Cursors.Hand;
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            b.BorderBrush = Ui.Line;
            b.BorderThickness = new Thickness(1);
            StackPanel sp = new StackPanel();
            sp.Orientation = Orientation.Horizontal;

            TextBlock glyph = Ui.T("\uE70D", 10.5, Ui.AccentText);   // 向下箭头
            glyph.FontFamily = Ui.Mdl;
            glyph.VerticalAlignment = VerticalAlignment.Center;
            glyph.Margin = new Thickness(0, 0, Ui.S.Sm, 0);
            sp.Children.Add(glyph);

            TextBlock label = Ui.T("低价值 " + lowCount + " 项（点击展开）", 11, Ui.AccentText);
            label.VerticalAlignment = VerticalAlignment.Center;
            sp.Children.Add(label);

            b.Content = sp;
            b.ToolTip = "展开低价值段（卸载器、帮助文档、许可协议等）";
            AutomationProperties.SetName(b, "展开低价值应用，共 " + lowCount + " 项");
            b.Click += delegate
            {
                try { SetCollapseLowValue(false); }
                catch (Exception ex) { Ui.LogError(ex, "展开低价值段"); }
            };
            return b;
        }


        /// <summary>
        /// 设置低价值段折叠状态并写回 settings。
        ///
        /// 展开/收起是纯 UI 状态，但要**持久化** —— 否则切到「常用」再切回来
        /// （每次切换都会全量重建）折叠状态就丢了。
        /// </summary>
        void SetCollapseLowValue(bool collapsed)
        {
            try
            {
                if (settings == null) return;
                if (settings.CollapseLowValue == collapsed) return;

                settings.CollapseLowValue = collapsed;
                settings.Save();

                // 正常磁贴保持原对象；只增删低价值段及其标题。
                if (!TryRefreshCurrentTilesInPlace()) RenderApps();
            }
            catch (Exception ex) { Ui.LogError(ex, "切换低价值段折叠"); }
        }


        /// <summary>
        /// 「全部」页底部统计：共 N 个应用，其中 M 个低价值。
        ///
        /// 只在「全部」页显示低价值数量 —— 「常用」页不受沉底影响，不显示。
        /// </summary>
        string BuildAllStats()
        {
            try
            {
                int total = 0;
                foreach (AppItem a in catalog.Apps)
                {
                    if (a == null || a.Hidden || a.ExcludedEntry || a.Role == AppRole.Computer) continue;
                    total++;
                }
                int low = CountLowValueVisible();

                if (low > 0)
                    return "共 " + total + " 个应用，其中 " + low + " 个低价值";
                return "共 " + total + " 个应用";
            }
            catch { return ""; }
        }


        /// <summary>
        /// 可见（未隐藏）的低价值应用数。
        ///
        /// 底部统计和低价值清单窗口共用这一个计数 —— 否则「其中 9 个低价值」
        /// 点开却是 8 个，数字对不上会直接让人不信这个功能。
        /// </summary>
        int CountLowValueVisible()
        {
            try
            {
                int low = 0;
                if (catalog == null) return 0;
                foreach (AppItem a in catalog.Apps)
                {
                    if (a == null || a.Hidden || a.ExcludedEntry || a.Role == AppRole.Computer) continue;
                    if (a.LowValue) low++;
                }
                return low;
            }
            catch { return 0; }
        }

        /// <summary>
        /// 「全部」的可见应用：低价值整体沉底，各段按逐字拼音排序；
        /// 排序键相同时再用路径兜底，保证刷新前后顺序稳定。
        /// </summary>
        static bool IsInAllApps(AppItem app)
        { return app != null && !app.Hidden && !app.ExcludedEntry && app.Role != AppRole.Computer; }

        List<AppItem> AllAppsSorted()
        {
            List<AppItem> list = new List<AppItem>();
            try
            {
                // ---- 1. 收集可见应用 + 按目标路径去重 ----
                //
                // 「目标路径相同的快捷方式只保留一个」：开始菜单里同一个程序
                // 常同时存在「用户」和「公共」两份 .lnk，解析后 Path 相同。
                HashSet<string> seenPath = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (AppItem a in catalog.Apps)
                {
                    if (!IsInAllApps(a)) continue;

                    string key = a.Path ?? "";
                    if (key.Length > 0 && !seenPath.Add(key)) continue;   // 已见过同路径 → 跳过

                    list.Add(a);
                }

                // ---- 2. 标记低价值（连原因一起写进 AppItem，供 ToolTip / 清单窗口用）----
                foreach (AppItem a in list)
                {
                    LowValueVerdict v = ExplainLowValue(a);
                    a.LowValue = v.IsLowValue;
                    a.LowValueReason = v.Reason;
                    a.LowValueDetail = v.Detail ?? "";
                }

                // ---- 3. 排序：低价值整体沉底，各自内部按当前所选方式排序 ----
                list.Sort(CompareAllApps);
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "排序全部应用");
            }
            return list;
        }


        /// <summary>只要布尔结论时的薄包装（保持既有调用点不变）。</summary>
        bool IsLowValueApp(AppItem a)
        {
            return ExplainLowValue(a).IsLowValue;
        }


        /// <summary>测试用：取当前真实渲染列表第一项的路径。</summary>
        internal string TestFirstRenderedPath()
        {
            try
            {
                return renderedApps != null && renderedApps.Count > 0
                    ? renderedApps[0].Path : null;
            }
            catch { return null; }
        }


        /// <summary>测试用：「全部」页的低价值条目数。</summary>
        internal int TestLowValueCount()
        {
            try
            {
                List<AppItem> list = AllAppsSorted();
                int n = 0;
                foreach (AppItem a in list) if (a != null && a.LowValue) n++;
                return n;
            }
            catch { return 0; }
        }


        /// <summary>测试用：全部页排序后，低价值是否全部排在末尾。</summary>
        internal bool TestLowValueAtEnd()
        {
            try
            {
                List<AppItem> list = renderedApps;
                bool seenLow = false;
                foreach (AppItem a in list)
                {
                    if (a == null) continue;
                    if (a.LowValue) { seenLow = true; }
                    else if (seenLow) return false;   // 低价值后面又出现正常项 → 没沉底
                }
                return true;
            }
            catch { return false; }
        }


        /// <summary>测试用：底部统计文字。</summary>
        internal string TestAllStatsText()
        {
            try { return BuildAllStats(); }
            catch { return ""; }
        }


        /// <summary>测试用：当前磁贴映射表的长度（应恒等于 renderedApps.Count）。</summary>
        internal int TestTileCount()
        {
            try { return renderedTiles.Count; }
            catch { return -1; }
        }


        /// <summary>测试用：当前分批磁贴是否已完整收尾。</summary>
        internal bool TestDeferredRenderComplete()
        {
            try
            {
                return !tileRenderPending && pendingRenderApps == null
                    && !string.IsNullOrEmpty(renderedSig);
            }
            catch { return false; }
        }


        /// <summary>测试用：分批磁贴是否仍有后续工作排队。</summary>
        internal bool TestDeferredRenderPending()
        {
            try { return tileRenderPending && pendingRenderApps != null; }
            catch { return false; }
        }


        /// <summary>测试用：设置低价值段折叠状态并重渲染（走生产路径 SetCollapseLowValue）。</summary>
        internal void TestSetCollapseLowValue(bool collapsed)
        {
            try { SetCollapseLowValue(collapsed); }
            catch (Exception ex) { Ui.LogError(ex, "测试：切换低价值段折叠"); }
        }


        /// <summary>测试用：当前低价值段是否收起。</summary>
        internal bool TestCollapseLowValue()
        {
            try { return settings != null && settings.CollapseLowValue; }
            catch { return false; }
        }


        /// <summary>
        /// 测试用：磁贴映射是否一致 —— tiles == apps，且每个 tile 的 appIndex 正确、
        /// 且每个 tile 确实是 tilePanel 的子元素。
        ///
        /// 这条断言就是「Children 索引映射陷阱」的回归保护：将来谁往 Children 里
        /// 插非磁贴元素（节标题之类），只要映射表没跟着维护，这里立刻报错。
        /// </summary>
        internal bool TestTileMapConsistent()
        {
            try
            {
                if (renderedApps == null) return false;
                if (renderedTiles.Count != renderedApps.Count) return false;
                if (tileAppIndex.Count != renderedTiles.Count) return false;

                for (int i = 0; i < renderedTiles.Count; i++)
                {
                    Border t = renderedTiles[i];
                    if (t == null) return false;
                    int mapped;
                    if (!tileAppIndex.TryGetValue(t, out mapped)) return false;
                    if (mapped != i) return false;
                    if (tilePanel == null || !tilePanel.Children.Contains(t)) return false;
                }
                return true;
            }
            catch { return false; }
        }


        internal int TestMountedTileIconCount()
        {
            try
            {
                int count = 0;
                foreach (TileIconState state in tileIconStates.Values)
                    if (state != null && state.Visual is Image) count++;
                return count;
            }
            catch { return -1; }
        }


        internal int TestWantedTileIconCount()
        {
            try
            {
                int count = 0;
                foreach (TileIconState state in tileIconStates.Values)
                    if (state != null && state.WantsImage) count++;
                return count;
            }
            catch { return -1; }
        }


        internal void TestRefreshViewportTileIcons()
        {
            RefreshViewportTileIcons();
        }


        /// <summary>测试用：设置/取消低价值标记。</summary>
        internal void TestSetLowValue(AppItem a, bool low)
        {
            try { SetLowValue(a, low); }
            catch { }
        }


        /// <summary>测试用：取当前列表中第一个正常应用路径。</summary>
        internal string TestFirstNormalRenderedPath()
        {
            try
            {
                if (renderedApps == null) return null;
                foreach (AppItem a in renderedApps)
                    if (a != null && !a.LowValue && !string.IsNullOrEmpty(a.Path)) return a.Path;
            }
            catch { }
            return null;
        }


        internal int TestRenderedIndexOfPath(string path)
        {
            try
            {
                if (renderedApps == null || string.IsNullOrEmpty(path)) return -1;
                for (int i = 0; i < renderedApps.Count; i++)
                    if (renderedApps[i] != null &&
                        string.Equals(renderedApps[i].Path, path, StringComparison.OrdinalIgnoreCase))
                        return i;
            }
            catch { }
            return -1;
        }


        /// <summary>测试用：按路径走真实低价值标记入口。</summary>
        internal bool TestSetLowValueByPath(string path, bool low)
        {
            try
            {
                AppItem a = FindAppByPath(path);
                if (a == null) return false;
                SetLowValue(a, low);
                return a.LowValue == low;
            }
            catch { return false; }
        }

        internal void TestRole(string path, bool auxiliary) { SetAppRole(FindAppByPath(path), auxiliary); }
        internal bool TestAuxiliary(string path) { return IsAuxiliaryRole(FindAppByPath(path)); }
        internal void TestCollapseAuxiliary(bool collapsed)
        {
            settings.CollapseAuxiliaryApps = collapsed;
            if (!TryRefreshCurrentTilesInPlace()) RenderApps();
        }
        internal void TestOrder(List<string> paths)
        {
            customOrders[current] = paths;
            if (!TryRefreshCurrentTilesInPlace()) RenderApps();
        }


        /// <summary>测试用：磁贴区是否可见。</summary>
        internal bool TestTilePanelVisible()
        {
            try
            {
                return tilePanel != null && tilePanel.Visibility == Visibility.Visible;
            }
            catch { return false; }
        }



    }
}
