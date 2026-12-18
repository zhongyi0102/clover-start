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
    static partial class AppDedup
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

    }
}
