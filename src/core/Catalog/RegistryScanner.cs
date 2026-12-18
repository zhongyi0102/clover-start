using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Clover
{
    /// <summary>
    /// 注册表 Uninstall 扫描：把「已安装但开始菜单里没有快捷方式」的软件找出来。
    ///
    /// **为什么需要这个来源**：
    /// 开始菜单只有用户能看见的快捷方式。很多软件（尤其开发工具、驱动配套程序、
    /// 绿色安装器）装完不建快捷方式，但它们确实"装了"。
    /// 用户打开启动面板找"那个软件"时，它应该在「全部」里。
    ///
    /// 读三处：
    ///   HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall            （64 位机器上的 64 位程序）
    ///   HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall（32 位程序）
    ///   HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall            （只对当前用户安装的）
    ///
    /// 过滤规则（都有明确理由，见各个 if 的注释）：
    ///   · 没有 DisplayName                    → 不是给人看的条目
    ///   · SystemComponent = 1                 → 系统组件，用户不会想"启动"它
    ///   · 有 ParentKeyName                    → 更新补丁（隶属于某个主程序）
    ///   · DisplayName 以 "KB" 开头            → Windows 更新
    ///
    /// 可启动路径解析（按顺序尝试，全部失败则 Launchable=false）：
    ///   1. DisplayIcon（去掉引号、",0" 这类图标序号）
    ///   2. InstallLocation 下与 DisplayName 最匹配的 exe
    ///   3. App Paths 注册表
    /// 拿到 exe 后用 PortableScanner.IsJunk 排除卸载器/安装器/更新器。
    ///
    /// 输出：config\registry-apps.json（独立文件，不碰 apps.json）
    /// </summary>
    static class RegistryScanner
    {
        internal sealed class Installation
        {
            internal string Key, Scope, View, PackageFullName, InstallSource, LocalPackage, PackageFileName;
            internal bool Msi, Component;
            internal Entry Metadata;
        }

        // Inventory needs the registration itself, including entries the launcher filters
        // or deduplicates. It never uses the launcher's guessed executable as identity.
        internal static List<Installation> ReadInstallations(Action<string> warning)
        {
            var result = new List<Installation>();
            var views = Environment.Is64BitOperatingSystem
                ? new[] { RegistryView.Registry64, RegistryView.Registry32 }
                : new[] { RegistryView.Registry32 };
            foreach (RegistryHive hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            foreach (RegistryView view in views)
            {
                string scope = hive == RegistryHive.LocalMachine ? "所有用户／机器级" : "当前用户";
                string bits = view == RegistryView.Registry64 ? "64 位" : "32 位";
                string source = "Windows 安装登记（" + scope + "，" + bits + "）";
                try
                {
                    using (RegistryKey root = RegistryKey.OpenBaseKey(hive, view))
                    using (RegistryKey registrations = root.OpenSubKey(UninstallPaths[0]))
                    {
                        if (registrations == null) continue;
                        foreach (string name in registrations.GetSubKeyNames())
                        {
                            try
                            {
                                using (RegistryKey sub = registrations.OpenSubKey(name))
                                {
                                    if (sub == null) { warning(source); continue; }
                                    string displayName = ReadValue(sub, "DisplayName");
                                    if (displayName.Length == 0) continue;
                                    var record = new Installation
                                    {
                                        Key = name, Scope = scope, View = bits,
                                        Msi = ReadValue(sub, "WindowsInstaller") == "1",
                                        PackageFullName = ReadValue(sub, "PackageFullName"),
                                        InstallSource = ReadValue(sub, "InstallSource"),
                                        LocalPackage = ReadValue(sub, "LocalPackage"),
                                        PackageFileName = ReadValue(sub, "PackageName"),
                                        Component = ReadValue(sub, "SystemComponent") == "1" || sub.GetValue("ParentKeyName") != null
                                            || (displayName.Length > 2 && displayName.StartsWith("KB", StringComparison.OrdinalIgnoreCase) && char.IsDigit(displayName[2])),
                                        Metadata = ReadRegistration(sub, displayName),
                                    };
                                    ReadMsiMedia(record);
                                    result.Add(record);
                                }
                            }
                            catch (Exception ex) { warning(source); Log.Hook(ex, "读取软件安装记录"); }
                        }
                    }
                }
                catch (Exception ex) { warning(source); Log.Hook(ex, "读取软件安装登记"); }
            }
            return result;
        }

        static Entry ReadRegistration(RegistryKey sub, string displayName, bool strict = true)
        {
            Func<RegistryKey, string, string> read = strict ? (Func<RegistryKey, string, string>)ReadValue : GetStr;
            return new Entry
            {
                DisplayName = displayName, Version = read(sub, "DisplayVersion"), Publisher = read(sub, "Publisher"),
                InstallDate = read(sub, "InstallDate"), InstallLocation = read(sub, "InstallLocation"),
                DisplayIcon = read(sub, "DisplayIcon"), UninstallString = read(sub, "UninstallString"),
            };
        }

        internal static string RegisteredIconExecutable(Entry entry)
        {
            return CleanIconPath(entry.DisplayIcon);
        }

        /// <summary>一条注册表条目的扫描结果（含统计用信息）。</summary>
        public class Entry
        {
            public string DisplayName;
            public string Version;
            public string Publisher;
            public string InstallDate;
            public string InstallLocation;
            public string DisplayIcon;
            public string UninstallString;

            /// <summary>解析出的可启动 exe（null = 解析失败）。</summary>
            public string LaunchPath;

            /// <summary>能否启动（界面只显示 true 的）。</summary>
            public bool Launchable;

            /// <summary>不能启动的原因（统计用）。</summary>
            public string SkipReason;
        }

        /// <summary>扫描统计（写日志/报告用）。</summary>
        public class Stats
        {
            public int ReadTotal;                 // 读到的原始条目数
            public int SkippedNoDisplayName;      // 无 DisplayName
            public int SkippedSystemComponent;    // SystemComponent=1
            public int SkippedParentKey;          // 有 ParentKeyName（补丁）
            public int SkippedKbUpdate;           // DisplayName 以 KB 开头
            public int SkippedNoLaunchPath;       // 解析不出可启动路径
            public int SkippedJunkExe;            // 解析出的 exe 是卸载器/安装器
            public int Launchable;                // 最终可启动条数
            public int DuplicateInRegistry;       // 注册表内部重复（同 exe）

            public int Filtered
            {
                get
                {
                    return SkippedNoDisplayName + SkippedSystemComponent
                         + SkippedParentKey + SkippedKbUpdate + SkippedJunkExe;
                }
            }

            public string Report()
            {
                return "注册表: 读到 " + ReadTotal + " 条"
                     + " | 过滤 " + Filtered + " 条"
                     + "（无名称 " + SkippedNoDisplayName
                     + " / 系统组件 " + SkippedSystemComponent
                     + " / 补丁 " + SkippedParentKey
                     + " / KB更新 " + SkippedKbUpdate
                     + " / 卸载器 " + SkippedJunkExe + "）"
                     + " | 无启动路径 " + SkippedNoLaunchPath
                     + " | 注册表内重复 " + DuplicateInRegistry
                     + " | 可启动 " + Launchable;
            }
        }

        /// <summary>Uninstall 注册表的三个位置。</summary>
        static readonly string[] UninstallPaths = new string[]
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"   // HKCU 用同一路径
        };

        internal static string RegistrationPath(Installation record)
        {
            return (record.Scope == "当前用户" ? "HKEY_CURRENT_USER" : "HKEY_LOCAL_MACHINE") + "\\" + UninstallPaths[0] + "\\" + record.Key;
        }

        // Query Windows Installer metadata directly; a product query does not run or repair it.
        [DllImport("msi.dll", CharSet = CharSet.Unicode, EntryPoint = "MsiGetProductInfoExW")]
        static extern uint MsiGetProductInfoEx(string product, string sid, uint context, string property, StringBuilder value, ref uint length);

        internal static string MsiProperty(string product, uint context, string property)
        {
            uint length = 260;
            var value = new StringBuilder((int)length);
            uint result = MsiGetProductInfoEx(product, null, context, property, value, ref length);
            if (result == 234 && length < 32768)
            {
                length++;
                value = new StringBuilder((int)length);
                result = MsiGetProductInfoEx(product, null, context, property, value, ref length);
            }
            return result == 0 ? value.ToString() : "";
        }

        static void ReadMsiMedia(Installation record)
        {
            Guid id;
            if (!record.Msi || !Guid.TryParse(record.Key, out id)) return;
            string product = id.ToString("B").ToUpperInvariant();
            // The uninstall hive distinguishes machine deployments from this user's registrations.
            // A user installation may use either Windows Installer user context.
            foreach (uint context in record.Scope == "当前用户" ? new uint[] { 2, 1 } : new uint[] { 4 })
            {
                string cached = MsiProperty(product, context, "LocalPackage");
                string source = MsiProperty(product, context, "InstallSource");
                if (cached.Length == 0 && source.Length == 0) continue;
                if (string.IsNullOrWhiteSpace(record.LocalPackage)) record.LocalPackage = cached;
                if (string.IsNullOrWhiteSpace(record.InstallSource)) record.InstallSource = source;
                if (string.IsNullOrWhiteSpace(record.PackageFileName))
                    record.PackageFileName = MsiProperty(product, context, "PackageName");
                break;
            }
        }

        /// <summary>
        /// 扫描注册表，返回**全部**条目（含不可启动的），并填充 stats。
        ///
        /// 调用方决定怎么用：可启动的接界面，不可启动的留着以后做「已安装清单」。
        /// 必须在后台线程调用（读注册表 + 探测文件存在性，约 200-800ms）。
        /// </summary>
        public static List<Entry> Scan(Stats stats)
        {
            List<Entry> result = new List<Entry>();
            if (stats == null) stats = new Stats();

            HashSet<string> seenExe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> seenKey = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // ---- HKLM 64 位 ----
            ScanHive(Registry.LocalMachine, UninstallPaths[0], result, stats, seenExe, seenKey);
            // ---- HKLM 32 位（WOW6432Node）----
            ScanHive(Registry.LocalMachine, UninstallPaths[1], result, stats, seenExe, seenKey);
            // ---- HKCU ----
            ScanHive(Registry.CurrentUser, UninstallPaths[2], result, stats, seenExe, seenKey);

            Log.Diagnostic(stats.Report());
            return result;
        }

        static void ScanHive(RegistryKey root, string subPath, List<Entry> result, Stats stats,
                             HashSet<string> seenExe, HashSet<string> seenKey)
        {
            try
            {
                using (RegistryKey key = root.OpenSubKey(subPath))
                {
                    if (key == null) return;

                    foreach (string subName in key.GetSubKeyNames())
                    {
                        try
                        {
                            using (RegistryKey sub = key.OpenSubKey(subName))
                            {
                                if (sub == null) continue;
                                stats.ReadTotal++;

                                // 同一个子键可能被两个 hive 都读到（HKLM 64/32 有交集时）
                                string keyId = root.Name + "\\" + subPath + "\\" + subName;
                                if (!seenKey.Add(keyId)) continue;

                                Entry e = ParseEntry(sub, subName, stats);
                                if (e == null) continue;

                                // 注册表内部按 exe 去重（同一程序在 64/32 位各注册一次很常见）
                                if (e.Launchable && !string.IsNullOrEmpty(e.LaunchPath))
                                {
                                    if (!seenExe.Add(e.LaunchPath))
                                    {
                                        stats.DuplicateInRegistry++;
                                        continue;
                                    }
                                }

                                result.Add(e);
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Warn("读注册表条目失败 " + subName + ": " + ex.Message);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // 某个 hive 读不到（权限/不存在）不影响其它两处
                Log.Warn("读注册表位置失败 " + subPath + ": " + ex.Message);
            }
        }

        /// <summary>解析单个注册表子键。返回 null 表示被过滤掉（stats 里已计数）。</summary>
        static Entry ParseEntry(RegistryKey sub, string subName, Stats stats)
        {
            try
            {
                string displayName = GetStr(sub, "DisplayName");

                // ---- 过滤 1：没有 DisplayName ----
                if (string.IsNullOrWhiteSpace(displayName))
                {
                    stats.SkippedNoDisplayName++;
                    return null;
                }
                displayName = displayName.Trim();

                // ---- 过滤 2：SystemComponent = 1（系统组件）----
                object sc = sub.GetValue("SystemComponent");
                if (sc != null)
                {
                    try { if (Convert.ToInt32(sc) == 1) { stats.SkippedSystemComponent++; return null; } }
                    catch { }
                }

                // ---- 过滤 3：有 ParentKeyName（更新补丁，隶属于主程序）----
                if (sub.GetValue("ParentKeyName") != null)
                {
                    stats.SkippedParentKey++;
                    return null;
                }

                // ---- 过滤 4：DisplayName 以 "KB" 开头（Windows 更新）----
                if (displayName.StartsWith("KB", StringComparison.OrdinalIgnoreCase)
                    && displayName.Length > 2 && char.IsDigit(displayName[2]))
                {
                    stats.SkippedKbUpdate++;
                    return null;
                }

                Entry e = ReadRegistration(sub, displayName, false);

                // ---- 解析可启动路径 ----
                string exe = ResolveLaunchPath(e);

                if (string.IsNullOrEmpty(exe))
                {
                    // 运行库、驱动、补丁这类没有可启动程序
                    e.Launchable = false;
                    e.SkipReason = "无可启动路径";
                    stats.SkippedNoLaunchPath++;
                    return e;   // 仍然返回（写进 json，标记 Launchable=false）
                }

                // ---- 过滤 5：卸载入口 ----
                //
                // 只拦「卸载」，不拦「安装器/更新器」（用户明确要求）：
                //   · 目标 exe 以 unins / uninst / uninstall 开头
                //   · DisplayName 以「卸载」或 Uninstall 开头
                //
                // 为什么不用 PortableScanner.IsJunk：那套规则是给便携目录设计的，
                // 按文件名关键词拦一切 install/setup/update —— 对注册表条目太激进，
                // Visual Studio Installer、Windows Update 这类用户要用的入口会被误拦。
                if (PortableScanner.IsUninstallEntry(e.DisplayName, exe))
                {
                    e.Launchable = false;
                    e.SkipReason = "卸载入口";
                    stats.SkippedJunkExe++;
                    return e;
                }

                e.LaunchPath = exe;
                e.Launchable = true;
                stats.Launchable++;
                return e;
            }
            catch (Exception ex)
            {
                Log.Warn("解析注册表条目失败 " + subName + ": " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// 按顺序尝试三种方式解析可启动 exe。全部失败返回 null。
        /// </summary>
        static string ResolveLaunchPath(Entry e)
        {
            // 三个候选按顺序尝试；每个都要过「安装包过滤」，
            // 被排除就用下一个候选。
            //
            // 为什么必须过滤：实测 Python 3.11.9 的 DisplayIcon 指向
            //   C:\Users\...\Package Cache\{1da2e09b-...}\python-3.11.9-amd64.exe
            // 那是**安装包**，不是已安装的解释器。点下去会重新运行安装程序。
            // 同理 Steam 的注册表条目指向 uninstall.exe —— 点「Steam」会卸载 Steam。

            // ---- 方式 1：DisplayIcon ----
            string fromIcon = CleanIconPath(e.DisplayIcon);
            if (fromIcon != null && File.Exists(fromIcon) && !IsInstallerPath(fromIcon))
                return fromIcon;

            // ---- 方式 2：InstallLocation 下与名称最匹配的 exe ----
            string fromLoc = FindExeInInstallLocation(e.InstallLocation, e.DisplayName);
            if (fromLoc != null && !IsInstallerPath(fromLoc)) return fromLoc;

            // ---- 方式 3：App Paths 注册表 ----
            string fromAppPaths = FindInAppPaths(e.DisplayName);
            if (fromAppPaths != null && !IsInstallerPath(fromAppPaths)) return fromAppPaths;

            return null;
        }

        /// <summary>
        /// 这个路径是不是「安装包 / 卸载器」（不该当启动路径）。
        ///
        /// 两类判断：
        ///   A. **所在目录**是安装缓存：Package Cache / Windows\Installer /
        ///      任何含 {GUID} 的目录 —— 这些目录里放的是 MSI 缓存和安装包
        ///   B. **文件名**是安装包：*-amd64.exe / *-x64.exe / *setup*.exe /
        ///      *install*.exe / uninstall*.exe / unins*.exe
        ///
        /// 实测要拦住的：
        ///   ...\Package Cache\{1da2e09b-...}\python-3.11.9-amd64.exe   ← A+B
        ///   D:\Program Files\steam\uninstall.exe                        ← B
        ///   D:\ProgramData\anaconda3\Uninstall-Anaconda3.exe            ← B
        ///
        /// 不能误伤的：
        ///   C:\Program Files\MySQL\MySQL Installer for Windows\MySQLInstaller.exe
        ///     —— 这个确实含 install，但它是 MySQL 的**管理入口**，用户要能用。
        ///     不过它是注册表条目吗？实测 MySQL Installer 走的是开始菜单 .lnk，
        ///     不经过这里；即使经过，本轮用户明确「不拦名字里含 install 的其他条目」，
        ///     所以文件名规则只拦 unins/uninst/uninstall 开头 + *-amd64/-x64 结尾 + setup。
        /// </summary>
        public static bool IsInstallerPath(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return false;
                string p = path.Trim().Trim('"');

                // ---- A. 目录判断 ----
                string dir = "";
                try { dir = Path.GetDirectoryName(p) ?? ""; } catch { }
                if (dir.Length > 0)
                {
                    string d = dir.ToLowerInvariant();

                    if (d.IndexOf("\\package cache\\") >= 0) return true;
                    if (d.IndexOf("\\windows\\installer") >= 0) return true;
                    if (d.IndexOf("\\installer\\") >= 0) return true;

                    // 任何含 {GUID} 的目录（MSI 缓存目录的典型形态）
                    int lb = d.IndexOf('{');
                    if (lb >= 0 && d.IndexOf('}', lb) > lb) return true;
                }

                // ---- B. 文件名判断 ----
                string fn = "";
                try { fn = Path.GetFileNameWithoutExtension(p); } catch { }
                if (string.IsNullOrEmpty(fn)) return false;
                string f = fn.ToLowerInvariant();

                // 卸载器：unins / uninst / uninstall 开头
                if (f.StartsWith("unins")) return true;
                if (f.StartsWith("uninst")) return true;
                if (f.StartsWith("uninstall")) return true;

                // 安装包：*-amd64 / *-x64 / *-x86 / *-arm64 结尾
                if (f.EndsWith("-amd64")) return true;
                if (f.EndsWith("-x64")) return true;
                if (f.EndsWith("-x86")) return true;
                if (f.EndsWith("-arm64")) return true;

                // setup / installer 结尾（精确结尾，不拦名字中间含这些词的）
                if (f.EndsWith("setup")) return true;
                if (f.EndsWith("_setup")) return true;
                if (f.EndsWith("-setup")) return true;
                if (f.EndsWith("installer")) return true;

                return false;
            }
            catch { return false; }
        }

        /// <summary>
        /// 清理 DisplayIcon 的值：去掉引号、去掉 ",0" 这类图标序号。
        ///
        /// 实测格式五花八门：
        ///   "C:\Program Files\App\app.exe",0
        ///   C:\Program Files\App\app.exe
        ///   C:\Program Files\App\app.exe,0
        ///   C:\Program Files\App\icon.ico      ← 不是 exe，不能用
        /// </summary>
        static string CleanIconPath(string raw)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(raw)) return null;
                string s = raw.Trim().Trim('"');

                // 去掉末尾的 ,N（图标序号）
                int comma = s.LastIndexOf(',');
                if (comma > 0)
                {
                    string tail = s.Substring(comma + 1).Trim();
                    bool allDigits = tail.Length > 0;
                    foreach (char c in tail) { if (!char.IsDigit(c)) { allDigits = false; break; } }
                    if (allDigits) s = s.Substring(0, comma).Trim().Trim('"');
                }

                // 只接受 .exe（.ico/.dll 不能启动）
                if (!s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
                return s;
            }
            catch { return null; }
        }

        /// <summary>
        /// 在 InstallLocation 下找与 DisplayName 最匹配的 exe。
        ///
        /// 只扫一层（不递归）：递归会在大型安装目录里跑几百毫秒，
        /// 而主程序几乎总在根目录或一层的子目录里。
        /// </summary>
        static string FindExeInInstallLocation(string location, string displayName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(location)) return null;
                string dir = location.Trim().Trim('"');
                if (!Directory.Exists(dir)) return null;

                // 候选：根目录 + 一层子目录
                List<string> candidates = new List<string>();
                try
                {
                    foreach (string f in Directory.EnumerateFiles(dir, "*.exe"))
                    {
                        candidates.Add(f);
                        if (candidates.Count >= 40) break;   // 上限：避免巨型目录
                    }
                }
                catch { }

                if (candidates.Count == 0)
                {
                    try
                    {
                        foreach (string sub in Directory.EnumerateDirectories(dir))
                        {
                            try
                            {
                                foreach (string f in Directory.EnumerateFiles(sub, "*.exe"))
                                {
                                    candidates.Add(f);
                                    if (candidates.Count >= 60) break;
                                }
                            }
                            catch { }
                            if (candidates.Count >= 60) break;
                        }
                    }
                    catch { }
                }

                if (candidates.Count == 0) return null;

                // 打分：文件名与 DisplayName 的归一化相似度 + 排除卸载器
                string normDisplay = NameMatch.Normalize(displayName);
                string best = null;
                int bestScore = -1;

                foreach (string f in candidates)
                {
                    try
                    {
                        string fileName = Path.GetFileName(f);
                        if (PortableScanner.IsJunk(fileName, f)) continue;

                        string normFile = NameMatch.Normalize(Path.GetFileNameWithoutExtension(f));
                        int score = Similarity(normDisplay, normFile);
                        if (score > bestScore) { bestScore = score; best = f; }
                    }
                    catch { }
                }

                // 分数太低说明只是碰巧同目录，不如不猜
                if (best == null || bestScore < 1) return null;
                return best;
            }
            catch { return null; }
        }

        /// <summary>
        /// 两个归一化名称的相似度：包含关系得分最高，其次是共同前缀。
        /// 返回 0 表示不相关。
        /// </summary>
        static int Similarity(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0;
            if (a == b) return 100;
            if (a.IndexOf(b, StringComparison.Ordinal) >= 0) return 80;
            if (b.IndexOf(a, StringComparison.Ordinal) >= 0) return 70;

            // 共同前缀长度（至少 3 个字符才算）
            int n = Math.Min(a.Length, b.Length);
            int common = 0;
            for (int i = 0; i < n; i++)
            {
                if (a[i] != b[i]) break;
                common++;
            }
            return common >= 3 ? common : 0;
        }

        /// <summary>
        /// 在 App Paths 注册表里找（很多程序在这里注册了 exe，但没有开始菜单项）。
        /// </summary>
        static string FindInAppPaths(string displayName)
        {
            try
            {
                string norm = NameMatch.Normalize(displayName);
                if (string.IsNullOrEmpty(norm)) return null;

                foreach (RegistryKey root in new RegistryKey[] { Registry.LocalMachine, Registry.CurrentUser })
                {
                    try
                    {
                        using (RegistryKey key = root.OpenSubKey(
                            @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths"))
                        {
                            if (key == null) continue;
                            foreach (string name in key.GetSubKeyNames())
                            {
                                try
                                {
                                    if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                                    string normName = NameMatch.Normalize(
                                        Path.GetFileNameWithoutExtension(name));
                                    if (normName != norm) continue;

                                    using (RegistryKey sub = key.OpenSubKey(name))
                                    {
                                        if (sub == null) continue;
                                        string path = sub.GetValue(null) as string;
                                        if (string.IsNullOrWhiteSpace(path)) continue;
                                        path = path.Trim().Trim('"').Trim();
                                        if (File.Exists(path)) return path;
                                    }
                                }
                                catch { }
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        static string GetStr(RegistryKey k, string name)
        {
            try { return ReadValue(k, name); }
            catch { return ""; }
        }

        static string ReadValue(RegistryKey k, string name)
        {
            return (Convert.ToString(k.GetValue(name)) ?? "").Trim();
        }

        /// <summary>输出文件路径。</summary>
        public static string PathOf(string baseDir)
        {
            return Path.Combine(baseDir, "config", "registry-apps.json");
        }

        /// <summary>
        /// 把扫描结果写成 registry-apps.json（独立文件，不碰 apps.json）。
        ///
        /// 不可启动的条目也写进去（Launchable=false），方便以后做「已安装清单」。
        /// </summary>
        public static bool Save(string baseDir, List<Entry> entries, Stats stats)
        {
            try
            {
                List<object> arr = new List<object>();
                foreach (Entry e in entries)
                {
                    Dictionary<string, object> m = new Dictionary<string, object>();
                    m["name"] = e.DisplayName;
                    m["launchPath"] = e.LaunchPath ?? "";
                    m["launchable"] = e.Launchable;
                    m["skipReason"] = e.SkipReason ?? "";
                    m["version"] = e.Version ?? "";
                    m["publisher"] = e.Publisher ?? "";
                    m["installDate"] = e.InstallDate ?? "";
                    m["installLocation"] = e.InstallLocation ?? "";
                    arr.Add(m);
                }

                Dictionary<string, object> root = new Dictionary<string, object>();
                root["apps"] = arr;

                System.Web.Script.Serialization.JavaScriptSerializer ser =
                    new System.Web.Script.Serialization.JavaScriptSerializer();
                ser.MaxJsonLength = int.MaxValue;
                JsonIO.WriteResult written = JsonIO.WriteAtomicIfChanged(
                    PathOf(baseDir), ser.Serialize(root));
                return written.Success;
            }
            catch (Exception ex)
            {
                Log.Hook(ex, "写 registry-apps.json");
                return false;
            }
        }
    }
}
