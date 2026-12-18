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
        void CompleteTileRendering(int generation, int originalListCount, int contentGeneration)
        {
            if (panelClosed || generation != tileRenderGeneration) return;
            if (current == "" && settings.CollapseAuxiliaryApps && pendingAuxiliaryCount > 0
                && pendingRenderApps != null && pendingRenderApps.Count == pendingActiveCount
                && renderedApps.Count == pendingActiveCount)
                tilePanel.Children.Add(MakeRoleSectionHeader(true, pendingAuxiliaryCount));
            tileRenderPending = false;

            if (pendingLowCount > 0 && pendingCollapseLow)
                tilePanel.Children.Add(MakeLowValueCollapsedRow(pendingLowCount));

            // 空状态：只在统一搜索结果列表也没有内容时才显示。
            bool hasSystemResults = searchResultPanel != null
                && searchResultPanel.Visibility == Visibility.Visible
                && searchResultPanel.Children.Count > 0;

            if (originalListCount == 0 && !(pendingQuery.Length > 0 && hasSystemResults))
            {
                string tip, sub, glyph;
                if (pendingQuery.Length > 0)
                {
                    glyph = "\uE721";                                   // 放大镜
                    tip = "没有找到「" + pendingQuery + "」";
                    sub = "换个说法试试，或者用拼音首字母（如 wx → 微信）";
                }
                else if (current == "常用")
                {
                    // 这个分支实际上到不了（「常用」为空时上面已自动切到「全部」），
                    // 但保留它作为防御：万一将来逻辑变化，也不会显示空白页。
                    glyph = "\uE735";                                   // 星标
                    tip = "还没有常用应用";
                    sub = "从面板启动几次，常用的会自动出现在这里";
                }
                else
                {
                    glyph = "\uE7C3";                                   // 页面
                    tip = "没有可显示的应用";
                    sub = "右下角「重新扫描应用」可以重新识别";
                }

                StackPanel empty = new StackPanel();
                empty.HorizontalAlignment = HorizontalAlignment.Left;
                empty.Margin = new Thickness(Ui.S.Xl, Ui.S.Xl + Ui.S.Sm, 0, 0);

                TextBlock ico = new TextBlock();
                ico.Text = glyph;
                ico.FontFamily = Ui.Mdl;
                ico.FontSize = 22;
                ico.Foreground = Ui.Sub;
                ico.Opacity = 0.55;      // 压低存在感：是装饰，不是内容
                ico.HorizontalAlignment = HorizontalAlignment.Left;
                empty.Children.Add(ico);

                TextBlock main = Ui.T(tip, 13.5, Ui.Fg, FontWeights.SemiBold);
                main.Margin = new Thickness(0, Ui.S.Sm, 0, 0);
                empty.Children.Add(main);

                TextBlock hint = Ui.T(sub, 12, Ui.Sub);
                hint.Margin = new Thickness(0, Ui.S.Xs, 0, 0);
                hint.TextWrapping = TextWrapping.Wrap;
                hint.MaxWidth = 320;
                empty.Children.Add(hint);

                tilePanel.Children.Add(empty);
            }

            RefreshFooterCount(pendingSearching);

            // 守卫：映射表必须与 renderedApps 等长。失败只记日志、不抛 ——
            // 渲染出问题不该让面板崩掉，但要让日志里能查到。
            if (renderedTiles.Count != renderedApps.Count)
                Ui.Log("磁贴映射不一致: tiles=" + renderedTiles.Count + " apps=" + renderedApps.Count);

            // 内容重建完再恢复滚动位置（放在最后，确保布局已经反映了新的磁贴集合）
            RestoreScrollOffset();
            pendingRenderApps = null;
            MarkFirstContentReady(contentGeneration);
        }


        /// <summary>刷新底部计数与两个可点击入口，不触碰磁贴或其它界面结构。</summary>
        void RefreshFooterCount(bool searching)
        {
            UpdateEntryGroupBanner();
            if (footerCount == null || catalog == null || current == SoftwareCategory || IsDeskTab(current)) return;
            footerCount.ToolTip = null;

            int visible = VisibleAppCount();
            if (searching)
            {
                int n = searchResults != null ? searchResults.ShownCount : 0;
                footerCount.Text = n > 0 ? "找到 " + n + " 条结果" : "搜索中…";
                return;
            }

            int hiddenCount = HiddenSnapshot().Count;
            int lowCount = CountLowValueVisible();
            footerCount.Inlines.Clear();

            HashSet<string> applicationGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (AppItem app in catalog.Apps) if (app != null && !app.Hidden && !app.ExcludedEntry && app.Role != AppRole.Computer) applicationGroups.Add(LaunchEntries.Group(app));
            Run head = new Run("共 " + applicationGroups.Count + " 个应用 / " + visible + " 个入口");
            head.Foreground = Ui.Sub;
            footerCount.Inlines.Add(head);

            if (hiddenCount > 0)
            {
                Run sep = new Run("，");
                sep.Foreground = Ui.Sub;
                footerCount.Inlines.Add(sep);

                Hyperlink link = new Hyperlink();
                link.Focusable = true;
                link.Inlines.Add(new Run("已隐藏 " + hiddenCount + " 个"));
                link.Foreground = Ui.AccentText;
                link.TextDecorations = TextDecorations.Underline;
                link.Cursor = System.Windows.Input.Cursors.Hand;
                link.ToolTip = "点击查看并恢复已隐藏的应用";
                AutomationProperties.SetName(link, "查看已隐藏的应用");
                AutomationProperties.SetHelpText(link, "打开隐藏管理，不启动应用");
                link.Click += delegate
                {
                    try { ShowHiddenItems(); }
                    catch (Exception ex) { Ui.LogError(ex, "打开整理与隐藏窗口"); }
                };
                footerCount.Inlines.Add(link);
            }

            if (lowCount > 0)
            {
                Run sep = new Run(hiddenCount > 0 ? "，" : "，其中 ");
                sep.Foreground = Ui.Sub;
                footerCount.Inlines.Add(sep);

                Hyperlink lowLink = new Hyperlink();
                lowLink.Focusable = true;
                lowLink.Inlines.Add(new Run(lowCount + " 个低价值"));
                lowLink.Foreground = Ui.AccentText;
                lowLink.TextDecorations = TextDecorations.Underline;
                lowLink.Cursor = System.Windows.Input.Cursors.Hand;
                lowLink.ToolTip = "点击查看低价值清单，可批量取消标记";
                AutomationProperties.SetName(lowLink, "查看低价值应用");
                AutomationProperties.SetHelpText(lowLink, "打开低价值清单，不启动应用");
                lowLink.Click += delegate
                {
                    try { ShowLowValueList(); }
                    catch (Exception ex) { Ui.LogError(ex, "打开低价值清单"); }
                };
                footerCount.Inlines.Add(lowLink);
            }
            List<AppItem> reviews = catalog.Apps.FindAll(a => !string.IsNullOrEmpty(a.ReviewNotice));
            if (reviews.Count > 0)
            {
                footerCount.Inlines.Add(new Run("，"));
                Hyperlink review = new Hyperlink(new Run(reviews.Count + " 项待核对")) { Foreground = Ui.AccentText, Focusable = true };
                AutomationProperties.SetName(review, "核对应用来源设置冲突");
                review.Click += delegate { LaunchEntryWindow.OpenReviews(baseDir, catalog.Apps, delegate { CatalogPreloader.Invalidate(); RefreshCatalogQuiet(); }); };
                footerCount.Inlines.Add(review);
            }
        }



        /// <summary>
        /// 建一块磁贴、放进 Children、并登记到映射表。
        ///
        /// **所有磁贴都必须走这里** —— 手动 Children.Add + renderedTiles.Add
        /// 两处一旦漏一处，索引映射就会错位（这正是要消灭的那类 bug）。
        /// </summary>
        void AddTileAt(AppItem a, int generation)
        {
            Border tile = null;
            string poolKey = a == null || string.IsNullOrEmpty(a.Path) ? "" : AppPaths.Normalize(a.Path);
            PooledTile pooled;
            if (poolKey.Length > 0 && tileControlPool.TryGetValue(poolKey, out pooled)
                && ReferenceEquals(pooled.App, a) && pooled.Tile != null && pooled.Tile.Parent == null)
            {
                tileControlPool.Remove(poolKey);
                tile = pooled.Tile;
                tile.Background = Brushes.Transparent;
                tile.BorderBrush = Brushes.Transparent;
                tile.BorderThickness = new Thickness(0);
                tile.Opacity = 1.0;
                UpdateTilePresentation(tile, a);
                if (pooled.IconBox != null && pooled.IconState != null)
                {
                    pooled.IconState.Generation = generation;
                    tileIconStates[pooled.IconBox] = pooled.IconState;
                    tileIconStatesByTile[tile] = pooled.IconState;
                }
            }
            else
            {
                tile = MakeTile(a, generation);
            }
            tilePanel.Children.Add(tile);
            // ★ 登记映射：tile 的下标 = 应用下标（与 Children 的位置无关）
            tileAppIndex[tile] = renderedTiles.Count;
            renderedTiles.Add(tile);
            // 只把已经存在对应 Border 的条目暴露给键盘、拖动与测试路径，
            // 因而分批期间也始终维持 tiles == apps 的不变式。
            renderedApps.Add(a);
            Grid box = FindTileIconBox(tile);
            TileIconState state;
            if (box != null && tileIconStates.TryGetValue(box, out state))
                tileIconStatesByTile[tile] = state;
            ScheduleViewportIconRefresh();
        }

        static Grid FindTileIconBox(Border tile)
        {
            try
            {
                StackPanel stack = tile == null ? null : tile.Child as StackPanel;
                if (stack == null) return null;
                foreach (UIElement child in stack.Children)
                {
                    Grid box = child as Grid;
                    if (box != null) return box;
                }
            }
            catch { }
            return null;
        }


        /// <summary>
        /// 用当前 Border/Image 控件协调「常用 / 全部」的最新列表。
        ///
        /// 右键操作通常只影响一个应用；全量 RenderApps 会销毁所有磁贴，造成
        /// 整页闪动、滚动/焦点丢失和重复图标请求。这里复用仍存在的磁贴，只为
        /// 真正新增的应用创建控件，并只移除已经不该显示的控件。
        /// </summary>
        bool TryRefreshCurrentTilesInPlace()
        {
            try
            {
                if (tilePanel == null || catalog == null) return false;
                if (tileRenderPending || pendingRenderApps != null) return false;
                if (renderedApps == null || renderedApps.Count != renderedTiles.Count) return false;
                if (searchBox != null && searchBox.Text.Trim().Length > 0) return false;

                bool common = current == "常用";
                if (!common && current != "") return false;
                if (!common && EffectiveAllSortMode() == "category" && !AllManualSort()) return false;

                List<AppItem> ordered = common ? CommonApps() : AllAppsSorted();
                // 「常用」为空时生产渲染会切回「全部」；这是页面切换，不属于
                // 单条磁贴更新，交回完整渲染路径处理。
                if (ordered.Count == 0 && common) return false;

                ApplyCustomOrder(ordered);
                if (common) RegroupCommonPins(ordered);
                if (!common) RegroupAllSections(ordered);

                bool collapseLow = !common && settings != null && settings.CollapseLowValue;
                List<AppItem> normalPart;
                List<AppItem> lowPart;
                if (common)
                {
                    normalPart = new List<AppItem>(ordered);
                    lowPart = new List<AppItem>();
                }
                else
                {
                    SplitLowValueSegment(ordered, collapseLow, out normalPart, out lowPart);
                }

                List<AppItem> desired = new List<AppItem>(normalPart);
                desired.AddRange(lowPart);
                int lowSectionCount = collapseLow
                    ? ordered.Count - normalPart.Count
                    : lowPart.Count;
                int auxiliaryCount = common ? 0 : normalPart.Count - CountActiveRole(normalPart);
                if (!common && settings.CollapseAuxiliaryApps)
                {
                    normalPart.RemoveAll(a => IsAuxiliaryRole(a));
                    desired = new List<AppItem>(normalPart);
                    desired.AddRange(lowPart);
                }

                Dictionary<AppItem, Border> oldTiles = new Dictionary<AppItem, Border>();
                for (int i = 0; i < renderedApps.Count; i++)
                {
                    AppItem app = renderedApps[i];
                    Border tile = renderedTiles[i];
                    if (app == null || tile == null || oldTiles.ContainsKey(app)) return false;
                    oldTiles[app] = tile;
                }

                List<Border> desiredTiles = new List<Border>();
                HashSet<Border> kept = new HashSet<Border>();
                foreach (AppItem app in desired)
                {
                    Border tile;
                    if (!oldTiles.TryGetValue(app, out tile))
                    {
                        tile = MakeTile(app, tileRenderGeneration);
                        Grid box = FindTileIconBox(tile);
                        TileIconState iconState;
                        if (box != null && tileIconStates.TryGetValue(box, out iconState))
                            tileIconStatesByTile[tile] = iconState;
                    }
                    UpdateTilePresentation(tile, app);
                    desiredTiles.Add(tile);
                    kept.Add(tile);
                }

                foreach (Border oldTile in renderedTiles)
                {
                    if (kept.Contains(oldTile)) continue;
                    TileIconState state;
                    if (tileIconStatesByTile.TryGetValue(oldTile, out state))
                    {
                        tileIconStatesByTile.Remove(oldTile);
                        if (state != null)
                        {
                            state.WantsImage = false;
                            if (state.Box != null) tileIconStates.Remove(state.Box);
                        }
                    }
                    if (ReferenceEquals(oldTile, selectedTile)) selectedTile = null;
                }

                double scrollBefore = contentScroll == null ? 0 : contentScroll.VerticalOffset;
                showingCommon = common;
                tilePanel.Children.Clear();

                int activeCount = common ? 0 : CountActiveRole(normalPart);
                int commonPinCount = common ? desired.FindAll(IsCommonPinned).Count : 0;
                if (common) tilePanel.Children.Add(MakeCommonListHeader(desiredTiles.Count));

                for (int i = 0; i < desiredTiles.Count; i++)
                {
                    if (common && commonPinCount > 0 && commonPinCount < desiredTiles.Count && i == commonPinCount)
                    {
                        Border recentHeader = MakeCommonSectionHeader("最近常用", desiredTiles.Count - commonPinCount,
                            CommonSortLabel(EffectiveCommonSortMode()) + " · " + (EffectiveCommonRetentionDays() <= 0 ? "不限时间" : EffectiveCommonRetentionDays() + " 天保留"));
                        recentHeader.Tag = TileSectionCommonRecentTag;
                        tilePanel.Children.Add(recentHeader);
                    }
                    if (!common && i == 0 && activeCount > 0)
                        tilePanel.Children.Add(MakeRoleSectionHeader(false, activeCount));
                    if (!common && i == activeCount && auxiliaryCount > 0)
                        tilePanel.Children.Add(MakeRoleSectionHeader(true, auxiliaryCount));
                    if (!common && !collapseLow && lowSectionCount > 0 && i == normalPart.Count)
                        tilePanel.Children.Add(MakeLowValueSectionHeader(lowSectionCount));
                    tilePanel.Children.Add(desiredTiles[i]);
                }
                if (!common && desiredTiles.Count == activeCount && auxiliaryCount > 0)
                    tilePanel.Children.Add(MakeRoleSectionHeader(true, auxiliaryCount));
                if (!common && collapseLow && lowSectionCount > 0)
                    tilePanel.Children.Add(MakeLowValueCollapsedRow(lowSectionCount));

                renderedApps = new List<AppItem>(desired);
                renderedTiles.Clear();
                renderedTiles.AddRange(desiredTiles);
                tileAppIndex.Clear();
                for (int i = 0; i < renderedTiles.Count; i++)
                    tileAppIndex[renderedTiles[i]] = i;

                selectedIndex = selectedTile == null ? -1 : renderedTiles.IndexOf(selectedTile);
                RefreshNavCountsInPlace();
                RefreshFooterCount(false);
                renderedSig = CurrentContentSig();
                tilePanel.InvalidateMeasure();
                if (contentScroll != null)
                {
                    contentScroll.UpdateLayout();
                    contentScroll.ScrollToVerticalOffset(scrollBefore);
                }
                ScheduleViewportIconRefresh();
                return true;
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "就地刷新应用磁贴");
                return false;
            }
        }


        void UpdateTilePresentation(Border tile, AppItem app)
        {
            if (tile == null) return;
            tile.ToolTip = TileToolTipOf(app);
            StackPanel labels = tile.Child as StackPanel;
            if (labels != null) foreach (UIElement child in labels.Children)
            {
                Border clipped = child as Border;
                TextBlock label = clipped == null ? child as TextBlock : clipped.Child as TextBlock;
                if (label != null && Equals(label.Tag, "app-name"))
                {
                    bool qualified = !string.IsNullOrEmpty(app.DisplayQualifier) || LaunchEntries.IsCustom(app);
                    label.Text = qualified ? app.Name : DisplayNameOf(app);
                    label.MaxHeight = qualified ? 15 : 30; if (clipped != null) clipped.MaxHeight = label.MaxHeight;
                }
                if (label != null && Equals(label.Tag, "entry-purpose"))
                { label.Text = LaunchEntries.IsCustom(app) ? app.EntryPurpose : app.DisplayQualifier; label.ToolTip = label.Text; label.Visibility = string.IsNullOrEmpty(label.Text) ? Visibility.Collapsed : Visibility.Visible; }
            }
            bool low = app != null && app.LowValue;
            tile.Opacity = low && !Ui.HasAutomaticPalette ? 0.45 : 1.0;
            Grid box = FindTileIconBox(tile);
            if (box != null) box.Opacity = low && Ui.HasAutomaticPalette ? 0.45 : 1.0;
            UpdateCommonPinBadge(tile, app);
            UpdateCompanionBadge(tile, app);
        }

        void UpdateCompanionBadge(Border tile, AppItem app)
        {
            Grid box = FindTileIconBox(tile); if (box == null) return;
            Button badge = null;
            foreach (UIElement child in box.Children) if (child is Button && Equals(((Button)child).Tag, "companion-entry")) badge = (Button)child;
            if (badge == null)
            {
                badge = new Button { Content = Ui.T("+", 14, Ui.Fg, FontWeights.SemiBold), Tag = "companion-entry", Width = 24, Height = 24,
                    Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, -10, -4),
                    Background = Ui.SearchBg, Foreground = Ui.Fg, BorderBrush = Ui.Line, BorderThickness = new Thickness(1), Template = UiButtons.Template(Ui.R.Sm),
                    ToolTip = "发现可能的汉化启动程序：点击填写并核对，尚未确认用途、兼容性或安全；不会自动运行" };
                AutomationProperties.SetName(badge, "发现配套入口，核对后添加到面板");
                badge.Click += delegate { LaunchEntryWindow.Open(baseDir, app, delegate { CatalogPreloader.Invalidate(); RefreshCatalogQuiet(); }, catalog.Apps, LaunchEntryOpenIntent.Companion); };
                box.Children.Add(badge);
            }
            badge.Visibility = app.HasCompanionCandidate && !LaunchEntries.IsCustom(app) ? Visibility.Visible : Visibility.Collapsed;
        }

        const string CommonPinBadgeTag = "common-pin-badge";
        void UpdateCommonPinBadge(Border tile, AppItem app)
        {
            Grid box = FindTileIconBox(tile);
            if (box == null) return;
            FrameworkElement badge = null;
            foreach (UIElement child in box.Children)
            {
                FrameworkElement element = child as FrameworkElement;
                if (element != null && Equals(element.Tag, CommonPinBadgeTag)) { badge = element; break; }
            }
            bool pinned = showingCommon && IsCommonPinned(app);
            if (pinned && badge == null)
            {
                // Reuse the panel's Windows icon font and fixed overlay slot.
                badge = new TextBlock
                {
                    Text = "\uE718", FontFamily = Ui.Mdl, TextAlignment = TextAlignment.Center,
                    Tag = CommonPinBadgeTag, FontSize = 12, Width = 14, Height = 14,
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, -3, -7, 0), IsHitTestVisible = false, Focusable = false
                };
                box.Children.Add(badge);
            }
            if (badge != null)
            {
                badge.Visibility = pinned ? Visibility.Visible : Visibility.Collapsed;
                ((TextBlock)badge).Foreground = Ui.Fg;
            }
            tile.ToolTip = TileToolTipOf(app) + (pinned ? "\n已固定到常用" : "");
            AutomationProperties.SetName(tile, DisplayNameOf(app) + (pinned ? "，已固定到常用" : ""));
        }


    }
}
