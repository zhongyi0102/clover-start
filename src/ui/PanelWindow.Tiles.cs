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
        /// 「常用」先列人工固定，再列最近 72 小时启动过的用户应用，无数量上限。
        ///
        /// **不设上限**：早期版本截断到前 12 个，导致右键「添加到常用」在
        /// 使用榜已满时点了没反应 —— 用户看不到任何变化，以为功能坏了。
        /// 现在全部列出，靠磁贴区自身滚动承载。
        ///
        /// 固定不伪造启动次数，旧有效固定记录继续使用。
        ///
        /// Hidden、低价值与电脑入口始终过滤，启动记录不能覆盖分类。
        /// </summary>
        List<AppItem> CommonApps()
        {
            List<AppItem> recent = new List<AppItem>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long nowTicks = DateTime.UtcNow.Ticks;
            List<AppItem> pinned = new List<AppItem>();
            if (settings != null && settings.PinnedCommon != null)
                foreach (string path in settings.PinnedCommon)
                {
                    AppItem a = FindAppByPath(path);
                    if (CommonUsagePolicy.CanPin(a) && seen.Add(a.Path)) pinned.Add(a);
                }
            int retentionDays = EffectiveCommonRetentionDays();
            foreach (AppItem a in catalog.Apps)
            {
                if (!CommonUsagePolicy.IsEligible(a, CommonDismissedAt(a.Path), nowTicks, retentionDays)) continue;
                if (seen.Add(a.Path)) recent.Add(a);
            }
            recent.Sort(delegate(AppItem a, AppItem b) { return CompareCommonRecent(a, b, nowTicks); });
            pinned.AddRange(recent);
            return pinned;
        }

        bool IsCommonPinned(AppItem app)
        {
            return CommonUsagePolicy.CanPin(app) && settings != null
                && (CommonUsagePolicy.IsPinned(settings.PinnedCommon, app.Path) || app.AliasPaths.Exists(p => CommonUsagePolicy.IsPinned(settings.PinnedCommon, p)));
        }
        int RecentDays(AppItem app, long nowTicks) { var paths = new List<string>(app.AliasPaths); paths.Add(app.Path); return usage.GetRecentDays(paths, nowTicks); }
        int RecentCount(AppItem app, long nowTicks)
        {
            int count = usage.GetRecentCount(app.Path, nowTicks);
            foreach (string alias in app.AliasPaths) count += usage.GetRecentCount(alias, nowTicks);
            return count;
        }

        // Stable partition after manual sorting: a drag never mixes pinned and automatic items.
        void RegroupCommonPins(List<AppItem> list)
        {
            List<AppItem> pins = list.FindAll(IsCommonPinned);
            List<AppItem> recent = list.FindAll(a => !IsCommonPinned(a));
            list.Clear(); list.AddRange(pins); list.AddRange(recent);
        }


        /// <summary>
        /// 单条应用能否**因使用记录**进入「常用」页。
        ///
        /// 抽成静态纯函数是为了能被测试直接调用 —— 这里曾经漏掉 `Hidden` 判断，
        /// 导致"隐藏但有使用记录"的应用重新出现在常用页上（用户刚藏起来，它却还在）。
        /// 三天未用只退出常用，不隐藏软件。
        /// </summary>
        internal static bool IsCommonByUsage(AppItem a)
        {
            return IsCommonByUsage(a, 0);
        }


        /// <summary>
        /// dismissedAt 是用户上次从「最近常用」移除它时的 LastUsed 快照。
        /// 再次真实启动会产生更大的 LastUsed，于是自然重新进入列表。
        /// </summary>
        internal static bool IsCommonByUsage(AppItem a, long dismissedAt)
        {
            return IsCommonByUsage(a, dismissedAt, DateTime.UtcNow.Ticks);
        }

        internal static bool IsCommonByUsage(AppItem a, long dismissedAt, long nowTicks)
        {
            return CommonUsagePolicy.IsEligible(a, dismissedAt, nowTicks);
        }


        /// <summary>按路径找应用（忽略大小写）；找不到返回 null。</summary>
        AppItem FindAppByPath(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || catalog == null) return null;
                foreach (AppItem a in catalog.Apps)
                {
                    if (a == null || string.IsNullOrEmpty(a.Path)) continue;
                    if (string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase)) return a;
                    if (a.AliasPaths.Exists(alias => string.Equals(alias, path, StringComparison.OrdinalIgnoreCase))) return a;
                }
            }
            catch { }
            return null;
        }


        long CommonDismissedAt(string path)
        {
            long at;
            if (string.IsNullOrEmpty(path) || settings == null || settings.CommonDismissed == null)
                return 0;
            long result = settings.CommonDismissed.TryGetValue(path, out at) ? at : 0;
            var app = FindAppByPath(path);
            if (app != null) foreach (string alias in app.AliasPaths)
                if (settings.CommonDismissed.TryGetValue(alias, out at)) result = Math.Max(result, at);
            return result;
        }

        /// <summary>
        /// 内容没变就不重建磁贴。避免“每次打开面板都销毁并重建全部控件”，
        /// 那是重复开关面板时内存持续上涨的主因。
        /// </summary>
        void RenderAppsIfNeeded()
        {
            try
            {
                RefreshNavCountsInPlace();
                string sig = CurrentContentSig();
                if (sig == renderedSig && !tileRenderPending && pendingRenderApps == null)
                {
                    MarkFirstContentReady();
                    return;
                }
                if (current != "常用" || !TryRefreshCurrentTilesInPlace()) RenderApps();
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "按需渲染磁贴");
            }
        }


        void RenderApps()
        {
            if (tilePanel == null) return;
            try
            {
                // 主动重建时同步刷新签名，避免下次 RenderAppsIfNeeded 误判为“没变”
                renderedSig = CurrentContentSig();
                RenderAppsCore();
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "渲染应用磁贴");
            }
        }


        /// <summary>
        /// 取消旧批次与其图标回调。DispatcherOperation 不需要逐个保存：代次守卫
        /// 会让已排队回调成为 O(1) 空操作。
        /// </summary>
        void StopDeferredRendering()
        {
            unchecked { tileRenderGeneration++; }
            tileRenderPending = false;
            pendingRenderApps = null;
        }


        /// <summary>骨架阶段的静态加载提示；不使用 shimmer/bounce，避免额外动画与分心。</summary>
        void ShowTileLoadingState(string text)
        {
            if (tilePanel == null) return;
            tilePanel.Children.Clear();

            StackPanel loading = new StackPanel();
            loading.Margin = new Thickness(Ui.S.Xl, Ui.S.Xl + Ui.S.Sm, 0, 0);
            loading.HorizontalAlignment = HorizontalAlignment.Left;

            TextBlock glyph = Ui.T("\uE895", 18, Ui.Sub);
            glyph.FontFamily = Ui.Mdl;
            glyph.Opacity = 0.55;
            loading.Children.Add(glyph);

            TextBlock label = Ui.T(text ?? "正在准备内容…", 12, Ui.Sub);
            label.Margin = new Thickness(0, Ui.S.Sm, 0, 0);
            AutomationProperties.SetName(label, text ?? "正在准备内容");
            loading.Children.Add(label);

            tilePanel.Children.Add(loading);
        }


        /// <summary>
        /// 路径列表签名。数量相同但内容/顺序变化时也必须不同，
        /// 否则「换了一个固定应用」会被按需渲染误判成没有变化。
        /// </summary>
        internal static string PathListSignature(List<string> paths)
        {
            if (paths == null) return "0";
            return paths.Count + "\u0002" + string.Join("\u0003", paths.ToArray());
        }


        /// <summary>当前界面内容的签名（分类、搜索、应用、排序、隐藏项与固定名单）。</summary>
        string CurrentContentSig()
        {
            try
            {
                string q = searchBox == null ? "" : searchBox.Text.Trim();
                List<string> order;
                if (!customOrders.TryGetValue(current, out order)) order = null;
                string orderSig = PathListSignature(order);
                // 时间跨过 72 小时边界也必须使签名变化，不依赖新的启动或扫描。
                string commonSig = current == "常用" ? PathListSignature(CommonApps().ConvertAll(a => a.Path)) : "";
                // 隐藏数进签名：隐藏/取消隐藏会改变内容，但 Apps.Count 不变，
                // 不带上它的话「按需渲染」会误判成"没变化"而跳过重建。
                int hiddenCount = catalog == null ? 0 : catalog.HiddenItems().Count;
                // 折叠状态进签名：它是纯 UI 状态，不改 Apps/顺序，
                // 不带上的话「展开→切走→切回」会因签名相同而跳过重建，状态看起来丢了
                string collapseSig = (settings != null && settings.CollapseLowValue) ? "1" : "0";
                collapseSig += settings != null && settings.CollapseAuxiliaryApps ? "A" : "a";
                collapseSig += PathListSignature(settings.ActiveAppRoles) + PathListSignature(settings.AuxiliaryAppRoles)
                    + PathListSignature(settings.ComputerAppRoles) + PathListSignature(settings.LowValueMarked)
                    + PathListSignature(settings.LowValueUnmarked);
                string dismissedSig = LongMapSignature(settings == null ? null : settings.CommonDismissed);
                return current + "\u0001" + q + "\u0001" + catalog.Apps.Count +
                       "\u0001" + orderSig + "\u0001" + hiddenCount + "\u0001" + commonSig +
                       "\u0001" + collapseSig + "\u0001" + dismissedSig + "\u0001" + usageRevision;
            }
            catch
            {
                return "";
            }
        }


        internal static string LongMapSignature(Dictionary<string, long> values)
        {
            if (values == null || values.Count == 0) return "0";
            List<string> keys = new List<string>(values.Keys);
            keys.Sort(StringComparer.OrdinalIgnoreCase);
            List<string> parts = new List<string>();
            foreach (string key in keys)
                parts.Add(key + "=" + values[key]);
            return values.Count + "\u0002" + string.Join("\u0003", parts.ToArray());
        }


        /// <summary>
        /// 记下当前分类的滚动偏移。
        ///
        /// 必须在**切换 current 之前**调用——切完之后 current 已经变了，
        /// 记下来的偏移会算到新分类头上，越切越乱。
        /// </summary>
        void SaveScrollOffset()
        {
            try
            {
                if (contentScroll == null) return;
                scrollOffsets[current] = contentScroll.VerticalOffset;
            }
            catch { }
        }


        /// <summary>
        /// 恢复当前分类上次的滚动偏移。
        ///
        /// 时机是关键：内容刚重建时 ExtentHeight 还是 0，
        /// 此时 ScrollToVerticalOffset 会被钳到 0（表现为"滚了但立刻弹回顶部"）。
        /// 所以先 UpdateLayout 让布局完成，再设偏移。
        /// </summary>
        void RestoreScrollOffset()
        {
            try
            {
                if (contentScroll == null) return;

                double target;
                // 新页面没有历史记录时应从顶部开始，不能沿用前一个长列表的偏移。
                // 已记录 0 也走同一路径，确保页面切换语义稳定。
                if (!scrollOffsets.TryGetValue(current, out target)) target = 0;
                if (target < 0) target = 0;

                // 布局没跑完就设偏移会被钳掉，先强制布局
                contentScroll.UpdateLayout();

                // 恢复动作本身也会触发 ScrollChanged，不设标记的话
                // 会把刚恢复的值当成"用户滚动"再记一次，多次切换后逐渐漂移
                suppressScrollRecord = true;
                try
                {
                    contentScroll.ScrollToVerticalOffset(target);
                    contentScroll.UpdateLayout();
                }
                finally
                {
                    suppressScrollRecord = false;
                }
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "恢复滚动位置");
            }
        }


        void RenderAppsCore()
        {
            if (current == SoftwareCategory)
            {
                RenderSoftwareTab();
                return;
            }

            // ---- 虚拟桌面（自定义标签）----
            //
            // 自定义标签展示的是磁盘上真实文件夹里的文件，不是应用磁贴，
            // 所以走独立渲染路径。
            if (IsDeskTab(current))
            {
                RenderDeskTab(current);
                return;
            }

            StopDeferredRendering();
            int generation = tileRenderGeneration;
            int contentGeneration = firstContentGeneration;

            // 回收当前已渲染磁贴进复用池（保留最多 256 个），切「常用 ↔ 全部」时直接复用控件、不闪图标。
            if (renderedApps != null && renderedTiles.Count == renderedApps.Count)
            {
                for (int i = 0; i < renderedTiles.Count; i++)
                {
                    AppItem prevApp = renderedApps[i];
                    Border prevTile = renderedTiles[i];
                    if (prevApp == null || prevTile == null || string.IsNullOrEmpty(prevApp.Path)) continue;
                    string poolKey = AppPaths.Normalize(prevApp.Path);
                    if (tileControlPool.Count < 256 || tileControlPool.ContainsKey(poolKey))
                    {
                        Grid prevBox = FindTileIconBox(prevTile);
                        TileIconState prevState = null;
                        if (prevBox != null) tileIconStates.TryGetValue(prevBox, out prevState);
                        tileControlPool[poolKey] = new PooledTile { App = prevApp, Tile = prevTile, IconBox = prevBox, IconState = prevState };
                    }
                }
            }
            tilePanel.Children.Clear();
            tileIconStates.Clear();
            tileIconStatesByTile.Clear();
            // 映射表与 Children 同步清空：Children 是渲染容器，映射表才是索引真相
            renderedTiles.Clear();
            tileAppIndex.Clear();

            string q = searchBox == null ? "" : searchBox.Text.Trim();
            showingCommon = (q.Length == 0 && current == "常用");
            List<AppItem> list;

            // ---- 系统级搜索（已安装目录 + 开始菜单/注册表索引）----
            //
            // 与下面的"应用清单过滤"是两件事，同时进行：
            //   · 应用清单过滤：已扫描的 119 个应用，按拼音/中英文匹配
            //   · 系统级搜索：Catalog 立即匹配，开始菜单/注册表索引后台补齐
            // 用户看到的是统一搜索结果列表；应用目录结果优先，系统索引补充。
            // 两者在同一个 Grid 里，必须**互斥显示**。
            //
            // 第一版只把 searchResultPanel 设 Visible、忘了把 tilePanel 设 Collapsed，
            // 结果两者叠在一起渲染 —— 搜索结果的文字直接压在磁贴上，
            // 用户看到的就是"文字互相重叠、糊成一片"。
            //
            bool searching = q.Length > 0;
            if (searching)
            {
                ShowContentLayer(ContentLayer.SearchResults);
                if (searchResults != null) searchResults.Search(q);
            }
            else
            {
                ShowContentLayer(ContentLayer.Tiles);
                if (searchResults != null) searchResults.Clear();
                UpdateContextChrome();
            }

            if (q.Length > 0)
            {
                // 搜索时**包含隐藏项**：用户主动搜名字，说明就是想找它
                list = new List<AppItem>();
                foreach (AppItem a in catalog.Apps)
                {
                    // 支持中文/英文直接匹配，也支持全拼（weixin）和首字母（wx）
                    if (!a.Hidden && !a.ExcludedEntry && SearchRanking.Matches(a.Name, q))
                        list.Add(a);
                }
                list.Sort(RenderCompare);
            }
            else if (current == "常用")
            {
                list = CommonApps();

                // 「常用」为空（没有使用记录）时自动切到「全部」。
                //
                // 为什么要这样做：新用户或刚清过 usage.json 的人打开面板，
                // 看到一个空白的「常用」页会以为程序坏了 ——
                // 而实际上 119 个应用都在「全部」里。
                //
                // 切过去而不是只显示提示：用户想要的是"看到应用"，
                // 不是"读一句解释"。切完再顺手写回 last-category，
                // 免得下次又回到空的「常用」。
                if (list.Count == 0)
                {
                    current = "";
                    showingCommon = false;
                    SaveLastCategory();
                    list = AllAppsSorted();
                    // 更新标签选中态（此时 RebuildNav 已完成，navItems 已就绪）
                    UpdateNav();
                }
            }
            else
            {
                // 「全部」：所有可见应用，按名称排序（逐字拼音）
                list = AllAppsSorted();
            }

            ApplyCustomOrder(list);

            if (current == "常用") RegroupCommonPins(list);
            // 全部仍保持角色与商店稳定分区（按分类分组或频率/最近安装时不强行把商店拆到最后）。
            if (current == "" && EffectiveAllSortMode() == "name") RegroupAllSections(list);

            // ---- 低价值段：在 ApplyCustomOrder **之后**切分 ----
            //
            // 先保留各区内部的人工顺序，再按真实标记分区；
            // 不能把第一个低价值之后的正常应用算作低价值。
            bool collapseLow = (current == "" && settings != null && settings.CollapseLowValue);
            List<AppItem> normalPart;
            List<AppItem> lowPart;
            if (current == "")
                SplitLowValueSegment(list, collapseLow, out normalPart, out lowPart);
            else
            {
                normalPart = new List<AppItem>(list);
                lowPart = new List<AppItem>();
            }

            pendingRenderApps = new List<AppItem>(normalPart);
            pendingRenderApps.AddRange(lowPart);
            pendingNormalCount = normalPart.Count;
            pendingCommonPinCount = showingCommon ? normalPart.FindAll(IsCommonPinned).Count : 0;
            pendingActiveCount = current == "" ? CountActiveRole(normalPart) : 0;
            pendingAuxiliaryCount = current == "" ? normalPart.Count - pendingActiveCount : 0;
            // 收起态不会把低价值项放进 lowPart，但入口仍要显示真实数量。
            pendingLowCount = collapseLow ? (list.Count - normalPart.Count) : lowPart.Count;
            if (current == "" && settings.CollapseAuxiliaryApps)
            {
                pendingRenderApps.RemoveAll(a => !a.LowValue && IsAuxiliaryRole(a));
                pendingNormalCount = pendingActiveCount;
            }
            pendingCollapseLow = collapseLow;
            pendingQuery = q;
            pendingSearching = searching;
            renderedApps = new List<AppItem>();

            // 重渲染会丢弃旧的 Border 对象，选中状态必须一起清掉（否则 selectedTile 指向已移除的控件）
            selectedTile = null;
            selectedIndex = -1;

            tileRenderPending = pendingRenderApps.Count > 0;
            if (pendingRenderApps.Count == 0)
            {
                CompleteTileRendering(generation, list.Count, contentGeneration);
                return;
            }

            // 第一批立即创建，让用户在本次 Dispatcher 回调结束时就看到真实内容；
            // 余下批次排到 Background，窗口绘制和输入都可以插队。
            RenderTileBatch(generation, list.Count, contentGeneration);
        }


        const string TileSectionActiveTag = "app-role-active";
        const string TileSectionAuxiliaryTag = "app-role-auxiliary";
        int pendingActiveCount;
        int pendingAuxiliaryCount;

        bool IsAuxiliaryRole(AppItem app)
        {
            // 旧辅助区域已经合并进低价值，保留接缝兼容已有拖动代码。
            return false;
        }

        int CountActiveRole(List<AppItem> list)
        {
            int count = 0;
            foreach (AppItem app in list) if (!app.LowValue && !IsAuxiliaryRole(app)) count++;
            return count;
        }

        void RegroupAllSections(List<AppItem> list)
        {
            List<AppItem> active = new List<AppItem>();
            List<AppItem> auxiliary = new List<AppItem>();
            List<AppItem> low = new List<AppItem>();
            foreach (AppItem app in list)
            {
                if (app == null || app.Hidden || app.ExcludedEntry || app.Role == AppRole.Computer) continue;
                if (app.LowValue) low.Add(app);
                else if (IsAuxiliaryRole(app)) auxiliary.Add(app);
                else active.Add(app);
            }
            // 在各角色内集中普通入口和商店入口；稳定分区保留组内人工顺序。
            GroupStoreApps(active);
            GroupStoreApps(auxiliary);
            GroupStoreApps(low);
            list.Clear();
            list.AddRange(active);
            list.AddRange(auxiliary);
            list.AddRange(low);
        }

        static bool HasStoreLabel(AppItem app)
        {
            return app != null && app.Source == AppPaths.SourceStore && !string.IsNullOrEmpty(app.Name);
        }

        static void GroupStoreApps(List<AppItem> list)
        {
            List<AppItem> ordinary = new List<AppItem>();
            List<AppItem> store = new List<AppItem>();
            foreach (AppItem app in list)
                if (HasStoreLabel(app)) store.Add(app); else ordinary.Add(app);
            list.Clear();
            list.AddRange(ordinary);
            list.AddRange(store);
        }

        Border MakeRoleSectionHeader(bool auxiliary, int count)
        {
            string title = auxiliary ? "低价值" : "用户用的";
            string hint = auxiliary
                ? "配套配置与维护入口"
                : (AllManualSort() ? "手动排序 · 新应用追加在末尾" : "可拖动排序或切换右上角排序方式");
            Border header = MakeCommonSectionHeader(title, count, hint);
            header.Tag = auxiliary ? TileSectionAuxiliaryTag : TileSectionActiveTag;
            if (auxiliary)
            {
                Grid row = header.Child as Grid;
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Button toggle = MakeDeskToolButton(settings.CollapseAuxiliaryApps ? "展开" : "收起",
                    "只折叠辅助配套，不改变低价值或隐藏状态", delegate
                    {
                        settings.CollapseAuxiliaryApps = !settings.CollapseAuxiliaryApps;
                        settings.Save();
                        if (!TryRefreshCurrentTilesInPlace()) RenderApps();
                    });
                Grid.SetColumn(toggle, 2);
                row.Children.Add(toggle);
            }
            else
            {
                AttachAllSortControls(header.Child as Grid);
            }
            return header;
        }

        void SetAppRole(AppItem app, bool auxiliary)
        {
            SetClassification(app, auxiliary ? AppRole.LowValue : AppRole.User);
        }


        void RenderTileBatch(int generation, int originalListCount, int contentGeneration)
        {
            if (panelClosed || generation != tileRenderGeneration || pendingRenderApps == null) return;

            int start = renderedApps.Count;
            if (start == 0)
            {
                bool showAlpha = current == "" && !pendingSearching
                    && EffectiveAllSortMode() == "name" && !AllManualSort() && pendingActiveCount >= 16;
                UpdateStickyAlphaBar(pendingRenderApps, pendingActiveCount, showAlpha);
            }
            if (current == "" && !pendingSearching)
            {
                if (start == 0 && pendingActiveCount > 0)
                {
                    tilePanel.Children.Add(MakeRoleSectionHeader(false, pendingActiveCount));
                }
                if (start == pendingActiveCount && pendingAuxiliaryCount > 0)
                    tilePanel.Children.Add(MakeRoleSectionHeader(true, pendingAuxiliaryCount));
            }
            if (showingCommon && start == 0)
                tilePanel.Children.Add(MakeCommonListHeader(originalListCount));
            if (showingCommon && pendingCommonPinCount > 0 && pendingCommonPinCount < pendingRenderApps.Count && start == pendingCommonPinCount)
            {
                Border recentHeader = MakeCommonSectionHeader("最近常用", pendingRenderApps.Count - pendingCommonPinCount,
                    CommonSortLabel(EffectiveCommonSortMode()) + " · " + (EffectiveCommonRetentionDays() <= 0 ? "不限时间" : EffectiveCommonRetentionDays() + " 天保留"));
                recentHeader.Tag = TileSectionCommonRecentTag;
                tilePanel.Children.Add(recentHeader);
            }
            if (start == pendingNormalCount && pendingLowCount > 0 && !pendingCollapseLow)
                tilePanel.Children.Add(MakeLowValueSectionHeader(pendingLowCount));

            int end = Math.Min(pendingRenderApps.Count, start + TileRenderBatchSize);
            if (showingCommon && pendingCommonPinCount > 0 && start < pendingCommonPinCount && end > pendingCommonPinCount)
                end = pendingCommonPinCount;
            if (current == "" && start < pendingActiveCount && end > pendingActiveCount)
                end = pendingActiveCount;
            // 不跨越分段点：标题必须在正常段之后、第一块低价值磁贴之前。
            if (start < pendingNormalCount && end > pendingNormalCount) end = pendingNormalCount;

            bool groupByCat = current == "" && !pendingSearching && EffectiveAllSortMode() == "category" && !AllManualSort();
            for (int i = start; i < end; i++)
            {
                if (groupByCat && i < pendingActiveCount)
                {
                    string catLabel = AllCategoryLabel(pendingRenderApps[i]);
                    string prevLabel = i == 0 ? null : AllCategoryLabel(pendingRenderApps[i - 1]);
                    if (catLabel != prevLabel) tilePanel.Children.Add(MakeCategorySubHeader(catLabel));
                }
                AddTileAt(pendingRenderApps[i], generation);
            }

            if (end >= pendingRenderApps.Count)
            {
                CompleteTileRendering(generation, originalListCount, contentGeneration);
                return;
            }

            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                new Action(delegate { RenderTileBatch(generation, originalListCount, contentGeneration); }));
        }


        Border MakeCommonSectionHeader(string title, int count, string hint)
        {
            Border b = new Border();
            // 拖动排序改为复用现有磁贴原地换位后，不能再靠 RenderApps 重建分组。
            // 给标题一个稳定标识，原地重排时把同一个标题控件放回正确边界。
            b.Margin = new Thickness(2, renderedApps.Count == 0 ? Ui.S.Xs : Ui.S.Md, 2, Ui.S.Xs);
            b.Padding = new Thickness(2, 2, 2, Ui.S.Xs);
            b.BorderBrush = Ui.Line;
            b.BorderThickness = new Thickness(0, 0, 0, 1);
            b.Background = Brushes.Transparent;
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });
            TextBlock name = Ui.T(title + " " + count, 11.5, Ui.Fg, FontWeights.SemiBold);
            name.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(name, 0);
            row.Children.Add(name);
            TextBlock detail = Ui.T(hint, 10.5, Ui.Sub);
            detail.Margin = new Thickness(Ui.S.Sm, 0, Ui.S.Sm, 0);
            detail.VerticalAlignment = VerticalAlignment.Center;
            detail.TextTrimming = TextTrimming.CharacterEllipsis;
            detail.ToolTip = hint;
            Grid.SetColumn(detail, 1);
            row.Children.Add(detail);
            b.Child = row;
            AutomationProperties.SetName(b, title + "，" + count + " 项。" + hint);
            return b;
        }

        bool CommonManualSort()
        {
            List<string> order;
            return customOrders.TryGetValue("常用", out order) && order != null && order.Count > 0;
        }

        Border MakeCommonListHeader(int count)
        {
            string sortMode = EffectiveCommonSortMode();
            string mode = CommonManualSort() ? "手动排序" : (sortMode == "smart" ? "自动排序" : CommonSortLabel(sortMode));
            int pins = CommonApps().FindAll(IsCommonPinned).Count;
            int days = EffectiveCommonRetentionDays();
            string expire = days <= 0 ? "不限时间" : days + " 天保留";
            string hint = pins > 0
                ? mode + " · 固定 " + pins + " 项优先 · " + expire
                : mode + " · 面板启动记录 · " + (days <= 0 ? "不限时间" : days + " 天未用退出本页");
            Border header = MakeCommonSectionHeader(pins > 0 ? "已固定" : "常用", pins > 0 ? pins : count, hint);
            header.Tag = TileSectionCommonTag;
            AttachCommonSortControls(header.Child as Grid);
            return header;
        }

        void UpdateCommonListHeader()
        {
            if (!showingCommon || tilePanel == null) return;
            for (int i = 0; i < tilePanel.Children.Count; i++)
            {
                Border header = tilePanel.Children[i] as Border;
                if (header == null || !Equals(header.Tag, TileSectionCommonTag)) continue;
                tilePanel.Children.RemoveAt(i);
                tilePanel.Children.Insert(i, MakeCommonListHeader(renderedApps.Count));
                break;
            }
        }

        void RestoreCommonAutoSort()
        {
            if (current != "常用" || !CommonManualSort()) return;
            CancelTileDrag();
            customOrders.Remove("常用");
            SaveCustomOrders();
            if (!TryRefreshCurrentTilesInPlace()) RenderApps();
            ShowToast("已恢复自动排序，启动记录已保留");
        }

        internal void TestRestoreCommonAutoSort() { RestoreCommonAutoSort(); }
        internal void TestRecordAppUsage(string path) { RecordAppUsage(path); }
        internal void TestDismissCommon(string path) { DismissRecentCommon(FindAppByPath(path)); }
        internal void TestExpireCommon(string path)
        {
            AppItem item = FindAppByPath(path);
            if (item != null) item.LastUsed = DateTime.UtcNow.Ticks - UsageStore.RecentWindowTicks;
            RenderAppsIfNeeded();
        }

        DispatcherTimer commonExpiryTimer;
        void StartCommonExpiryTimer()
        {
            if (commonExpiryTimer != null) return;
            commonExpiryTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
            commonExpiryTimer.Interval = TimeSpan.FromSeconds(30);
            commonExpiryTimer.Tick += delegate
            {
                if (panelClosed || !IsVisible || Mouse.LeftButton == MouseButtonState.Pressed || dragSourceApp != null) return;
                RefreshNavCountsInPlace();
                if (current == "常用" && (searchBox == null || searchBox.Text.Length == 0)) RenderAppsIfNeeded();
            };
            commonExpiryTimer.Start();
        }


    }
}
