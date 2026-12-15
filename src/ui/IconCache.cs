using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Clover
{
    /// <summary>
    /// 应用图标缓存：
    /// 1) 进程内字典（同一路径只取一次）；
    /// 2) 磁盘缓存 config\iconcache\&lt;hash&gt;.png，键包含文件和快捷方式图标来源的修改时间与大小；
    /// 3) 启动时清理：太久没用（90 天）或数量过多（&gt;800）时删掉最旧的一批，
    ///    避免卸载过的软件把缓存目录撑大。
    /// 取不到的图标返回 null，由调用方显示首字占位，不抛异常。
    /// </summary>
    static class IconCache
    {
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szDisplayName;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 80)]
            public string szTypeName;
        }

        [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

        [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern uint ExtractIconEx(string file, int index, out IntPtr large, IntPtr small, uint count);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr hIcon);

        // ---------- 商店应用取图标用的 Shell 接口 ----------
        //
        // SHGetFileInfo 对 shell:AppsFolder\... 取不到图标（返回 0 句柄），
        // 必须走 IShellItemImageFactory —— 这是 Windows 给虚拟命名空间项
        // 提供缩略图/图标的官方接口。
        //
        // 为什么不用手写 IShellFolder + STRRET：
        //   实测那套接口的 Explicit 布局极易出错，抛出的异常连 ToString 都失败。
        //   IShellItemImageFactory 只需要一个方法，稳定得多。

        [System.Runtime.InteropServices.ComImport,
         System.Runtime.InteropServices.Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"),
         System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemImageFactory
        {
            [System.Runtime.InteropServices.PreserveSig]
            int GetImage(SIZE size, int flags, out IntPtr phbm);
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct SIZE
        {
            public int cx;
            public int cy;
        }

        [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid,
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Interface)] out object ppv);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr hObject);

        /// <summary>SIIGBF_ICONONLY：只取图标，不要缩略图。</summary>
        const int SIIGBF_ICONONLY = 0x8;

        const uint SHGFI_ICON = 0x0100;
        const uint SHGFI_LARGEICON = 0x0000;
        const uint SHGFI_USEFILEATTRIBUTES = 0x0010;

        const int MaxCacheFiles = 800;
        const int MaxAgeDays = 90;

        internal const int MemoryCacheCapacity = 128;
        static readonly object gate = new object();
        static readonly BoundedLruCache<string, ImageSource> memory =
            new BoundedLruCache<string, ImageSource>(MemoryCacheCapacity,
                StringComparer.OrdinalIgnoreCase);
        static string cacheDir;
        static bool cleaned;

        /// <summary>初始化缓存目录（应在启动时调用一次）。</summary>
        public static void Init(string baseDir)
        {
            try
            {
                string next = Path.Combine(baseDir, "config", "iconcache");
                Directory.CreateDirectory(next);
                lock (gate)
                {
                    if (!string.Equals(cacheDir, next, StringComparison.OrdinalIgnoreCase))
                    {
                        memory.Clear();
                        cleaned = false;
                    }
                    cacheDir = next;
                }
            }
            catch (Exception ex)
            {
                ErrorLog.Warn("图标缓存目录初始化失败: " + ex.Message);
                cacheDir = null;
            }
        }

        /// <summary>取应用图标；取不到返回 null。</summary>
        public static ImageSource Get(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;

            string prefix, target, iconFile;
            int iconIndex;
            string key = BuildKey(path, out prefix, out target, out iconFile, out iconIndex);
            if (key == null) return null;

            lock (gate)
            {
                ImageSource hit;
                if (memory.TryGetValue(key, out hit)) return hit;
            }

            ImageSource result = LoadFromDisk(key);
            if (result == null)
            {
                result = Extract(path, target, iconFile, iconIndex);
                if (result != null) SaveToDisk(key, result);
            }

            lock (gate)
            {
                memory.Set(key, result);
                // 同一路径的旧版本 key 顺手清掉，避免内存里堆积
                List<string> stale = null;
                foreach (string k in memory.KeysSnapshot())
                {
                    if (k == key) continue;
                    if (prefix != null && k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        if (stale == null) stale = new List<string>();
                        stale.Add(k);
                    }
                }
                if (stale != null) foreach (string k in stale) memory.Remove(k);
            }
            return result;
        }

        /// <summary>
        /// 系统文件夹图标。使用模拟目录属性，不触碰实际目录。
        /// </summary>
        internal static ImageSource GetFolderIcon()
        {
            SHFILEINFO info = new SHFILEINFO();
            try
            {
                SHGetFileInfo("folder", 0x10u,
                    ref info, (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(SHFILEINFO)),
                    SHGFI_ICON | SHGFI_LARGEICON | SHGFI_USEFILEATTRIBUTES);
                if (info.hIcon == IntPtr.Zero) return null;
                ImageSource source = Imaging.CreateBitmapSourceFromHIcon(info.hIcon,
                    Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            catch { return null; }
            finally { if (info.hIcon != IntPtr.Zero) DestroyIcon(info.hIcon); }
        }

        internal static int CachedCountForTest
        {
            get { lock (gate) return memory.Count; }
        }

        // 快捷方式单独换版：跳过旧的代理图标缓存，保留普通文件与 Windows 应用的缓存。
        const string ExtractVersion = "v2", ShortcutExtractVersion = "v3";

        static string BuildKey(string path, out string prefix, out string target, out string iconFile, out int iconIndex)
        {
            prefix = target = iconFile = null;
            iconIndex = 0;
            if (AppPaths.IsShellPath(path))
            {
                string aumid = AppPaths.ExtractAumid(path);
                return string.IsNullOrEmpty(aumid) ? null : ExtractVersion + "-shell-" + Hash(aumid.ToLowerInvariant());
            }

            string stamp = FileStamp(path);
            if (stamp == null) return null;
            bool shortcut = path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);
            prefix = (shortcut ? ShortcutExtractVersion : ExtractVersion) + "-" + Hash(path.ToLowerInvariant()) + "-";
            if (!shortcut) return prefix + stamp;

            var link = ShortcutResolver.Read(path);
            if (link == null) return prefix + stamp;
            string targetStamp = FileStamp(link.Target);
            if (targetStamp != null) target = link.Target;
            string icon = ReadIconPath(link.IconLocation, out iconIndex);
            string iconStamp = FileStamp(icon);
            if (iconStamp != null) iconFile = icon;

            // 程序或图标文件更新时，快捷方式本身可以完全没有变化。
            return prefix + stamp + "-" + Hash((target ?? "").ToLowerInvariant() + "\0" + targetStamp + "\0"
                + (iconFile ?? "").ToLowerInvariant() + "\0" + iconStamp + "\0" + iconIndex.ToString(CultureInfo.InvariantCulture));
        }

        static string FileStamp(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                var file = new FileInfo(path);
                return file.Exists ? file.LastWriteTimeUtc.Ticks.ToString("x") + "_" + file.Length.ToString("x") : null;
            }
            catch { return null; }
        }

        static string ReadIconPath(string location, out int index)
        {
            index = 0;
            if (string.IsNullOrWhiteSpace(location)) return null;
            string path = location.Trim();
            int comma = path.LastIndexOf(',');
            if (comma >= 0 && int.TryParse(path.Substring(comma + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out index))
                path = path.Substring(0, comma);
            path = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
            // 直接读取本地资源；其他形式留给 Windows Shell 的快捷方式处理。
            return path.Length > 3 && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/') ? path : null;
        }

        static string Hash(string text)
        {
            try
            {
                using (SHA1 sha = SHA1.Create())
                {
                    byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
                    StringBuilder sb = new StringBuilder(bytes.Length * 2);
                    foreach (byte b in bytes) sb.Append(b.ToString("x2"));
                    return sb.ToString();
                }
            }
            catch
            {
                // 极端情况下退化为简单哈希，仍可用
                return Math.Abs(text.GetHashCode()).ToString("x8");
            }
        }

        static string KeyToFile(string key)
        {
            if (string.IsNullOrEmpty(cacheDir)) return null;
            return Path.Combine(cacheDir, key + ".png");
        }

        static ImageSource LoadFromDisk(string key)
        {
            string file = KeyToFile(key);
            if (file == null) return null;
            try
            {
                if (!File.Exists(file)) return null;
                BitmapImage b = new BitmapImage();
                b.BeginInit();
                b.CacheOption = BitmapCacheOption.OnLoad;
                b.UriSource = new Uri(file, UriKind.Absolute);
                b.EndInit();
                b.Freeze();
                try { File.SetLastAccessTimeUtc(file, DateTime.UtcNow); } catch { }
                return b;
            }
            catch
            {
                return null;
            }
        }

        static void SaveToDisk(string key, ImageSource image)
        {
            string file = KeyToFile(key);
            if (file == null) return;
            try
            {
                BitmapSource bs = image as BitmapSource;
                if (bs == null) return;
                PngBitmapEncoder enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bs));

                string tmp = file + ".tmp";
                using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    enc.Save(fs);
                }
                if (File.Exists(file)) File.Delete(file);
                File.Move(tmp, file);

                CleanupOnce();
            }
            catch (Exception ex)
            {
                ErrorLog.Warn("写图标缓存失败: " + ex.Message);
            }
        }

        static ImageSource Extract(string path, string target, string iconFile, int iconIndex)
        {
            try
            {
                if (AppPaths.IsShellPath(path)) return ExtractShellIcon(path);
                // 代理 exe 可能只有通用图标。按快捷方式的指定资源取图，也不会带上叠加箭头。
                return ExtractResource(iconFile, iconIndex) ?? ExtractFileIcon(target) ?? ExtractFileIcon(path);
            }
            catch (Exception ex)
            {
                ErrorLog.Warn("提取图标失败: " + path + " -> " + ex.Message);
                return null;
            }
        }

        static ImageSource ExtractResource(string path, int index)
        {
            if (path == null) return null;
            IntPtr icon = IntPtr.Zero;
            try { return ExtractIconEx(path, index, out icon, IntPtr.Zero, 1) == 1 ? FromIcon(icon) : null; }
            catch { return null; }
            finally { if (icon != IntPtr.Zero) DestroyIcon(icon); }
        }

        static ImageSource ExtractFileIcon(string path)
        {
            if (path == null) return null;
            SHFILEINFO info = new SHFILEINFO();
            try
            {
                SHGetFileInfo(path, 0, ref info, (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(SHFILEINFO)), SHGFI_ICON | SHGFI_LARGEICON);
                return FromIcon(info.hIcon);
            }
            finally { if (info.hIcon != IntPtr.Zero) DestroyIcon(info.hIcon); }
        }

        static ImageSource FromIcon(IntPtr icon)
        {
            if (icon == IntPtr.Zero) return null;
            ImageSource image = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }

        /// <summary>
        /// 用 IShellItemImageFactory 取商店应用图标。
        /// 取不到返回 null（不抛异常）。
        /// </summary>
        static ImageSource ExtractShellIcon(string shellPath)
        {
            IntPtr hbmp = IntPtr.Zero;
            try
            {
                Guid iid = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
                object obj;
                SHCreateItemFromParsingName(shellPath, IntPtr.Zero, ref iid, out obj);
                if (obj == null) return null;

                IShellItemImageFactory factory = obj as IShellItemImageFactory;
                if (factory == null) return null;

                SIZE size = new SIZE();
                size.cx = 32;
                size.cy = 32;

                int hr = factory.GetImage(size, SIIGBF_ICONONLY, out hbmp);
                if (hr != 0 || hbmp == IntPtr.Zero) return null;

                // HBITMAP → WPF ImageSource
                BitmapSource src = Imaging.CreateBitmapSourceFromHBitmap(
                    hbmp, IntPtr.Zero, Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(32, 32));
                src.Freeze();
                return src;
            }
            catch (Exception ex)
            {
                ErrorLog.Warn("提取商店应用图标失败: " + shellPath + " -> " + ex.Message);
                return null;
            }
            finally
            {
                if (hbmp != IntPtr.Zero)
                {
                    try { DeleteObject(hbmp); } catch { }
                }
            }
        }

        /// <summary>每个进程只做一次：删掉过期条目，数量超限时删最旧的一半。</summary>
        static void CleanupOnce()
        {
            if (cleaned) return;
            cleaned = true;
            try
            {
                if (string.IsNullOrEmpty(cacheDir) || !Directory.Exists(cacheDir)) return;
                FileInfo[] files = new DirectoryInfo(cacheDir).GetFiles("*.png");
                if (files.Length == 0) return;

                DateTime cutoff = DateTime.UtcNow.AddDays(-MaxAgeDays);
                List<FileInfo> live = new List<FileInfo>();
                int removed = 0;
                foreach (FileInfo f in files)
                {
                    try
                    {
                        DateTime stamp = f.LastAccessTimeUtc > f.LastWriteTimeUtc ? f.LastAccessTimeUtc : f.LastWriteTimeUtc;
                        if (stamp < cutoff)
                        {
                            f.Delete();
                            removed++;
                        }
                        else
                        {
                            live.Add(f);
                        }
                    }
                    catch { }
                }

                if (live.Count > MaxCacheFiles)
                {
                    live.Sort(delegate(FileInfo a, FileInfo b) { return a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc); });
                    int drop = live.Count - MaxCacheFiles;
                    for (int i = 0; i < drop; i++)
                    {
                        try { live[i].Delete(); removed++; } catch { }
                    }
                }

                if (removed > 0) Ui.Log("图标缓存清理: 删除 " + removed + " 个旧条目");
            }
            catch { }
        }
    }
}
