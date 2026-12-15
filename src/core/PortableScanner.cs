using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Web.Script.Serialization;

namespace Clover
{
    /// <summary>
    /// 识别“没有开始菜单/桌面快捷方式”的软件（Green/便携版，例如 geek.exe 这种直接解压就用的）。
    /// 做法：扫描配置的目录或常见软件收藏目录，
    /// 每个含主程序的文件夹挑出一个主 exe 作为应用，追加进 apps.json。
    /// 可选的根目录配置在 config\portable-roots.json：{"roots":["D:\\Software\\Portable"]}。
    /// </summary>
    static class PortableScanner
    {
        /// <summary>
        /// 便携条目的 folder 标记。
        /// 提成常量是因为 NativeScanner 要靠它把上一轮的便携条目认回来
        /// （否则每轮扫描都会把它们整批抹掉），两处字面量必须一致。
        /// </summary>
        public const string FolderMarker = "便携识别";

        const int MaxDepth = 5;
        const int MaxDirs = 8000;
        const long MinExeSize = 200 * 1024;
        const int MaxApps = 200;

        /// <summary>单次扫描最多处理多少个文件条目（防止超大目录树拖慢系统）。</summary>
        const int MaxFiles = 200000;

        /// <summary>单次扫描总超时（毫秒），超时就中止并写日志。</summary>
        const int ScanTimeoutMs = 60000;

        internal sealed class Candidate
        {
            public string Name;
            public string Path;
        }

        sealed class ScanState
        {
            internal readonly Stopwatch Time = Stopwatch.StartNew();
            internal readonly List<Candidate> Found = new List<Candidate>();
            internal Action<string> Warning;
            internal int Files, Directories;
            internal bool Stopped;

            internal void Warn(string reason)
            {
                if (Warning != null) Warning("便携识别（" + reason + "）");
            }

            internal bool ShouldStop()
            {
                if (Stopped) return true;
                string reason = Files >= MaxFiles ? "达到文件数上限" :
                    Time.ElapsedMilliseconds > ScanTimeoutMs ? "扫描超时" : null;
                if (reason == null) return false;
                Stopped = true;
                Warn(reason);
                Log.Warn("便携软件扫描中止：" + reason + "，保留已读取结果");
                return true;
            }
        }

        // The inventory reads the same discovery roots without changing the launcher's cache.
        internal static List<Candidate> Discover(string baseDir, Action<string> warning = null)
        {
            int visited;
            return Discover(baseDir, warning, out visited);
        }

        static List<Candidate> Discover(string baseDir, Action<string> warning, out int visited)
        {
            var state = new ScanState { Warning = warning };
            foreach (string root in Roots(baseDir, warning)) Walk(root, 1, state);
            visited = state.Directories;
            return state.Found;
        }

        // exe 文件名里出现这些词就不是应用本体（卸载器、安装器、更新器、崩溃上报……）
        static readonly string[] JunkNameParts = new string[]
        {
            "unins", "uninst", "setup", "install", "update", "upgrade", "patch",
            "crash", "report", "helper", "vcredist", "redist", "dxsetup",
            "telemetry", "updater", "卸载", "安装", "更新", "升级", "反馈"
        };

        // 描述里出现这些词说明是安装/卸载程序（注意：不能用 install/uninstall，
        // 否则像 "Geek Uninstaller" 这种正牌应用会被误杀）
        static readonly string[] JunkDescParts = new string[]
        {
            "安装程序", "安装向导", "卸载程序", "卸载向导", "setup",
            "crash reporter", "安装包"
        };

        // 目录路径里出现这些片段，说明这个 exe 是**安装器/更新器/运行时**，
        // 不是应用本体。
        //
        // 为什么需要路径级判断（不只是文件名）：
        // 实测「Microsoft Office 家庭和学生版 2021」的 DisplayIcon 指向
        //   C:\Program Files\Microsoft Shared\ClickToRun\OfficeClickToRun.exe
        // 文件名 "OfficeClickToRun" 里没有 unins/setup/update 这些词，
        // 单看名字会误判成 Office 主程序 —— 但它其实是 Office 的安装/更新引擎。
        static readonly string[] JunkPathParts = new string[]
        {
            "\\clicktorun\\",              // Office 安装/更新引擎
            "\\microsoft shared\\office",  // Office 共享组件（不是主程序）
            "\\installer\\",               // MSI 缓存目录
            "\\common files\\installshield",
            "\\updater\\",
            "\\servicing\\"
        };

        static readonly string[] SkipDirs = new string[]
        {
            "$recycle.bin", "system volume information", "windows", "windowsapps",
            "installer", "installers", "backup", "备份", "cache", "temp", "tmp",
            "node_modules", "driverstore", "drivers", "servicing", "packages", "logs",
            "logs2", "日志"
        };

        /// <summary>把识别到的便携/无快捷方式软件补进 apps.json，返回新增数量。</summary>
        public static int Merge(string baseDir)
        {
            try
            {
                string appsPath = Path.Combine(baseDir, "config", "apps.json");
                string text = JsonIO.Read(appsPath);
                if (string.IsNullOrEmpty(text)) return 0;

                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = int.MaxValue;
                Dictionary<string, object> root = ser.Deserialize<Dictionary<string, object>>(text);
                if (root == null) return 0;

                List<object> apps = new List<object>();
                object arrObj;
                if (root.TryGetValue("apps", out arrObj) && arrObj != null)
                {
                    foreach (object o in JsonIO.AsArray(arrObj)) apps.Add(o);
                }
                List<string> order = new List<string>();
                if (root.TryGetValue("order", out arrObj) && arrObj != null)
                {
                    foreach (string s in JsonIO.AsStringArray(arrObj)) order.Add(s);
                }
                if (order.Count == 0)
                {
                    foreach (string c in Catalog.DefaultOrder) order.Add(c);
                }

                HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (object o in apps)
                {
                    Dictionary<string, object> m = o as Dictionary<string, object>;
                    if (m == null) continue;
                    string p = Str(m, "path");
                    paths.Add(AppPaths.Normalize(p));
                    if (p.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                    {
                        string target = ShortcutResolver.Resolve(p);
                        if (!string.IsNullOrEmpty(target)) paths.Add(AppPaths.Normalize(target));
                    }
                }

                List<string> hidden = LoadHidden(baseDir);

                int visited;
                List<Candidate> found = Discover(baseDir, null, out visited);

                int added = 0;
                foreach (Candidate c in found)
                {
                    if (added >= MaxApps) break;
                    if (string.IsNullOrEmpty(c.Path) || string.IsNullOrEmpty(c.Name)) continue;
                    if (!paths.Add(AppPaths.Normalize(c.Path))) continue;

                    string name = c.Name.Trim();

                    string cat = Catalog.GuessCategory(name);
                    if (hidden.Contains(cat)) cat = "其他";

                    Dictionary<string, object> m = new Dictionary<string, object>();
                    m["name"] = name;
                    m["path"] = c.Path;
                    m["category"] = cat;
                    m["folder"] = FolderMarker;
                    apps.Add(m);
                    added++;
                }

                if (added == 0) return 0;

                apps.Sort(delegate(object x, object y)
                {
                    Dictionary<string, object> a = x as Dictionary<string, object>;
                    Dictionary<string, object> b = y as Dictionary<string, object>;
                    if (a == null || b == null) return 0;
                    int ia = order.IndexOf(Str(a, "category"));
                    int ib = order.IndexOf(Str(b, "category"));
                    if (ia < 0) ia = order.Count;
                    if (ib < 0) ib = order.Count;
                    if (ia != ib) return ia.CompareTo(ib);
                    int byName = string.Compare(Str(a, "name"), Str(b, "name"),
                        System.Globalization.CultureInfo.GetCultureInfo("zh-CN"),
                        System.Globalization.CompareOptions.None);
                    return byName != 0 ? byName : string.Compare(Str(a, "path"), Str(b, "path"), StringComparison.OrdinalIgnoreCase);
                });

                root["apps"] = apps;
                // updated 是旧版诊断字段；继续写它会让相同目录每轮都产生不同 JSON，
                // 破坏“内容未变不触盘”的保证。读取仍兼容旧字段，写回时移除。
                root.Remove("updated");
                JsonIO.WriteResult written = JsonIO.WriteAtomicIfChanged(
                    appsPath, ser.Serialize(root));
                if (!written.Success) return 0;
                Log.Diagnostic("便携软件识别：新增 " + added + " 个（扫描目录 " + visited + " 个，候选 " + found.Count + " 个）");
                return added;
            }
            catch (Exception ex)
            {
                Log.Hook(ex, "便携软件识别");
                return 0;
            }
        }

        static void Walk(string dir, int depth, ScanState scan)
        {
            if (depth > MaxDepth || scan.ShouldStop()) return;
            if (scan.Directories >= MaxDirs) { scan.Warn("达到目录数上限"); scan.Stopped = true; return; }
            scan.Directories++;
            try
            {
                if (SkipDir(dir)) return;
                if (scan.Warning != null && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;

                string main = PickMainExe(dir, scan);
                if (main != null)
                {
                    scan.Found.Add(new Candidate { Name = DisplayName(main), Path = main });
                    return; // 这个文件夹就是一个软件，不再往下钻
                }

                if (depth == MaxDepth || scan.ShouldStop()) return;
                foreach (string s in Directory.EnumerateDirectories(dir))
                {
                    if (scan.ShouldStop()) return;
                    Walk(s, depth + 1, scan);
                }
            }
            catch { scan.Warn("部分目录无法读取"); }
        }

        /// <summary>挑出这个文件夹里的主程序；容器目录（多个候选又看不出主次）返回 null 继续往下找。</summary>
        static string PickMainExe(string dir, ScanState scan)
        {
            string[] files;
            try { files = Directory.GetFiles(dir, "*.exe"); }
            catch { scan.Warn("部分目录无法读取"); return null; }

            scan.Files += files.Length;
            if (scan.ShouldStop()) return null;

            List<string> cands = new List<string>();
            foreach (string f in files)
            {
                if (scan.ShouldStop()) return null;
                try
                {
                    FileInfo fi = new FileInfo(f);
                    if (fi.Length < MinExeSize) continue;
                    if (IsJunk(fi.Name, fi.FullName)) continue;
                    cands.Add(f);
                }
                catch { scan.Warn("部分程序无法读取"); }
            }
            if (cands.Count == 0) return null;
            if (cands.Count == 1) return cands[0];

            // 多个候选：优先与目录同名的（允许带版本号后缀）
            string dn = Norm(Path.GetFileName(dir));
            foreach (string c in cands)
            {
                string en = Norm(Path.GetFileNameWithoutExtension(c));
                if (en.Length == 0) continue;
                if (dn.StartsWith(en, StringComparison.OrdinalIgnoreCase) ||
                    en.StartsWith(dn, StringComparison.OrdinalIgnoreCase)) return c;
            }

            // 最大的那个通常才是本体（例如 xxx.exe + 小工具.exe）
            string best = null;
            long bestSize = 0;
            foreach (string c in cands)
            {
                try
                {
                    long len = new FileInfo(c).Length;
                    if (len > bestSize) { bestSize = len; best = c; }
                }
                catch { }
            }
            return best;
        }

        static string DisplayName(string exePath)
        {
            string desc = "";
            try { desc = Convert.ToString(FileVersionInfo.GetVersionInfo(exePath).FileDescription); } catch { }
            if (!string.IsNullOrEmpty(desc) && desc.Trim().Length > 1 && !Matches(desc, JunkDescParts)) return desc.Trim();

            string baseName = Path.GetFileNameWithoutExtension(exePath);
            if (!Matches(baseName, JunkNameParts)) return baseName;

            try
            {
                string parent = Path.GetFileName(Path.GetDirectoryName(exePath));
                if (!string.IsNullOrEmpty(parent)) return parent;
            }
            catch { }
            return baseName;
        }

        static string Str(Dictionary<string, object> m, string key)
        {
            object v;
            if (m != null && m.TryGetValue(key, out v) && v != null) return Convert.ToString(v);
            return "";
        }

        /// <summary>
        /// 判定一个 exe 是不是「卸载器/安装器/更新器/运行时」（不是应用本体）。
        ///
        /// 三层判断：
        ///   1. 文件名里含 junk 关键词（unins/setup/update…）
        ///   2. 文件描述里含 junk 关键词（安装程序/卸载向导…）
        ///   3. **所在路径**含安装器目录（ClickToRun / Installer / Updater…）
        ///
        /// 第 3 层是后加的：实测 Office 的 OfficeClickToRun.exe 前两层都躲过了，
        /// 会被误当成 Office 主程序。
        /// </summary>
        public static bool IsJunk(string fileName, string fullPath)
        {
            string baseName = Path.GetFileNameWithoutExtension(fileName);
            if (Matches(baseName, JunkNameParts)) return true;

            string desc = "";
            try { desc = Convert.ToString(FileVersionInfo.GetVersionInfo(fullPath).FileDescription); } catch { }
            if (!string.IsNullOrEmpty(desc) && Matches(desc, JunkDescParts)) return true;

            // 路径级判断：把路径补上首尾分隔符，方便匹配 "\xxx\"
            try
            {
                if (!string.IsNullOrEmpty(fullPath))
                {
                    string p = fullPath.ToLowerInvariant();
                    if (!p.StartsWith("\\")) p = "\\" + p;
                    if (!p.EndsWith("\\")) p = p + "\\";
                    foreach (string part in JunkPathParts)
                    {
                        if (p.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                    }
                }
            }
            catch { }

            return false;
        }

        /// <summary>
        /// 判定是不是「**卸载入口**」（只拦卸载，不拦安装器/更新器）。
        ///
        /// 与 IsJunk 的区别（用户明确要求分开）：
        ///   · IsJunk 是给**便携目录扫描**用的，按文件名关键词拦一切
        ///     unins/setup/install/update —— 那套规则对开始菜单 .lnk 太激进，
        ///     Windows Update、Visual Studio Installer、GeForce Experience
        ///     这类**用户要用的入口**会被误拦
        ///   · 本方法只拦两类，都不碰「名字里含 install/setup/update」的正常软件：
        ///
        ///     ① 目标 exe 文件名以 unins / uninst / uninstall 开头
        ///        （如 Uninstall-Anaconda3.exe、uninstall.exe）
        ///     ② 快捷方式/显示名以「卸载」或 Uninstall 开头
        ///        （如「卸载微信」）
        ///
        /// 明确**不拦**（实测这些是正常入口）：
        ///   Visual Studio Installer / MySQL Installer - Community /
        ///   Windows Update / GeForce Experience Update /
        ///   Geek Uninstaller（文件名 geek.exe，且名字不以「卸载/Uninstall」开头）
        /// </summary>
        /// <param name="displayName">显示名（快捷方式名 / DisplayName），可为 null</param>
        /// <param name="exePath">目标 exe 完整路径，可为 null（只有名字时传 null）</param>
        public static bool IsUninstallEntry(string displayName, string exePath)
        {
            try
            {
                // ---- ① 目标 exe 文件名以 unins / uninst / uninstall 开头 ----
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    string fn = "";
                    try { fn = Path.GetFileNameWithoutExtension(exePath); } catch { }
                    if (!string.IsNullOrEmpty(fn))
                    {
                        string f = fn.ToLowerInvariant();
                        if (f.StartsWith("unins")) return true;
                        if (f.StartsWith("uninst")) return true;
                        if (f.StartsWith("uninstall")) return true;
                    }
                }

                // ---- ② 显示名以「卸载」或 Uninstall 开头 ----
                if (!string.IsNullOrWhiteSpace(displayName))
                {
                    string n = displayName.Trim();
                    if (n.StartsWith("卸载", StringComparison.Ordinal)) return true;
                    if (n.StartsWith("Uninstall", StringComparison.OrdinalIgnoreCase)) return true;
                    if (n.StartsWith("Uninstall ", StringComparison.OrdinalIgnoreCase)) return true;
                }

                return false;
            }
            catch { return false; }
        }
        static bool Matches(string text, string[] parts)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string t = text.ToLowerInvariant();
            foreach (string p in parts)
            {
                if (t.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        static bool SkipDir(string dir)
        {
            try
            {
                string name = Path.GetFileName(dir.TrimEnd('\\', '/')).ToLowerInvariant();
                if (name.Length == 0) return false;
                if (name.StartsWith(".")) return true;
                foreach (string s in SkipDirs)
                {
                    if (name == s || name.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
                return false;
            }
            catch { return true; }
        }

        static string Norm(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            System.Text.StringBuilder sb = new System.Text.StringBuilder(s.Length);
            foreach (char c in s.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c)) sb.Append(c);
            }
            return sb.ToString();
        }

        static List<string> LoadHidden(string baseDir)
        {
            List<string> list = new List<string>();
            try
            {
                string path = Path.Combine(baseDir, "config", "settings.json");
                if (!File.Exists(path)) return list;
                JavaScriptSerializer ser = new JavaScriptSerializer();
                Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(JsonIO.Read(path));
                object arr;
                if (d != null && d.TryGetValue("hiddenCategories", out arr) && arr != null)
                {
                    foreach (string s in JsonIO.AsStringArray(arr)) list.Add(s);
                }
            }
            catch { }
            return list;
        }

        /// <summary>扫描根目录：优先 config\portable-roots.json，否则自动推断常见软件目录。</summary>
        static List<string> Roots(string baseDir, Action<string> warning)
        {
            List<string> list = new List<string>();
            string cfgPath = Path.Combine(baseDir, "config", "portable-roots.json");
            bool hasConfig = File.Exists(cfgPath);
            JsonIO.ReadResult source = warning == null ? null : JsonIO.ReadDetailed(cfgPath);
            if (source != null && source.UsedBackup) warning("便携识别目录（来自备份）");
            List<string> extraList = new List<string>();
            if (hasConfig || source != null && (source.Success || source.PrimaryError != "文件不存在" || source.BackupError != "文件不存在"))
            {
                try
                {
                    JavaScriptSerializer ser = new JavaScriptSerializer();
                    ser.MaxJsonLength = int.MaxValue;
                    Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(source == null ? JsonIO.Read(cfgPath) : source.Text);
                    object arr = null;
                    bool hasExplicitRoots = d != null && d.TryGetValue("roots", out arr) && arr is System.Collections.IList;
                    if (hasExplicitRoots)
                    {
                        foreach (object o in JsonIO.AsArray(arr))
                        {
                            string p = Convert.ToString(o);
                            if (warning != null && (string.IsNullOrEmpty(p) || !Path.IsPathRooted(p) || p.StartsWith("\\\\", StringComparison.Ordinal)))
                            { warning("便携识别目录（部分位置无效）"); continue; }
                            if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) Add(list, p);
                            else if (warning != null) warning("便携识别目录（部分位置不可用）");
                        }
                    }
                    object extraObj = null;
                    bool hasExtra = d != null && d.TryGetValue("extraRoots", out extraObj) && extraObj is System.Collections.IList;
                    if (hasExtra)
                    {
                        foreach (object o in JsonIO.AsArray(extraObj))
                        {
                            string p = Convert.ToString(o);
                            if (!string.IsNullOrEmpty(p) && Path.IsPathRooted(p) && !p.StartsWith("\\\\", StringComparison.Ordinal) && Directory.Exists(p))
                                Add(extraList, p);
                        }
                    }
                    if (!hasExplicitRoots && !hasExtra && warning != null) warning("便携识别目录（无法读取）");
                    if (hasExplicitRoots && warning != null && list.Count == 0) return list;
                }
                catch { if (warning != null) warning("便携识别目录（无法读取）"); }
                if (warning != null && list.Count == 0 && extraList.Count == 0) return list;
            }

            if (list.Count == 0)
            {
                // 只扫“软件收藏”类目录与当前用户标准安装目录（%LocalAppData%\Programs）：
                // Program Files 里的程序基本都有开始菜单快捷方式，扫它只会带进一堆服务/OEM 组件，
                // 所以默认不扫（需要时可写进 portable-roots.json）。
                string[] names = new string[] { "Software", "Portable", "Programs", "Apps", "Tools", "绿色软件", "软件", "应用" };
                try
                {
                    string localPrograms = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
                    Add(list, localPrograms);
                    foreach (DriveInfo d in DriveInfo.GetDrives())
                    {
                        if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                        foreach (string n in names) Add(list, Path.Combine(d.RootDirectory.FullName, n));
                    }
                }
                catch { }
            }
            foreach (string extra in extraList) Add(list, extra);

            // 去掉被其它根包含的根，避免重复扫描
            List<string> result = new List<string>();
            foreach (string p in list)
            {
                bool nested = false;
                foreach (string q in list)
                {
                    if (string.Equals(p, q, StringComparison.OrdinalIgnoreCase)) continue;
                    if (p.StartsWith(q.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) { nested = true; break; }
                }
                if (!nested) result.Add(p);
            }
            return result;
        }

        static void Add(List<string> list, string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (!Directory.Exists(path)) return;
                foreach (string p in list)
                {
                    if (string.Equals(p, path, StringComparison.OrdinalIgnoreCase)) return;
                }
                list.Add(path);
            }
            catch { }
        }
    }
}
