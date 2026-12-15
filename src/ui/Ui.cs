using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace Clover
{
    static class Ui
    {
        static Ui() { UiDependencies.Ensure(); }
        internal static bool IsContextMenuKey(System.Windows.Input.Key key, System.Windows.Input.ModifierKeys modifiers)
        {
            return (key == System.Windows.Input.Key.Apps && modifiers == System.Windows.Input.ModifierKeys.None)
                || (key == System.Windows.Input.Key.F10 && modifiers == System.Windows.Input.ModifierKeys.Shift);
        }

        internal static System.Windows.Input.Key EffectiveKey(System.Windows.Input.KeyEventArgs e)
        {
            return e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
        }

        /// <summary>主题模式。System = 跟随 Windows 的浅色/深色设置。</summary>
        public enum ThemeMode { Light, Dark, System }

        // ---------- 颜色刷子 ----------
        //
        // 这里**故意不 Freeze**：全项目 126 处调用点持有的是这些刷子的
        // **对象引用**，所以切换主题时只要改 brush.Color，整棵界面立刻变色 ——
        // 既不用重建控件树，也不用去改那 15 个文件里的调用点。
        //
        // 代价与约束：
        //   · 未冻结的刷子比冻结的略慢（100+ 磁贴下可忽略）
        //   · 未冻结的 Freezable **只能在创建它的线程上改**，即界面线程。
        //     本程序所有刷子使用都在界面线程（面板与三个悬浮窗都由 WPF 调度器创建，
        //     AppWatcher 的后台线程只调 Ui.Log，不碰刷子），所以这条天然成立。
        public static readonly SolidColorBrush Bg = new SolidColorBrush();
        public static readonly SolidColorBrush SolidBg = new SolidColorBrush();
        public static readonly SolidColorBrush SoftwareDetailSurface = new SolidColorBrush();
        public static readonly SolidColorBrush Line = new SolidColorBrush();
        /// <summary>
        /// 面板外框色（比 Line 更淡）。
        ///
        /// 分两个层级：外框只负责"勾出面板边界"，内部（侧栏分隔线、磁贴边框）
        /// 用 Line。同一个颜色用在两处会显得边界过重 —— 玻璃质感的做法是
        /// 外框最淡、内部稍实。
        /// </summary>
        public static readonly SolidColorBrush Edge = new SolidColorBrush();
        public static readonly SolidColorBrush Fg = new SolidColorBrush();
        public static readonly SolidColorBrush Sub = new SolidColorBrush();
        public static readonly SolidColorBrush Hover = new SolidColorBrush();
        /// <summary>
        /// 按下态（比 Hover 再深一档）。
        ///
        /// 补全"静止 / 悬停 / 按下"三态：此前磁贴只有悬停和选中，
        /// 鼠标按下去到松开之间**没有任何视觉反馈** —— 点一个启动稍慢的应用时，
        /// 用户不知道是"没点中"还是"正在启动"。
        /// </summary>
        public static readonly SolidColorBrush Pressed = new SolidColorBrush();
        /// <summary>
        /// 应用磁贴专用悬停色。
        ///
        /// 磁贴直接铺在壁纸/玻璃背景上，不能复用普通控件的实色 Hover：
        /// 浅色主题下 96x90 的不透明色块会像贴了一张白纸。这里始终使用
        /// 半透明叠色，让交互态可见但仍保留底图纹理。
        /// </summary>
        public static readonly SolidColorBrush TileHover = new SolidColorBrush();
        /// <summary>应用磁贴专用按下色（比 TileHover 对比更强，仍保持半透明）。</summary>
        public static readonly SolidColorBrush TilePressed = new SolidColorBrush();
        public static readonly SolidColorBrush SearchBg = new SolidColorBrush();
        /// <summary>浮在壁纸上的轻量半透明玻璃条底色（绝不用不透明白底，避免割裂壁纸）。</summary>
        public static readonly SolidColorBrush GlassStrip = new SolidColorBrush();
        public static readonly SolidColorBrush Accent = new SolidColorBrush();
        public static readonly SolidColorBrush AccentSoft = new SolidColorBrush();
        public static readonly SolidColorBrush AccentText = new SolidColorBrush();
        /// <summary>
        /// 设置类窗口里的卡片底色：比窗口底色略亮一档（浅色近白、深色白 6%）。
        /// 只用于成组的设置行，不用于主面板（主面板直接铺在壁纸上）。
        /// </summary>
        public static readonly SolidColorBrush Card = new SolidColorBrush();

        public static readonly FontFamily YaHei = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
        public static readonly FontFamily Mdl = new FontFamily("Segoe MDL2 Assets");

        /// <summary>当前已应用的主题（System 会被解析成 Light 或 Dark）。</summary>
        public static ThemeMode AppliedTheme = ThemeMode.Light;

        /// <summary>尊重 Windows“关闭动画效果”；环境变量供自动化验证使用。</summary>
        public static bool ReducedMotion
        {
            get
            {
                try
                {
                    if (Environment.GetEnvironmentVariable("CLOVER_REDUCE_MOTION") == "1") return true;
                    return !SystemParameters.ClientAreaAnimation;
                }
                catch { return false; }
            }
        }

        /// <summary>主题切换后的回调（各窗口用它重画临时控件上的颜色）。</summary>
        public static Action ThemeChanged = delegate { };

        /// <summary>
        /// 一套配色。
        ///
        /// 颜色用 **ARGB**（32 位），不再只有 RGB —— 因为"玻璃感"的关键
        /// 恰恰在于边框和分隔线要**半透明**，而不是实色。
        /// 参考 GlassBoard 的做法：边框用 alpha 0x2A / 0x24 的发丝线，
        /// 让下层颜色透一点上来，边界才不会像"贴了张纸"。
        /// </summary>
        class Palette
        {
            public uint Bg, Line, Fg, Sub, Hover, Pressed, TileHover, TilePressed,
                SearchBg, Accent, AccentSoft, AccentText;
            /// <summary>面板外框（比内部分隔线更淡，只用来勾出边界）。</summary>
            public uint Edge;
        }

        // 浅色
        //
        // Line 从实色 #E2DFDA 改为半透明蓝灰：
        // 实色边框在任何底色上都是"硬线"，而发丝线会随底层明暗自然融合。
        // alpha 的实测校准：0x2A(16%) 叠在 #FBFAF8 上差值只有 53，
        // 肉眼几乎不可分（用户反馈"看不出来"）—— 提到 0x55(33%) 才有
        // "能看见但仍然柔和"的边界。
        // Edge 稍淡（alpha 26%），只负责勾边。
        static readonly Palette Light = new Palette
        {
            Bg = 0xFFFBFAF8,
            Line = 0x557687A2,
            Edge = 0x428A93A8,
            Fg = 0xFF202020,
            Sub = 0xFF787672,
            Hover = 0xFFF3F1ED,
            Pressed = 0xFFE8E5DF,
            // 磁贴浮在壁纸上：浅色用低透明度黑色叠层，既有反馈又不遮底图。
            TileHover = 0x14000000,    // 黑 8%
            TilePressed = 0x24000000,  // 黑 14%
            SearchBg = 0xFFF2F0EC,
            Accent = 0xFF388C48,
            AccentSoft = 0xFFE8F3E9,
            AccentText = 0xFF1E692D
        };

        // 深色 —— 目标样式：深青玻璃（参考用户给的启动台截图）
        //
        // 色相从"中性灰"改为"青蓝"：
        //   #172A30 是那张截图里毛玻璃区域的主色调（占比 15.7%），
        //   比纯灰更耐看，且与壁纸的冷色系更协调。
        //
        // ★ Bg 的 alpha 是**实测调出来的**，两头都试过：
        //   · 0xC4(77%) → 壁纸上的文字（"我们买了50箱泡面"）透过来干扰阅读，
        //     实测视觉评估判为"中等干扰"
        //   · 0xFF(100%) → 毛玻璃完全看不见，退化成纯色板
        //   0xE6(90%) 是平衡点：玻璃的"透"还在（能感知到背后有明暗），
        //   但壁纸细节（文字、图案）被压到看不清，不干扰内容。
        //
        // Line 用冷白 alpha 0x3C(24%) —— 深底上的"微光"，再低就看不见。
        // Accent 系在深色下必须变亮：同一个绿色放深底上会显脏、对比度不足。
        static readonly Palette Dark = new Palette
        {
            Bg = 0xE6172A30,        // 深青黑，90% 不透明
            Line = 0x3CD5E3FF,      // 冷白发丝线
            Edge = 0x30D5E3FF,      // 外框更淡
            Fg = 0xFFF0F4F5,          // 近白（深底上要够亮）
            Sub = 0xFFC4D0D5,         // 青灰（比原 #A8B6BC 提亮一档：
                                      //   实测最亮背景（纯白壁纸 + 低浓度）上
                                      //   次要文字对比度 2.69 → 3.55，达到 WCAG AA 3.0；
                                      //   仍明显弱于 Fg #F0F4F5，视觉层级不变）
            Hover = 0x38FFFFFF,     // 白 22%（玻璃上的悬停是高光，不是加深）
            Pressed = 0x50FFFFFF,   // 白 31%
            // 深色壁纸上改用冷白高光；强度低于普通按钮，避免形成发亮的大方块。
            TileHover = 0x24FFFFFF,    // 白 14%
            TilePressed = 0x38FFFFFF,  // 白 22%
            SearchBg = 0x2EFFFFFF,  // 白 18%（搜索框比周围略亮）
            Accent = 0xFF4FC3D9,      // 青蓝强调色（与主色调同族，比绿更协调）
            AccentSoft = 0x332E8FA3,
            AccentText = 0xFF8FDCE8
        };

        /// <summary>32 位 ARGB（含 alpha）。</summary>
        static Color FromArgb32(uint argb)
        {
            return Color.FromArgb(
                (byte)((argb >> 24) & 0xFF),
                (byte)((argb >> 16) & 0xFF),
                (byte)((argb >> 8) & 0xFF),
                (byte)(argb & 0xFF));
        }

        /// <summary>24 位 RGB（alpha 固定 255）。</summary>
        static Color FromRgb24(uint rgb)
        {
            return Color.FromRgb((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
        }

        static void Fill(Palette p)
        {
            // 全部用 ARGB —— Bg / Hover / Pressed / SearchBg 在深色下
            // 也需要半透明（玻璃感），浅色下它们的 alpha 是 FF，行为不变。
            Bg.Color = FromArgb32(p.Bg);
            SolidBg.Color = Color.FromRgb(Bg.Color.R, Bg.Color.G, Bg.Color.B);
            SoftwareDetailSurface.Color = Color.FromArgb(184, Bg.Color.R, Bg.Color.G, Bg.Color.B);
            GlassStrip.Color = p == Dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(72, Bg.Color.R, Bg.Color.G, Bg.Color.B);
            Line.Color = FromArgb32(p.Line);
            Edge.Color = FromArgb32(p.Edge);
            Fg.Color = FromArgb32(p.Fg);
            Sub.Color = FromArgb32(p.Sub);
            Hover.Color = FromArgb32(p.Hover);
            Pressed.Color = FromArgb32(p.Pressed);
            TileHover.Color = FromArgb32(p.TileHover);
            TilePressed.Color = FromArgb32(p.TilePressed);
            SearchBg.Color = FromArgb32(p.SearchBg);
            Accent.Color = FromArgb32(p.Accent);
            AccentSoft.Color = FromArgb32(p.AccentSoft);
            AccentText.Color = FromArgb32(p.AccentText);
            Card.Color = p == Dark ? FromArgb32(0x10FFFFFF) : FromArgb32(0xFFFFFFFF);
        }

        /// <summary>
        /// 运行时覆盖强调色（壁纸主色 / 用户自定义色）。
        ///
        /// 为什么可以这样改：Accent 系列刷子是**未冻结**的，
        /// 全项目 100+ 处持有的是同一个对象引用 ——
        /// 改 brush.Color 整棵界面立刻变色，不用重建控件树。
        /// （这也是 Fill() 里注释说的那个设计）
        ///
        /// 注意：这个覆盖是"一次性的" —— 下次 ApplyTheme 会重新填主题默认色。
        ///
        /// **调用方**（2026-10 接线）：
        ///   · Ui.ApplyTheme —— 当 accentOverride 有值时（settings.glassAccent 非空）
        ///   · Ui.SetAccentOverride —— 设置/清除自定义强调色
        /// 之前的注释写「PanelWindow.ApplyTheme 里已接」是错的（实际没接），已改正。
        /// </summary>
        /// <summary>
        /// 用户自定义的强调色（来自 settings.glassAccent）。null = 用主题默认。
        ///
        /// 为什么要存成静态字段：ApplyTheme 会在切主题时重跑，
        /// 它必须知道"要不要在 Fill(palette) 之后再覆盖强调色"。
        /// </summary>
        static Color? accentOverride;
        static WallpaperAppearance.Scheme automaticPalette;
        public static bool HasAutomaticPalette { get { return automaticPalette != null; } }

        public static void SetAutomaticPalette(WallpaperAppearance.Scheme scheme)
        {
            automaticPalette = scheme;
            if (scheme == null) return;
            FillAutomatic(scheme);
            try { ThemeChanged(); } catch { }
        }

        static void FillAutomatic(WallpaperAppearance.Scheme s)
        {
            AppliedTheme = s.Dark ? ThemeMode.Dark : ThemeMode.Light;
            Fill(s.Dark ? Dark : Light);
            Bg.Color = SolidBg.Color = FromRgb24(s.Surface);
            SoftwareDetailSurface.Color = Color.FromArgb(184, Bg.Color.R, Bg.Color.G, Bg.Color.B);
            GlassStrip.Color = s.Dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(72, Bg.Color.R, Bg.Color.G, Bg.Color.B);
            Fg.Color = FromRgb24(s.Foreground);
            Sub.Color = FromRgb24(s.Secondary);
            SearchBg.Color = FromRgb24(s.Surface);
            Hover.Color = FromRgb24(WallpaperAppearance.Mix(s.Surface, s.Foreground, 0.06));
            Pressed.Color = FromRgb24(WallpaperAppearance.Mix(s.Surface, s.Foreground, 0.10));
            // A translucent white hover can erase white labels on dark wallpaper.
            // Opaque, same-family surfaces keep all interaction states readable.
            TileHover.Color = Hover.Color;
            TilePressed.Color = Pressed.Color;
            Accent.Color = FromRgb24(s.Accent);
            AccentSoft.Color = FromRgb24(s.AccentSoft);
            AccentText.Color = FromRgb24(s.AccentText);
            Card.Color = FromRgb24(WallpaperAppearance.Mix(s.Surface, 0xFFFFFFu, s.Dark ? 0.05 : 0.6));
        }

        /// <summary>
        /// 设置/清除自定义强调色。传 null 表示回到主题默认。
        ///
        /// 会立刻重跑一次当前主题，让新颜色生效。
        /// </summary>
        public static void SetAccentOverride(Color? accent)
        {
            accentOverride = accent;
            ApplyTheme(AppliedTheme);   // 重新填色（内部会再调 SetAccent）
        }

        /// <summary>当前是否设置了自定义强调色（诊断用）。</summary>
        public static bool HasAccentOverride { get { return accentOverride.HasValue; } }

        /// <summary>
        /// 从一个强调色派生 AccentSoft（浅色强调底）和 AccentText（强调文字色）。
        ///
        /// 规则（与 Dark/Light 调色板里那三色的关系一致）：
        ///   · 深色主题：Soft = 主色压暗 + 低不透明度（33%）；Text = 主色提亮
        ///   · 浅色主题：Soft = 主色提亮 + 高不透明度（浅底上的浅色块）；Text = 主色压暗
        /// </summary>
        static void DeriveAccentVariants(Color accent, bool dark, out Color soft, out Color text)
        {
            if (dark)
            {
                soft = Color.FromArgb(0x33,
                    (byte)(accent.R * 0.55), (byte)(accent.G * 0.55), (byte)(accent.B * 0.55));
                text = Color.FromArgb(0xFF,
                    Lighten(accent.R, 0.45), Lighten(accent.G, 0.45), Lighten(accent.B, 0.45));
            }
            else
            {
                soft = Color.FromArgb(0xFF,
                    Lighten(accent.R, 0.85), Lighten(accent.G, 0.85), Lighten(accent.B, 0.85));
                text = Color.FromArgb(0xFF,
                    (byte)(accent.R * 0.55), (byte)(accent.G * 0.55), (byte)(accent.B * 0.55));
            }
        }

        /// <summary>把颜色通道往 255 靠 t（0=不变，1=纯白）。</summary>
        static byte Lighten(byte c, double t)
        {
            double v = c + (255 - c) * t;
            if (v < 0) v = 0;
            if (v > 255) v = 255;
            return (byte)Math.Round(v);
        }

        public static void SetAccent(Color accent, Color accentSoft, Color accentText)
        {
            try
            {
                Accent.Color = accent;
                AccentSoft.Color = accentSoft;
                AccentText.Color = accentText;

                try { ThemeChanged(); } catch { }
            }
            catch { }
        }

        /// <summary>当前强调色（供壁纸页判断是否已被覆盖）。</summary>
        public static Color CurrentAccent
        {
            get { return Accent.Color; }
        }

        /// <summary>
        /// 应用主题。System 会读注册表决定用浅色还是深色。
        /// 幂等：同一主题重复调用只是再写一遍颜色。
        /// </summary>
        public static void ApplyTheme(ThemeMode mode)
        {
            if (automaticPalette != null)
            {
                FillAutomatic(automaticPalette);
                try { ThemeChanged(); } catch { }
                return;
            }
            ThemeMode effective = mode;
            if (mode == ThemeMode.System) effective = SystemPrefersDark() ? ThemeMode.Dark : ThemeMode.Light;

            AppliedTheme = effective;
            Fill(effective == ThemeMode.Dark ? Dark : Light);

            // ---- 自定义强调色覆盖（settings.glassAccent）----
            //
            // 必须放在 Fill(palette) **之后** —— Fill 会把 Accent 系列重置成主题默认值。
            // 覆盖色由 SetAccentOverride 存进静态字段，所以切主题后仍然生效。
            if (accentOverride.HasValue)
            {
                Color c = accentOverride.Value;
                Color soft, text;
                DeriveAccentVariants(c, effective == ThemeMode.Dark, out soft, out text);
                SetAccent(c, soft, text);
            }

            try { ThemeChanged(); }
            catch { }
        }

        /// <summary>
        /// 读 Windows 的「应用模式」是浅色还是深色。
        /// AppsUseLightTheme: 0 = 深色，1 = 浅色；键不存在时按浅色处理。
        /// </summary>
        public static bool SystemPrefersDark()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (k == null) return false;
                    object v = k.GetValue("AppsUseLightTheme");
                    if (v == null) return false;
                    return Convert.ToInt32(v) == 0;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>把设置里的字符串转成主题模式（非法值按「跟随系统」）。</summary>
        public static ThemeMode ParseTheme(string s)
        {
            if (string.Equals(s, "light", StringComparison.OrdinalIgnoreCase)) return ThemeMode.Light;
            if (string.Equals(s, "dark", StringComparison.OrdinalIgnoreCase)) return ThemeMode.Dark;
            return ThemeMode.System;
        }

        /// <summary>主题模式转成存进 settings.json 的字符串。</summary>
        public static string ThemeToString(ThemeMode m)
        {
            switch (m)
            {
                case ThemeMode.Light: return "light";
                case ThemeMode.Dark: return "dark";
                default: return "system";
            }
        }

        /// <summary>给菜单显示用的中文名。</summary>
        public static string ThemeDisplayName(ThemeMode m)
        {
            switch (m)
            {
                case ThemeMode.Light: return "浅色";
                case ThemeMode.Dark: return "深色";
                default: return "跟随系统";
            }
        }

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
