using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Clover
{
    /// <summary>
    /// .lnk 快捷方式解析（带缓存）。
    ///
    /// **为什么需要这个类**：
    /// 开始菜单里 112/119 条是 `.lnk` 路径，而注册表给的是真实 exe 路径。
    /// 不解析 lnk 就无法按路径去重 —— 同一个程序会以两个名字出现两次
    /// （`7-Zip File Manager.lnk` 和 `D:\...\7zFM.exe`）。
    ///
    /// 放在 core 层而不是复用 ui 层的 PanelWindow.ResolveShortcutTarget：
    /// core 不能依赖 ui（build.ps1 会单独编译 core 来验证这一点）。
    ///
    /// 缓存策略：
    ///   · key = lnk 完整路径（忽略大小写）
    ///   · value = 目标、参数与文件状态；失败不缓存，安装改写后重新解析。
    /// </summary>
    static class ShortcutResolver
    {
        /// <summary>lnk 路径 → 完整入口身份与文件状态。</summary>
        internal sealed class Link
        {
            internal string Target, Arguments, WorkingDirectory, IconLocation;
            internal int WindowStyle;
            internal bool RunAs;
            internal long Modified, Length;
        }
        static readonly Dictionary<string, Link> cache =
            new Dictionary<string, Link>(StringComparer.OrdinalIgnoreCase);

        static readonly object gate = new object();

        /// <summary>统计：实际解析次数（未命中缓存）。</summary>
        static int realResolves;

        /// <summary>统计：缓存命中次数。</summary>
        static int cacheHits;

        /// <summary>实际解析次数（COM 调用）。</summary>
        public static int RealResolves { get { lock (gate) { return realResolves; } } }

        /// <summary>缓存命中次数。</summary>
        public static int CacheHits { get { lock (gate) { return cacheHits; } } }

        /// <summary>缓存条目数。</summary>
        public static int CacheCount { get { lock (gate) { return cache.Count; } } }

        /// <summary>
        /// 解析 .lnk 的目标路径。失败返回 null。
        ///
        /// **不做任何猜测**：解析不出来就是 null，调用方保留原有逻辑
        /// （用户要求"解析失败时不要强行合并"）。
        /// </summary>
        public static string Resolve(string lnkPath)
        {
            Link link = Read(lnkPath);
            return link == null ? null : link.Target;
        }

        internal static Link Read(string lnkPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(lnkPath)) return null;
                string key = lnkPath.Trim();
                FileInfo file = new FileInfo(key);
                if (!file.Exists) return null;
                long modified = file.LastWriteTimeUtc.Ticks, length = file.Length;

                lock (gate)
                {
                    Link cached;
                    if (cache.TryGetValue(key, out cached) && cached.Modified == modified && cached.Length == length)
                    {
                        cacheHits++;
                        return cached;
                    }
                }

                Link target = ResolveCore(key);
                lock (gate) { realResolves++; }
                // Installation may rewrite an incomplete shortcut; never cache failures
                // or a result whose file changed while COM was resolving it.
                file.Refresh();
                if (target == null || !file.Exists || file.LastWriteTimeUtc.Ticks != modified || file.Length != length) return null;
                target.Modified = modified; target.Length = length;

                lock (gate)
                {
                    cache[key] = target;
                }
                return target;
            }
            catch { return null; }
        }

        static Link ResolveCore(string lnkPath)
        {
            object shell = null, sc = null;
            try
            {
                if (!File.Exists(lnkPath)) return null;

                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return null;

                shell = Activator.CreateInstance(shellType);
                if (shell == null) return null;

                sc = shellType.InvokeMember("CreateShortcut",
                    BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                if (sc == null) return null;

                object tp = sc.GetType().InvokeMember("TargetPath",
                    BindingFlags.GetProperty, null, sc, null);
                string s = tp as string;

                // 普通 Shell 快捷方式可能没有文件目标，但其启动选项仍可读取。
                string arguments = sc.GetType().InvokeMember("Arguments", BindingFlags.GetProperty, null, sc, null) as string;
                string directory = sc.GetType().InvokeMember("WorkingDirectory", BindingFlags.GetProperty, null, sc, null) as string;
                string icon = null;
                try { icon = sc.GetType().InvokeMember("IconLocation", BindingFlags.GetProperty, null, sc, null) as string; }
                catch { }
                int style = Convert.ToInt32(sc.GetType().InvokeMember("WindowStyle", BindingFlags.GetProperty, null, sc, null));
                bool runAs;
                using (FileStream input = new FileStream(lnkPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (BinaryReader reader = new BinaryReader(input))
                {
                    if (input.Length < 76 || reader.ReadUInt32() != 76) return null;
                    input.Position = 20; runAs = (reader.ReadUInt32() & 0x2000) != 0;
                }
                return new Link { Target = string.IsNullOrWhiteSpace(s) ? null : s.Trim(), Arguments = arguments ?? "", WorkingDirectory = directory ?? "", IconLocation = icon,
                    WindowStyle = style, RunAs = runAs };
            }
            catch { return null; }
            finally
            {
                if (sc != null && Marshal.IsComObject(sc)) Marshal.ReleaseComObject(sc);
                if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
            }
        }

        /// <summary>
        /// 解析并返回"去重用的路径键"。
        ///
        /// 与 Resolve 的区别：
        ///   · .lnk → 目标 exe 与参数身份（解析失败返回 null）
        ///   · 其他（.exe / shell 路径）→ 原样归一化
        ///
        /// 返回 null 表示"这个条目的路径不适合当去重键"
        /// （比如 lnk 解析失败），调用方应退回名称匹配。
        /// </summary>
        public static string ResolveDedupKey(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return null;

                string p = path.Trim().Trim('"').Trim();

                // Shell 路径（商店应用）：直接归一化，不需要解析
                if (AppPaths.IsShellPath(p)) return AppPaths.Normalize(p);

                // .lnk：解析出目标
                if (p.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    Link link = Read(p);
                    string target = link == null ? null : link.Target;
                    if (string.IsNullOrEmpty(target)) return null;   // 解析失败 → 不用路径去重
                    // 目标必须是文件（有些 lnk 指向文件夹或 URL）
                    if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                        || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        return null;
                    try { if (!File.Exists(target)) return null; } catch { return null; }
                    // Arguments are case-sensitive content (URLs, scripts, profiles).
                    // Encode their UTF-8 bytes so an ordinal-ignore-case path map cannot
                    // collapse distinct entry points. The original launch path is untouched.
                    return ActionKey(target, link.Arguments, link.WorkingDirectory, link.WindowStyle, link.RunAs);
                }

                // 其他（.exe 等）：直接归一化
                return AppPaths.Normalize(p);
            }
            catch { return null; }
        }

        internal static string ActionKey(string target, string arguments, string workingDirectory, int style, bool runAs)
        {
            string args = (arguments ?? "").Trim();
            string directory = NormalizeWorkingDirectory(workingDirectory);
            string defaultDirectory = NormalizeWorkingDirectory(Path.GetDirectoryName(target));
            return AppPaths.Normalize(target) + (args.Length == 0 ? "" : "\0args:"
                + BitConverter.ToString(System.Text.Encoding.UTF8.GetBytes(args)))
                + (directory.Length == 0 || directory == defaultDirectory ? "" : "\0cwd:" + directory)
                + (style == 1 ? "" : "\0show:" + style)
                + (runAs ? "\0runas" : "");
        }

        internal static string NormalizeWorkingDirectory(string directory)
        { return AppPaths.Normalize(Environment.ExpandEnvironmentVariables(directory ?? "")).TrimEnd('\\'); }

        /// <summary>清空缓存（重新扫描时调用）。</summary>
        public static void Clear()
        {
            lock (gate)
            {
                cache.Clear();
                realResolves = 0;
                cacheHits = 0;
            }
        }
    }
}
