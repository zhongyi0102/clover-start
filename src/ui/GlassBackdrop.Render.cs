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
        /// 生成 64×64 的噪点平铺图。
        ///
        /// 做法：随机灰度 + 随机 alpha，画到一个 WPF 位图上并冻结。
        /// 冻结后可跨窗口/跨次复用，所以做成 static 缓存（只生成一次）。
        ///
        /// 为什么是 64×64：够大以至于平铺时看不出重复，又够小（16 KB）
        /// 以至于不影响内存。视觉上人眼对这么细的随机噪点分辨不出周期性。
        /// </summary>
        static BitmapSource BuildGrainTile()
        {
            const int N = 64;
            try
            {
                // 用 Bgra32 直接写像素，比逐点 SetPixel 快几百倍
                int stride = N * 4;
                byte[] pixels = new byte[N * N * 4];
                Random rnd = new Random(20261028);   // 固定种子：每次生成同一张，避免闪烁

                for (int i = 0; i < N * N; i++)
                {
                    // 灰度量：0-255 随机；alpha：随机但整体很低（真正的强度由
                    // ImageBrush.Opacity 控制，这里给满 alpha 保证颗粒清晰）
                    byte v = (byte)rnd.Next(0, 256);
                    int o = i * 4;
                    pixels[o + 0] = v;      // B
                    pixels[o + 1] = v;      // G
                    pixels[o + 2] = v;      // R
                    pixels[o + 3] = 255;    // A
                }

                BitmapSource bmp = BitmapSource.Create(
                    N, N, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>把背景图挂到最底层（幂等：已有就更新，没有就建）。</summary>
        /// <summary>
        /// 应用文字清晰保底：按区域在 guardLayer 上画半透明矩形。
        ///
        /// **四条硬约束**：
        ///   1. 关掉时**彻底清空** guardLayer（不残留黑/白蒙层）
        ///   2. **只画文字区域**，不整面板压暗/提亮（否则毁掉毛玻璃观感）
        ///   3. 某区域已达标 → 不画（保护原有外观）
        ///   4. 用**降采样图**算，不碰全尺寸位图（性能）
        ///
        /// 采样来源：把当前已合成的背景（innerLayer 的图 + 染色 + 亮度）
        /// 用 RenderTargetBitmap 渲染到 64×40 的小图上，再交给 ContrastGuard。
        /// </summary>
        void AttachGuardLayer(ImageSource img)
        {
            try
            {
                if (guardLayer == null) return;

                // ---- 约束 1：关掉时彻底清空 ----
                guardLayer.Children.Clear();
                GuardAlpha = 0;
                if (!ContrastGuardEnabled) return;

                if (host == null || img == null) return;
                double pw = host.ActualWidth > 0 ? host.ActualWidth : owner.ActualWidth;
                double ph = host.ActualHeight > 0 ? host.ActualHeight : owner.ActualHeight;
                if (pw < 56 || ph < 56) return;

                // ---- 约束 4：降采样采样 ----
                //
                // 把「底图 + 亮度层 + 染色层」按顺序画到 64×40 的小图上。
                // 为什么不用 RenderTargetBitmap 渲染整个视觉树：那会把文字也画进去，
                // 而且开销大。这里只关心**背景色**，所以手动复刻三层叠加。
                byte[] samples = SampleBackground(img, pw, ph);
                if (samples == null) return;

                bool dark = Ui.AppliedTheme == Ui.ThemeMode.Dark;
                Color fg = Ui.Fg.Color, sub = Ui.Sub.Color;

                List<ContrastGuard.RegionNeed> needs = ContrastGuard.ComputeRegions(
                    samples, ContrastGuard.SampleW, ContrastGuard.SampleH, dark,
                    fg.R, fg.G, fg.B, sub.R, sub.G, sub.B);

                if (needs == null || needs.Count == 0) return;

                // ---- 约束 2 + 3：只画需要的区域 ----
                double maxAlpha = 0;
                foreach (ContrastGuard.RegionNeed need in needs)
                {
                    if (need.Alpha <= 0) continue;
                    if (need.Alpha > maxAlpha) maxAlpha = need.Alpha;

                    byte ov = (byte)(need.IsBlack ? 0 : 255);
                    byte a = (byte)Math.Round(Math.Max(0, Math.Min(1, need.Alpha)) * 255);
                    if (a == 0) continue;

                    Rectangle r = new Rectangle();
                    r.Fill = new SolidColorBrush(Color.FromArgb(a, ov, ov, ov));
                    r.Width = need.Region.W * pw;
                    r.Height = need.Region.H * ph;
                    r.RadiusX = r.RadiusY = 4;   // 轻微圆角，避免硬边
                    Canvas.SetLeft(r, need.Region.X * pw);
                    Canvas.SetTop(r, need.Region.Y * ph);
                    guardLayer.Children.Add(r);
                }
                GuardAlpha = maxAlpha;
            }
            catch (Exception ex)
            {
                // 异常：清空并回退（不补偿，绝不留下半成品蒙层）
                try { if (guardLayer != null) guardLayer.Children.Clear(); } catch { }
                GuardAlpha = 0;
                Ui.LogError(ex, "文字清晰保底");
            }
        }

        /// <summary>
        /// 把当前背景合成结果采样成 ContrastGuard 需要的 BGRA 数组。
        ///
        /// 复刻 Attach 的叠加顺序：底图 → 亮度层 → 染色层。
        /// 不含噪点（2.5%，影响可忽略）和高光（1px 边框，不在文字区域）。
        /// </summary>
        byte[] SampleBackground(ImageSource img, double pw, double ph)
        {
            try
            {
                int w = ContrastGuard.SampleW, h = ContrastGuard.SampleH;

                DrawingVisual dv = new DrawingVisual();
                using (DrawingContext dc = dv.RenderOpen())
                {
                    dc.DrawImage(img, new Rect(0, 0, w, h));

                    // 亮度层
                    int b = Math.Max(-50, Math.Min(50, Brightness));
                    if (b != 0)
                    {
                        byte a = (byte)Math.Round(Math.Abs(b) / 50.0 * 0.5 * 255);
                        Color c = b > 0 ? Colors.White : Colors.Black;
                        dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B)), null,
                            new Rect(0, 0, w, h));
                    }

                    // 染色层
                    Color tintColor = TintColor.HasValue ? TintColor.Value : Ui.Accent.Color;
                    byte ta = (byte)Math.Round(Math.Max(0, Math.Min(1, TintStrength)) * 255);
                    if (ta > 0)
                    {
                        dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(ta, tintColor.R, tintColor.G, tintColor.B)),
                            null, new Rect(0, 0, w, h));
                    }
                }

                RenderTargetBitmap rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(dv);
                rtb.Freeze();

                byte[] px = new byte[w * h * 4];
                rtb.CopyPixels(px, w * 4, 0);
                return px;
            }
            catch { return null; }
        }

        void Attach(ImageSource img)
        {
            try
            {
                if (img == null || host == null) return;

                if (AutomaticAppearance && OnBackgroundSample != null)
                {
                    if (!object.ReferenceEquals(lastSampleImage, img) || lastSample == null)
                    {
                        lastSample = SampleImage(img);
                        lastSampleImage = img;
                    }
                    OnBackgroundSample(lastSample);
                }

                if (blur == null)
                {
                    blur = new BlurEffect();
                    // Quality 而不是 Performance：缩图后图很小，Quality 的开销
                    // 可以忽略，但边缘过渡明显更平滑（Performance 会有块状感）
                    blur.RenderingBias = RenderingBias.Quality;
                }
                blur.Radius = BlurRadius;

                if (outerLayer == null)
                {
                    // 结构（自下而上，四层叠加 = 真玻璃质感）：
                    //   outerLayer（裁剪圆角）
                    //     └ Grid
                    //         ├ innerLayer    （模糊图 → 透出壁纸明暗）
                    //         ├ tintLayer     （染色   → 玻璃色调）
                    //         ├ grainLayer    （噪点   → 磨砂颗粒，白壁纸上的关键）
                    //         └ highlightLayer（内边缘高光 → 玻璃厚度）
                    //
                    // 为什么用 Grid 叠多层而不是在图上画：
                    // ImageBrush 无法叠加颜色/纹理，每层必须独立，
                    // 否则换色/调强度都要重新处理位图（那要几百毫秒）。
                    innerLayer = new Border();
                    innerLayer.Tag = "glassBackdrop";
                    innerLayer.Effect = blur;

                    tintLayer = new Border();
                    tintLayer.Tag = "glassBackdropTint";

                    // 亮度层：叠一层半透明白/黑实现提亮/压暗。
                    // 为什么不用 Effect 调亮度：WPF 没有内置亮度 Effect，
                    // 而叠一层纯色是零成本（GPU 一次 alpha 混合）。
                    brightLayer = new Border();
                    brightLayer.Tag = "glassBackdropBright";

                    grainLayer = new Border();
                    grainLayer.Tag = "glassBackdropGrain";

                    highlightLayer = new Border();
                    highlightLayer.Tag = "glassBackdropHighlight";

                    // 文字保底层：Canvas 才能按区域精确定位（Grid 会拉伸子元素）
                    guardLayer = new Canvas();
                    guardLayer.Tag = "glassBackdropGuard";
                    guardLayer.IsHitTestVisible = false;

                    Grid stack = new Grid();
                    stack.Children.Add(innerLayer);
                    stack.Children.Add(brightLayer);   // 亮度层压在模糊图上方、染色下方
                    stack.Children.Add(tintLayer);
                    stack.Children.Add(grainLayer);
                    stack.Children.Add(highlightLayer);
                    stack.Children.Add(guardLayer);   // 保底层压在最上面

                    outerLayer = new Border();
                    outerLayer.Tag = "glassBackdrop";
                    outerLayer.IsHitTestVisible = false;   // 不挡鼠标
                    outerLayer.Child = stack;

                    host.Children.Insert(0, outerLayer);
                }

                // ---- 噪点（磨砂颗粒）----
                //
                // 用 ImageBrush + TileMode.Tile 平铺一张 64×64 的随机噪点图。
                // 为什么平铺而不是整图：一张 1053×632 的噪点图要 2.5 MB 内存，
                // 而 64×64 只有 16 KB，平铺后视觉上分辨不出重复。
                try
                {
                    if (grainLayer != null && GrainStrength > 0)
                    {
                        if (grainTile == null) grainTile = BuildGrainTile();

                        ImageBrush gb = new ImageBrush(grainTile);
                        gb.TileMode = TileMode.Tile;
                        gb.Stretch = Stretch.None;
                        gb.Viewport = new Rect(0, 0, 64, 64);
                        gb.ViewportUnits = BrushMappingMode.Absolute;
                        gb.Opacity = GrainStrength;
                        gb.Freeze();
                        grainLayer.Background = gb;
                    }
                    else if (grainLayer != null)
                    {
                        grainLayer.Background = null;
                    }
                }
                catch { }

                // ---- 内边缘高光（玻璃厚度）----
                //
                // 用 BorderBrush + 1px 内边距实现：外圈亮、内部透明。
                // 为什么不用 DropShadowEffect(InnerShadow)：WPF 没有内阴影，
                // 用 Border 的边框是最省的做法，且不引入额外 Effect 开销。
                try
                {
                    if (highlightLayer != null && HighlightStrength > 0)
                    {
                        byte a = (byte)Math.Round(Math.Max(0, Math.Min(1, HighlightStrength)) * 255);
                        SolidColorBrush hl = new SolidColorBrush(Color.FromArgb(a, 255, 255, 255));
                        hl.Freeze();
                        highlightLayer.BorderBrush = hl;
                        highlightLayer.BorderThickness = new Thickness(1);
                        highlightLayer.CornerRadius = new CornerRadius(CornerRadius);
                    }
                }
                catch { }

                // 染色：用当前强调色 + 极低 alpha。
                // 强调色随主题变（深色下更亮），所以每次 Attach 都重设。
                try
                {
                    // 染色色优先用自定义 TintColor，否则用当前强调色（改动前的行为）
                    Color tintColor = TintColor.HasValue ? TintColor.Value : Ui.Accent.Color;
                    byte a = (byte)Math.Round(Math.Max(0, Math.Min(1, TintStrength)) * 255);
                    SolidColorBrush tint = new SolidColorBrush(
                        Color.FromArgb(a, tintColor.R, tintColor.G, tintColor.B));
                    tint.Freeze();
                    tintLayer.Background = tint;
                }
                catch { }

                // 高质量缩放：默认是 Linear，放大时明显发糊。
                // HighQuality 用 Fant 重采样，代价是每帧多几毫秒 GPU，
                // 但背景是静态缓存（只有尺寸/位置变才重算），完全划算。
                RenderOptions.SetBitmapScalingMode(innerLayer, BitmapScalingMode.HighQuality);
                innerLayer.Background = new ImageBrush(img) { Stretch = Stretch.Fill };

                // Brightness was previously sampled but never painted on brightLayer.
                int brightness = Math.Max(-50, Math.Min(50, Brightness));
                brightLayer.Background = brightness == 0 ? null : new SolidColorBrush(Color.FromArgb(
                    (byte)Math.Round(Math.Abs(brightness) / 100.0 * 255),
                    (byte)(brightness > 0 ? 255 : 0), (byte)(brightness > 0 ? 255 : 0), (byte)(brightness > 0 ? 255 : 0)));

                // 文字清晰保底：必须放在所有层都设好之后
                // （它要采样「底图+亮度+染色」的合成结果）
                AttachGuardLayer(img);
                innerLayer.CornerRadius = new CornerRadius(CornerRadius);
                outerLayer.CornerRadius = new CornerRadius(CornerRadius);

                // 圆角裁剪：不裁的话图片会盖到圆角外面，露出方角
                double w = host.ActualWidth > 0 ? host.ActualWidth : owner.ActualWidth;
                double h = host.ActualHeight > 0 ? host.ActualHeight : owner.ActualHeight;
                RectangleGeometry clip = new RectangleGeometry(
                    new Rect(0, 0, Math.Max(1, w), Math.Max(1, h)),
                    CornerRadius, CornerRadius);
                innerLayer.Clip = clip;
                outerLayer.Clip = clip;

                // 图片层用**满不透明**，玻璃浓度改由底色的 alpha 控制。
                //
                // 为什么改：原先两层都在压不透明度（图 0.8 × 底色留 0.68），
                // 壁纸实际只透出 26% —— 实测五个采样点差值全是 11，
                // 说明背景变成了均匀纯色，完全看不出"透的是壁纸"。
                // 现在图 100% 铺开，只靠底色 alpha 调节"多少底色盖在上面"，
                // 链路简单、可控，也不会重复衰减。
                outerLayer.Opacity = 1.0;
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "挂载毛玻璃背景");
            }
        }

        /// <summary>移除背景（关闭该功能或切换主题时）。</summary>
        public void Clear()
        {
            try
            {
                if (outerLayer != null && host != null)
                {
                    host.Children.Remove(outerLayer);
                }
                outerLayer = null;
                innerLayer = null;
                tintLayer = null;
                brightLayer = null;
                grainLayer = null;
                highlightLayer = null;
                guardLayer = null;
                blur = null;
                cached = null;
                cacheKey = "";
                lastSampleImage = null;
                lastSample = null;
                desktopWallpaper = null;
                desktopWallpaperKey = "";
                backgroundImage = null;
                ReleaseCustomImage();
                ReleaseWeImage();
            }
            catch { }
        }

        /// <summary>停止定时器（退出时调用）。</summary>
        public void Stop()
        {
            try { if (refreshTimer != null) { refreshTimer.Stop(); refreshTimer = null; } }
            catch { }
        }

        internal static byte[] SampleImage(ImageSource image)
        {
            if (image == null) return null;
            DrawingVisual visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.Gray, null, new Rect(0, 0, 64, 40));
                dc.DrawImage(image, new Rect(0, 0, 64, 40));
            }
            RenderTargetBitmap bitmap = new RenderTargetBitmap(64, 40, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            byte[] pixels = new byte[64 * 40 * 4];
            bitmap.CopyPixels(pixels, 64 * 4, 0);
            return pixels;
        }

        /// <summary>窗口所在显示器的 DPI（Win10 1607+ 用 GetDpiForWindow，失败回退系统 DPI）。</summary>
        static int DpiOf(IntPtr hwnd)
        {
            try
            {
                int dpi = Native.GetDpiForWindow(hwnd);
                if (dpi > 0) return dpi;
            }
            catch { }
            try
            {
                uint d = Native.GetDpiForSystem();
                if (d > 0) return (int)d;
            }
            catch { }
            return 96;
        }
    }
}
