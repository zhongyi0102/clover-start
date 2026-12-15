using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;

namespace Clover
{
    sealed class MergedAppSource
    {
        internal readonly string Path, Name, Source, Reason;
        internal MergedAppSource(string path, string name, string source, string reason)
        { Path = path; Name = name; Source = source; Reason = reason; }
    }

    /// <summary>
    /// 去重：把「开始菜单 / 注册表 / 商店」三个来源的条目合并成一份不重复的应用列表。
    ///
    /// 自动入口按完整启动动作匹配，保留原始快捷方式和来源说明。
    /// 安装登记属于元数据，只有能核对到相同程序或安装时才并入。
    /// Windows 包独立于桌面版；普通 Shell 入口用应用标识或动作归并。
    /// </summary>
    static class AppDedup
    {
        internal const string SameAction = "启动目标和选项相同";
        internal const string SameShellAction = "Windows 标识或启动动作相同";
        internal const string SameExecutable = "安装登记与启动入口指向同一程序";
        internal const string ProxyEntry = "快捷方式经代理启动，图标和名称对应此安装";
        internal const string ArchitectureEntry = "同一安装的不同位数程序，采用开始菜单入口";
        internal const string SettingsEntry = "开始菜单打开设置，安装登记指向输入法引擎";
        internal const string LauncherEntry = "同一安装的启动器，采用开始菜单入口";

        /// <summary>去重统计。</summary>
        public class Stats
        {
            public int StartMenuCount;        // 开始菜单原始条目
            public int RegistryCount;         // 注册表可启动条目
            public int RegistryTotal;         // 注册表全部条目（含不可启动）
            public int StoreCount;            // 商店原始条目

            public int LnkResolved;           // 实际解析的 lnk 数（COM 调用）
            public int LnkCacheHits;          // 命中缓存的 lnk 数
            public int LnkFailed;             // 解析失败的 lnk 数

            public int MergedByPath;          // 因（真实）路径相同被合并
            public int KeptStoreSeparate;     // 商店应用保持独立
            public int SkippedStoreDuplicate; // 非真商店 AppsFolder 条目，Catalog 已有对应条目
            public int SkippedSameSourceDuplicate; // 开始菜单内同目标的非主快捷方式被丢弃
            public int DroppedNoName;         // 无名称被丢弃
            public int DroppedUnlaunchable;   // 不可启动被丢弃

            public int FinalCount;            // 最终应用数

            /// <summary>被合并的组（前 N 组，用于人工核对是否误合并）。</summary>
            public List<string> MergeSamples = new List<string>();

            /// <summary>没能用路径匹配、退回名称匹配的条目（供核对）。</summary>
            public List<string> PathUnresolvedSamples = new List<string>();

            public string Report()
            {
                return "去重: 开始菜单 " + StartMenuCount
                     + " + 注册表可启动 " + RegistryCount + "（总 " + RegistryTotal + "）"
                     + " + 商店 " + StoreCount
                     + " → 最终 " + FinalCount
                     + "\n      程序或安装归并 " + MergedByPath
                     + " | 商店独立 " + KeptStoreSeparate
                     + " | 非商店AppsFolder重复 " + SkippedStoreDuplicate
                     + " | 同源重复快捷方式 " + SkippedSameSourceDuplicate
                     + " | 丢弃无名称 " + DroppedNoName
                     + " | 丢弃不可启动 " + DroppedUnlaunchable
                     + "\n      lnk 解析: 实际 " + LnkResolved + " 次 / 缓存命中 " + LnkCacheHits
                     + " 次 / 失败 " + LnkFailed + " 次";
            }

            public string SampleReport(int max)
            {
                if (MergeSamples.Count == 0) return "（无合并）";
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                int n = Math.Min(max, MergeSamples.Count);
                for (int i = 0; i < n; i++) sb.AppendLine("    " + MergeSamples[i]);
                if (MergeSamples.Count > n)
                    sb.AppendLine("    …还有 " + (MergeSamples.Count - n) + " 组");
                return sb.ToString();
            }

            public string UnresolvedReport(int max)
            {
                if (PathUnresolvedSamples.Count == 0) return "（全部解析成功）";
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                int n = Math.Min(max, PathUnresolvedSamples.Count);
                for (int i = 0; i < n; i++) sb.AppendLine("    " + PathUnresolvedSamples[i]);
                if (PathUnresolvedSamples.Count > n)
                    sb.AppendLine("    …还有 " + (PathUnresolvedSamples.Count - n) + " 条");
                return sb.ToString();
            }
        }

        /// <summary>
        /// 合并三个来源。返回去重后的列表（已排序）。
        /// </summary>
        /// <param name="startMenu">开始菜单 + 便携（来自 apps.json）</param>
        /// <param name="registry">注册表条目（含不可启动的）</param>
        /// <param name="store">商店应用</param>
        public static List<AppItem> Merge(
            List<AppItem> startMenu,
            List<RegistryScanner.Entry> registry,
            List<StoreAppScanner.Entry> store,
            Stats stats,
            HashSet<string> registeredTargets = null,
            Func<string, bool> isHidden = null)
        {
            if (stats == null) stats = new Stats();

            List<AppItem> result = new List<AppItem>();
            var superseded = new HashSet<AppItem>();

            // 路径索引：归一化路径 → 结果列表里的下标
            Dictionary<string, int> byPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            // 名称索引：归一化名称 → 下标列表（一个名称可能对应多个不同程序）
            Dictionary<string, List<int>> byName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

            // ---------- 0. 开始菜单内「同目标的重复快捷方式」预过滤 ----------
            //
            // ── 实测 bug（用户截图）──
            //
            // 某安装器在开始菜单建了两份快捷方式：
            //   · Agent Orchestrator.lnk  → ...\agent-orchestrator.exe
            //   · Orchestrator.inc.lnk    → 同一个 exe
            // 名称不同、lnk 路径不同，但目标是**同一个 exe** —— 界面上
            // 同一个程序出现两条（「全部」「常用」页都有）。
            //
            // ── 为什么不直接「同目标就合并」──
            //
            // DedupTest 第 12 条固化过既有结论：Anaconda Prompt /
            // Command Prompt / Node.js command prompt 三个 lnk 都指向
            // cmd.exe，但它们是**不同用途的入口**，必须全部保留。
            // 无脑按目标合并会把它们吃掉两个。
            //
            // ── 「主快捷方式」规则（旧规则，现补完整动作来源归组）──
            //
            //   · 主快捷方式：条目名与目标 exe 文件名**归一化后一致**
            //     （Agent Orchestrator ↔ agent-orchestrator.exe → 一致）
            //   · 同目标组里**存在主快捷方式**时，只保留主快捷方式，
            //     其余视为安装器误建的重复入口，丢弃
            //   · 同目标组里**没有任何**主快捷方式（cmd.exe 三入口：
            //     名称都与 cmd 无关）→ 全部保留，行为与以前一致
            //
            // 2026-11-19: shared hosts stay separate; other equivalent automatic
            // shortcuts merge even without a basename match. The launch key also
            // includes arguments, nondefault cwd, show mode and elevation.
            if (startMenu != null && startMenu.Count > 1)
            {
                startMenu = FilterSameSourceDuplicates(startMenu, stats);
            }

            // ---------- 1. 开始菜单（含便携）作为基底 ----------
            if (startMenu != null)
            {
                foreach (AppItem a in startMenu)
                {
                    try
                    {
                        if (a == null || string.IsNullOrWhiteSpace(a.Name))
                        {
                            stats.DroppedNoName++;
                            continue;
                        }
                        stats.StartMenuCount++;
                        if (a.Source == AppPaths.SourceStartupFolder) continue;

                        // 开始菜单来源的标记（老数据可能没有 Source）
                        if (string.IsNullOrEmpty(a.Source))
                        {
                            a.Source = AppPaths.IsShellPath(a.Path)
                                ? AppPaths.SourceStore
                                : AppPaths.SourceStartMenu;
                        }

                        int idx = result.Count;
                        result.Add(a);
                        Index(byPath, byName, a, idx, stats);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("去重: 处理开始菜单条目失败 " + (a == null ? "(null)" : a.Name) + ": " + ex.Message);
                    }
                }
            }

            // ---------- 2. 注册表：合并进已有条目，或新增 ----------
            if (registry != null)
            {
                if (registeredTargets == null) registeredTargets = RegistrationTargets(registry);
                var shortcuts = result.Where(a => IsShortcut(a) && a.Launchable)
                    .Select(a => new { App = a, Target = LaunchEntries.Target(a) }).ToArray();
                foreach (RegistryScanner.Entry r in registry)
                {
                    try
                    {
                        if (r == null) continue;
                        stats.RegistryTotal++;

                        // 不可启动的不进界面列表（但数据留在 registry-apps.json）
                        if (!r.Launchable || string.IsNullOrWhiteSpace(r.LaunchPath))
                        {
                            stats.DroppedUnlaunchable++;
                            continue;
                        }
                        if (string.IsNullOrWhiteSpace(r.DisplayName))
                        {
                            stats.DroppedNoName++;
                            continue;
                        }
                        stats.RegistryCount++;

                        // 注册表给的就是真实 exe 路径，直接归一化
                        string normPath = AppPaths.Normalize(r.LaunchPath);

                        int hit;
                        var installation = shortcuts.Select(a => new { a.App, Reason = RegistrationReason(a.App, r, registeredTargets, a.Target) })
                            .Where(x => x.Reason != null).ToList();
                        bool foundPath = byPath.TryGetValue(normPath, out hit);
                        if (installation.Count != 0 && (!foundPath || result[hit].Source == AppPaths.SourcePortable || IsShortcut(result[hit])))
                        {
                            installation.Sort((left, right) =>
                            {
                                int exact = (right.Reason == SameExecutable).CompareTo(left.Reason == SameExecutable);
                                if (exact != 0) return exact;
                                int defaultAction = (ShortcutResolver.ResolveDedupKey(right.App.Path) == normPath)
                                    .CompareTo(ShortcutResolver.ResolveDedupKey(left.App.Path) == normPath);
                                return defaultAction != 0 ? defaultAction : CompareShortcuts(left.App, right.App, r.LaunchPath);
                            });
                            foreach (var existing in installation)
                            {
                                NoteInstallationTarget(existing.App, r);
                                MergeInto(existing.App, r, stats, existing.Reason);
                            }
                            var primary = installation[0];
                            RecordMerge(primary.App, r.LaunchPath, r.DisplayName, AppPaths.SourceRegistry, primary.Reason);
                            // A portable scan can find the same EXE as installation inventory.
                            // Neither record supplies an additional user selected action.
                            if (foundPath && result[hit].Source == AppPaths.SourcePortable)
                            {
                                RecordMerge(primary.App, result[hit].Path, result[hit].Name, AppPaths.SourcePortable, primary.Reason);
                                superseded.Add(result[hit]);
                                byPath[normPath] = result.IndexOf(primary.App);
                            }
                            else if (!foundPath) byPath[normPath] = result.IndexOf(primary.App);
                            stats.MergedByPath++;
                            continue;
                        }
                        if (foundPath && !LaunchEntries.IsCustom(result[hit]))
                        {
                            MergeInto(result[hit], r, stats, SameExecutable);
                            RecordMerge(result[hit], r.LaunchPath, r.DisplayName, AppPaths.SourceRegistry, SameExecutable);
                            stats.MergedByPath++;
                            continue;
                        }

                        // ---- 新增 ----
                        AppItem item = new AppItem();
                        item.Name = r.DisplayName;
                        item.Path = r.LaunchPath;
                        item.Source = AppPaths.SourceRegistry;
                        item.Version = r.Version ?? "";
                        item.Publisher = r.Publisher ?? "";
                        item.InstallDate = r.InstallDate ?? "";
                        item.InstallLocation = r.InstallLocation ?? "";
                        item.Launchable = true;

                        int ni = result.Count;
                        result.Add(item);
                        Index(byPath, byName, item, ni, stats);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("去重: 处理注册表条目失败 " + (r == null ? "(null)" : r.DisplayName) + ": " + ex.Message);
                    }
                }
            }

            // ---------- 3. shell:AppsFolder 条目 ----------
            //
            // **分两类处理，分类与去重分开**（用户明确要求）：
            //
            // A. 真商店应用（IsRealStore，AUMID 形如 <PackageFamilyName>!<AppId>）
            //    → 收录，Source = Store（界面加 ·商店 后缀）
            //    → 不跨来源合并：同名的商店版和安装版是两个不同的软件
            //
            // B. 非真商店（AUMID 不是包族名格式，如 Chrome / Microsoft.Office.EXCEL.EXE.15）
            //    → 它们其实是传统软件在 AppsFolder 里的入口，开始菜单/注册表多半已有
            //    → 按「名称归一化」或「目标路径」匹配已有条目：匹配上就跳过（避免重复）
            //    → 匹配不上才收录，Source = AppsFolder（界面**不加** ·商店 后缀）
            if (store != null)
            {
                var shortcutIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (StoreAppScanner.Entry s in store)
                {
                    try
                    {
                        if (s == null || string.IsNullOrWhiteSpace(s.DisplayName)) continue;
                        if (string.IsNullOrWhiteSpace(s.Aumid)) continue;

                        // ---- A. 真商店 ----
                        if (s.IsRealStore)
                        {
                            stats.StoreCount++;

                            AppItem item = new AppItem();
                            item.Name = s.DisplayName;
                            item.Path = s.LaunchPath;
                            item.Aumid = s.Aumid;
                            item.Source = AppPaths.SourceStore;
                            item.Launchable = true;

                            // 同 AUMID 已在结果里（apps.json 里已有该商店应用）→ 保留那条
                            string normPath = AppPaths.Normalize(item.Path);
                            int existing;
                            if (byPath.TryGetValue(normPath, out existing))
                            {
                                AppItem cand = result[existing];
                                if (cand != null && string.IsNullOrEmpty(cand.Aumid))
                                    cand.Aumid = item.Aumid;
                                stats.KeptStoreSeparate++;
                                continue;
                            }

                            int ni = result.Count;
                            result.Add(item);
                            byPath[normPath] = ni;
                            continue;
                        }

                        // ---- B. 非真商店：先查是否已有对应条目 ----
                        stats.StoreCount++;
                        int shellIndex;
                        if (byPath.TryGetValue(AppPaths.Normalize(s.LaunchPath), out shellIndex))
                        {
                            stats.SkippedStoreDuplicate++;
                            continue;
                        }
                        var sameEntry = FindLegacyShellAlias(result.Where(a => !superseded.Contains(a)), s, shortcutIds);
                        // A user may have hidden the English shortcut while leaving the
                        // localized Shell entry visible. Preserve both paths' choices.
                        bool shellHidden = isHidden != null && isHidden(s.LaunchPath);
                        if (sameEntry != null && (isHidden == null || isHidden(sameEntry.Path) == shellHidden
                            || SameValue(sameEntry.Name, s.DisplayName) || sameEntry.AliasNames.Exists(name => SameValue(name, s.DisplayName))))
                        {
                            if (!LocalExecutable(s.TargetPath ?? "") && string.IsNullOrEmpty(LaunchEntries.Target(sameEntry)))
                                sameEntry.Aumid = s.Aumid;
                            RecordMerge(sameEntry, s.LaunchPath, s.DisplayName, AppPaths.SourceAppsFolder, SameShellAction);
                            stats.SkippedStoreDuplicate++;
                            continue;
                        }
                        // Older caches have no target evidence. Retain their exact-name fallback
                        // without treating the name as a proven alias for user settings.
                        List<int> candidates;
                        if (sameEntry == null && !s.HasActionEvidence && byName.TryGetValue(NameMatch.Normalize(s.DisplayName), out candidates)
                            && candidates.Count(i => !superseded.Contains(result[i]) && !result[i].ExcludedEntry && !AppPaths.IsShellPath(result[i].Path)
                                && !LaunchEntries.IsCustom(result[i]) && SameValue(result[i].Name, s.DisplayName)
                                && (isHidden == null || isHidden(result[i].Path) == shellHidden)
                                && string.IsNullOrEmpty(GetShortcutAppId(result[i], shortcutIds))) == 1)
                        {
                            stats.SkippedStoreDuplicate++;
                            continue;
                        }

                        AppItem legacy = new AppItem();
                        legacy.Name = s.DisplayName;
                        legacy.Path = s.LaunchPath;
                        legacy.Aumid = s.Aumid;
                        legacy.Source = AppPaths.SourceAppsFolder;   // 不加 ·商店
                        legacy.Launchable = true;

                        int li = result.Count;
                        result.Add(legacy);
                        byPath[AppPaths.Normalize(legacy.Path)] = li;

                        string ln = NameMatch.Normalize(legacy.Name);
                        if (!string.IsNullOrEmpty(ln))
                        {
                            List<int> lst;
                            if (!byName.TryGetValue(ln, out lst))
                            {
                                lst = new List<int>();
                                byName[ln] = lst;
                            }
                            lst.Add(li);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("去重: 处理 AppsFolder 条目失败 " + (s == null ? "(null)" : s.DisplayName) + ": " + ex.Message);
                    }
                }
            }

            // ---------- 4. 稳定排序 ----------
            //
            // 按 名称拼音键 → 路径 排序。不依赖 Dictionary 枚举顺序，
            // 同样输入每次结果完全一致（用户要求"去重结果确定性"）。
            result.RemoveAll(superseded.Contains);
            result.Sort(delegate(AppItem a, AppItem b)
            {
                if (a == null) return b == null ? 0 : 1;
                if (b == null) return -1;
                int c = string.Compare(Pinyin.SortKey(a.Name), Pinyin.SortKey(b.Name), StringComparison.Ordinal);
                if (c != 0) return c;
                return string.Compare(a.Path ?? "", b.Path ?? "", StringComparison.OrdinalIgnoreCase);
            });

            // ---------- 5. 回填 lnk 解析统计 ----------
            //
            // ShortcutResolver 是全局的，这里把它的计数读进本次统计，
            // 方便报告"实际解析了多少次 / 命中缓存多少次"。
            try
            {
                stats.LnkResolved = ShortcutResolver.RealResolves;
                stats.LnkCacheHits = ShortcutResolver.CacheHits;
                stats.LnkFailed = stats.PathUnresolvedSamples.Count;
            }
            catch { }

            stats.FinalCount = result.Count;
            return result;
        }

        /// <summary>
        /// 开始菜单内「同目标重复快捷方式」过滤。
        ///
        /// 按完整启动动作归组，优先名称与EXE名一致的正式入口，再按
        /// 来源路径稳定选择；共享脚本宿主及明确自定义用途不参与。
        /// 不改变原始启动路径，其他扫描来源作为别名保留。
        /// </summary>
        static List<AppItem> FilterSameSourceDuplicates(List<AppItem> startMenu, Stats stats)
        {
            List<AppItem> kept = new List<AppItem>(startMenu.Count);
            try
            {
                // 组键 → 该组全部条目的下标（按原顺序）
                Dictionary<string, List<int>> groups = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < startMenu.Count; i++)
                {
                    AppItem a = startMenu[i];
                    if (a == null || !a.Launchable || string.IsNullOrWhiteSpace(a.Name) || LaunchEntries.IsCustom(a)) continue;
                    // 商店/shell 条目不参与（它们的去重在后面的 AppsFolder 段做）
                    if (a.Path != null && AppPaths.IsShellPath(a.Path)) continue;

                    string key = ShortcutResolver.ResolveDedupKey(a.Path);
                    if (string.IsNullOrEmpty(key)) continue;

                    List<int> g;
                    if (!groups.TryGetValue(key, out g))
                    {
                        g = new List<int>();
                        groups[key] = g;
                    }
                    g.Add(i);
                }

                // 需要丢弃的下标集合
                HashSet<int> drop = new HashSet<int>();

                foreach (KeyValuePair<string, List<int>> kv in groups)
                {
                    List<int> g = kv.Value;
                    if (g == null || g.Count < 2) continue;
                    if (IsSharedHost(kv.Key)) continue;

                    // 组内找主快捷方式：名称与 exe 名归一化后一致
                    string target = kv.Key.Split('\0')[0];
                    int primary = -1;
                    foreach (int i in g)
                    {
                        AppItem item = startMenu[i];
                        if (item.Source == AppPaths.SourceStartupFolder) continue;
                        if (primary < 0 || IsShortcut(item) && !IsShortcut(startMenu[primary])
                            || IsShortcut(item) == IsShortcut(startMenu[primary]) && CompareShortcuts(item, startMenu[primary], target) < 0) primary = i;
                    }
                    if (primary < 0) continue;
                    bool hasShortcut = IsShortcut(startMenu[primary]);

                    foreach (int i in g)
                    {
                        if (i != primary && (hasShortcut || startMenu[i].Source == AppPaths.SourceStartupFolder))
                        {
                            drop.Add(i);
                            AppItem keptApp = startMenu[primary], aliasApp = startMenu[i];
                            RecordMerge(keptApp, aliasApp.Path, aliasApp.Name, aliasApp.Source, SameAction);
                            foreach (string alias in aliasApp.AliasPaths) AddAlias(keptApp, alias);
                            foreach (string name in aliasApp.AliasNames) AddAliasName(keptApp, name);
                            keptApp.MergedSources.AddRange(aliasApp.MergedSources);
                        }
                    }
                }

                if (drop.Count == 0) return startMenu;

                for (int i = 0; i < startMenu.Count; i++)
                {
                    if (drop.Contains(i)) continue;
                    AppItem a = startMenu[i];
                    if (a == null) continue;
                    kept.Add(a);
                }

                if (stats != null)
                {
                    stats.SkippedSameSourceDuplicate = drop.Count;
                    foreach (int i in drop)
                    {
                        if (stats.MergeSamples.Count < 10)
                        {
                            AppItem a = startMenu[i];
                            // 找它所在组的保留项，方便人工核对
                            string key = (a != null && a.Path != null && !AppPaths.IsShellPath(a.Path))
                                ? ShortcutResolver.ResolveDedupKey(a.Path) : null;
                            int primary = -1;
                            List<int> grp;
                            if (!string.IsNullOrEmpty(key) && groups.TryGetValue(key, out grp))
                            {
                                foreach (int j in grp)
                                {
                                    if (!drop.Contains(j)) { primary = j; break; }
                                }
                            }
                            stats.MergeSamples.Add(string.Format("[同源重复] 丢弃「{0}」  (保留「{1}」，同一目标)",
                                Trim(a == null ? "" : a.Name, 28),
                                primary >= 0 ? Trim(startMenu[primary].Name, 28) : "?"));
                        }
                    }
                }

                Log.Info("去重: 开始菜单内同目标重复快捷方式丢弃 " + drop.Count + " 条");
                return kept;
            }
            catch (Exception ex)
            {
                // 过滤失败绝不能影响正常合并 —— 返回原列表
                Log.Warn("去重: 同源重复过滤失败（已跳过）: " + ex.Message);
                return startMenu;
            }
        }

        /// <summary>
        /// 从去重键（归一化目标路径）取 exe 文件名的归一化形式。
        ///
        /// 键是 AppPaths.Normalize 的产物（小写、展开路径），
        /// 这里取文件名、去扩展名，再用 NameMatch.Canonical 归一化，
        /// 与条目名比（Agent Orchestrator ↔ c:\...\agent-orchestrator.exe → agentorchestrator）。
        /// </summary>
        static string ExeNormOfKey(string dedupKey)
        {
            try
            {
                if (string.IsNullOrEmpty(dedupKey)) return null;
                int arguments = dedupKey.IndexOf('\0');
                if (arguments >= 0) dedupKey = dedupKey.Substring(0, arguments);
                string fn = System.IO.Path.GetFileName(dedupKey);
                if (string.IsNullOrEmpty(fn)) return null;
                return NameMatch.Canonical(System.IO.Path.GetFileNameWithoutExtension(fn));
            }
            catch { return null; }
        }

        internal static bool IsSharedHost(string key)
        {
            string name = ExeNormOfKey(key);
            return Array.IndexOf(new[] { "cmd", "powershell", "pwsh", "python", "pythonw", "rundll32", "wscript", "cscript", "mshta" }, name) >= 0;
        }

        static bool IsShortcut(AppItem app)
        { return app != null && (app.Path ?? "").EndsWith(".lnk", StringComparison.OrdinalIgnoreCase); }

        static readonly Regex AlternateLabel = new Regex(@"\s*[(（][^()（）]*[)）]\s*$", RegexOptions.CultureInvariant);

        static int CompareShortcuts(AppItem left, AppItem right, string target)
        {
            string stem = ExeNormOfKey(target);
            int first = ShortcutRank(left, stem), second = ShortcutRank(right, stem);
            int rank = first.CompareTo(second);
            return rank != 0 ? rank : string.Compare(left.Path, right.Path, StringComparison.OrdinalIgnoreCase);
        }

        static int ShortcutRank(AppItem app, string stem)
        {
            string name = (app.Name ?? "").Trim();
            return NameMatch.Canonical(name) == stem ? 0 : AlternateLabel.IsMatch(name) ? 2 : 1;
        }

        static readonly Regex ArchitectureSuffix = new Regex(@"(?:[ ._-]?(?:arm64|x64|x86|amd64|32bit|64bit|32|64))$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex ProxySuffix = new Regex(@"proxy$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex ProxyLabel = new Regex(@"\s*[(（][^()（）]*(?:代理|\bproxy\b)[^()（）]*[)）]\s*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Registration is inventory, not a second user action. A wrapper/core
        // association additionally needs a sibling Start/Launcher naming relation
        // and the same embedded signer certificate. This is grouping evidence,
        // NOT a security/trust certification or permission to execute the file.
        internal static bool MatchesRegistration(AppItem app, RegistryScanner.Entry registration)
        { return RegistrationReason(app, registration) != null; }

        internal static HashSet<string> RegistrationTargets(IEnumerable<RegistryScanner.Entry> records)
        {
            return new HashSet<string>(records.Where(r => r != null && r.Launchable && !string.IsNullOrWhiteSpace(r.LaunchPath))
                .Select(r => AppPaths.Normalize(r.LaunchPath)), StringComparer.OrdinalIgnoreCase);
        }

        internal static string RegistrationReason(AppItem app, RegistryScanner.Entry registration, HashSet<string> registeredTargets = null, string knownTarget = null)
        {
            if (app == null || registration == null || LaunchEntries.IsCustom(app) || !app.Launchable) return null;
            string target = knownTarget ?? LaunchEntries.Target(app), core = registration.LaunchPath;
            if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(core)) return null;
            string targetKey = AppPaths.Normalize(target), coreKey = AppPaths.Normalize(core);
            if (targetKey == coreKey)
                return !IsShortcut(app) || !IsSharedHost(targetKey) || ShortcutResolver.ResolveDedupKey(app.Path) == coreKey ? SameExecutable : null;
            if (registeredTargets != null && registeredTargets.Contains(targetKey)) return null;
            try
            {
                if (app.Source != AppPaths.SourceStartMenu || !IsShortcut(app)
                    || IsSharedHost(coreKey)) return null;
                string targetDirectory = AppPaths.Normalize(Path.GetDirectoryName(target));
                string installDirectory = AppPaths.Normalize(Path.GetDirectoryName(core));
                string stem = Path.GetFileNameWithoutExtension(core), wrapper = Path.GetFileNameWithoutExtension(target);
                if (targetDirectory != installDirectory)
                    return ProxyLabelMatches(app.Name, registration.DisplayName, registration.Version)
                        && LocalExecutable(core) && ProxyIconTarget(app.Path, target) == coreKey ? ProxyEntry : null;

                if (!LocalExecutable(target) || !LocalExecutable(core)) return null;

                if (string.Equals(wrapper, stem + "Start", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(wrapper, stem + "Launcher", StringComparison.OrdinalIgnoreCase))
                    return SameSigner(target, core) ? LauncherEntry : null;

                // Some input methods register an engine icon instead of a user launch command.
                // Verify the explicit settings action, sibling family, product and version before hiding it.
                const string serverSuffix = "_server";
                if (stem.EndsWith(serverSuffix, StringComparison.OrdinalIgnoreCase)
                    && SameValue(wrapper, stem.Substring(0, stem.Length - serverSuffix.Length) + "_update")
                    && SameValue(app.Name, registration.DisplayName))
                {
                    var link = ShortcutResolver.Read(app.Path);
                    var settings = FileVersionInfo.GetVersionInfo(target);
                    var engine = FileVersionInfo.GetVersionInfo(core);
                    return link != null && string.Equals(link.Arguments.Trim(), "-showsetting", StringComparison.Ordinal)
                        && SameValue(settings.ProductName, registration.DisplayName)
                        && SameValue(settings.CompanyName, engine.CompanyName)
                        && SameValue(ProductVersion(settings), ProductVersion(engine))
                        && SameValue(ProductVersion(engine), KnownVersion(registration.Version)) && SameSigner(target, core) ? SettingsEntry : null;
                }

                string left = ArchitectureSuffix.Replace(wrapper, ""), right = ArchitectureSuffix.Replace(stem, "");
                if (left.Length == 0 || !string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
                    || left == wrapper && right == stem || !SameSigner(target, core)) return null;
                var a = FileVersionInfo.GetVersionInfo(target);
                var b = FileVersionInfo.GetVersionInfo(core);
                return SameValue(a.ProductName, b.ProductName) && SameValue(a.CompanyName, b.CompanyName)
                    && SameValue(ProductVersion(a), ProductVersion(b)) ? ArchitectureEntry : null;
            }
            catch { return null; }
        }

        static bool LocalExecutable(string path)
        {
            return path.Length > 3 && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/')
                && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path);
        }

        static bool SameSigner(string left, string right)
        {
            using (var a = X509Certificate.CreateFromSignedFile(left))
            using (var b = X509Certificate.CreateFromSignedFile(right))
                return SameValue(a.GetCertHashString(), b.GetCertHashString());
        }

        static bool SameValue(string a, string b)
        { return !string.IsNullOrWhiteSpace(a) && string.Equals(a.Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase); }

        static string ProductVersion(FileVersionInfo info)
        { return KnownVersion(string.IsNullOrWhiteSpace(info.ProductVersion) ? info.FileVersion : info.ProductVersion); }

        internal static string KnownVersion(string value)
        {
            string version = (value ?? "").Trim();
            return Regex.IsMatch(version, @"\A0+(?:[.\s,]0+)*\z", RegexOptions.CultureInvariant) ? "" : version;
        }

        internal static string ProxyIconTarget(string path, string target)
        {
            // The icon path is a candidate, not ownership. Callers require a
            // matching installation registration and an independently matching label.
            if (string.IsNullOrEmpty(target) || !(path ?? "").EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return "";
            try
            {
                if (!ProxySuffix.IsMatch(Path.GetFileNameWithoutExtension(target)) || !LocalExecutable(target)) return "";
                var link = ShortcutResolver.Read(path);
                string icon = link == null ? "" : (link.IconLocation ?? "").Trim();
                int comma = icon.LastIndexOf(',');
                int index;
                if (comma >= 0 && int.TryParse(icon.Substring(comma + 1), out index)) icon = icon.Substring(0, comma);
                icon = Environment.ExpandEnvironmentVariables(icon.Trim().Trim('"'));
                if (!LocalExecutable(icon) || IsSharedHost(icon)
                    || AppPaths.Normalize(Path.GetDirectoryName(icon)) == AppPaths.Normalize(Path.GetDirectoryName(target))) return "";
                var metadata = FileVersionInfo.GetVersionInfo(target);
                return string.IsNullOrWhiteSpace(metadata.ProductName) && ProductVersion(metadata).Length == 0 ? AppPaths.Normalize(icon) : "";
            }
            catch { return ""; }
        }

        internal static bool ProxyLabelMatches(string name, string registeredName, string version)
        {
            registeredName = (registeredName ?? "").Trim();
            version = KnownVersion(version);
            if (version.Length > 0)
                registeredName = Regex.Replace(registeredName, @"\s+v?" + Regex.Escape(version) + "$", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            name = ProxyLabel.Replace(name ?? "", "").Trim();
            return name.Length > 0 && string.Equals(NameMatch.Fold(name), NameMatch.Fold(registeredName), StringComparison.Ordinal);
        }

        internal static void NoteInstallationTarget(AppItem app, RegistryScanner.Entry registration)
        {
            if (string.IsNullOrEmpty(app.InstallationTarget)) app.InstallationTarget = registration.LaunchPath;
            AddAliasName(app, registration.DisplayName);
        }

        static string GetShortcutAppId(AppItem app, Dictionary<string, string> shortcutIds)
        {
            if (!string.IsNullOrEmpty(app.Aumid)) return app.Aumid;
            if (!IsShortcut(app)) return null;
            string id;
            if (!shortcutIds.TryGetValue(app.Path, out id)) shortcutIds[app.Path] = id = StoreAppScanner.ReadShortcutAppId(app.Path);
            return id;
        }

        static AppItem FindLegacyShellAlias(IEnumerable<AppItem> apps, StoreAppScanner.Entry shell, Dictionary<string, string> shortcutIds)
        {
            string target = shell.TargetPath ?? "";
            bool hasFileTarget = LocalExecutable(target);
            string normalized = AppPaths.Normalize(target);
            AppItem byId = null, byAction = null;
            bool ambiguousId = false, ambiguousAction = false;
            foreach (var app in apps)
            {
                if (!app.Launchable || app.ExcludedEntry || AppPaths.IsShellPath(app.Path) || LaunchEntries.IsCustom(app)) continue;
                string resolved = LaunchEntries.Target(app);
                if (hasFileTarget && AppPaths.Normalize(resolved) != normalized) continue;
                if (!hasFileTarget && !string.IsNullOrEmpty(resolved) && (shell.HasActionEvidence || !SameValue(app.Name, shell.DisplayName))) continue;
                string id = GetShortcutAppId(app, shortcutIds);
                if (string.Equals(id, shell.Aumid, StringComparison.OrdinalIgnoreCase))
                {
                    var link = IsShortcut(app) ? ShortcutResolver.Read(app.Path) : null;
                    if (shell.HasActionEvidence && link != null && (!string.Equals(link.Arguments.Trim(), (shell.Arguments ?? "").Trim(), StringComparison.Ordinal)
                        || link.RunAs || link.WindowStyle != 1)) continue;
                    if (hasFileTarget && !string.IsNullOrWhiteSpace(shell.WorkingDirectory) && !string.Equals(ShortcutResolver.ResolveDedupKey(app.Path),
                        ShortcutResolver.ActionKey(target, shell.Arguments, shell.WorkingDirectory, 1, false), StringComparison.OrdinalIgnoreCase)) continue;
                    if (byId != null) ambiguousId = true;
                    byId = app;
                }
                else if (hasFileTarget && string.IsNullOrEmpty(id) && !IsSharedHost(normalized)
                    && string.Equals(ShortcutResolver.ResolveDedupKey(app.Path),
                        ShortcutResolver.ActionKey(target, shell.Arguments, shell.WorkingDirectory, 1, false), StringComparison.OrdinalIgnoreCase))
                {
                    if (byAction != null) ambiguousAction = true;
                    byAction = app;
                }
            }
            return ambiguousId ? null : byId ?? (ambiguousAction ? null : byAction);
        }

        /// <summary>
        /// 索引完整启动动作，旧版 AppsFolder 缓存另用名称索引。
        /// </summary>
        static void Index(Dictionary<string, int> byPath,
                          Dictionary<string, List<int>> byName,
                          AppItem a, int idx, Stats stats)
        {
            try
            {
                if (a == null || LaunchEntries.IsCustom(a)) return;

                // ---- 路径索引（用去重键）----
                string key = ShortcutResolver.ResolveDedupKey(a.Path);
                if (!string.IsNullOrEmpty(key))
                {
                    if (!byPath.ContainsKey(key)) byPath[key] = idx;
                    if (IsShortcut(a) && !IsSharedHost(key))
                    {
                        a.ScannedLaunchTarget = key.Split('\0')[0];
                        AddAliasName(a, Path.GetFileNameWithoutExtension(a.ScannedLaunchTarget));
                    }
                }
                else if (!string.IsNullOrEmpty(a.Path)
                         && a.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    // lnk 解析失败：记录样本，方便核对
                    if (stats != null && stats.PathUnresolvedSamples.Count < 10)
                        stats.PathUnresolvedSamples.Add(a.Name + "  (" + a.Path + ")");
                }

                // ---- 名称索引 ----
                string n = NameMatch.Normalize(a.Name);
                if (!string.IsNullOrEmpty(n))
                {
                    List<int> list;
                    if (!byName.TryGetValue(n, out list))
                    {
                        list = new List<int>();
                        byName[n] = list;
                    }
                    list.Add(idx);
                }
            }
            catch { }
        }

        static void AddAlias(AppItem app, string path, string name = null)
        {
            if (!string.IsNullOrWhiteSpace(path) && !string.Equals(app.Path, path, StringComparison.OrdinalIgnoreCase)
                && !app.AliasPaths.Exists(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase))) app.AliasPaths.Add(path);
            AddAliasName(app, name);
        }

        internal static void RecordMerge(AppItem app, string path, string name, string source, string reason, bool inheritState = true)
        {
            if (inheritState) AddAlias(app, path, name);
            else AddAliasName(app, name);
            if (!app.MergedSources.Exists(note => note.Source == source && SameValue(note.Path, path) && SameValue(note.Name, name)))
                app.MergedSources.Add(new MergedAppSource(path, name, source, reason));
        }

        internal static HashSet<string> RepresentedPaths(IEnumerable<AppItem> apps)
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (AppItem app in apps)
            {
                if (app == null) continue;
                paths.Add(AppPaths.Normalize(app.Path));
                paths.Add(AppPaths.Normalize(app.InstallationTarget));
                paths.Add(AppPaths.Normalize(app.ScannedLaunchTarget));
                foreach (var path in app.AliasPaths) paths.Add(AppPaths.Normalize(path));
                foreach (var source in app.MergedSources) paths.Add(AppPaths.Normalize(source.Path));
            }
            paths.Remove("");
            return paths;
        }

        static void AddAliasName(AppItem app, string name)
        {
            if (!string.IsNullOrWhiteSpace(name) && !SameValue(app.Name, name)
                && !app.AliasNames.Exists(existing => SameValue(existing, name))) app.AliasNames.Add(name);
        }

        /// <summary>
        /// 把注册表条目的补充信息合并进已有条目。
        ///
        /// 只补**空的**字段，不覆盖已有值 —— 开始菜单那条更接近用户认知。
        /// 启动路径也只在原条目不可启动时才替换。
        /// </summary>
        internal static void MergeInto(AppItem target, RegistryScanner.Entry r, Stats stats, string reason)
        {
            try
            {
                if (target == null || r == null) return;

                bool filled = false;

                if (KnownVersion(target.Version).Length == 0 && KnownVersion(r.Version).Length > 0)
                { target.Version = r.Version; filled = true; }
                if (string.IsNullOrEmpty(target.Publisher) && !string.IsNullOrEmpty(r.Publisher))
                { target.Publisher = r.Publisher; filled = true; }
                if (string.IsNullOrEmpty(target.InstallDate) && !string.IsNullOrEmpty(r.InstallDate))
                { target.InstallDate = r.InstallDate; filled = true; }
                if (string.IsNullOrEmpty(target.InstallLocation) && !string.IsNullOrEmpty(r.InstallLocation))
                { target.InstallLocation = r.InstallLocation; filled = true; }

                // 启动路径：原条目不可启动时才用注册表的
                if (!target.Launchable && !string.IsNullOrEmpty(r.LaunchPath))
                {
                    target.Path = r.LaunchPath;
                    target.Launchable = true;
                    filled = true;
                }

                // 记录样本（前 10 组），供人工核对是否误合并
                if (stats.MergeSamples.Count < 10)
                {
                    stats.MergeSamples.Add(string.Format("[{0}] {1}  (开始菜单「{2}」← 注册表「{3}」{4})",
                        reason, Trim(target.Name, 28), Trim(target.Name, 20), Trim(r.DisplayName, 20),
                        filled ? " +补充信息" : " 无新信息"));
                }
            }
            catch { }
        }

        static string Trim(string s, int n)
        {
            if (s == null) return "";
            return s.Length <= n ? s : s.Substring(0, n - 1) + "…";
        }
    }
}
