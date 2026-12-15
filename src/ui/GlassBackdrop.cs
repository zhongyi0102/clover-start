using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Rectangle = System.Windows.Shapes.Rectangle;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>
    /// 毛玻璃背景（参考 GlassBoard 的做法，纯 WPF 实现）。
    ///
    /// **原理**：不调用系统亚克力 API（DwmExtendFrameIntoClientArea 之类），
    /// 而是「截取窗口所在位置的桌面背景 → 缩到 1/8 → 模糊 → 当图片垫在最底层」。
    ///
    /// 为什么这么做而不是用系统 API：
    ///   · 系统亚克力只对「窗口自身背景」生效，WPF 的 AllowsTransparency=true
    ///     窗口（本项目正是）会让它失效
    ///   · 系统 API 在 Win10/11 上行为不一致，且随系统更新变化
    ///   · 截屏方案完全可控，效果可预期
    ///
    /// 代价：
    ///   · 截屏有开销（一次约 5-15 ms），所以**必须缓存**，只在
    ///     位置/尺寸/DPI/主题变化时才重截
    ///   · 窗口可见时重截要**先把自己移出屏幕**，否则会截到自己形成"镜中镜"
    ///
    /// 性能与降级：
    ///   · 图片缩到 1/8：模糊半径固定时，图越小 GPU 开销越低，
    ///     反正要模糊，细节本来就看不见
    ///   · 软件渲染（RenderCapability.Tier &lt; 2）时**完全不做**：
    ///     整窗模糊在软件渲染下极贵，会让动画卡顿
    /// </summary>
    partial class GlassBackdrop
    {
        /// <summary>
        /// 软件渲染降级判定。
        ///
        /// Tier 0 = 无硬件加速，Tier 1 = 部分，Tier 2 = 完整。
        /// 只取高位（(tier &gt;&gt; 16)）才是真正的渲染层级别。
        /// </summary>
        static readonly bool SlowRender = (RenderCapability.Tier >> 16) < 2;

        // 注：这两个常量用于**截屏模式**（当前模式）。
        // 若切回固定背景图（CaptureFromFile），它们就不需要了。

        /// <summary>
        /// 缩图倍率（截屏后先缩小再模糊，大幅降低 GPU 开销）。
        ///
        /// 1/4 是实测的平衡点：
        ///   · 1/8 太小 —— 1053×632 会变成 131×79，壁纸的色块边界全丢，
        ///     拉回原尺寸后只剩一片平均色，看不出"透的是壁纸"
        ///   · 1/2 太大 —— 模糊开销翻 4 倍，但没有可见收益
        /// </summary>
        /// <summary>
        /// 截屏降采样倍数。
        ///
        /// ── 为什么从 4 改成 2 ──
        ///
        /// 4 倍时：面板 912x632 → 截 884x604 → 缩到 221x151 → 再放大 4.1 倍。
        /// 放大 4 倍必然糊，这是画质的主要瓶颈（模糊只是掩盖了它）。
        ///
        /// 2 倍时：442x302 → 放大 2.05 倍，细节保留明显更好，
        /// 内存/耗时增加约 4 倍，但单帧只有 0.5 MB 级别，可接受。
        ///
        /// 副作用：视觉模糊半径 = BlurRadius × Downscale，
        /// 所以同样的 BlurRadius 看起来会"没那么糊"—— 这正是要的效果。
        /// </summary>
        const int Downscale = 2;

        /// <summary>
        /// 截屏时向内收缩的边距（DIP）。
        ///
        /// 为什么要收缩：窗口边缘是圆角，截到的四个角是圆角外的桌面，
        /// 直接铺上去会在圆角处露出不匹配的颜色。收缩后只用中间部分，
        /// 拉伸铺满时圆角区域被拉伸的像素覆盖，看不出接缝。
        /// </summary>
        const double Inset = 14;

        /// <summary>解码比最终显示尺寸多留 15%，抵消高质量缩放与轻微裁切的清晰度损失。</summary>
        internal const double DecodeOverscan = 1.15;

        /// <summary>再大的源图也不让单张解码位图长边超过 4096，避免极端竖图吃掉数十 MB。</summary>
        internal const int MaxDecodedLongEdge = 4096;

        internal struct DecodeSize
        {
            public int Width;
            public int Height;
        }
        readonly Window owner;
        /// <summary>承载背景图的容器（背景会被插到它的最底层）。</summary>
        readonly Panel host;
        Border outerLayer;             // 外层：统一裁剪圆角
        Border innerLayer;             // 内层：图片 + 模糊
        Border tintLayer;              // 染色层：叠在模糊图上，提供"玻璃色调"
        Border brightLayer;            // 亮度层：半透明白/黑，实现提亮/压暗
        Border grainLayer;             // 噪点层：磨砂颗粒感
        Border highlightLayer;         // 高光层：内边缘 1px 亮线，模拟玻璃厚度
        Canvas guardLayer;              // 文字保底层：**只在文字区域**画半透明矩形

        ImageSource cached;
        string cacheKey = "";
        BlurEffect blur;

        DispatcherTimer refreshTimer;

        /// <summary>
        /// 圆角半径。
        ///
        /// 为什么从外面传而不是读 host.CornerRadius：宿主是一个普通 Grid
        /// （为了能在同一层里叠「背景 + 内容」），Grid 没有 CornerRadius 属性。
        /// 圆角属于面板（root Border），所以由调用方传入。
        /// </summary>
        public double CornerRadius = 16;

        public GlassBackdrop(Window owner, Panel host, string resDirectory)
        {
            this.owner = owner;
            this.host = host;
            this.resDir = resDirectory;
        }

        /// <summary>当前是否可用（软件渲染时不可用）。</summary>
        public static bool Supported { get { return !SlowRender; } }

        /// <summary>玻璃浓度 0-100。0 = 完全关闭（不读图、不垫底）。</summary>
        public double OpacityPercent = 72;

        /// <summary>
        /// 模糊半径（作用在裁剪后的背景图上）。
        ///
        /// 固定背景图模式下，图片按面板比例裁剪后被 Stretch.Fill 铺满，
        /// 所以 Radius 就是**视觉上的模糊像素数**。
        ///
        /// 10.0 是"看得出是渐变、但看不出任何边界"的程度 ——
        /// 青灰背景本身就是柔和的光斑叠加，模糊只是让边缘不显生硬。
        /// 若切回截屏模式（CaptureFromScreen），需要改成 5.0：
        /// 那时图片先缩了 4 倍，视觉模糊 = Radius × 4。
        /// </summary>
        public double BlurRadius = 10.0;

        /// <summary>
        /// 染色强度（0-1）。
        ///
        /// **为什么必须染色**：毛玻璃的本质是"透出背景色 + 模糊"。
        /// 如果壁纸本身接近纯白（实测这台机器平均亮度 244/255），
        /// 透出来还是白的 —— 用户会觉得"看不出效果"。
        /// 真正的毛玻璃（macOS、Win11 亚克力）都会**染色**：
        /// 叠一层极淡的强调色，让面板在任何壁纸上都有明确的"玻璃色调"，
        /// 而不是完全被动地复制背景。
        ///
        /// 0.10 = 10% 的强调色，足够看出色调、又不会盖住壁纸的明暗层次。
        /// </summary>
        public double TintStrength = 0.10;

        // ---------- 外观参数（第 1 个提交新增）----------
        //
        // 由 ApplyGlassSettings 从 settings.json 注入。
        // 这些是「运行时可变」的参数，改了要 Refresh() 才生效。

        /// <summary>自定义染色色。null = 用当前强调色（改动前的行为）。</summary>
        public Color? TintColor;

        /// <summary>亮度偏移 -50 ~ +50（作用在模糊后的底图上）。</summary>
        public int Brightness;

        /// <summary>
        /// 文字清晰保底：是否启用。关掉时 guardLayer 会被清空（不残留蒙层）。
        /// </summary>
        public bool ContrastGuardEnabled = true;

        /// <summary>
        /// 当前保底计算的 alpha（诊断/测试用）。0 = 未补偿。
        /// </summary>
        public double GuardAlpha;
        public bool AutomaticAppearance;
        public Action<byte[]> OnBackgroundSample;
        public Action OnBackgroundUnavailable;
        ImageSource lastSampleImage;
        byte[] lastSample;
        BitmapImage desktopWallpaper;
        string desktopWallpaperKey = "";

        internal byte[] CurrentBackgroundSample { get { return lastSample; } }
        public void InvalidateSource()
        {
            cacheKey = ""; lastSampleImage = null;
            // Same-path replacements must not keep an already decoded old image.
            ReleaseWeImage(); ReleaseCustomImage(); desktopWallpaper = null;
            backgroundImage = null;
        }


        /// <summary>
        /// 噪点强度（0-1）。
        ///
        /// **这是白壁纸上唯一有效的质感来源**。
        /// 实测这台机器的壁纸平均亮度 244/255（接近纯白），
        /// 模糊后就是一片白 —— 染色能给出色调，但"磨砂感"必须靠颗粒。
        ///
        /// 真磨砂玻璃的微观结构就是无数微小颗粒，所以噪点不是"装饰"，
        /// 而是这种材质的物理特征。2.5% 的强度：能看出颗粒、又不脏。
        /// </summary>
        public double GrainStrength = 0.025;

        /// <summary>
        /// 内边缘高光强度（0-1）。
        ///
        /// 模拟玻璃厚度的折射：面板内侧一圈极淡的亮线，
        /// 让面板看起来有"厚度"而不是一张贴纸。
        /// </summary>
        public double HighlightStrength = 0.30;

        /// <summary>缓存的噪点图（生成一次，全局复用）。</summary>
        static BitmapSource grainTile;

        /// <summary>
        /// 按当前状态刷新背景。
        ///
        /// 调用时机：窗口显示后、位置/尺寸变化后、主题切换后。
        /// 内部有缓存键，没变化时直接复用（开销接近 0）。
        /// </summary>
        public void Refresh()
        {
            try
            {
                if (!Supported) { Clear(); if (OnBackgroundUnavailable != null) OnBackgroundUnavailable(); return; }
                if (OpacityPercent <= 0) { Clear(); return; }
                if (owner == null || host == null) return;

                // 窗口尺寸太小就不折腾了（还没布局完）
                if (owner.ActualWidth < 56 || owner.ActualHeight < 56) return;

                IntPtr hwnd;
                try { hwnd = new WindowInteropHelper(owner).EnsureHandle(); }
                catch (InvalidOperationException) { return; }   // 窗口已关闭

                Native.RECT rect;
                if (!Native.GetWindowRectPhysical(hwnd, out rect)) return;
                int w = rect.Right - rect.Left, h = rect.Bottom - rect.Top;
                if (w < 56 || h < 56) return;

                int dpi = DpiOf(hwnd);
                // 缓存键必须包含背景来源身份。
                //
                // 之前只区分 screen / fixed：从固定图切到 WE scene 时，窗口位置、
                // DPI、主题都没变，便直接命中旧的 fixed 缓存，导致“提示已应用，
                // 面板仍是青灰背景”。WE 还必须带完整路径，否则两个 scene 之间
                // 切换也会继续复用上一张预览。
                string sourceKey;
                if (UseWeImage)
                {
                    string p = "";
                    try { p = System.IO.Path.GetFullPath(WeImagePath ?? ""); }
                    catch { p = WeImagePath ?? ""; }
                    sourceKey = "we:" + p.ToLowerInvariant();
                }
                else if (UseCustomImage)
                {
                    string p = BackgroundStore.Find(BaseDir) ?? "";
                    try { p = System.IO.Path.GetFullPath(p); } catch { }
                    sourceKey = "custom:" + p.ToLowerInvariant();
                }
                else
                {
                    sourceKey = FollowWallpaper ? "screen" : "fixed";
                }

                string key = rect.Left + "_" + rect.Top + "_" + w + "_" + h + "_" + dpi
                           + "_" + sourceKey;

                // Theme only affects composition, not source capture.
                if (cached != null && cacheKey == key)
                {
                    Attach(cached);
                    return;
                }

                // 窗口可见时直接截屏会截到自己 → 先移出屏幕
                bool wasVisible = owner.IsVisible;
                double oldLeft = owner.Left, oldTop = owner.Top;
                if (wasVisible && FollowWallpaper && !AutomaticAppearance)
                {
                    owner.Left = -30000;
                    owner.Top = -30000;
                }

                try
                {
                    cached = Capture(rect, dpi);
                    cacheKey = key;
                }
                finally
                {
                    if (wasVisible && FollowWallpaper && !AutomaticAppearance)
                    {
                        owner.Left = oldLeft;
                        owner.Top = oldTop;
                    }
                }

                if (cached != null) Attach(cached);
                else if (OnBackgroundUnavailable != null) OnBackgroundUnavailable();
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "毛玻璃背景");
                if (OnBackgroundUnavailable != null) OnBackgroundUnavailable();
            }
        }

        /// <summary>
        /// 延迟刷新（合并多次请求）。
        ///
        /// 切换壁纸/显示器时系统会连发多条广播，1.2 秒内只重截一次。
        /// </summary>
        public void RefreshSoon()
        {
            try
            {
                if (!Supported) return;
                if (refreshTimer == null)
                {
                    refreshTimer = new DispatcherTimer();
                    refreshTimer.Interval = TimeSpan.FromMilliseconds(1200);
                    refreshTimer.Tick += delegate
                    {
                        refreshTimer.Stop();
                        Refresh();
                    };
                }
                refreshTimer.Stop();
                refreshTimer.Start();
            }
            catch { }
        }

        /// <summary>
        /// 背景图文件名（res 目录下）。
        ///
        /// **为什么不再截屏**：
        /// 截屏方案依赖桌面壁纸，壁纸一换观感全变，而且壁纸上的文字/图案
        /// 会透过来干扰阅读 —— 实测壁纸上的"我们买了50箱泡面"透过
        /// 77% 不透明度的面板仍然清晰可辨。
        ///
        /// 固定背景图则完全可控：配色自己定，永远不干扰文字。
        ///
        /// 这张 background-cyangray.png 是**青灰玻璃**：
        ///   · 打底 #172A30（深青），对角渐变到 #3E484F（青灰）
        ///   · 左上青蓝光斑 #4FC3D9（alpha 52）—— 模拟玻璃受光
        ///   · 右下冷灰光斑 #455058（alpha 45）
        ///   · 中部极淡水平亮带（alpha 28）—— 玻璃厚度感
        ///   · 细噪点 ±2 灰度 —— 磨砂质感
        ///   实测采样：左上 #234048、中心 #39535C、右下 #3D4950，
        ///   平均 RGB(50,73,81)，亮度差 33（有层次不死板）。
        ///
        /// 与面板主色 #172A30 同族，所以整体协调。
        /// </summary>
        const string BackgroundFile = "background-cyangray.png";

        /// <summary>背景图所在目录（res）。构造时传入。</summary>
        string resDir;

        /// <summary>已加载的背景图（只读一次，之后复用）。</summary>
        BitmapImage backgroundImage;

    }
}
