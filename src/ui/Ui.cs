using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace Clover
{
    static partial class Ui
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

    }
}
