using System;
using System.Collections.Generic;
using System.IO;

namespace Clover
{
    /// <summary>
    /// 支持将桌面的 .lnk 快捷方式或本地 .exe 手动拖入「常用 / 全部」应用面板。
    ///
    /// 规则：
    ///   · 桌面上的 .lnk（默认非 Ctrl 复制）：先补齐空的 WorkingDirectory，再核对式移入
    ///     `managed-shortcuts\` 托管目录并登记到 `config\manual-apps.json`，同时同步更新
    ///     `entry-defaults.json` 中的旧桌面路径引用。
    ///   · 非桌面的 .lnk 或按住 Ctrl 复制：保留原文件位置，直接登记到 `manual-apps.json`。
    ///   · .exe：绝不移动原程序文件（防止丢失同目录 DLL），直接登记其当前路径。
    /// </summary>
    public static class ManualAppImport
    {
        public class Result
        {
            public List<string> AddedPaths = new List<string>();
            public List<DeskImporter.MoveEntry> Moved = new List<DeskImporter.MoveEntry>();
            public List<string> Skipped = new List<string>();
            public List<string> Failed = new List<string>();
            public List<string> Reasons = new List<string>();
            public int MovedFromDesktopCount;

            public int AddedCount { get { return AddedPaths.Count; } }
            public int SkippedCount { get { return Skipped.Count; } }
            public bool AnyAdded { get { return AddedPaths.Count > 0; } }
            public bool AllOk { get { return Failed.Count == 0; } }
        }

        public static string ManagedShortcutsDir(string baseDir)
        {
            return Path.Combine(baseDir ?? "", "managed-shortcuts");
        }

        public static bool IsSupportedAppDrop(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
                string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
                return ext == ".lnk" || ext == ".exe";
            }
            catch { return false; }
        }

        public static bool CanAccept(IEnumerable<string> paths)
        {
            if (paths == null) return false;
            foreach (string p in paths)
                if (IsSupportedAppDrop(p)) return true;
            return false;
        }

        public static bool WillMoveAnyFromDesktop(IEnumerable<string> paths, bool copy)
        {
            if (copy || paths == null) return false;
            foreach (string p in paths)
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                if (p.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(p)
                    && DeskImporter.IsFromDesktop(p))
                    return true;
            }
            return false;
        }

        public static Result Import(string baseDir, IEnumerable<string> paths, bool copy)
        {
            Result r = new Result();
            if (string.IsNullOrWhiteSpace(baseDir) || paths == null) return r;

            FileOperationLifetime.Scope scope = null;
            try
            {
                scope = FileOperationLifetime.Enter("拖入应用面板");
                string managedDir = ManagedShortcutsDir(baseDir);

                foreach (string raw in paths)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string src;
                    try { src = Path.GetFullPath(raw); }
                    catch { continue; }

                    if (!IsSupportedAppDrop(src))
                    {
                        r.Skipped.Add(Path.GetFileName(src));
                        continue;
                    }

                    bool isLnk = src.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);
                    string finalPath = src;

                    if (isLnk && !copy && DeskImporter.IsFromDesktop(src))
                    {
                        try
                        {
                            if (!Directory.Exists(managedDir)) Directory.CreateDirectory(managedDir);
                            DesktopContentRules.EnsureShortcutWorkingDirectory(src);
                            string target = DeskImporter.MakeUniqueTarget(managedDir, Path.GetFileName(src), false);
                            VerifiedFileMove.Result moved = VerifiedFileMove.Move(src, target, null);
                            if (!moved.Ok)
                            {
                                r.Failed.Add(Path.GetFileName(src));
                                r.Reasons.Add(moved.Message ?? "移动失败");
                                continue;
                            }
                            finalPath = moved.Target;
                            r.Moved.Add(new DeskImporter.MoveEntry { From = src, To = finalPath });
                            r.MovedFromDesktopCount++;
                            AppEntryGroups.RelinkPath(baseDir, src, finalPath);
                            Log.Info("应用拖入托管: " + src + " → " + finalPath);
                        }
                        catch (Exception ex)
                        {
                            r.Failed.Add(Path.GetFileName(src));
                            r.Reasons.Add(ex.Message);
                            continue;
                        }
                    }

                    string name = Path.GetFileNameWithoutExtension(finalPath);
                    if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileName(finalPath);
                    string category = Catalog.GuessCategory(name);

                    AppItem app = new AppItem
                    {
                        Name = name,
                        Path = finalPath,
                        Category = string.IsNullOrWhiteSpace(category) ? "其他" : category
                    };

                    if (Catalog.RegisterManual(baseDir, app))
                    {
                        r.AddedPaths.Add(finalPath);
                    }
                    else
                    {
                        r.Failed.Add(Path.GetFileName(finalPath));
                        r.Reasons.Add("写入手动应用清单失败");
                    }
                }
            }
            catch (Exception ex)
            {
                r.Failed.Add("(整体)");
                r.Reasons.Add(ex.Message);
            }
            finally
            {
                if (scope != null)
                {
                    if (r.Failed.Count > 0) scope.Fail();
                    scope.Dispose();
                }
            }
            return r;
        }
    }
}
