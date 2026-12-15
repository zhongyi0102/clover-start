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
        /// <summary>截取窗口所在区域并缩小、模糊。</summary>
        /// <summary>
        /// 取得背景图。
        ///
        /// 两种模式（由 settings 的 glassMode 决定）：
        ///   · "fixed"  → 读 res\background-cyangray.png（观感稳定，默认）
        ///   · "screen" → 截取桌面壁纸并模糊（透出真实桌面）
        ///   · "custom" → 读用户导入的 config\background\custom.*（缺失则回退 fixed）
        ///   · "we"     → 读 WE 壁纸的静态图（scene 类；video 类由 VideoBackdrop 处理）
        ///
        /// 为什么要两种：固定图的配色完全可控，但"透出桌面"是另一种合理审美
        /// （换壁纸整个面板氛围跟着变）。用户自己选。
        /// </summary>
        ImageSource Capture(Native.RECT rect, int dpi)
        {
            try
            {
                // 自定义图优先：找不到/读不出会回退到内置固定图
                // WE 壁纸静态图优先（scene 类的 preview.*）
                if (UseWeImage)
                {
                    ReleaseCustomImage();
                    ImageSource we = CaptureFromWeImage(rect);
                    if (we != null) return we;
                }
                else
                {
                    ReleaseWeImage();
                }

                if (UseCustomImage)
                {
                    ImageSource custom = CaptureFromCustom(rect);
                    if (custom != null) return custom;
                    // 回退：继续往下走固定图分支（不 return）
                }
                else
                {
                    ReleaseCustomImage();
                }

                if (FollowWallpaper) return AutomaticAppearance ? CaptureWallpaperImage(rect) : CaptureFromScreen(rect, dpi);
                return CaptureFromFile(rect, dpi);
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "取得毛玻璃背景");
                return null;
            }
        }

        /// <summary>
        /// 背景是否跟随桌面壁纸。由设置决定，切换后需要 Refresh。
        ///
        /// true  → 截屏 + 模糊（CaptureFromScreen）
        /// false → 读固定图（CaptureFromFile）
        /// </summary>
        public bool FollowWallpaper = false;

        /// <summary>
        /// 背景是否用用户导入的自定义图（`config\background\custom.*`）。
        ///
        /// true  → 读自定义图（找不到就回退内置固定图，见 Capture）
        /// false → 走原有逻辑（FollowWallpaper 决定 fixed / screen）
        /// </summary>
        public bool UseCustomImage = false;

        /// <summary>程序根目录（找 config\background\custom.* 用）。</summary>
        public string BaseDir = "";

        /// <summary>
        /// 背景是否用 WE 壁纸的静态图（scene 类的 preview.*）。
        ///
        /// 与 UseCustomImage 互斥：两个都为 false 时走固定图 / 跟随桌面。
        /// </summary>
        public bool UseWeImage = false;

        /// <summary>WE 壁纸静态图的绝对路径（每次定位后由上层注入）。</summary>
        public string WeImagePath = "";

        /// <summary>
        /// 截取桌面壁纸（备用方案，当前未调用）。
        ///
        /// 保留它是因为：截屏模式的"透出真实桌面"是另一种合理审美，
        /// 而且它已经调好了（Downscale 4 / Inset 14 / BlurRadius 5）。
        /// 想切回去只需把 Capture() 里的调用换成 CaptureFromScreen。
        /// </summary>
        ImageSource CaptureFromScreen(Native.RECT rect, int dpi)
        {
            try
            {
                double scale = dpi / 96.0;
                int inset = (int)Math.Round(Inset * scale);

                int srcX = rect.Left + inset;
                int srcY = rect.Top + inset;
                int srcW = Math.Max(1, (rect.Right - rect.Left) - inset * 2);
                int srcH = Math.Max(1, (rect.Bottom - rect.Top) - inset * 2);

                // 屏幕边界保护：窗口可能有一部分在屏幕外（拖到边缘时）
                if (srcX < 0) { srcW += srcX; srcX = 0; }
                if (srcY < 0) { srcH += srcY; srcY = 0; }
                if (srcW < 1 || srcH < 1) return null;

                using (System.Drawing.Bitmap full = new System.Drawing.Bitmap(srcW, srcH))
                {
                    using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(full))
                    {
                        g.CopyFromScreen(srcX, srcY, 0, 0, new System.Drawing.Size(srcW, srcH));
                    }

                    int sw = Math.Max(1, srcW / Downscale);
                    int sh = Math.Max(1, srcH / Downscale);
                    using (System.Drawing.Bitmap small = new System.Drawing.Bitmap(full, sw, sh))
                    using (MemoryStream ms = new MemoryStream())
                    {
                        small.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                        ms.Position = 0;

                        BitmapImage img = new BitmapImage();
                        img.BeginInit();
                        img.CacheOption = BitmapCacheOption.OnLoad;
                        img.StreamSource = ms;
                        img.EndInit();
                        img.Freeze();
                        return img;
                    }
                }
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "截取毛玻璃背景");
                return null;
            }
        }

        /// <summary>Automatic mode reads the wallpaper, never captures foreground apps
        /// or moves its own window offscreen. Fit/fill/style use physical monitor bounds.</summary>
        ImageSource CaptureWallpaperImage(Native.RECT rect)
        {
            try
            {
                string path = "", style = "10", tiled = "0";
                using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop"))
                    if (key != null)
                    { path = Convert.ToString(key.GetValue("WallPaper")); style = Convert.ToString(key.GetValue("WallpaperStyle")); tiled = Convert.ToString(key.GetValue("TileWallpaper")); }
                if (!File.Exists(path))
                {
                    // A solid desktop color is a valid wallpaper, not an error.
                    using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors"))
                    {
                        string[] rgb = key == null ? new string[0] : Convert.ToString(key.GetValue("Background")).Split(' ');
                        byte r, g, b;
                        if (rgb.Length == 3 && byte.TryParse(rgb[0], out r) && byte.TryParse(rgb[1], out g) && byte.TryParse(rgb[2], out b))
                        { byte[] pixel = { b, g, r, 255 }; return BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, pixel, 4); }
                    }
                    return null;
                }
                string identity = path + "|" + File.GetLastWriteTimeUtc(path).Ticks;
                if (desktopWallpaper == null || desktopWallpaperKey != identity)
                {
                    BitmapImage bitmap = LoadBitmap(path, 2048);
                    if (bitmap == null) return null;
                    desktopWallpaper = bitmap; desktopWallpaperKey = identity;
                }
                System.Drawing.Rectangle bounds = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(owner).Handle).Bounds;
                if (style == "22") bounds = System.Windows.Forms.SystemInformation.VirtualScreen;
                double sw = bounds.Width, sh = bounds.Height, iw = desktopWallpaper.PixelWidth, ih = desktopWallpaper.PixelHeight;
                double factor = style == "6" ? Math.Min(sw / iw, sh / ih) : Math.Max(sw / iw, sh / ih);
                double dw = iw * factor, dh = ih * factor;
                if (style == "2") { dw = sw; dh = sh; }
                if (style == "0") { dw = iw; dh = ih; }
                double left = bounds.Left + (sw - dw) / 2, top = bounds.Top + (sh - dh) / 2;
                int width = Math.Max(1, (rect.Right - rect.Left) / 2), height = Math.Max(1, (rect.Bottom - rect.Top) / 2);
                DrawingVisual visual = new DrawingVisual();
                using (DrawingContext dc = visual.RenderOpen())
                {
                    dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, width, height));
                    dc.PushTransform(new ScaleTransform((double)width / (rect.Right - rect.Left), (double)height / (rect.Bottom - rect.Top)));
                    dc.PushTransform(new TranslateTransform(-rect.Left, -rect.Top));
                    if (tiled == "1")
                    {
                        ImageBrush tile = new ImageBrush(desktopWallpaper) { TileMode = TileMode.Tile, Stretch = Stretch.Fill,
                            ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(bounds.Left, bounds.Top, iw, ih) };
                        dc.DrawRectangle(tile, null, new Rect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top));
                    }
                    else dc.DrawImage(desktopWallpaper, new Rect(left, top, dw, dh));
                    dc.Pop(); dc.Pop();
                }
                RenderTargetBitmap result = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                result.Render(visual); result.Freeze(); return result;
            }
            catch (Exception ex) { Ui.LogError(ex, "读取桌面壁纸"); return null; }
        }

        /// <summary>
        /// 从 res 读固定背景图，并按面板比例裁剪。
        ///
        /// 为什么不直接整图铺：背景图是 1920×1200（屏幕尺寸），
        /// 面板只是其中一块。整图 Stretch.Fill 会把画面压扁变形。
        /// 这里按面板的宽高比从对应位置裁一块。
        ///
        /// 为什么裁剪位置跟着面板走：让背景随面板移动而"平移"，
        /// 视觉上像一张固定的壁纸在面板后面（而不是每块面板都显示
        /// 同一块画面，那样移动时会觉得背景"粘"在窗口上）。
        /// </summary>
        /// <summary>
        /// 从用户导入的自定义图裁剪一块。
        ///
        /// 裁剪逻辑与 `CaptureFromFile` 一致（按面板在屏幕上的相对位置取景），
        /// 区别只是图源换成了 `config\background\custom.*`。
        ///
        /// **失败一律返回 null** —— 调用方会回退到内置固定图，
        /// 不弹窗、不报错（用户可能手动删了那张图）。
        /// </summary>
        /// <summary>
        /// 从 WE 壁纸的静态图裁剪一块（scene 类的 preview.*）。
        ///
        /// 裁剪逻辑与 `CaptureFromCustom` 一致，只是图源换成了
        /// 上层注入的 `WeImagePath`。
        ///
        /// **失败返回 null** → 回退固定图（用户可能取消订阅了）。
        /// </summary>
        ImageSource CaptureFromWeImage(Native.RECT rect)
        {
            try
            {
                string path = WeImagePath;
                int panelW = Math.Max(1, rect.Right - rect.Left);
                int panelH = Math.Max(1, rect.Bottom - rect.Top);

                bool pathChanged = !string.Equals(weImagePath, path,
                    StringComparison.OrdinalIgnoreCase);
                if (pathChanged)
                {
                    ReleaseWeImage();
                    weImagePath = path;
                    if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;

                    if (!TryGetImageSize(path, out weSourceWidth, out weSourceHeight))
                        return null;
                }

                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                if (weSourceWidth <= 0 || weSourceHeight <= 0)
                {
                    if (!TryGetImageSize(path, out weSourceWidth, out weSourceHeight))
                        return null;
                }

                DecodeSize need = CalculateCoverDecodeSize(
                    weSourceWidth, weSourceHeight, panelW, panelH);

                // 窗口变大时升级解码尺寸；缩小时保留现有版本，避免拖动尺寸来回抖动。
                if (weImage == null || weDecodedWidth < need.Width || weDecodedHeight < need.Height)
                {
                    BitmapImage bi = LoadBitmap(path, need.Width);
                    if (bi == null) return null;

                    weImage = bi;
                    weDecodedWidth = need.Width;
                    weDecodedHeight = need.Height;
                }

                if (weImage == null) return null;

                BitmapImage cached = weImage;

                // Generic centered cover, identical to the video surface. No
                // integer aspect division or anchor tuned to a particular wallpaper.
                CroppedBitmap crop = new CroppedBitmap(cached,
                    CalculateCoverCrop(cached.PixelWidth, cached.PixelHeight, panelW, panelH));
                crop.Freeze();
                return crop;
            }            catch (Exception ex)
            {
                try { Ui.Log("WE 壁纸静态图读取失败，回退固定图: " + ex.Message); } catch { }
                return null;
            }
        }

        /// <summary>已加载的 WE 静态图。</summary>
        BitmapImage weImage;
        string weImagePath = "";
        int weSourceWidth;
        int weSourceHeight;
        int weDecodedWidth;
        int weDecodedHeight;

        /// <summary>丢弃 WE 静态图缓存（换壁纸后调）。</summary>
        public void InvalidateWeCache()
        {
            ReleaseWeImage();
        }

        void ReleaseWeImage()
        {
            weImage = null;
            weImagePath = "";
            weSourceWidth = weSourceHeight = 0;
            weDecodedWidth = weDecodedHeight = 0;
        }

        ImageSource CaptureFromCustom(Native.RECT rect)
        {
            try
            {
                if (string.IsNullOrEmpty(BaseDir)) return null;
                string path = BackgroundStore.Find(BaseDir);
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;

                bool pathChanged = !string.Equals(customImagePath, path,
                    StringComparison.OrdinalIgnoreCase);
                if (pathChanged)
                {
                    ReleaseCustomImage();
                    customImagePath = path;
                    if (!TryGetImageSize(path, out customSourceWidth, out customSourceHeight))
                        return null;
                }

                if (customSourceWidth <= 0 || customSourceHeight <= 0)
                {
                    if (!TryGetImageSize(path, out customSourceWidth, out customSourceHeight))
                        return null;
                }

                int panelW = Math.Max(1, rect.Right - rect.Left);
                int panelH = Math.Max(1, rect.Bottom - rect.Top);
                double screenW = Math.Max(1, SystemParameters.PrimaryScreenWidth);
                DecodeSize need = AutomaticAppearance ? CalculateCoverDecodeSize(
                    customSourceWidth, customSourceHeight, panelW, panelH) : CalculateAnchoredCropDecodeSize(
                    customSourceWidth, customSourceHeight, panelW, panelH, screenW);

                if (customImage == null || customDecodedWidth < need.Width ||
                    customDecodedHeight < need.Height)
                {
                    customImage = LoadBitmap(path, need.Width);
                    if (customImage == null) return null;
                    customDecodedWidth = need.Width;
                    customDecodedHeight = need.Height;
                }

                BitmapImage cached = customImage;

                if (AutomaticAppearance)
                {
                    CroppedBitmap cover = new CroppedBitmap(cached,
                        CalculateCoverCrop(cached.PixelWidth, cached.PixelHeight, panelW, panelH));
                    cover.Freeze(); return cover;
                }

                double scrW = Math.Max(1, SystemParameters.PrimaryScreenWidth);
                double scrH = Math.Max(1, SystemParameters.PrimaryScreenHeight);
                double relX = (rect.Left + (rect.Right - rect.Left) / 2.0) / scrW;
                double relY = (rect.Top + (rect.Bottom - rect.Top) / 2.0) / scrH;

                // 等比映射：面板占屏幕多大比例，就从图里取多大比例。
                //
                // 旧公式 `panelW/scrW + 0.35` 有两个毛病：
                //   1. 凭空多取 35%，面板 640 宽时要裁 68% 的图，取景和面板
                //      尺寸不成比例 —— 缩放窗口时背景跳变，不像"同一张图在动"
                //   2. 被 Math.Min(1.0, ...) 钳住：面板宽 ≥ 1248（65% 屏宽）
                //      后恒为 100%，尺寸再变背景完全不动 —— 这就是"大小不自适应"
                double cropW = cached.PixelWidth * Math.Min(1.0, panelW / scrW);
                double cropH = cropW * (panelH / panelW);

                if (cropH > cached.PixelHeight)
                {
                    cropH = cached.PixelHeight;
                    cropW = cropH * (panelW / panelH);
                }
                if (cropW > cached.PixelWidth)
                {
                    cropW = cached.PixelWidth;
                    cropH = cropW * (panelH / panelW);
                }

                double x = cached.PixelWidth * relX - cropW / 2.0;
                double y = cached.PixelHeight * relY - cropH / 2.0;

                x = Math.Max(0, Math.Min(x, cached.PixelWidth - cropW));
                y = Math.Max(0, Math.Min(y, cached.PixelHeight - cropH));

                Int32Rect src = new Int32Rect(
                    (int)Math.Round(x), (int)Math.Round(y),
                    Math.Max(1, (int)Math.Round(cropW)),
                    Math.Max(1, (int)Math.Round(cropH)));

                CroppedBitmap crop = new CroppedBitmap(cached, src);
                crop.Freeze();
                return crop;
            }
            catch (Exception ex)
            {
                try { Ui.Log("自定义背景裁剪失败，回退内置图: " + ex.Message); } catch { }
                return null;
            }
        }

        /// <summary>已加载的自定义背景图（只读一次）。</summary>
        BitmapImage customImage;
        string customImagePath = "";
        int customSourceWidth;
        int customSourceHeight;
        int customDecodedWidth;
        int customDecodedHeight;

        /// <summary>丢弃缓存（导入/清除后调用，让下次重读）。</summary>
        public void InvalidateCustomCache()
        {
            ReleaseCustomImage();
        }

        void ReleaseCustomImage()
        {
            customImage = null;
            customImagePath = "";
            customSourceWidth = customSourceHeight = 0;
            customDecodedWidth = customDecodedHeight = 0;
        }

        /// <summary>
        /// 计算 cover 模式需要的解码尺寸：两个方向都覆盖面板并留 15% 余量，
        /// 但不放大超过源图，也不突破内存长边上限。
        /// </summary>
        internal static DecodeSize CalculateCoverDecodeSize(
            int sourceWidth, int sourceHeight, double panelWidth, double panelHeight)
        {
            if (sourceWidth <= 0 || sourceHeight <= 0 || panelWidth <= 0 || panelHeight <= 0)
                return new DecodeSize { Width = 1, Height = 1 };

            double scale = Math.Max(
                panelWidth * DecodeOverscan / sourceWidth,
                panelHeight * DecodeOverscan / sourceHeight);
            return ClampDecodeSize(sourceWidth, sourceHeight, scale);
        }

        internal static Int32Rect CalculateCoverCrop(int sourceWidth, int sourceHeight,
            double panelWidth, double panelHeight)
        {
            if (sourceWidth <= 0 || sourceHeight <= 0 || panelWidth <= 0 || panelHeight <= 0)
                return new Int32Rect(0, 0, 1, 1);
            double ratio = panelWidth / panelHeight;
            int width = sourceWidth, height = sourceHeight;
            if ((double)sourceWidth / sourceHeight > ratio)
                width = Math.Max(1, Math.Min(sourceWidth, (int)Math.Round(sourceHeight * ratio)));
            else height = Math.Max(1, Math.Min(sourceHeight, (int)Math.Round(sourceWidth / ratio)));
            return new Int32Rect((sourceWidth - width) / 2, (sourceHeight - height) / 2, width, height);
        }

        /// <summary>
        /// 自定义/固定图按“整张图铺在屏幕后，从面板位置裁一块”的旧语义取景。
        /// 先算全尺寸时实际会裁到多少像素，再反推让该裁片达到面板 115% 所需的
        /// 最小解码比例；因此不改变锚点与裁剪，只减少源位图内存。
        /// </summary>
        internal static DecodeSize CalculateAnchoredCropDecodeSize(
            int sourceWidth, int sourceHeight, double panelWidth, double panelHeight,
            double screenWidth)
        {
            if (sourceWidth <= 0 || sourceHeight <= 0 || panelWidth <= 0 ||
                panelHeight <= 0 || screenWidth <= 0)
                return new DecodeSize { Width = 1, Height = 1 };

            double cropW = sourceWidth * Math.Min(1.0, panelWidth / screenWidth);
            double cropH = cropW * panelHeight / panelWidth;
            if (cropH > sourceHeight)
            {
                cropH = sourceHeight;
                cropW = cropH * panelWidth / panelHeight;
            }
            double scale = cropW <= 0 ? 1 : panelWidth * DecodeOverscan / cropW;
            return ClampDecodeSize(sourceWidth, sourceHeight, scale);
        }

        static DecodeSize ClampDecodeSize(int sourceWidth, int sourceHeight, double scale)
        {
            scale = Math.Max(0.0001, Math.Min(1.0, scale));
            int sourceLong = Math.Max(sourceWidth, sourceHeight);
            if (sourceLong * scale > MaxDecodedLongEdge)
                scale = (double)MaxDecodedLongEdge / sourceLong;

            return new DecodeSize
            {
                Width = Math.Max(1, Math.Min(sourceWidth,
                    (int)Math.Ceiling(sourceWidth * scale))),
                Height = Math.Max(1, Math.Min(sourceHeight,
                    (int)Math.Ceiling(sourceHeight * scale)))
            };
        }

        static bool TryGetImageSize(string path, out int width, out int height)
        {
            width = height = 0;
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    BitmapDecoder decoder = BitmapDecoder.Create(fs,
                        BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.DelayCreation,
                        BitmapCacheOption.None);
                    if (decoder.Frames.Count == 0) return false;
                    width = decoder.Frames[0].PixelWidth;
                    height = decoder.Frames[0].PixelHeight;
                    return width > 0 && height > 0;
                }
            }
            catch { return false; }
        }

        static BitmapImage LoadBitmap(string path, int decodePixelWidth)
        {
            try
            {
                BitmapImage bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.UriSource = new Uri(path, UriKind.Absolute);
                if (decodePixelWidth > 0) bi.DecodePixelWidth = decodePixelWidth;
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
            catch { return null; }
        }

        ImageSource CaptureFromFile(Native.RECT rect, int dpi)
        {
            try
            {
                if (backgroundImage == null)
                {
                    if (string.IsNullOrEmpty(resDir)) return null;
                    string path = System.IO.Path.Combine(resDir, BackgroundFile);
                    if (!File.Exists(path)) return null;

                    BitmapImage bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.UriSource = new Uri(path, UriKind.Absolute);
                    bi.EndInit();
                    bi.Freeze();
                    backgroundImage = bi;
                }

                BitmapImage cached = backgroundImage;

                if (AutomaticAppearance)
                {
                    CroppedBitmap cover = new CroppedBitmap(cached, CalculateCoverCrop(
                        cached.PixelWidth, cached.PixelHeight, rect.Right - rect.Left, rect.Bottom - rect.Top));
                    cover.Freeze(); return cover;
                }

                // 按面板在屏幕上的相对位置，从背景图里裁对应区域
                double scrW = Math.Max(1, SystemParameters.PrimaryScreenWidth);
                double scrH = Math.Max(1, SystemParameters.PrimaryScreenHeight);
                double relX = (rect.Left + (rect.Right - rect.Left) / 2.0) / scrW;
                double relY = (rect.Top + (rect.Bottom - rect.Top) / 2.0) / scrH;

                double panelW = Math.Max(1, rect.Right - rect.Left);
                double panelH = Math.Max(1, rect.Bottom - rect.Top);

                // 裁剪窗口：以面板中心为锚点，尺寸按面板比例
                // 等比映射：面板占屏幕多大比例，就从图里取多大比例。
                //
                // 旧公式 `panelW/scrW + 0.35` 有两个毛病：
                //   1. 凭空多取 35%，面板 640 宽时要裁 68% 的图，取景和面板
                //      尺寸不成比例 —— 缩放窗口时背景跳变，不像"同一张图在动"
                //   2. 被 Math.Min(1.0, ...) 钳住：面板宽 ≥ 1248（65% 屏宽）
                //      后恒为 100%，尺寸再变背景完全不动 —— 这就是"大小不自适应"
                double cropW = cached.PixelWidth * Math.Min(1.0, panelW / scrW);
                double cropH = cropW * (panelH / panelW);
                if (cropH > cached.PixelHeight)
                {
                    cropH = cached.PixelHeight;
                    cropW = cropH * (panelW / panelH);
                }

                int cx = (int)Math.Round(relX * cached.PixelWidth);
                int cy = (int)Math.Round(relY * cached.PixelHeight);
                int x0 = (int)Math.Max(0, Math.Min(cached.PixelWidth - cropW, cx - cropW / 2));
                int y0 = (int)Math.Max(0, Math.Min(cached.PixelHeight - cropH, cy - cropH / 2));
                int cw = (int)Math.Max(1, Math.Min(cropW, cached.PixelWidth - x0));
                int ch = (int)Math.Max(1, Math.Min(cropH, cached.PixelHeight - y0));

                CroppedBitmap crop = new CroppedBitmap(cached, new Int32Rect(x0, y0, cw, ch));
                crop.Freeze();
                return crop;
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "读取背景图");
                return null;
            }
        }

    }
}
