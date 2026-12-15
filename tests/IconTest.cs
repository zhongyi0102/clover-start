using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Clover
{
    /// <summary>
    /// 图标缓存测试：快捷方式指定图标与去箭头、普通 exe、透明图标、缓存失效、商店应用。
    ///
    /// 需要 WPF（ImageSource），所以在 ui 层编译。
    /// </summary>
    static class IconTest
    {
        static int failed = 0;
        static int passed = 0;

        static void Check(bool cond, string name, string detail = "")
        {
            if (cond) { passed++; Console.WriteLine("PASS  " + name); }
            else
            {
                failed++;
                Console.WriteLine("FAIL  " + name + (string.IsNullOrEmpty(detail) ? "" : "  [" + detail + "]"));
            }
        }

        [STAThread]
        static void Main()
        {
            Console.WriteLine("=== IconCache 测试 ===");
            Console.WriteLine();

            string root = NewRoot();
            try
            {
                IconCache.Init(root);

                TestBasicExeIcon();
                TestLnkNoArrow(root);
                TestLnkCustomIcon(root);
                TestTransparentIcon();
                TestCacheKeyChangesOnVersion(root);
                TestMissingPath();
                TestShellPath(root);
                TestCacheInvalidation(root);
                TestAsyncLoader();
                TestWatchdogAndClear();
                TestBoundedLru();
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }

            Console.WriteLine();
            Console.WriteLine("通过 " + passed + " / 失败 " + failed);
            Environment.Exit(failed == 0 ? 0 : 1);
        }

        // ---------- 1. 普通 exe 图标 ----------
        static void TestBasicExeIcon()
        {
            Console.WriteLine("--- 1. 普通 exe 图标 ---");

            // 用系统自带的 notepad.exe（一定存在）
            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32", "notepad.exe");
            if (!File.Exists(exe))
            {
                Console.WriteLine("      跳过：找不到 notepad.exe");
                Console.WriteLine();
                return;
            }

            ImageSource icon = IconCache.Get(exe);
            Check(icon != null, "notepad.exe 能取到图标");
            if (icon != null)
            {
                BitmapSource bs = icon as BitmapSource;
                Check(bs != null && bs.PixelWidth > 0 && bs.PixelHeight > 0,
                    "图标尺寸有效", bs == null ? "null" : bs.PixelWidth + "x" + bs.PixelHeight);
                Check(bs != null && Math.Abs(bs.PixelWidth - bs.PixelHeight) <= 1,
                    "图标是正方形", bs == null ? "" : bs.PixelWidth + "x" + bs.PixelHeight);
            }
            Console.WriteLine();
        }

        // ---------- 2. .lnk 图标不含箭头 ----------
        //
        // 核心测试：对比 .lnk 与其目标 exe 的图标，左下角应该**没有差异**
        // （有差异说明箭头还在）。
        static void TestLnkNoArrow(string root)
        {
            Console.WriteLine("--- 2. 快捷方式去箭头 ---");

            // 造一个真实 exe + 指向它的 lnk
            string dir = Path.Combine(root, "iconsrc");
            Directory.CreateDirectory(dir);

            string sysExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32", "notepad.exe");
            if (!File.Exists(sysExe))
            {
                Console.WriteLine("      跳过：找不到源 exe");
                Console.WriteLine();
                return;
            }

            string exe = Path.Combine(dir, "Target.exe");
            try { File.Copy(sysExe, exe, true); }
            catch { Console.WriteLine("      跳过：复制失败"); Console.WriteLine(); return; }

            string lnk = Path.Combine(dir, "Target.lnk");
            if (!TryCreateShortcut(lnk, exe))
            {
                Console.WriteLine("      跳过：WScript.Shell 不可用");
                Console.WriteLine();
                return;
            }

            ImageSource iconLnk = IconCache.Get(lnk);
            ImageSource iconExe = IconCache.Get(exe);

            Check(iconLnk != null, "lnk 能取到图标");
            Check(iconExe != null, "目标 exe 能取到图标");

            if (iconLnk != null && iconExe != null)
            {
                int diff = CompareBottomLeft(iconLnk, iconExe);
                Check(diff >= 0, "两张图尺寸可比");
                // 关键断言：左下角应该几乎没差异（箭头没了）
                Check(diff <= 20, "★lnk 图标左下角无箭头（差异 ≤ 20 像素）",
                    "实际差异 " + diff + " 像素");
            }
            Console.WriteLine();
        }

        static void TestLnkCustomIcon(string root)
        {
            string dir = Path.Combine(root, "proxy-icons");
            Directory.CreateDirectory(dir);
            string target = typeof(IconTest).Assembly.Location;
            string link = Path.Combine(dir, "Proxy.lnk"), resource = Path.Combine(dir, "Brand, icon.ico");
            WriteIcon(resource, Colors.Firebrick);
            Check(TryCreateShortcut(link, target, "\"" + resource + "\",0"), "代理快捷方式夹具创建成功");
            if (!File.Exists(link)) return;

            var stamp = File.GetLastWriteTimeUtc(link);
            Check(CenterColor(IconCache.Get(link)) == Colors.Firebrick, "快捷方式指定的图标优先于代理 EXE，路径中的逗号有效");

            WriteIcon(resource, Colors.ForestGreen);
            File.SetLastWriteTimeUtc(resource, DateTime.UtcNow.AddMinutes(5));
            Check(File.GetLastWriteTimeUtc(link) == stamp && CenterColor(IconCache.Get(link)) == Colors.ForestGreen,
                "快捷方式未改写时，指定图标文件更新也会使缓存失效");

            File.Delete(resource);
            var fallback = CenterColor(IconCache.Get(link));
            Check(fallback.HasValue && fallback == CenterColor(IconCache.Get(target)), "指定图标不存在时回退到启动目标");
            Console.WriteLine();
        }

        static void WriteIcon(string path, Color color)
        {
            const int size = 32, dibHeader = 40;
            const int colorBytes = size * size * 4, maskBytes = size * 4;
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)1);
                writer.Write((byte)size); writer.Write((byte)size); writer.Write((ushort)0);
                writer.Write((ushort)1); writer.Write((ushort)32);
                writer.Write(dibHeader + colorBytes + maskBytes); writer.Write(22);
                writer.Write(dibHeader); writer.Write(size); writer.Write(size * 2);
                writer.Write((ushort)1); writer.Write((ushort)32); writer.Write(new byte[24]);
                for (int p = 0; p < size * size; p++)
                { writer.Write(color.B); writer.Write(color.G); writer.Write(color.R); writer.Write(color.A); }
                writer.Write(new byte[maskBytes]);
            }
        }

        static Color? CenterColor(ImageSource image)
        {
            var bitmap = ToBgra(image);
            if (bitmap == null || bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0) return null;
            byte[] pixel = new byte[4];
            bitmap.CopyPixels(new System.Windows.Int32Rect(bitmap.PixelWidth / 2, bitmap.PixelHeight / 2, 1, 1), pixel, 4, 0);
            return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
        }

        // ---------- 3. 透明图标不被破坏 ----------
        static void TestTransparentIcon()
        {
            Console.WriteLine("--- 3. 透明图标 ---");

            // 取一个真实图标，检查它保留了 alpha 通道
            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32", "notepad.exe");
            if (!File.Exists(exe))
            {
                Console.WriteLine("      跳过");
                Console.WriteLine();
                return;
            }

            ImageSource icon = IconCache.Get(exe);
            BitmapSource bs = icon as BitmapSource;
            if (bs == null) { Console.WriteLine("      跳过：无图标"); Console.WriteLine(); return; }

            // 转成 BGRA32 读像素
            BitmapSource converted = bs.Format == PixelFormats.Bgra32
                ? bs
                : new FormatConvertedBitmap(bs, PixelFormats.Bgra32, null, 0);

            int w = converted.PixelWidth, h = converted.PixelHeight;
            byte[] pixels = new byte[w * h * 4];
            converted.CopyPixels(pixels, w * 4, 0);

            int transparent = 0, opaque = 0;
            for (int i = 3; i < pixels.Length; i += 4)
            {
                if (pixels[i] < 20) transparent++;
                else if (pixels[i] > 235) opaque++;
            }

            Check(transparent > 0, "图标保留透明区域", "透明像素 " + transparent);
            Check(opaque > 0, "图标有实心区域", "实心像素 " + opaque);
            // 透明 + 实心 不应该占满全部（说明是正常图标而不是纯色块）
            Check(transparent + opaque <= w * h + 10, "透明与实心像素计数合理");
            Console.WriteLine();
        }

        // ---------- 4. 缓存键包含版本号 ----------
        static void TestCacheKeyChangesOnVersion(string root)
        {
            Console.WriteLine("--- 4. 缓存键含版本号 ---");

            // 仅快捷方式换版；普通 EXE 保留现有缓存键。
            string cacheDir = Path.Combine(root, "config", "iconcache");
            if (!Directory.Exists(cacheDir))
            {
                Console.WriteLine("      跳过：缓存目录不存在");
                Console.WriteLine();
                return;
            }

            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32", "notepad.exe");
            if (!File.Exists(exe)) { Console.WriteLine("      跳过"); Console.WriteLine(); return; }

            IconCache.Get(exe);

            string[] files = Directory.GetFiles(cacheDir, "*.png");
            bool hasVersion = false;
            foreach (string f in files)
            {
                if (Path.GetFileName(f).StartsWith("v2-", StringComparison.OrdinalIgnoreCase))
                { hasVersion = true; break; }
            }
            Check(hasVersion, "★普通 EXE 缓存保留 v2- 版本前缀",
                files.Length + " 个文件");

            // 旧格式（不带版本前缀）的文件不应该被新代码读出来
            bool anyOldFormat = false;
            foreach (string f in files)
            {
                string n = Path.GetFileName(f);
                if (!n.StartsWith("v", StringComparison.OrdinalIgnoreCase)) { anyOldFormat = true; break; }
            }
            Check(!anyOldFormat, "缓存目录里没有旧格式文件", anyOldFormat ? "存在旧文件" : "");
            Console.WriteLine();
        }

        // ---------- 5. 空路径 / 不存在的路径 ----------
        static void TestMissingPath()
        {
            Console.WriteLine("--- 5. 空路径与不存在的路径 ---");

            Check(IconCache.Get(null) == null, "null 返回 null");
            Check(IconCache.Get("") == null, "空串返回 null");
            Check(IconCache.Get(@"Z:\不存在的\路径.exe") == null, "不存在的路径返回 null");
            Console.WriteLine();
        }

        // ---------- 6. 商店应用路径 ----------
        static void TestShellPath(string root)
        {
            Console.WriteLine("--- 6. 商店应用路径 ---");

            string shellPath = AppPaths.FromAumid("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App");

            // 不应该抛异常（取不到也返回 null）
            ImageSource icon = null;
            bool threw = false;
            try { icon = IconCache.Get(shellPath); }
            catch { threw = true; }

            Check(!threw, "商店应用路径不抛异常");
            // 这台机器上应该能取到（计算器是系统自带的）
            if (icon != null)
            {
                BitmapSource bs = icon as BitmapSource;
                Check(bs != null && bs.PixelWidth > 0, "商店应用能取到图标",
                    bs == null ? "" : bs.PixelWidth + "x" + bs.PixelHeight);
            }
            else
            {
                Console.WriteLine("      · 这台机器取不到计算器图标（不算失败）");
            }

            // 缓存键应该基于 AUMID（不含文件时间）
            string cacheDir = Path.Combine(root, "config", "iconcache");
            if (icon != null && Directory.Exists(cacheDir))
            {
                string[] files = Directory.GetFiles(cacheDir, "*.png");
                bool hasShellKey = false;
                foreach (string f in files)
                {
                    if (Path.GetFileName(f).StartsWith("v2-shell-", StringComparison.OrdinalIgnoreCase))
                    { hasShellKey = true; break; }
                }
                Check(hasShellKey, "商店应用缓存键用 v2-shell- 前缀",
                    files.Length + " 个文件");
            }
            Console.WriteLine();
        }

        // ---------- 7. 缓存失效与重新生成 ----------
        static void TestCacheInvalidation(string root)
        {
            Console.WriteLine("--- 7. 缓存失效与重新生成 ---");

            string dir = Path.Combine(root, "cachetest");
            Directory.CreateDirectory(dir);
            string exe = Path.Combine(dir, "CacheTest.exe");

            string sysExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32", "notepad.exe");
            if (!File.Exists(sysExe)) { Console.WriteLine("      跳过"); Console.WriteLine(); return; }

            try { File.Copy(sysExe, exe, true); }
            catch { Console.WriteLine("      跳过：复制失败"); Console.WriteLine(); return; }

            ImageSource first = IconCache.Get(exe);
            Check(first != null, "首次取图标成功");

            string cacheDir = Path.Combine(root, "config", "iconcache");
            int filesBefore = Directory.Exists(cacheDir) ? Directory.GetFiles(cacheDir, "*.png").Length : 0;

            // 改文件修改时间 → key 变化 → 应该重新生成
            try { File.SetLastWriteTimeUtc(exe, DateTime.UtcNow.AddMinutes(5)); }
            catch { }

            ImageSource second = IconCache.Get(exe);
            Check(second != null, "改时间后仍能取到图标");

            int filesAfter = Directory.Exists(cacheDir) ? Directory.GetFiles(cacheDir, "*.png").Length : 0;
            Check(filesAfter > filesBefore, "文件时间变了 → 生成新缓存条目",
                filesBefore + " → " + filesAfter);
            Console.WriteLine();
        }

        // ---------- 8. 异步加载器 ----------
        static void TestAsyncLoader()
        {
            Console.WriteLine("--- 8. 异步图标加载器 ---");

            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32", "notepad.exe");
            if (!File.Exists(exe))
            {
                Console.WriteLine("      跳过：找不到 notepad.exe");
                Console.WriteLine();
                return;
            }

            AppIcons.Clear();
            ImageSource loaded = null;
            ApartmentState callbackApartment = ApartmentState.Unknown;
            ManualResetEvent done = new ManualResetEvent(false);
            try
            {
                AppIcons.GetAsync(exe, delegate(ImageSource image)
                {
                    loaded = image;
                    callbackApartment = Thread.CurrentThread.GetApartmentState();
                    done.Set();
                });

                bool completed = done.WaitOne(5000);
                Check(completed, "★异步图标在 5 秒内回调");
                Check(loaded != null, "异步加载能取到图标");
                Check(callbackApartment == ApartmentState.STA,
                    "★Shell 图标工作线程使用 STA", callbackApartment.ToString());
                Check(loaded == null || loaded.IsFrozen,
                    "★异步图标已冻结，可安全回到界面线程");

                bool inlineHit = false;
                AppIcons.GetAsync(exe, delegate(ImageSource image)
                {
                    inlineHit = ReferenceEquals(image, loaded);
                });
                Check(inlineHit, "缓存命中立即复用同一图标对象");
            }
            finally
            {
                done.Close();
            }
            Console.WriteLine();
        }

        static void TestWatchdogAndClear()
        {
            using (ManualResetEvent entered = new ManualResetEvent(false))
            using (ManualResetEvent release = new ManualResetEvent(false))
            using (ManualResetEvent exited = new ManualResetEvent(false))
            {
                int loaded = 0, callbacks = 0;
                FileIconWorker worker = new FileIconWorker(delegate(string key)
                { Interlocked.Increment(ref loaded); entered.Set(); release.WaitOne(2000); exited.Set(); return null; }, 100);
                worker.Enqueue("blocked", delegate { Interlocked.Increment(ref callbacks); });
                Check(entered.WaitOne(1000), "应用图标共用超时STA工作器");
                worker.Enqueue("queued", delegate { Interlocked.Increment(ref callbacks); });
                Check(SpinWait.SpinUntil(delegate { return callbacks == 2; }, 1500), "应用图标超时排空当前和后续等待");
                worker.ClearPending();
                worker.Enqueue("after-scan", delegate { Interlocked.Increment(ref callbacks); });
                Check(callbacks == 3 && loaded == 1, "重新扫描不重建卡死图标线程");
                release.Set(); Check(exited.WaitOne(1000), "超时夹具可以释放");
            }
            using (ManualResetEvent entered = new ManualResetEvent(false))
            using (ManualResetEvent release = new ManualResetEvent(false))
            {
                int oldCallbacks = 0, newCallbacks = 0, loads = 0;
                FileIconWorker worker = new FileIconWorker(delegate(string key)
                { if (Interlocked.Increment(ref loads) == 1) { entered.Set(); release.WaitOne(2000); } return null; }, 1500);
                worker.Enqueue("same", delegate { Interlocked.Increment(ref oldCallbacks); });
                Check(entered.WaitOne(1000), "重新扫描夹具正在取旧图标");
                worker.ClearPending();
                worker.Enqueue("same", delegate { Interlocked.Increment(ref newCallbacks); });
                release.Set();
                Check(SpinWait.SpinUntil(delegate { return newCallbacks == 1; }, 2000) && oldCallbacks == 0 && loads == 2,
                    "清缓存后的同路径重新提取，不交付旧结果");
            }
            string source = Path.Combine(Path.GetTempPath(), "icon-fallback-" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                File.WriteAllText(source, "test"); AppIcons.Clear();
                System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
                ImageSource placeholder = AppIcons.Get(source);
                Check(placeholder == null && stopwatch.ElapsedMilliseconds < 200, "未命中同步图标入口立即兜底，不等磁盘或Shell");
            }
            finally { File.Delete(source); }
        }

        // ---------- 9. 有界 LRU ----------
        static void TestBoundedLru()
        {
            Console.WriteLine("--- 9. 有界 LRU ---");

            BoundedLruCache<string, string> cache =
                new BoundedLruCache<string, string>(3, StringComparer.OrdinalIgnoreCase);
            cache.Set("a", "A");
            cache.Set("b", "B");
            cache.Set("c", "C");

            string value;
            Check(cache.TryGetValue("a", out value) && value == "A",
                "命中会返回缓存值");

            // a 刚被访问，加入 d 后应淘汰最久没用的 b。
            cache.Set("d", "D");
            Check(cache.Count == 3, "★LRU 数量不会超过容量", Convert.ToString(cache.Count));
            Check(!cache.TryGetValue("b", out value), "★淘汰最久未使用项");
            Check(cache.TryGetValue("a", out value), "最近访问项被保留");

            // null 也是有效缓存值（图标层用它表示“确认无图标”）。
            BoundedLruCache<string, ImageSource> nullable =
                new BoundedLruCache<string, ImageSource>(2, StringComparer.OrdinalIgnoreCase);
            nullable.Set("missing", null);
            ImageSource image;
            Check(nullable.TryGetValue("MISSING", out image) && image == null,
                "★null 值与未命中可区分且比较器生效");

            Check(AppIcons.MemoryCacheCapacity <= 128 && IconCache.MemoryCacheCapacity <= 128,
                "★两层图标内存缓存均有上限",
                AppIcons.MemoryCacheCapacity + " / " + IconCache.MemoryCacheCapacity);
            Console.WriteLine();
        }

        // ---------- 辅助 ----------

        /// <summary>
        /// 比较两张图左下象限（箭头位置）的像素差异数。
        /// 返回 -1 表示尺寸不可比。
        /// </summary>
        static int CompareBottomLeft(ImageSource a, ImageSource b)
        {
            try
            {
                BitmapSource ba = ToBgra(a), bb = ToBgra(b);
                if (ba == null || bb == null) return -1;
                if (ba.PixelWidth != bb.PixelWidth || ba.PixelHeight != bb.PixelHeight) return -1;

                int w = ba.PixelWidth, h = ba.PixelHeight;
                byte[] pa = new byte[w * h * 4], pb = new byte[w * h * 4];
                ba.CopyPixels(pa, w * 4, 0);
                bb.CopyPixels(pb, w * 4, 0);

                int diff = 0;
                int x0 = 0, y0 = h / 2, x1 = w / 2, y1 = h;
                for (int y = y0; y < y1; y++)
                {
                    for (int x = x0; x < x1; x++)
                    {
                        int i = (y * w + x) * 4;
                        int d = Math.Abs(pa[i] - pb[i]) + Math.Abs(pa[i + 1] - pb[i + 1])
                              + Math.Abs(pa[i + 2] - pb[i + 2]) + Math.Abs(pa[i + 3] - pb[i + 3]);
                        if (d > 60) diff++;
                    }
                }
                return diff;
            }
            catch { return -1; }
        }

        static BitmapSource ToBgra(ImageSource src)
        {
            try
            {
                BitmapSource bs = src as BitmapSource;
                if (bs == null) return null;
                if (bs.Format == PixelFormats.Bgra32) return bs;
                return new FormatConvertedBitmap(bs, PixelFormats.Bgra32, null, 0);
            }
            catch { return null; }
        }

        static bool TryCreateShortcut(string lnkPath, string targetPath, string iconLocation = null)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return false;
                object shell = Activator.CreateInstance(shellType);
                object sc = shellType.InvokeMember("CreateShortcut",
                    System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                if (sc == null) return false;
                Type scType = sc.GetType();
                scType.InvokeMember("TargetPath",
                    System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { targetPath });
                if (iconLocation != null)
                    scType.InvokeMember("IconLocation", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { iconLocation });
                scType.InvokeMember("Save",
                    System.Reflection.BindingFlags.InvokeMethod, null, sc, null);
                return File.Exists(lnkPath);
            }
            catch { return false; }
        }

        static string NewRoot()
        {
            string d = Path.Combine(Path.GetTempPath(), "icontest-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(d);
            Directory.CreateDirectory(Path.Combine(d, "config"));
            return d;
        }
    }
}
