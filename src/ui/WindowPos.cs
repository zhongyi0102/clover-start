using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Forms;
using System.Web.Script.Serialization;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>
    /// 窗口位置记忆：记住设置 / 整理与隐藏 / 外观三个窗口的位置与尺寸。
    ///
    /// ── 存哪里 ──
    ///
    /// `config\window-positions.json`，一个文件存所有窗口：
    ///
    /// <code>
    /// {
    ///   "settings":  { "left": 100, "top": 80, "width": 500, "height": 640, "maximized": false },
    ///   "organize":  { "left": 300, "top": 120, "width": 560, "height": 700, "maximized": false },
    ///   "appearance":{ "left": 420, "top": 100, "width": 420, "height": 620, "maximized": false }
    /// }
    /// </code>
    ///
    /// ── 为什么只记三个窗口 ──
    ///
    /// 确认框 / 输入框 / 批量预览是一次性小弹窗，记忆位置反而怪
    /// （下次出现时可能在屏幕角落）。只有长期使用的设置类窗口值得记。
    ///
    /// ── 关键约束 ──
    ///
    ///   1. **最大化时存 RestoreBounds** —— WPF 的 Left/Top/Width/Height
    ///      在最大化状态下是屏幕尺寸，直接存下来下次还原就是满屏。
    ///      必须用 `RestoreBounds` 取"还原后的框"，另存 `maximized` 标记。
    ///   2. **读回时和 MinWidth/MinHeight 取较大值** —— 防止旧记录把窗口压得过小。
    ///   3. **多显示器越界纠正** —— 用窗口标题栏是否落在**任意一块**显示器工作区判断，
    ///      而不是只对主屏判断。换显示器后跑到屏外就拉回最近的屏幕。
    ///   4. **损坏 / 缺字段 → 整体回退 CenterOwner**，不报错、不弹窗。
    ///   5. **写入失败静默** —— 只读目录、被占用都只记日志。
    ///   6. **保存时先读整个文件，只改自己那一项再写回** —— 三个窗口不互相覆盖。
        ///   7. **DPI**：旧 DIP 字段兼容保留；新物理像素字段用于跨屏校正，
        ///      HWND 建立后用物理坐标定位，不把 WPF DIP 与屏幕像素直接比较。
    /// </summary>
    public static class WindowPos
    {
        /// <summary>窗口标识（配置文件里的 key）。</summary>
        public const string Settings = "settings";
        public const string Organize = "organize";
        public const string Appearance = "appearance";

        static string PathOf(string baseDir)
        {
            return System.IO.Path.Combine(baseDir, "config", "window-positions.json");
        }

        // ========== 读取 ==========

        /// <summary>
        /// 读整个文件成字典。文件不存在 / 损坏 → 返回空字典（不抛异常）。
        /// </summary>
        static Dictionary<string, object> ReadAll(string baseDir)
        {
            Dictionary<string, object> result = new Dictionary<string, object>();
            try
            {
                string path = PathOf(baseDir);
                if (!File.Exists(path)) return result;

                string json = JsonIO.Read(path);
                if (string.IsNullOrEmpty(json)) return result;

                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = int.MaxValue;
                Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(json);
                if (d == null) return result;
                return d;
            }
            catch (Exception ex)
            {
                try { Log.Warn("读取 window-positions.json 失败，回退默认位置: " + ex.Message); } catch { }
                return new Dictionary<string, object>();
            }
        }

        /// <summary>
        /// 把一个窗口恢复到上次的位置与尺寸。
        ///
        /// 返回 true = 恢复成功（调用方不要再设 CenterOwner）；
        /// 返回 false = 无记录或记录无效（调用方保持 CenterOwner）。
        /// </summary>
        public static bool Restore(string baseDir, string key, Window w)
        {
            try
            {
                if (string.IsNullOrEmpty(baseDir) || string.IsNullOrEmpty(key) || w == null) return false;

                Dictionary<string, object> all = ReadAll(baseDir);

                object raw;
                if (!all.TryGetValue(key, out raw) || raw == null) return false;

                Dictionary<string, object> d = raw as Dictionary<string, object>;
                if (d == null) return false;

                // ---- 逐字段读，缺任何一个都整体回退 ----
                double left, top, width, height;
                if (!TryNum(d, "left", out left)) return false;
                if (!TryNum(d, "top", out top)) return false;
                if (!TryNum(d, "width", out width)) return false;
                if (!TryNum(d, "height", out height)) return false;

                // ---- 和最小尺寸取较大值 ----
                double minW = w.MinWidth > 0 ? w.MinWidth : 0;
                double minH = w.MinHeight > 0 ? w.MinHeight : 0;
                if (width < minW) width = minW;
                if (height < minH) height = minH;

                // 非有限值一律拒绝
                if (double.IsNaN(width) || double.IsInfinity(width)) return false;
                if (double.IsNaN(height) || double.IsInfinity(height)) return false;
                if (double.IsNaN(left) || double.IsInfinity(left)) return false;
                if (double.IsNaN(top) || double.IsInfinity(top)) return false;

                // ---- 越界纠正 ----
                double scale = WindowScale(w);
                double px = 0, py = 0, pw = 0, ph = 0;
                bool physical = TryNum(d, "physicalLeft", out px) && TryNum(d, "physicalTop", out py)
                    && TryNum(d, "physicalWidth", out pw) && TryNum(d, "physicalHeight", out ph);
                double savedScale;
                if (physical && TryNum(d, "pixelScale", out savedScale) && Finite(savedScale) && savedScale > 0)
                {
                    pw = pw / savedScale * scale;
                    ph = ph / savedScale * scale;
                }
                if (!physical) { px = left * scale; py = top * scale; pw = width * scale; ph = height * scale; }
                if (!Finite(px) || !Finite(py) || !Finite(pw) || !Finite(ph) || pw <= 0 || ph <= 0) return false;
                Rect corrected = ClampPhysical(new Rect(px, py, Math.Max(pw, minW * scale), Math.Max(ph, minH * scale)));
                left = corrected.Left / scale; top = corrected.Top / scale;
                width = Math.Max(minW, corrected.Width / scale); height = Math.Max(minH, corrected.Height / scale);

                // 先设尺寸再设位置（WPF 里顺序不影响，但这样布局更稳）
                w.Width = width;
                w.Height = height;
                w.Left = left;
                w.Top = top;

                // Legacy DIP records remain readable. New records carry actual screen pixels;
                // place them only after HWND creation, without changing process DPI awareness.
                Action place = delegate
                {
                    IntPtr handle = new WindowInteropHelper(w).Handle;
                    if (handle != IntPtr.Zero) PlacePhysical(w, corrected);
                };
                if (new WindowInteropHelper(w).Handle != IntPtr.Zero) place();
                else w.SourceInitialized += delegate { place(); };

                // ---- 最大化标记 ----
                bool maximized = false;
                object mv;
                if (d.TryGetValue("maximized", out mv) && mv != null)
                {
                    try { maximized = Convert.ToBoolean(mv); } catch { maximized = false; }
                }
                if (maximized) w.WindowState = WindowState.Maximized;

                return true;
            }
            catch (Exception ex)
            {
                try { Log.Warn("恢复窗口位置失败: " + key + " -> " + ex.Message); } catch { }
                return false;
            }
        }

        // ========== 写入 ==========

        /// <summary>
        /// 保存一个窗口的位置与尺寸。
        ///
        /// **先读入整个文件，只改自己那一项再写回** —— 三个窗口不互相覆盖。
        /// 写入失败静默（只记日志）。
        /// </summary>
        public static void Save(string baseDir, string key, Window w)
        {
            try
            {
                if (string.IsNullOrEmpty(baseDir) || string.IsNullOrEmpty(key) || w == null) return;

                // ---- 取"还原后的框" ----
                //
                // 最大化时 Left/Top/Width/Height 是屏幕尺寸，直接存下来
                // 下次还原就是满屏。必须用 RestoreBounds。
                Rect bounds;
                bool maximized = (w.WindowState == WindowState.Maximized);
                bool normal = w.WindowState == WindowState.Normal;

                if (!normal)
                {
                    bounds = w.RestoreBounds;
                    // RestoreBounds 在从未还原过时可能是 Empty
                    if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
                        return;   // 拿不到有效还原框 → 不写，保留旧记录
                }
                else
                {
                    bounds = new Rect(w.Left, w.Top, w.Width, w.Height);
                    if (bounds.Width <= 0 || bounds.Height <= 0) return;
                }

                // 非有限值拒绝
                if (double.IsNaN(bounds.X) || double.IsInfinity(bounds.X)) return;
                if (double.IsNaN(bounds.Y) || double.IsInfinity(bounds.Y)) return;
                if (double.IsNaN(bounds.Width) || double.IsInfinity(bounds.Width)) return;
                if (double.IsNaN(bounds.Height) || double.IsInfinity(bounds.Height)) return;

                // ---- 读全量，改自己那一项 ----
                Dictionary<string, object> all = ReadAll(baseDir);

                Dictionary<string, object> mine = new Dictionary<string, object>();
                mine["left"] = Math.Round(bounds.X, 1);
                mine["top"] = Math.Round(bounds.Y, 1);
                mine["width"] = Math.Round(bounds.Width, 1);
                mine["height"] = Math.Round(bounds.Height, 1);
                mine["maximized"] = maximized;
                Native.RECT actual = new Native.RECT();
                IntPtr handle = new WindowInteropHelper(w).Handle;
                bool hasPhysical = handle != IntPtr.Zero && (normal
                    ? Native.GetWindowRectPhysical(handle, out actual)
                    : Native.GetRestoreRectPhysical(handle, out actual));
                if (hasPhysical)
                {
                    mine["physicalLeft"] = actual.Left; mine["physicalTop"] = actual.Top;
                    mine["physicalWidth"] = actual.Right - actual.Left; mine["physicalHeight"] = actual.Bottom - actual.Top;
                    mine["pixelScale"] = (actual.Right - actual.Left) / bounds.Width;
                }
                else if (handle == IntPtr.Zero && normal)
                {
                    double scale = WindowScale(w);
                    mine["physicalLeft"] = bounds.Left * scale; mine["physicalTop"] = bounds.Top * scale;
                    mine["physicalWidth"] = bounds.Width * scale; mine["physicalHeight"] = bounds.Height * scale;
                    mine["pixelScale"] = scale;
                }
                // If native placement cannot be read, save only legacy DIP fields.
                // Fabricated physical coordinates would override the valid fallback next time.

                all[key] = mine;

                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = int.MaxValue;
                JsonIO.WriteAtomic(PathOf(baseDir), ser.Serialize(all));
            }
            catch (Exception ex)
            {
                // 只读目录 / 被占用 → 静默，只记一条日志
                try { Log.Warn("保存窗口位置失败: " + key + " -> " + ex.Message); } catch { }
            }
        }

        // ========== 越界纠正 ==========

        /// <summary>
        /// 兼容旧 DIP 调用：统一转成物理像素，再依据最近显示器工作区纠正。
        ///
        /// ── 为什么不能用主屏判断 ──
        ///
        /// 用户可能在副屏上开窗口。只对 `SystemParameters.PrimaryScreenWidth`
        /// 判断的话，副屏上的窗口会被误判成越界、被硬拉回主屏。
        ///
        /// ── 判断标准 ──
        ///
        /// 尽量保持位置与尺寸，并保证标题栏和底部操作可达。
        /// </summary>
        public static void ClampToVisible(double left, double top, double width, double height,
            out double outLeft, out double outTop)
        {
            double scale = WindowScale(null);
            Rect corrected = ClampPhysical(new Rect(left * scale, top * scale, width * scale, height * scale));
            outLeft = corrected.Left / scale; outTop = corrected.Top / scale;
        }

        static bool Finite(double value) { return !double.IsNaN(value) && !double.IsInfinity(value); }
        internal static Rect WorkAreaDip(Window w)
        {
            double scale = WindowScale(w);
            IntPtr handle = w == null ? IntPtr.Zero : new WindowInteropHelper(w).Handle;
            System.Drawing.Rectangle area = handle == IntPtr.Zero
                ? Screen.PrimaryScreen.WorkingArea : Screen.FromHandle(handle).WorkingArea;
            return new Rect(area.Left / scale, area.Top / scale, area.Width / scale, area.Height / scale);
        }

        static double WindowScale(Window w)
        {
            PresentationSource source = w == null ? null : PresentationSource.FromVisual(w);
            if (source != null && source.CompositionTarget != null) return source.CompositionTarget.TransformToDevice.M11;
            try { uint dpi = Native.GetDpiForSystem(); if (dpi > 0) return dpi / 96.0; } catch { }
            return 1;
        }

        internal static Rect FitPhysical(Rect bounds, Rect work)
        {
            double width = Math.Min(bounds.Width, work.Width), height = Math.Min(bounds.Height, work.Height);
            return new Rect(Math.Max(work.Left, Math.Min(bounds.Left, work.Right - width)),
                Math.Max(work.Top, Math.Min(bounds.Top, work.Bottom - height)), width, height);
        }

        internal static Rect ClampPhysical(Rect bounds)
        {
            try
            {
                Native.RECT pixels = new Native.RECT { Left = checked((int)bounds.Left), Top = checked((int)bounds.Top),
                    Right = checked((int)bounds.Right), Bottom = checked((int)bounds.Bottom) };
                Native.MONITORINFO monitor;
                if (Native.TryGetMonitorInfoForRect(pixels, out monitor))
                {
                    Native.RECT work = monitor.rcWork;
                    return FitPhysical(bounds, new Rect(work.Left, work.Top, work.Right - work.Left, work.Bottom - work.Top));
                }
            }
            catch { }
            return bounds;
        }

        static void PlacePhysical(Window w, Rect pixels)
        {
            Native.SetWindowPosPhysical(new WindowInteropHelper(w).Handle, IntPtr.Zero,
                (int)Math.Round(pixels.Left), (int)Math.Round(pixels.Top),
                (int)Math.Round(pixels.Width), (int)Math.Round(pixels.Height), Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        }

        internal static void EnsureVisible(Window w)
        {
            if (w == null || w.WindowState != WindowState.Normal) return;
            Native.RECT pixels;
            IntPtr handle = new WindowInteropHelper(w).Handle;
            if (handle != IntPtr.Zero && Native.GetWindowRectPhysical(handle, out pixels))
            {
                Rect before = new Rect(pixels.Left, pixels.Top, pixels.Right - pixels.Left, pixels.Bottom - pixels.Top);
                Rect after = ClampPhysical(before);
                if (before != after) PlacePhysical(w, after);
            }
            else
            {
                double scale = WindowScale(w);
                Rect after = ClampPhysical(new Rect(w.Left * scale, w.Top * scale, w.Width * scale, w.Height * scale));
                w.Left = after.Left / scale; w.Top = after.Top / scale;
            }
        }

        // ========== 辅助 ==========

        /// <summary>从字典里读一个数字（支持 int / double / string）。</summary>
        static bool TryNum(Dictionary<string, object> d, string key, out double v)
        {
            v = 0;
            try
            {
                object o;
                if (d == null || !d.TryGetValue(key, out o) || o == null) return false;

                if (o is int) { v = (int)o; return true; }
                if (o is long) { v = (long)o; return true; }
                if (o is double) { v = (double)o; return true; }
                if (o is decimal) { v = (double)(decimal)o; return true; }

                string s = Convert.ToString(o);
                if (string.IsNullOrWhiteSpace(s)) return false;

                double parsed;
                if (!double.TryParse(s, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out parsed)) return false;

                v = parsed;
                return true;
            }
            catch { return false; }
        }

        // ========== 便捷封装 ==========

        /// <summary>
        /// 给窗口套上"打开时恢复、关闭时保存"。
        ///
        /// 用法：构造完窗口、设好 MinWidth/MinHeight 之后调一次。
        /// 返回 true 表示恢复成功（调用方不要再设 CenterOwner）。
        /// </summary>
        public static bool Attach(string baseDir, string key, Window w)
        {
            bool restored = false;
            try
            {
                restored = Restore(baseDir, key, w);
            }
            catch { restored = false; }

            try
            {
                w.Loaded += delegate { EnsureVisible(w); };
                w.StateChanged += delegate { EnsureVisible(w); };
                w.SourceInitialized += delegate
                {
                    HwndSource source = HwndSource.FromHwnd(new WindowInteropHelper(w).Handle);
                    if (source == null) return;
                    HwndSourceHook hook = delegate(IntPtr hwnd, int message, IntPtr wp, IntPtr lp, ref bool handled)
                    {
                        if (message == 0x007E || message == 0x02E0 || message == 0x001A)
                            w.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate { if (w.IsVisible) EnsureVisible(w); }));
                        return IntPtr.Zero;
                    };
                    source.AddHook(hook);
                    w.Closed += delegate { source.RemoveHook(hook); };
                };
                w.Closing += delegate
                {
                    try { Save(baseDir, key, w); }
                    catch (Exception ex)
                    {
                        try { Log.Warn("关闭时保存窗口位置失败: " + ex.Message); } catch { }
                    }
                };
            }
            catch { }

            return restored;
        }
    }
}
