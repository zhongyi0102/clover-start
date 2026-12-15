using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Web.Script.Serialization;

namespace Clover
{
    /// <summary>数据层：目录/配置的加载与保存、刷新、对外接口（供 TriggerWindow 与 AppWatcher 调用）。</summary>
    partial class PanelWindow
    {
        /// <summary>测试用：直接施加一组可见/全屏/电池策略。</summary>
        internal void TestApplyVideoPolicy(bool visible, bool fullscreen, bool battery)
        {
            try { if (videoBackdrop != null) videoBackdrop.ApplyPolicy(visible, fullscreen, battery); }
            catch { }
        }
        /// <summary>测试用：当前视频背景源路径。</summary>
        internal string TestVideoBackdropPath()
        {
            try { return videoBackdrop == null ? null : videoBackdrop.CurrentPathForTest; }
            catch { return null; }
        }
        /// <summary>隐藏项数量（供右键菜单显示）。</summary>
        public int HiddenCount()
        {
            try { return catalog == null ? 0 : catalog.HiddenItems().Count; }
            catch { return 0; }
        }

        /// <summary>
        /// 当前浏览的分类（对外只读）。
        /// 供验收测试断言「重启后是否停在有效分类」，避免那条边界再次悄悄坏掉。
        /// </summary>
        public string CurrentCategory()
        {
            return current;
        }

        /// <summary>当前磁贴区的滚动偏移（验收测试用；-1 表示取不到）。</summary>
        public double CurrentScrollOffset()
        {
            try { return contentScroll == null ? -1 : contentScroll.VerticalOffset; }
            catch { return -1; }
        }

        /// <summary>已记录滚动位置的分类数（验收测试用）。</summary>
        public int ScrollMemoryCount()
        {
            try { return scrollOffsets.Count; }
            catch { return -1; }
        }

        /// <summary>某个分类是否已有记录的滚动位置。</summary>
        public bool HasScrollMemory(string cat)
        {
            try { return cat != null && scrollOffsets.ContainsKey(cat); }
            catch { return false; }
        }

        /// <summary>供测试直接设置滚动偏移（模拟用户滚动）。</summary>
        public void ScrollToForTest(double offset)
        {
            try
            {
                if (contentScroll == null) return;
                StopSmoothScroll(false);
                contentScroll.UpdateLayout();
                contentScroll.ScrollToVerticalOffset(offset);
                contentScroll.UpdateLayout();
                scrollOffsets[current] = contentScroll.VerticalOffset;
            }
            catch { }
        }

        /// <summary>验收用：走与真实滚轮相同的平滑滚动入口并返回目标偏移。</summary>
        internal double TestSmoothWheel(int delta)
        {
            try
            {
                if (contentScroll == null) return -1;
                StartSmoothWheelScroll(delta);
                return smoothScrollTarget;
            }
            catch { return -1; }
        }

        internal bool TestSmoothScrollActive()
        {
            return smoothScrollActive;
        }

        /// <summary>
        /// 供测试切换分类（绕开鼠标点击）。
        ///
        /// 为什么不走真实点击：合成鼠标事件会让面板失焦，触发已存在的
        /// "点击面板外自动收起"，测试就断在中间了。这里直接走切换逻辑，
        /// 覆盖的是滚动记忆本身。
        /// </summary>
        public void SwitchCategoryForTest(string cat)
        {
            try
            {
                SaveScrollOffset();
                current = cat;
                SaveLastCategory();
                RebuildNav();
                RenderApps();
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "测试切换分类");
            }
        }

        /// <summary>
        /// 一键隐藏一整类（如「系统工具」45 个）。
        ///
        /// ── 先预览再执行 ──
        ///
        /// 改造点：以前是直接执行，用户看到面板突然少一大片才知道发生了什么。
        /// 现在先弹「将隐藏 N 个应用」（可展开清单），确认后才动手。
        /// 预览框默认焦点在「取消」，回车不会误触。
        ///
        /// ── 例外名单 ──
        ///
        /// 已在 `batchExceptions` 里的应用**不计入、不显示** ——
        /// 用户明确表示过"这个我要留着"，再列进"将隐藏"清单只会让人困惑。
        ///
        /// 返回实际隐藏的数量。
        /// </summary>
        public int HideCategory(string category)
        {
            try
            {
                if (string.IsNullOrEmpty(category)) return 0;
                if (hiddenApps == null) hiddenApps = HiddenApps.Load(baseDir);

                // ---- 1. 收集候选（排除例外名单）----
                List<AppItem> targets = new List<AppItem>();
                foreach (AppItem a in catalog.Apps)
                {
                    if (a == null) continue;
                    if (a.Hidden || a.Category != category) continue;
                    if (string.IsNullOrEmpty(a.Path)) continue;

                    // ★ 例外名单里的不隐藏、不显示
                    if (hiddenApps.IsException(a.Path)) continue;

                    targets.Add(a);
                }

                if (targets.Count == 0)
                {
                    MessageBox.Show(this,
                        "「" + category + "」里没有可隐藏的应用。"
                        + "\r\n\r\n（全部都在例外名单里，或已经隐藏了）",
                        AppBrand.Text("四叶草 · 批量隐藏"),
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return 0;
                }

                // ---- 2. 预览确认 ----
                BatchHidePreviewDialog dlg = new BatchHidePreviewDialog(this, category, targets);
                if (!dlg.ShowDialog()) return 0;   // 用户取消

                // ---- 3. 执行 ----
                HideReason reason = HideReason.Batch(category);
                int n = 0;
                foreach (AppItem a in targets)
                {
                    if (hiddenApps.Hide(a.Path, reason))
                    {
                        a.Hidden = true;
                        n++;
                    }
                }

                if (n > 0)
                {
                    Ui.Log("隐藏分类: " + category + " (" + n + " 个)");
                    if (current == category) { current = ""; SaveLastCategory(); }
                    RefreshHiddenDisplay();
                }
                return n;
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "隐藏分类");
                return 0;
            }
        }

        /// <summary>恢复全部，保留用户明确恢复的批量 / 建议隐藏例外。</summary>
        public int UnhideAll()
        {
            return RestoreAllHidden();
        }

        // ========== 「已隐藏的应用」页面需要的接口 ==========

        void RefreshHiddenDisplay()
        {
            RefreshNavCountsInPlace();
            if (softwareView != null) softwareView.CatalogChanged();
            // 保留软件管理与桌面收纳的浏览状态。
            if (IsDeskTab(current) || current == SoftwareCategory) { renderedSig = ""; return; }
            if (searchBox != null && searchBox.Text.Trim().Length > 0)
            { if (IsVisible && !panelClosed && searchResults != null) searchResults.Search(searchBox.Text.Trim()); renderedSig = ""; return; }
            if (!TryRefreshCurrentTilesInPlace()) RenderApps();
        }

        internal List<AppHideSuggestion> HideSuggestionSnapshot()
        {
            if (hiddenApps == null) hiddenApps = HiddenApps.Load(baseDir);
            return AppHideSuggestions.Build(catalog == null ? null : catalog.Apps, settings, hiddenApps);
        }

        internal int ApplyHideSuggestions(List<AppHideChoice> choices)
        {
            if (hiddenApps == null) hiddenApps = HiddenApps.Load(baseDir);
            int count = AppHideSuggestions.Apply(catalog == null ? null : catalog.Apps, settings, hiddenApps, choices);
            if (count > 0)
            {
                RefreshHiddenDisplay();
                Ui.Log("确认建议隐藏: " + count + " 个");
            }
            return count;
        }

        internal void ShowHideSuggestions(Window owner)
        {
            try
            {
                SuggestedHideDialog preview = new SuggestedHideDialog(owner ?? this, HideSuggestionSnapshot());
                if (preview.ShowDialog()) ApplyHideSuggestions(preview.Choices());
            }
            catch (Exception ex) { Ui.LogError(ex, "建议隐藏预览"); }
        }

        /// <summary>隐藏应用快照（供弹窗显示）。</summary>
        internal List<AppItem> HiddenSnapshot()
        {
            try { return catalog == null ? new List<AppItem>() : catalog.Apps.FindAll(a => a.Hidden && !a.GroupedIntoParent); }
            catch { return new List<AppItem>(); }
        }

        /// <summary>取某应用的隐藏原因（没记录 → 手动隐藏）。</summary>
        internal HideReason ReasonOf(string appPath)
        {
            try
            {
                if (hiddenApps == null) hiddenApps = HiddenApps.Load(baseDir);
                AppItem computer = FindAppByPath(appPath);
                if (computer != null && computer.PanelSuppressed) return HideReason.Suggested("面板版本选择（文件仍保留）");
                if (computer != null && !hiddenApps.IsHidden(appPath))
                    foreach (string alias in computer.AliasPaths) if (hiddenApps.IsHidden(alias)) return hiddenApps.ReasonOf(alias);
                if (computer != null && !computer.Hidden && computer.Role == AppRole.Computer)
                    return HideReason.Computer();
                return hiddenApps.ReasonOf(appPath);
            }
            catch { return HideReason.Manual(); }
        }

        /// <summary>
        /// 恢复一个隐藏项。
        ///
        /// **例外名单写入时机**：原因是「批量 / 建议隐藏」时才写
        /// （`ShowWithException`）；手动隐藏的项走普通 `Show`，不写例外。
        /// </summary>
        internal bool RestoreHidden(AppItem a)
        {
            try
            {
                if (a == null || string.IsNullOrEmpty(a.Path)) return false;
                if (hiddenApps == null) hiddenApps = HiddenApps.Load(baseDir);

                if (!a.Hidden) return false;
                bool restoredVersion = a.PanelSuppressed;
                if (restoredVersion) PanelAppIdentity.ShowAll(baseDir, new List<AppItem> { a });

                HideReason r = hiddenApps.ReasonOf(a.Path);
                bool wasBatch = (r != null && r.RetainOnRestore);

                bool ok = wasBatch
                    ? hiddenApps.ShowWithException(a.Path)
                    : hiddenApps.Show(a.Path);
                foreach (string alias in a.AliasPaths)
                    if (hiddenApps.IsHidden(alias)) ok |= hiddenApps.ReasonOf(alias).RetainOnRestore ? hiddenApps.ShowWithException(alias) : hiddenApps.Show(alias);

                a.Hidden = false;

                Ui.Log("恢复隐藏项: " + a.Name + (wasBatch ? "（已加入保留例外）" : ""));

                RefreshHiddenDisplay();
                return ok || restoredVersion;
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "恢复隐藏项");
                return false;
            }
        }

        /// <summary>恢复全部隐藏项（不清例外名单）。</summary>
        internal int RestoreAllHidden()
        {
            try
            {
                if (hiddenApps == null) hiddenApps = HiddenApps.Load(baseDir);

                // 只清 paths 和 reasons，保留 batchExceptions
                List<string> all = hiddenApps.Snapshot();
                int n = 0;
                foreach (string p in all)
                {
                    bool changed = hiddenApps.ReasonOf(p).RetainOnRestore
                        ? hiddenApps.ShowWithException(p) : hiddenApps.Show(p);
                    if (changed) n++;
                }

                if (catalog != null)
                {
                    List<AppItem> versions = catalog.Apps.FindAll(a => a.PanelSuppressed);
                    if (versions.Count > 0) { PanelAppIdentity.ShowAll(baseDir, versions); n += versions.Count; }
                    foreach (AppItem a in catalog.Apps)
                    {
                        a.Hidden = false;
                    }
                }

                Ui.Log("恢复全部隐藏项: " + n + " 个（例外名单保留）");
                RefreshHiddenDisplay();
                return n;
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "恢复全部隐藏项");
                return 0;
            }
        }

        /// <summary>例外名单快照。</summary>
        internal List<string> BatchExceptionSnapshot()
        {
            try
            {
                if (hiddenApps == null) hiddenApps = HiddenApps.Load(baseDir);
                return hiddenApps.ExceptionSnapshot();
            }
            catch { return new List<string>(); }
        }

        /// <summary>从例外名单移除（之后批量隐藏会重新包含它）。</summary>
        internal bool RemoveBatchException(string key)
        {
            try
            {
                if (hiddenApps == null) hiddenApps = HiddenApps.Load(baseDir);
                return hiddenApps.RemoveException(key);
            }
            catch { return false; }
        }

        /// <summary>
        /// 查看隐藏的项目（右键菜单用）。
        ///
        /// 分类标签只剩「常用」「全部」后，没有「隐藏的项目」页了 ——
        /// 改成弹一个对话框逐个恢复。
        ///
        /// 为什么不只留「取消隐藏全部」：用户误隐藏了一个常用软件时，
        /// 得先全部恢复、再重新隐藏其余的，很别扭。逐个恢复才是对的。
        /// </summary>
        public void ShowHiddenItems()
        {
            try
            {
                HandoffToWorkspace(delegate
                {
                    // 统一入口：打开「整理与隐藏」窗口并定位到标签二
                    OrganizeDialog dlg = new OrganizeDialog(
                        this, baseDir, settings, watcher, this,
                        null,
                        OrganizeDialog.Tab.Hidden);
                    dlg.Show();
                });
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "打开整理与隐藏窗口");
            }
        }

    }
}
