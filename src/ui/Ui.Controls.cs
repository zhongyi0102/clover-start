using System;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace Clover
{
    static partial class Ui
    {
        public static TextBlock T(string text, double size, Brush color)
        {
            return T(text, size, color, FontWeights.Normal);
        }

        public static TextBlock T(string text, double size, Brush color, FontWeight weight)
        {
            TextBlock t = new TextBlock();
            t.Text = text;
            t.FontFamily = YaHei;
            t.FontSize = size;
            t.Foreground = color;
            t.FontWeight = weight;
            t.VerticalAlignment = VerticalAlignment.Center;
            return t;
        }

        // ──────────── 细滚动条 ────────────
        //
        // 主面板不是 FluentWindow，拿不到 WPF UI 的滚动条样式，会落回系统经典样式：
        // 17px 宽、白色轨道、上下箭头 —— 压在壁纸玻璃上非常突兀。
        // 这里给一套“轨道透明、细胶囊滑块、悬停加粗”的样式，颜色跟随 Ui.Sub。
        static Style thinScrollBar;

        /// <summary>轨道透明的细竖向滚动条（只在界面线程调用；仅用于禁用横向滚动的容器）。</summary>
        public static Style ThinScrollBarStyle()
        {
            if (thinScrollBar != null) return thinScrollBar;
            const string xaml = @"
<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='{x:Type ScrollBar}'>
  <Setter Property='Background' Value='Transparent'/>
  <Setter Property='Width' Value='10'/>
  <Setter Property='MinWidth' Value='10'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='{x:Type ScrollBar}'>
        <Border Background='Transparent'>
          <Track x:Name='PART_Track' Orientation='Vertical' IsDirectionReversed='True'>
            <Track.DecreaseRepeatButton>
              <RepeatButton Command='{x:Static ScrollBar.PageUpCommand}' Focusable='False'>
                <RepeatButton.Template><ControlTemplate TargetType='{x:Type RepeatButton}'><Border Background='Transparent'/></ControlTemplate></RepeatButton.Template>
              </RepeatButton>
            </Track.DecreaseRepeatButton>
            <Track.Thumb>
              <Thumb MinHeight='32'>
                <Thumb.Template>
                  <ControlTemplate TargetType='{x:Type Thumb}'>
                    <Border x:Name='Grip' Margin='4,2' CornerRadius='2' Opacity='0.45'
                            Background='{Binding Foreground, RelativeSource={RelativeSource AncestorType={x:Type ScrollBar}}}'/>
                    <ControlTemplate.Triggers>
                      <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Grip' Property='Opacity' Value='0.8'/></Trigger>
                      <Trigger Property='IsDragging' Value='True'><Setter TargetName='Grip' Property='Opacity' Value='0.95'/></Trigger>
                    </ControlTemplate.Triggers>
                  </ControlTemplate>
                </Thumb.Template>
              </Thumb>
            </Track.Thumb>
            <Track.IncreaseRepeatButton>
              <RepeatButton Command='{x:Static ScrollBar.PageDownCommand}' Focusable='False'>
                <RepeatButton.Template><ControlTemplate TargetType='{x:Type RepeatButton}'><Border Background='Transparent'/></ControlTemplate></RepeatButton.Template>
              </RepeatButton>
            </Track.IncreaseRepeatButton>
          </Track>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsMouseOver' Value='True'>
            <Setter TargetName='PART_Track' Property='Margin' Value='-1,0'/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";
            Style style = (Style)System.Windows.Markup.XamlReader.Parse(xaml);
            // 必须用 Binding 引用：Setter 的 Freezable 值在样式封存时会被冻结，
            // 直接放 Sub 会让全局刷子只读，切主题改 Color 即抛异常。
            style.Setters.Add(new Setter(Control.ForegroundProperty, new System.Windows.Data.Binding { Source = Sub }));
            thinScrollBar = style;
            return style;
        }

        public static DropShadowEffect Shadow(double blur, double opacity, double depth)
        {
            DropShadowEffect e = new DropShadowEffect();
            e.BlurRadius = blur;
            e.ShadowDepth = depth;
            e.Opacity = opacity;
            e.Color = Color.FromRgb(0, 0, 0);
            return e;
        }

        /// <summary>
        /// 面板投影——**近距**那层。
        ///
        /// 双层投影（ambient + direct）：近距负责"接触"，远距负责"悬浮"。
        ///
        /// 不透明度经验值（实测校准过）：
        ///   · < 0.10 摊开后每像素不到 2%，肉眼不可见 —— 第一版用了 0.16，
        ///     结果"看不出来"（用户反馈）。0.28 起，浅色下才能看到投影贴着面板边。
        ///   · 深色可以更浓，因为暗底上投影本来就更难察觉。
        /// </summary>
        public static DropShadowEffect PanelShadowNear()
        {
            return AppliedTheme == ThemeMode.Dark
                ? Shadow(10, 0.55, 3)    // 深色：短而实
                : Shadow(12, 0.28, 3);   // 浅色
        }

        /// <summary>
        /// 面板投影——**远距**那层（环境光）。
        ///
        /// 大模糊会把不透明度摊到很大范围，每像素实际只占很小比例，
        /// 所以这层的标称值必须比看起来想要的效果**大得多**：
        /// 0.14 的远距投影实测几乎不存在，0.32 才有"浮起来"的感觉。
        /// </summary>
        public static DropShadowEffect PanelShadowFar()
        {
            return AppliedTheme == ThemeMode.Dark
                ? Shadow(44, 0.55, 12)   // 深色：靠浓度表现
                : Shadow(40, 0.32, 12);  // 浅色
        }

        /// <summary>
        /// 旧接口：单层投影。保留给弹窗等轻量场景（它们不需要双层）。
        /// </summary>
        public static DropShadowEffect PanelShadow()
        {
            return AppliedTheme == ThemeMode.Dark
                ? Shadow(34, 0.55, 4)
                : Shadow(30, 0.20, 6);
        }

        // ════════════════════════════════════════════════════════════
        //  设计令牌（design tokens）
        //
        //  原先数值散落在各文件里：圆角有 0/1/2/6/7/8/10/12/16/17 共 **10 种**，
        //  间距混了 1/2/6/10/18 这些不成倍数的值。看起来"每处都合理"，
        //  合起来就没有体系 —— 这是最典型的"AI 拼出来"的痕迹。
        //  这里收敛成有限几档，改的时候只改这里。
        // ════════════════════════════════════════════════════════════

        /// <summary>
        /// 圆角三档。
        ///
        /// 按元素**层级**选，不按大小选：控件 → 卡片 → 容器，越大越圆。
        /// 统一圆角会显得像盖章盖出来的（每个元素都一个样）。
        /// </summary>
        public static class R
        {
            /// <summary>小：按钮、磁贴、列表项、输入框。</summary>
            public const double Sm = 8;
            /// <summary>中：对话框、卡片。</summary>
            public const double Md = 12;
            /// <summary>大：面板主体、大容器。</summary>
            public const double Lg = 16;
            /// <summary>胶囊：搜索框这种完全圆头（高的一半）。</summary>
            public const double Pill = 999;
        }

        /// <summary>
        /// 间距阶梯，**全是 4 的倍数**。
        ///
        /// 4px 基准是屏幕像素与视觉节奏的公约数：既能表达细腻层次，
        /// 又保证任意两档之和不出现奇数（奇数间距在高 DPI 下会半像素糊边）。
        /// 原来的 1/6/10/18 会让相邻元素的边界落在半像素上。
        /// </summary>
        public static class S
        {
            /// <summary>4 — 紧贴（图标与文字之间）。</summary>
            public const double Xs = 4;
            /// <summary>8 — 相关元素之间（磁贴间距）。</summary>
            public const double Sm = 8;
            /// <summary>12 — 同组元素之间。</summary>
            public const double Md = 12;
            /// <summary>16 — 组与组之间（面板内边距）。</summary>
            public const double Lg = 16;
            /// <summary>20 — 区域与区域之间。</summary>
            public const double Xl = 20;
        }

        // ──────────── 缓动 ────────────
        //
        // 此前全项目 **0 处缓动**，所有动画都是 WPF 默认的线性插值。
        // 线性动画的问题是两端速度不变：入场结尾"急停"像被掐断，
        // 出场开头"猛冲"像被踢了一脚。
        //
        // 只用 CubicEase 这一个家族：
        //   · EaseOut → 入场（快起慢收，落得稳）
        //   · EaseIn  → 出场（慢起快收，走得干脆）
        //   · EaseInOut → 需要"对称感"的位移
        //
        // ⚠ 明确不用 BackEase / ElasticEase / BounceEase：
        //   那是"回弹/弹性"效果，在桌面工具类界面里会显得轻浮、花哨，
        //   而且会让高频操作（反复开关面板）产生晕眩感。

        static readonly IEasingFunction EaseOut = FreezeEase(EasingMode.EaseOut);
        static readonly IEasingFunction EaseIn = FreezeEase(EasingMode.EaseIn);
        static readonly IEasingFunction EaseInOut = FreezeEase(EasingMode.EaseInOut);

        static IEasingFunction FreezeEase(EasingMode mode)
        {
            CubicEase e = new CubicEase();
            e.EasingMode = mode;
            e.Freeze();   // 冻结后可跨控件/跨次复用，避免反复 new
            return e;
        }

        /// <summary>
        /// 入场缓动（快起慢收）。动画对象会被冻结，可安全跨控件共享。
        ///
        /// 注意：**冻结的动画不能再改属性**（`From`、`To`）。
        /// 所以这里只在"起点固定"的场合用（如悬停放大固定从 1.0 起）。
        /// 起点每次不同的动画（如面板透明度从当前值起）用 <see cref="EnterAnim"/>。
        /// </summary>
        public static DoubleAnimation Enter(double to, double ms, double? from = null)
        {
            DoubleAnimation a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms));
            a.EasingFunction = EaseOut;
            if (from.HasValue) a.From = from.Value;
            a.Freeze();
            return a;
        }

        /// <summary>出场缓动（慢起快收），冻结版。同上：起点固定时用。</summary>
        public static DoubleAnimation Exit(double to, double ms, double? from = null)
        {
            DoubleAnimation a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms));
            a.EasingFunction = EaseIn;
            if (from.HasValue) a.From = from.Value;
            a.Freeze();
            return a;
        }

        /// <summary>对称缓动（两端都柔），冻结版。用于位移类。</summary>
        public static DoubleAnimation Shift(double to, double ms, double? from = null)
        {
            DoubleAnimation a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms));
            a.EasingFunction = EaseInOut;
            if (from.HasValue) a.From = from.Value;
            a.Freeze();
            return a;
        }

        // ── 可复用的未冻结动画（起点每回合都要改）──
        //
        // 面板的透明度/位移动画起点每次都不同（当前值 → 目标值），
        // 所以必须是**未冻结**的对象，由调用方在复用前重设 From。
        // 仍然复用同一个对象实例（而不是每次 new），避免反复开关面板
        // 造成托管堆增长 —— 这个坑项目里踩过一次。

        /// <summary>建一个可复用的入场动画（起点留空，调用方每次设 From）。</summary>
        public static DoubleAnimation ReusableEnter(double to, double ms)
        {
            DoubleAnimation a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms));
            a.EasingFunction = EaseOut;
            return a;
        }

        /// <summary>建一个可复用的出场动画（起点留空）。</summary>
        public static DoubleAnimation ReusableExit(double to, double ms)
        {
            DoubleAnimation a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms));
            a.EasingFunction = EaseIn;
            return a;
        }

        public static void Log(string msg)
        {
            try
            {
                string p = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "clover.log");
                System.IO.File.AppendAllText(p, DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine);
            }
            catch { }
        }

        /// <summary>只输出到 clover.log，同时把异常细节写进 error.log。</summary>
        public static void LogError(Exception ex, string where)
        {
            Log(where + ": " + (ex == null ? "(null)" : ex.Message));
            ErrorLog.Hook(ex, where);
        }

        /// <summary>读取图片；失败（文件被删、损坏、权限不足）时返回 null，不抛异常拖垮窗口构造。</summary>
        public static BitmapImage LoadImage(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return null;
                BitmapImage b = new BitmapImage();
                b.BeginInit();
                b.CacheOption = BitmapCacheOption.OnLoad;
                b.UriSource = new Uri(path, UriKind.Absolute);
                b.EndInit();
                b.Freeze();
                return b;
            }
            catch (Exception ex)
            {
                ErrorLog.Warn("读取图片失败: " + path + " -> " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// 加载四叶草图标。单文件 exe 场景下没有外部 res\ 目录，
        /// 所以优先读 <paramref name="externalPath"/>，读不到就用**嵌入资源**兜底。
        /// 两条路都失败时返回 null（调用方显示首字占位，不崩）。
        /// </summary>
        public static BitmapImage LoadCloverIcon(string externalPath)
        {
            // The new embedded brand wins over stale clover assets in an old installation.
            try
            {
                using (System.IO.Stream brand = System.Reflection.Assembly.GetExecutingAssembly()
                    .GetManifestResourceStream("CloverStart.brand.png"))
                    if (brand != null) return DecodeStream(brand);
            }
            catch (Exception ex) { ErrorLog.Warn("读取品牌图标失败: " + ex.Message); }
            string directory = string.IsNullOrEmpty(externalPath) ? "" : System.IO.Path.GetDirectoryName(externalPath);
            BitmapImage img = LoadImage(System.IO.Path.Combine(directory, "brand.png"));
            if (img == null) img = LoadImage(externalPath);
            if (img != null) return img;

            // 兜底：编译时嵌入的程序集资源（见 build.ps1 的 /resource 参数）
            try
            {
                System.Reflection.Assembly asm = System.Reflection.Assembly.GetExecutingAssembly();
                using (System.IO.Stream s = asm.GetManifestResourceStream("CloverStart.clover.png"))
                {
                    if (s == null)
                    {
                        // 资源名可能带目录前缀，模糊匹配一次
                        foreach (string name in asm.GetManifestResourceNames())
                        {
                            if (name.EndsWith("clover.png", StringComparison.OrdinalIgnoreCase))
                            {
                                using (System.IO.Stream s2 = asm.GetManifestResourceStream(name))
                                {
                                    if (s2 != null) return DecodeStream(s2);
                                }
                            }
                        }
                        return null;
                    }
                    return DecodeStream(s);
                }
            }
            catch (Exception ex)
            {
                ErrorLog.Warn("读取嵌入图标失败: " + ex.Message);
                return null;
            }
        }

        static BitmapImage DecodeStream(System.IO.Stream stream)
        {
            BitmapImage b = new BitmapImage();
            b.BeginInit();
            b.CacheOption = BitmapCacheOption.OnLoad;
            b.StreamSource = stream;
            b.EndInit();
            b.Freeze();
            return b;
        }
    }
}
