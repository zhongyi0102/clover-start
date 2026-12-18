using System;
using System.Collections.Generic;
using System.IO;

namespace Clover
{
    /// <summary>
    /// 轻量只读「归位体检」（纯 Core，无 WPF 依赖，不修改任何用户文件或注册表）。
    /// 检查四类常见退化项：失联的固定文件、失效的应用快捷方式、低价值候选数量、手动拖入托管快捷方式数。
    /// </summary>
    static class HealthCheck
    {
        internal sealed class Report
        {
            public readonly List<string> MissingPinnedFiles = new List<string>();
            public readonly List<string> BrokenAppShortcuts = new List<string>();
            public int LowValueCount;
            public int ManagedShortcutsCount;
            public int SkippedUncCount;

            public int TotalIssues
            {
                get { return MissingPinnedFiles.Count + BrokenAppShortcuts.Count; }
            }

            public string SummaryText()
            {
                if (TotalIssues == 0 && LowValueCount == 0)
                    return "状态良好：未发现失效快捷方式或失联固定文件。";

                List<string> parts = new List<string>();
                if (MissingPinnedFiles.Count > 0) parts.Add(MissingPinnedFiles.Count + " 项固定文件失联");
                if (BrokenAppShortcuts.Count > 0) parts.Add(BrokenAppShortcuts.Count + " 项应用快捷方式失效");
                if (LowValueCount > 0) parts.Add(LowValueCount + " 项低价值应用待查看");
                return string.Join(" · ", parts.ToArray());
            }
        }

        public static bool IsUncPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            return path.StartsWith(@"\\", StringComparison.Ordinal);
        }

        public static Report Run(string baseDir, IEnumerable<AppItem> apps)
        {
            Report report = new Report();

            // 1. 固定文件可用性检查
            try
            {
                if (!string.IsNullOrWhiteSpace(baseDir))
                {
                    PinnedFilesStore store = new PinnedFilesStore(baseDir);
                    store.Load();
                    foreach (PinnedFilesStore.Item item in store.Items)
                    {
                        if (item == null || string.IsNullOrWhiteSpace(item.Path)) continue;
                        if (IsUncPath(item.Path)) { report.SkippedUncCount++; continue; }
                        bool exists = item.IsFolder ? Directory.Exists(item.Path) : File.Exists(item.Path);
                        if (!exists)
                        {
                            string label = string.IsNullOrWhiteSpace(item.Name)
                                ? Path.GetFileName(item.Path)
                                : item.Name;
                            report.MissingPinnedFiles.Add((label ?? item.Path) + " (" + item.Path + ")");
                        }
                    }
                }
            }
            catch { }

            // 2. 应用快捷方式有效性检查 + 低价值计数
            try
            {
                if (apps != null)
                {
                    report.LowValueCount = PanelViewProjection.CollectLowValueApps(apps).Count;
                    HashSet<string> seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (AppItem app in apps)
                    {
                        if (app == null || app.Hidden || string.IsNullOrWhiteSpace(app.Path)) continue;
                        if (app.Path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!seenPaths.Add(app.Path)) continue;

                        if (app.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                        {
                            if (IsUncPath(app.Path)) { report.SkippedUncCount++; continue; }
                            if (!File.Exists(app.Path))
                            {
                                report.BrokenAppShortcuts.Add((app.Name ?? Path.GetFileNameWithoutExtension(app.Path)) + "（快捷方式缺失）");
                                continue;
                            }
                            string target = DesktopKeep.ResolveTarget(app.Path);
                            if (IsUncPath(target)) { report.SkippedUncCount++; continue; }
                            if (!string.IsNullOrWhiteSpace(target)
                                && Path.IsPathRooted(target)
                                && !File.Exists(target)
                                && !Directory.Exists(target))
                            {
                                report.BrokenAppShortcuts.Add((app.Name ?? Path.GetFileNameWithoutExtension(app.Path)) + " → " + target);
                            }
                        }
                    }
                }
            }
            catch { }

            // 3. 手动拖入托管快捷方式计数
            try
            {
                if (!string.IsNullOrWhiteSpace(baseDir))
                {
                    string dir = ManualAppImport.ManagedShortcutsDir(baseDir);
                    if (Directory.Exists(dir))
                        report.ManagedShortcutsCount = Directory.GetFiles(dir, "*.lnk").Length;
                }
            }
            catch { }

            return report;
        }
    }
}
