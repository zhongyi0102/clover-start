using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>
    /// 搜索结果列表（系统级搜索的界面部分）。
    ///
    /// 与磁贴区分开：结果还可能来自开始菜单或注册表，不一定有 AppItem。
    /// 因此使用独立列表，提供启动、打开所在位置和复制路径。
    ///
    /// 两级加载：目录中的应用从内存立即匹配；开始菜单与注册表从内存索引
    /// 在后台补充。图标也异步加载，首次冷建索引不会阻塞界面线程。
    ///
    /// 取消机制：每次输入新词就取消上一次的搜索，
    /// 避免连续打字累积成多个并发搜索。
    /// </summary>
    partial class SearchResultList
    {
        readonly StackPanel host;

        /// <summary>已显示的结果（用于去重与计数）。</summary>
        readonly HashSet<string> shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int resultCount;
        int generation;
        SearchQuerySession activeQuery;
        readonly object queryGate = new object();
        readonly HashSet<SearchQuerySession> queries = new HashSet<SearchQuerySession>();
        bool stopped;
        bool completed;
        string lastQuery = "";
        ContextMenu activeMenu;
        int selectionGeneration;
        readonly Dictionary<string, Border> rowsByKey = new Dictionary<string, Border>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<int, TextBlock> headersByRole = new Dictionary<int, TextBlock>();

        /// <summary>结果条数或完成状态变化时通知宿主更新底栏。</summary>
        public Action ResultsChanged;

        /// <summary>结果成功打开后通知宿主记录真实启动历史。</summary>
        public Action<string> ResultOpened;

        /// <summary>需要向宿主展示的状态提示（如剪贴板占用）。</summary>
        public Action<string> Notice;

        /// <summary>
        /// 当前已显示的结果条数（底部计数栏用）。
        ///
        /// 计数随结果追加而增长 —— 这正是期望行为：
        /// 用户看到"找到 N 条结果"在慢慢变大，知道搜索还在进行。
        /// </summary>
        public int ShownCount
        {
            get { return resultCount; }
        }

        public bool Completed { get { return completed; } }
        internal int PendingQueriesForTest { get { lock (queryGate) return queries.Count; } }

        /// <summary>立即撤掉过期结果；实际匹配仍由宿主防抖后执行。</summary>
        public void Invalidate()
        {
            Clear();
            completed = false;
            NotifyChanged();
        }

        bool IsCurrentResult(SearchResult result)
        {
            if (host == null || result == null) return false;
            foreach (UIElement child in host.Children)
            {
                Border row = child as Border;
                if (row != null && ReferenceEquals(row.Tag, result)) return true;
            }
            return false;
        }

        /// <summary>键盘操作当前搜索结果，不借用已隐藏的应用磁贴选择。</summary>
        internal bool HandleKey(Key key, bool inSearchBox)
        {
            if (host == null || (key != Key.Enter && key != Key.Up && key != Key.Down
                && key != Key.Home && key != Key.End && key != Key.Tab)) return false;
            if (inSearchBox && (key == Key.Home || key == Key.End)) return false;
            if (key == Key.Tab && (!inSearchBox || Keyboard.Modifiers != ModifierKeys.None)) return false;
            List<Border> rows = new List<Border>();
            foreach (UIElement child in host.Children)
            {
                Border row = child as Border;
                if (row != null && row.Tag is SearchResult) rows.Add(row);
            }
            int index = rows.FindIndex(row => row.IsKeyboardFocusWithin);
            if (key == Key.Tab)
            {
                if (rows.Count == 0) return false;
                rows[0].Focus();
                rows[0].BringIntoView();
                return true;
            }
            if (key == Key.Enter)
            {
                if (index < 0 && !inSearchBox) return false;
                if (rows.Count > 0)
                {
                    SearchResult target = (SearchResult)rows[Math.Max(0, index)].Tag;
                    ModifierKeys mods = Keyboard.Modifiers;
                    if (mods == (ModifierKeys.Control | ModifierKeys.Shift)) RunResultAsAdmin(target);
                    else if (mods == ModifierKeys.Control) OpenResultLocation(target);
                    else Open(target);
                }
                return true;
            }
            if (rows.Count == 0) return true;
            if (key == Key.Home) index = 0;
            else if (key == Key.End) index = rows.Count - 1;
            else if (index < 0) index = 0;
            else index = Math.Max(0, Math.Min(rows.Count - 1, index + (key == Key.Up ? -1 : 1)));
            rows[index].Focus();
            rows[index].BringIntoView();
            return true;
        }

        /// <summary>结果条数上限（界面上超过这个数也没人翻）。</summary>
        const int MaxDisplay = 60;

        public SearchResultList(StackPanel host)
        {
            this.host = host;
            if (host != null)
            {
                host.Background = Brushes.Transparent;
                host.Focusable = true;
            }
        }

        internal void ClearSelectionFromBackground()
        {
            selectionGeneration++;
            ContextMenu previous = activeMenu;
            activeMenu = null;
            if (previous != null) previous.IsOpen = false;
            if (host != null) host.Focus();
        }

        void OpenResultLocation(SearchResult r)
        {
            if (r == null || string.IsNullOrEmpty(r.Path)) return;
            string p = r.Path;
            if (p.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                string resolved = ShortcutResolver.Resolve(p);
                if (!string.IsNullOrEmpty(resolved)) p = resolved;
            }
            if (AppPaths.IsShellPath(p) || (!File.Exists(p) && !Directory.Exists(p)))
            {
                if (Notice != null) Notice("商店应用或无效路径无法打开文件位置");
                return;
            }
            try { Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + p + "\"") { UseShellExecute = true }); }
            catch (Exception ex) { Ui.LogError(ex, "搜索结果快捷键打开位置"); }
        }

        void RunResultAsAdmin(SearchResult r)
        {
            if (r == null || string.IsNullOrEmpty(r.Path)) return;
            string p = r.Path;
            if (AppPaths.IsShellPath(p) || (!File.Exists(p) && !Directory.Exists(p)))
            {
                if (Notice != null) Notice("此项不支持以管理员身份运行");
                return;
            }
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(p) { UseShellExecute = true, Verb = "runas" };
                Process.Start(psi);
                if (ResultOpened != null) ResultOpened(r.Path);
            }
            catch (System.ComponentModel.Win32Exception) { /* 用户取消 UAC */ }
            catch (Exception ex) { Ui.LogError(ex, "搜索结果管理员运行"); }
        }

        /// <summary>清空并取消正在进行的搜索。</summary>
        public void Clear()
        {
            try
            {
                CancelQuery();
                unchecked { generation++; }
                shown.Clear();
                resultCount = 0;
                completed = true;
                if (host != null) host.Children.Clear();
                if (activeMenu != null) activeMenu.IsOpen = false;
                rowsByKey.Clear(); headersByRole.Clear(); lastQuery = "";
                NotifyChanged();
            }
            catch { }
        }

        void CancelQuery()
        {
            if (activeQuery != null) activeQuery.Cancel();
            activeQuery = null;
        }

        internal void Shutdown()
        {
            stopped = true;
            Clear();
            SearchQuerySession[] pending;
            lock (queryGate) { pending = new List<SearchQuerySession>(queries).ToArray(); }
            Stopwatch deadline = Stopwatch.StartNew();
            foreach (SearchQuerySession session in pending)
            {
                session.Cancel();
                session.Wait(Math.Max(0, 150 - (int)deadline.ElapsedMilliseconds));
            }
        }

        /// <summary>
        /// 应用清单（由 PanelWindow 注入）。
        ///
        /// 为什么要注入而不是直接读 Catalog：
        /// Catalog 每次 Load 都要解析 JSON，搜索是高频操作（每敲一个字），
        /// 不能每次都读盘。PanelWindow 已经持有内存中的 catalog，传进来即可。
        /// </summary>
        public Func<List<AppItem>> CatalogProvider;
        public Func<string, List<SearchResult>> PinnedFilesProvider;
        readonly HashSet<string> pendingEntryLaunches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly LaunchThrottle entryLaunchThrottle = new LaunchThrottle(2000);
        AppItem CatalogEntry(string path) { var apps = CatalogProvider == null ? null : CatalogProvider(); return apps == null ? null : apps.Find(a => a.Path == path); }
        string ActualPath(string path) { var app = CatalogEntry(path); return LaunchEntries.IsCustom(app) ? app.LaunchExecutable : path; }

        /// <summary>系统索引结果也可读取启动历史，避免只对目录结果个性化。</summary>
        public Func<string, int> UsageProvider;
        public Func<string, long> LastUsedProvider;
        public Func<SearchResult, bool> ResultAllowed;
        public Func<SearchResult, int> RoleProvider;
        public Action<SearchResult, AppRole> ClassificationChanged;
        public Func<SearchResult, Action> SoftwareDetailsAction;
        public Action<AppItem, AppEntryVariant> EntryVariantSelected;
        public Action<AppItem, AppEntryVariant> EntryVariantLaunched;
        public Action<string> BuiltInActionInvoked;

        /// <summary>
        /// 在已扫描的应用清单里匹配（支持中文/英文/全拼/首字母）。
        ///
        /// 与 SystemSearch 的分工：
        ///   · 这里搜的是"已经扫描进面板的 119 个应用" —— 带拼音支持
        ///   · SystemSearch 搜的是"系统里存在但可能没被扫进面板的程序"
        /// 两者互补，缺一不可。
        /// </summary>
        List<SearchResult> MatchCatalog(string query)
        {
            List<SearchResult> list = new List<SearchResult>();
            try
            {
                if (CatalogProvider == null) return list;
                List<AppItem> apps = CatalogProvider();
                if (apps == null) return list;

                foreach (AppItem a in apps)
                {
                    if (a == null || a.Hidden || a.ExcludedEntry || string.IsNullOrEmpty(a.Path)) continue;
                    if (!SearchRanking.Matches(LaunchEntries.Label(a), query) && !a.AliasNames.Exists(name => SearchRanking.Matches(name, query))) continue;

                    SearchResult r = new SearchResult();
                    r.Name = LaunchEntries.Label(a);
                    r.Path = a.Path;
                    r.IsFolder = false;
                    r.Source = LaunchEntries.IsCustom(a)
                        ? a.EntryPurpose
                        : (a.EntryVariants != null && a.EntryVariants.Count >= 2)
                            ? "默认：" + (string.IsNullOrEmpty(a.DefaultEntryLabel) ? "原版" : a.DefaultEntryLabel) + "（" + a.EntryVariants.Count + " 个入口）"
                            : "已安装";
                    r.Ext = LaunchEntries.IsCustom(a) ? ".exe" : Path.GetExtension(a.Path).ToLowerInvariant();
                    r.Usage = a.Usage;
                    r.LastUsed = a.LastUsed;
                    r.Pinned = false;
                    r.RoleRank = (int)a.Role;
                    list.Add(r);
                }

                SearchRanking.Sort(list, query);
            }
            catch { }
            return list;
        }

        /// <summary>
        /// 执行一次完整搜索。**必须在界面线程调用**。
        ///
        /// 两路职责（不是"完全统一"，是主 + 补充）：
        ///   · 主：MatchCatalog —— 已扫描进面板的应用清单，**支持拼音**
        ///     （`wx` / `weixin` → 微信），这是系统索引做不到的
        ///   · 补充：SystemSearch.Instant —— 查询预热后的开始菜单 + 注册表
        ///     App Paths / Uninstall 内存索引，能发现没被扫进清单的程序
        ///     （`notepad` / `7z` / `code` 这类只在注册表里的）
        ///
        /// **为什么两路都要**（实测数据）：
        ///   · 只有 MatchCatalog：`notepad` / `7z` 搜不到（0 条）
        ///   · 只有系统索引：`wx` / `weixin` 搜不到（0 条，无拼音）
        ///
        /// 补充结果**总是执行**（不因主搜索有结果就跳过）。返回后两路先
        /// 合并去重，再按匹配质量和用户习惯统一重排，最后应用 MaxDisplay。
        /// </summary>
        static SearchResult MatchLocalPath(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return null;
            string raw = query.Trim().Trim('"');
            if (raw.Length < 2) return null;
            bool looksLikePath = (raw.Length >= 2 && char.IsLetter(raw[0]) && raw[1] == ':')
                || raw.StartsWith("%", StringComparison.Ordinal);
            if (!looksLikePath) return null;
            try
            {
                string expanded = raw.IndexOf('%') >= 0 ? Environment.ExpandEnvironmentVariables(raw) : raw;
                expanded = expanded.Replace('/', '\\').Trim();
                if (expanded.Length < 2 || expanded.StartsWith("\\\\", StringComparison.Ordinal)) return null;
                if (expanded.Length == 2 && char.IsLetter(expanded[0]) && expanded[1] == ':') expanded += "\\";
                string full = Path.GetFullPath(expanded);
                bool isDir = Directory.Exists(full);
                bool isFile = !isDir && File.Exists(full);
                if (!isDir && !isFile) return null;
                return new SearchResult
                {
                    Name = full,
                    Path = full,
                    IsFolder = isDir,
                    Ext = isDir ? "" : Path.GetExtension(full).ToLowerInvariant(),
                    Source = isDir ? "本地文件夹" : "本地文件"
                };
            }
            catch { return null; }
        }

        public void Search(string query)
        {
            try
            {
                if (stopped) return;
                if (!string.Equals(lastQuery, query, StringComparison.Ordinal)) Clear();
                else { CancelQuery(); unchecked { generation++; } }
                lastQuery = query;
                if (host == null) return;
                if (string.IsNullOrWhiteSpace(query)) return;
                completed = false;
                int ownGeneration = generation;

                // ---- 第零级：已扫描的应用清单 ----
                //
                // ★ 这一步是必须的，不是优化：
                // 搜索时面板会把 tilePanel 设成 Collapsed（让位给搜索结果），
                // 而 SystemSearch.Instant 只搜"开始菜单 + 注册表"，
                // **不包含 catalog.Apps 里那 119 个已扫描应用**。
                // 结果是：拼音搜索（weixin / wx）在界面上永远搜不到微信 ——
                // 应用清单匹配到了，但磁贴被隐藏，搜索结果里又没有它。
                //
                // 探针实测 Pinyin.Matches("微信", "weixin") == true，
                // 所以匹配逻辑本身没问题，是数据源漏了这一档。
                List<SearchResult> ownMain = MatchCatalog(query);
                SearchResult directPath = MatchLocalPath(query);
                if (directPath != null) ownMain.Insert(0, directPath);
                if (PinnedFilesProvider != null)
                {
                    try
                    {
                        List<SearchResult> pinnedHits = PinnedFilesProvider(query);
                        if (pinnedHits != null && pinnedHits.Count > 0) ownMain.AddRange(pinnedHits);
                    }
                    catch { }
                }
                RenderMerged(ownMain, null, query, false);

                if (ownGeneration != generation || stopped) return;
                SearchQuerySession session = new SearchQuerySession();
                activeQuery = session;
                lock (queryGate) { queries.Add(session); }

                // ---- 第一级：系统补充（后台）----
                // 即使搜索索引尚未预热，首次递归开始菜单/读取注册表也不会占住 UI。
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        List<SearchResult> instant = SystemSearch.Instant(query, session.Token);
                        if (session.IsCanceled) return;
                        host.Dispatcher.BeginInvoke(new Action(delegate
                        {
                            if (stopped || session.IsCanceled || ownGeneration != generation) return;
                            DecorateUsage(instant);
                            RenderMerged(ownMain, instant, query, true);
                        }));
                    }
                    catch (OperationCanceledException) { }
                    catch { }
                    finally
                    {
                        session.Complete();
                        lock (queryGate) { queries.Remove(session); }
                    }
                });
                NotifyChanged();

            }

            catch (Exception ex)
            {
                Ui.LogError(ex, "搜索");
            }
        }

        /// <summary>
        /// 把统一排名后的结果渲染为列表，并做最后一道防御性去重。
        /// 来源不再切成大分组，否则一个精确注册表结果仍会被视觉上压到
        /// 模糊目录结果之后；来源改为每行的次要说明。
        /// </summary>
        void AppendBatch(List<SearchResult> batch)
        {
            try
            {
                if (host == null || batch == null) return;

                int previousRole = -1;
                List<UIElement> desired = new List<UIElement>();
                Dictionary<string, Border> nextRows = new Dictionary<string, Border>(StringComparer.OrdinalIgnoreCase);
                IInputElement focusBefore = Keyboard.FocusedElement;
                foreach (SearchResult r in batch)
                {
                    if (r == null) continue;
                    if (resultCount >= MaxDisplay) break;
                    if (!shown.Add(AppPaths.Normalize(r.Path))) continue;

                    if (previousRole != r.RoleRank)
                    {
                        TextBlock header;
                        if (!headersByRole.TryGetValue(r.RoleRank, out header))
                        {
                            header = Ui.T(r.RoleRank == 2 ? "电脑用的（仅搜索显示）" : r.RoleRank == 1 ? "低价值" : "用户用的",
                                11, Ui.Sub, FontWeights.SemiBold);
                            headersByRole[r.RoleRank] = header;
                        }
                        header.Margin = new Thickness(Ui.S.Xs, resultCount == 0 ? Ui.S.Xs : Ui.S.Md, 0, Ui.S.Xs);
                        desired.Add(header);
                        previousRole = r.RoleRank;
                    }
                    string rowKey = r.Path + "\n" + r.Name + "\n" + ResultDetail(r);
                    Border row;
                    if (!rowsByKey.TryGetValue(rowKey, out row)) row = MakeRow(r);
                    nextRows[rowKey] = row;
                    desired.Add(row);
                    resultCount++;
                }

                for (int i = host.Children.Count - 1; i >= 0; i--)
                    if (!desired.Contains(host.Children[i])) host.Children.RemoveAt(i);
                for (int i = 0; i < desired.Count; i++)
                {
                    int existing = host.Children.IndexOf(desired[i]);
                    if (existing == i) continue;
                    if (existing >= 0) host.Children.RemoveAt(existing);
                    host.Children.Insert(i, desired[i]);
                }
                rowsByKey.Clear();
                foreach (KeyValuePair<string, Border> pair in nextRows) rowsByKey[pair.Key] = pair.Value;
                UIElement focused = focusBefore as UIElement;
                if (focused != null && desired.Contains(focused) && !focused.IsKeyboardFocused) focused.Focus();

                NotifyChanged();
            }
            catch { }
        }

        void DecorateUsage(List<SearchResult> results)
        {
            if (results == null) return;
            foreach (SearchResult r in results)
            {
                if (r == null || string.IsNullOrEmpty(r.Path)) continue;
                try { if (UsageProvider != null) r.Usage = UsageProvider(r.Path); } catch { }
                try { if (LastUsedProvider != null) r.LastUsed = LastUsedProvider(r.Path); } catch { }
                r.Pinned = false; // 固定功能已取消，旧补充结果也不能带回固定优先级。
                try { if (RoleProvider != null) r.RoleRank = RoleProvider(r); } catch { }
            }
        }

        /// <summary>
        /// 后台来源返回后统一重排，而不是简单追加。这样精确匹配、固定项和常用项
        /// 不会因为来自注册表就永远排在一个较差的目录子串结果后面。
        /// </summary>
        void RenderMerged(List<SearchResult> main, List<SearchResult> extra,
            string query, bool final)
        {
            if (host == null) return;
            shown.Clear();
            resultCount = 0;

            // Catalog identity/aliases take precedence over a second system scan.
            // Do not hide a real independent entry merely because its label matches.
            var catalogApps = CatalogProvider == null ? null : CatalogProvider();
            if (extra != null && catalogApps != null)
            {
                var represented = AppDedup.RepresentedPaths(catalogApps);
                extra = extra.FindAll(result => result != null && !represented.Contains(AppPaths.Normalize(result.Path)));
            }
            if (ResultAllowed != null)
            {
                if (main != null) main = main.FindAll(result => result != null && ResultAllowed(result));
                if (extra != null) extra = extra.FindAll(result => result != null && ResultAllowed(result));
            }
            List<SearchResult> merged = SearchRanking.Merge(main, extra, query, MaxDisplay);
            AppendBatch(merged);
            if (final)
            {
                completed = true;
                if (resultCount == 0) ShowEmpty(query);
            }
            NotifyChanged();
        }

    }
}
