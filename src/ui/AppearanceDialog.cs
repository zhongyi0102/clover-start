using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>
    /// 「外观…」设置窗口：预设选择 + 参数滑块 + 颜色选择。
    ///
    /// **设计约束**
    ///
    /// 1. 内容按钮／色板／滑块保留原生控件，窗口共用成熟UI宿主。
    /// 2. **拖动实时预览，松手才写盘**：
    ///    · 拖动中：只改 settings 内存值 + 调 panel.ApplyGlassSettingPreview()
    ///      （降采样 + 短防抖，几毫秒一次）
    ///    · 松手（Thumb.DragCompleted）或关窗：一次原子写盘 + 全尺寸重算
    ///    这样拖 100 次不会写 100 次盘。
    /// 3. **窗口跟随主题**：所有颜色走 Ui.* 刷子（未冻结，改 .Color 自动重绘）。
    /// 4. **任何异常都回退纯色**：出错只写日志，不让面板打不开。
    /// </summary>
    static partial class AppearanceDialog
    {
        /// <summary>预设按钮的尺寸。</summary>
        const int PresetBtnW = 88;
        const int PresetBtnH = 30;

        /// <summary>
        /// 打开外观窗口。owner 为空时也能开（独立窗口）。
        /// </summary>
        /// <param name="owner">父窗口（用于居中）</param>
        /// <param name="settings">当前设置（**直接改这个对象**）</param>
        /// <param name="panel">面板（用于实时预览；可为 null）</param>
        /// <param name="onCommit">写盘并全尺寸重算的回调（松手/关窗时调）</param>
        public static void Show(Window owner, string baseDir, Settings settings, PanelWindow panel, Action onCommit)
        {
            try
            {
                if (AppWindows.ActivateWorkspace("appearance")) return;
                Window dlg = AppWindows.Create(AppWindowKind.Workspace);
                dlg.Title = "外观";
                dlg.Width = DefaultW;
                dlg.Height = DefaultH;
                dlg.FontFamily = Ui.YaHei;
                // 与其它长期窗口共用成熟标题栏与边缘缩放。
                dlg.Background = Ui.Bg;
                // 四边保留缩放热区，不再叠加内外两套 ResizeGrip。
                dlg.ResizeMode = ResizeMode.CanResize;
                dlg.MinWidth = 360;
                dlg.MinHeight = 300;
                // 最大不超过屏幕工作区。初值按主屏算，窗口移动/尺寸变化时
                // 再按所在屏幕重算（多显示器时上限跟着走）。
                ApplyWorkAreaLimits(dlg);
                dlg.ShowInTaskbar = true;
                dlg.WindowStartupLocation = owner != null
                    ? WindowStartupLocation.CenterOwner
                    : WindowStartupLocation.CenterScreen;
                if (owner != null) dlg.Owner = owner;

                // 位置记忆：有记录就恢复（此时不要再 CenterOwner）
                // ── 关键：不允许以最大化状态恢复 ──
                //
                // 历史记录里可能有 "maximized": true（早先拖到屏幕顶边被 Aero Snap
                // 最大化后关窗就存下来了）。最大化窗口在 Windows 里本来就不能
                // 拖边缘缩放 —— 四边四角全失效，且尺寸等于整个工作区。
                if (WindowPos.Attach(baseDir, WindowPos.Appearance, dlg))
                {
                    dlg.WindowStartupLocation = WindowStartupLocation.Manual;
                }

                // 记录里可能存着撑满工作区的尺寸（最大化时存下来的），收回到合理大小。
                ClampToReasonableSize(dlg);

                // ---- 预览防抖 ----
                //
                // 拖动滑块会连发几十次 ValueChanged。每次都全尺寸重算会卡，
                // 所以：
                //   · 拖动中：120ms 防抖 + 降采样预览（panel 内部处理）
                //   · 松手：立刻全尺寸重算
                DispatcherTimer previewTimer = new DispatcherTimer();
                previewTimer.Interval = TimeSpan.FromMilliseconds(120);
                bool previewPending = false;

                Action doPreview = delegate
                {
                    try
                    {
                        if (panel != null) panel.ApplyGlassPreview();
                    }
                    catch (Exception ex) { Ui.LogError(ex, "外观预览"); }
                };

                previewTimer.Tick += delegate
                {
                    previewTimer.Stop();
                    if (previewPending) { previewPending = false; doPreview(); }
                };

                Action schedulePreview = delegate
                {
                    previewPending = true;
                    previewTimer.Stop();
                    previewTimer.Start();
                };

                Action commit = delegate
                {
                    try
                    {
                        previewTimer.Stop();
                        previewPending = false;
                        if (settings != null) settings.Save();
                        if (panel != null) panel.ApplyGlassSetting();
                        if (onCommit != null) onCommit();
                    }
                    catch (Exception ex) { Ui.LogError(ex, "外观提交"); }
                };

                // ---- 根容器 ----
                Border root = new Border();
                root.Background = Ui.Bg;

                Grid layout = new Grid();
                layout.RowDefinitions.Add(new RowDefinition());   // 标题
                layout.RowDefinitions.Add(new RowDefinition());   // 内容
                layout.RowDefinitions.Add(new RowDefinition());   // 底部
                layout.RowDefinitions[0].Height = GridLength.Auto;
                layout.RowDefinitions[1].Height = new GridLength(1, GridUnitType.Star);
                layout.RowDefinitions[2].Height = GridLength.Auto;

                // ---- 内容（可滚动）----
                ScrollViewer scroll = new ScrollViewer();
                scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                scroll.Margin = new Thickness(Ui.S.Xl, Ui.S.Sm, Ui.S.Xl, Ui.S.Sm);

                StackPanel body = new StackPanel();
                scroll.Content = body;
                Grid.SetRow(scroll, 1);
                layout.Children.Add(scroll);

                // ===== 主题（三选一，原右键菜单「主题 ▸」迁移至此）=====
                body.Children.Add(SectionLabel("主题"));

                TextBlock themeHint = Ui.T("跟随系统时，Windows 切深浅色本程序会自动跟随", 10.5, Ui.Sub);
                themeHint.Margin = new Thickness(0, 2, 0, 0);
                body.Children.Add(themeHint);

                StackPanel themeRow = new StackPanel();
                themeRow.Orientation = Orientation.Horizontal;
                themeRow.Margin = new Thickness(0, Ui.S.Sm, 0, Ui.S.Lg);

                Ui.ThemeMode curTheme = Ui.ParseTheme(settings.Theme);
                List<Button> themeChips = new List<Button>();

                foreach (Ui.ThemeMode m in new Ui.ThemeMode[]
                    { Ui.ThemeMode.System, Ui.ThemeMode.Light, Ui.ThemeMode.Dark })
                {
                    Ui.ThemeMode mm = m;
                    bool on = (mm == curTheme);

                    Button chip = MakeChip(Ui.ThemeDisplayName(mm), null);
                    chip.Margin = new Thickness(0, 0, Ui.S.Sm, 0);
                    SetChipActive(chip, on);

                    themeChips.Add(chip);

                    chip.Click += delegate
                    {
                        try
                        {
                            settings.Theme = Ui.ThemeToString(mm);
                            settings.Save();
                            Ui.ApplyTheme(mm);
                            Ui.Log("主题 -> " + Ui.ThemeDisplayName(mm));

                            // 重画所有用旧主题颜色的地方
                            if (panel != null) { try { panel.ApplyTheme(); } catch { } }
                            if (onCommit != null) { try { onCommit(); } catch { } }

                            // 刷新三个胶囊的选中态
                            int idx = 0;
                            foreach (Ui.ThemeMode each in new Ui.ThemeMode[]
                                { Ui.ThemeMode.System, Ui.ThemeMode.Light, Ui.ThemeMode.Dark })
                            {
                                Button bc = themeChips[idx++];
                                bool sel = (each == mm);
                                SetChipActive(bc, sel);
                            }
                        }
                        catch (Exception ex) { Ui.LogError(ex, "切换主题"); }
                    };

                    themeRow.Children.Add(chip);
                }

                body.Children.Add(themeRow);

                // Manual settings are preserved; the entry switches mode rather than
                // presenting a disabled expander that looks clickable.
                StackPanel manualBody = body;
                manualBody.Visibility = Visibility.Collapsed;
                Button manualSettings = MakeChip("手动调整", null);
                manualSettings.HorizontalAlignment = HorizontalAlignment.Left;
                manualSettings.Margin = new Thickness(0, Ui.S.Md, 0, Ui.S.Sm);
                body = new StackPanel();
                scroll.Content = body;
                TextBlock heading = Ui.T("让背景与内容更协调", 16, Ui.Fg, FontWeights.SemiBold);
                heading.Margin = new Thickness(0, Ui.S.Md, 0, Ui.S.Sm);
                body.Children.Add(heading);
                CheckBox autoMode = new CheckBox { Content = "自动适配壁纸", Foreground = Ui.Fg,
                    IsChecked = settings != null && settings.AutoAppearance,
                    FontSize = 13, MinHeight = 36, VerticalContentAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, Ui.S.Sm, 0, Ui.S.Sm) };
                body.Children.Add(autoMode);
                TextBlock autoHint = Ui.T("自动选择明暗、配色和文字保护。无需逐项调节，原手动参数仍保留。", 12, Ui.Sub);
                autoHint.TextWrapping = TextWrapping.Wrap;
                body.Children.Add(autoHint);
                TextBlock autoStatus = Ui.T("", 12, Ui.Sub);
                autoStatus.Margin = new Thickness(0, Ui.S.Sm, 0, Ui.S.Md);
                autoStatus.TextWrapping = TextWrapping.Wrap;
                body.Children.Add(autoStatus);
                Action fitContent = null;
                Button reset = null;
                bool? lastAutomatic = null;
                Action refreshAutomatic = delegate
                {
                    bool automatic = settings != null && settings.AutoAppearance;
                    autoMode.IsChecked = automatic;
                    manualBody.Visibility = automatic ? Visibility.Collapsed : Visibility.Visible;
                    manualSettings.Content = automatic ? "手动调整…" : "返回自动适配";
                    manualSettings.ToolTip = automatic ? "切换到手动模式，使用之前保留的参数" : "恢复自动适配，不覆盖手动参数";
                    if (reset != null) reset.Content = automatic ? "重新适配" : "恢复默认";
                    autoStatus.Text = panel == null ? (automatic ? "自动适配已开启" : "手动调整 · 原参数已保留")
                        : panel.AutomaticAppearanceDescription;
                    if (lastAutomatic != automatic)
                    {
                        lastAutomatic = automatic;
                        if (fitContent != null) fitContent();
                    }
                };
                autoMode.Click += delegate
                {
                    if (settings != null) settings.AutoAppearance = autoMode.IsChecked == true;
                    commit();
                    refreshAutomatic();
                };
                manualSettings.Click += delegate
                {
                    if (settings != null) settings.AutoAppearance = !settings.AutoAppearance;
                    commit();
                    refreshAutomatic();
                };

                // ===== 预设 =====
                manualBody.Children.Add(SectionLabel("预设"));

                WrapPanel presetRow = new WrapPanel();
                presetRow.Margin = new Thickness(0, Ui.S.Sm, 0, Ui.S.Lg);
                manualBody.Children.Add(presetRow);

                // 预设按钮的选中态要跟着 settings 变 → 存下来便于刷新
                Dictionary<string, Button> presetButtons = new Dictionary<string, Button>(StringComparer.OrdinalIgnoreCase);

                // refreshAll 要在预设按钮之前声明（预设点击回调里会用到）
                Action refreshAll = null;

                Action refreshPresetButtons = null;
                refreshPresetButtons = delegate
                {
                    try
                    {
                        string cur = settings == null ? AppearancePresets.Custom : settings.GlassPreset;
                        foreach (KeyValuePair<string, Button> kv in presetButtons)
                        {
                            bool on = string.Equals(kv.Key, cur, StringComparison.OrdinalIgnoreCase);
                            SetChipActive(kv.Value, on);
                        }
                    }
                    catch { }
                };

                foreach (AppearancePresets.Preset p in AppearancePresets.AllPresets)
                {
                    AppearancePresets.Preset preset = p;
                    Button b = MakeChip(preset.DisplayName, null);
                    b.Width = PresetBtnW;
                    b.Height = PresetBtnH;
                    b.Margin = new Thickness(0, 0, Ui.S.Sm, Ui.S.Sm);
                    b.Cursor = Cursors.Hand;
                    b.Background = Ui.SearchBg;
                    b.BorderBrush = Ui.Line;
                    b.BorderThickness = new Thickness(1);
                    b.ToolTip = preset.Description;

                    b.Click += delegate
                    {
                        try
                        {
                            if (preset.IsCustom)
                            {
                                // 选「自定义」：只改名字，不动参数（用户明确要求）
                                if (settings != null) settings.GlassPreset = AppearancePresets.Custom;
                                refreshPresetButtons();
                                commit();
                                return;
                            }

                            AppearancePresets.Apply(preset, settings);

                            // 预设改了 theme 时要让窗口跟着变
                            if (settings != null && !string.IsNullOrEmpty(settings.Theme))
                                Ui.ApplyTheme(Ui.ParseTheme(settings.Theme));

                            refreshAll();
                            commit();
                        }
                        catch (Exception ex) { Ui.LogError(ex, "应用预设"); }
                    };

                    presetRow.Children.Add(b);
                    presetButtons[preset.Key] = b;
                }

                // ===== 滑块 =====
                manualBody.Children.Add(SectionLabel("参数"));

                // 用一个列表存「从 settings 刷新 UI」的动作
                List<Action> refreshers = new List<Action>();


                // ---- 浓度（glassOpacity 0-100）----
                manualBody.Children.Add(MakeSlider("壁纸透出", 0, 100, 1,
                    delegate { return settings == null ? 0 : settings.GlassOpacity; },
                    delegate(double v)
                    {
                        if (settings == null) return;
                        settings.GlassOpacity = (int)Math.Round(v);
                        AppearancePresets.MarkCustom(settings);
                    },
                    delegate(double v) { return ((int)Math.Round(v)).ToString() + "%"; },
                    "面板底色盖住壁纸的程度。0 = 关闭玻璃（纯色），越大越透出壁纸",
                    schedulePreview, commit, refreshPresetButtons, refreshers));

                // ---- 模糊（glassBlur 0-30）----
                manualBody.Children.Add(MakeSlider("模糊", 0, 30, 0.5,
                    delegate { return settings == null ? 0 : settings.GlassBlur; },
                    delegate(double v)
                    {
                        if (settings == null) return;
                        settings.GlassBlur = Math.Round(v, 1);
                        AppearancePresets.MarkCustom(settings);
                    },
                    delegate(double v) { return v.ToString("0.#", CultureInfo.InvariantCulture); },
                    "底图的模糊程度。固定图模式下差异较小，跟随桌面模式更明显",
                    schedulePreview, commit, refreshPresetButtons, refreshers));

                // ---- 染色强度（glassTintStrength 0-100）----
                manualBody.Children.Add(MakeSlider("染色强度", 0, 100, 1,
                    delegate { return settings == null ? 0 : settings.GlassTintStrength; },
                    delegate(double v)
                    {
                        if (settings == null) return;
                        settings.GlassTintStrength = (int)Math.Round(v);
                        AppearancePresets.MarkCustom(settings);
                    },
                    delegate(double v) { return ((int)Math.Round(v)).ToString() + "%"; },
                    "染色层的浓度。与「浓度」不同：那个管透出多少壁纸，这个管颜色多重",
                    schedulePreview, commit, refreshPresetButtons, refreshers));

                // ---- 亮度（glassBrightness -50~+50）----
                manualBody.Children.Add(MakeSlider("亮度", -50, 50, 1,
                    delegate { return settings == null ? 0 : settings.GlassBrightness; },
                    delegate(double v)
                    {
                        if (settings == null) return;
                        settings.GlassBrightness = (int)Math.Round(v);
                        AppearancePresets.MarkCustom(settings);
                    },
                    delegate(double v)
                    {
                        int i = (int)Math.Round(v);
                        return (i > 0 ? "+" : "") + i.ToString();
                    },
                    "正值提亮、负值压暗（作用在模糊后的底图上）",
                    schedulePreview, commit, refreshPresetButtons, refreshers));

                // ---- 背景暗度（glassDarkness 0~60）----
                //
                // 壁纸偏亮时文字看不清 —— 在背景之上叠一层半透明深色。
                // 只改一个 Opacity 值，不重算毛玻璃，拖滑块即时见效。
                manualBody.Children.Add(MakeSlider("背景暗度", 0, 60, 1,
                    delegate { return settings == null ? 0 : settings.GlassDarkness; },
                    delegate(double v)
                    {
                        if (settings == null) return;
                        settings.GlassDarkness = Math.Round(v);
                    },
                    delegate(double v)
                    {
                        int i = (int)Math.Round(v);
                        return i == 0 ? "关" : (i + "%");
                    },
                    "在背景上叠一层深色遮罩，壁纸偏亮时调大它让文字更清楚（所有背景模式通用）",
                    schedulePreview,
                    commit, refreshPresetButtons, refreshers));

                // ===== 颜色 =====
                manualBody.Children.Add(SectionLabel("颜色"));

                // 染色色板
                manualBody.Children.Add(MakeColorRow("染色", settings,
                    delegate { return settings == null ? "" : settings.GlassTint; },
                    delegate(string hex)
                    {
                        if (settings == null) return;
                        settings.GlassTint = hex ?? "";
                        AppearancePresets.MarkCustom(settings);
                    },
                    "空 = 用当前强调色",
                    null,   // 染色不需要额外说明
                    schedulePreview, commit, refreshPresetButtons, refreshers));

                // 界面强调色板
                //
                // 名字带「界面」前缀，因为它**不只影响面板背景**：
                // glassAccent → Ui.SetAccentOverride → 全局 Ui.Accent 刷子，
                // 按钮、选中态、胶囊、搜索框焦点都跟着变。
                // 用户在这里改，是整个界面变色，不是只改玻璃染色。
                manualBody.Children.Add(MakeColorRow("界面强调色", settings,
                    delegate { return settings == null ? "" : settings.GlassAccent; },
                    delegate(string hex)
                    {
                        if (settings == null) return;
                        settings.GlassAccent = hex ?? "";
                        AppearancePresets.MarkCustom(settings);

                        // 强调色立刻生效（Ui.Accent 是全局未冻结刷子）
                        byte r, g, b;
                        if (!string.IsNullOrEmpty(hex) && Settings.TryParseHexColor(hex, out r, out g, out b))
                            Ui.SetAccentOverride(Color.FromRgb(r, g, b));
                        else
                            Ui.SetAccentOverride(null);
                    },
                    "空 = 用主题默认强调色",
                    "影响整个界面的强调色，包括按钮、选中状态等；不只影响面板背景。",
                    schedulePreview, commit, refreshPresetButtons, refreshers));

                // ===== 背景模式 =====
                body.Children.Add(SectionLabel("背景"));

                WrapPanel modeRow = new WrapPanel();
                modeRow.Margin = new Thickness(0, Ui.S.Sm, 0, Ui.S.Sm);
                body.Children.Add(modeRow);

                Button bScreen = null, bCustom = null, bWe = null;
                TextBlock customPathText = null;
                Button btnChange = null;
                Grid customRow = null;

                // 拖放提示的当前文案（空 = 没有提示，refreshMode 按文件名显示）。
                // 用局部变量而不是字段：AppearanceDialog 是 static class，
                // 而提示的生命周期只在这一个窗口内。
                string customNoticeText = "";

                Action refreshMode = null;
                refreshMode = delegate
                {
                    try
                    {
                        string mode = settings == null ? "screen" : (settings.GlassMode ?? "screen");
                        bool screen = string.Equals(mode, "screen", StringComparison.OrdinalIgnoreCase);
                        bool custom = string.Equals(mode, "custom", StringComparison.OrdinalIgnoreCase);
                        bool we = string.Equals(mode, "we", StringComparison.OrdinalIgnoreCase);

                        SetChipActive(bScreen, screen);
                        SetChipActive(bCustom, custom);
                        SetChipActive(bWe, we);

                        if (customPathText != null)
                        {
                            // 有拖放提示正在显示时不要覆盖它 —— 提示刚说完
                            // 「已设为背景：x.png」，refreshMode 立刻改回文件名
                            // 会让用户看不到反馈。
                            if (!string.IsNullOrEmpty(customNoticeText))
                            {
                                customPathText.Text = customNoticeText;
                                customPathText.Foreground = Ui.AccentText;
                            }
                            else
                            {
                                string f = BackgroundStore.Find(baseDir);
                                customPathText.Text = custom ? "自定义图片 · " + (string.IsNullOrEmpty(f)
                                    ? "尚未选择图片"
                                    : System.IO.Path.GetFileName(f) + "  ·  " + FormatSize(f))
                                    : we ? "WE 壁纸 · " + (string.IsNullOrEmpty(settings.WeWallpaperTitle) ? "尚未选择壁纸" : settings.WeWallpaperTitle)
                                    : "使用当前桌面壁纸";
                                customPathText.Foreground = Ui.Sub;
                                customPathText.ToolTip = custom ? f : we ? settings.WeWallpaperTitle : "桌面壁纸更换后自动跟随";
                            }
                        }
                        if (btnChange != null)
                        {
                            btnChange.Visibility = custom || we ? Visibility.Visible : Visibility.Collapsed;
                            btnChange.Content = we ? "更换壁纸…" : "更换图片…";
                        }
                    }
                    catch { }
                };


                bScreen = MakeChip("跟随桌面", delegate
                {
                    customNoticeText = "";
                    if (settings != null) settings.GlassMode = "screen";
                    commit();
                    refreshMode();
                    refreshAutomatic();
                });
                bScreen.ToolTip = "自动模式直接读取桌面壁纸并保护文字；手动模式沿用桌面取景";
                modeRow.Children.Add(bScreen);

                bCustom = MakeChip("自定义图片", delegate
                {
                    try
                    {
                        // Selecting an existing source switches to it. Selecting the
                        // already active source is a shortcut to replacing its image.
                        if (!BackgroundStore.Exists(baseDir) || settings.GlassMode == "custom")
                        {
                            if (!DoImportCustom(dlg, baseDir, panel)) return;
                        }
                        customNoticeText = "";
                        if (settings != null) settings.GlassMode = "custom";
                        InvalidateCustomCache(panel);
                        commit();
                        refreshMode();
                        refreshAutomatic();
                    }
                    catch (Exception ex) { Ui.LogError(ex, "切换到自定义背景"); }
                });
                bCustom.ToolTip = "导入你自己的图片作为面板背景（jpg/png/bmp/gif/webp/tif）";
                modeRow.Children.Add(bCustom);

                // ---- WE 壁纸（引用模式，与前三项互斥）----
                Action chooseWe = delegate
                {
                    try
                    {
                        WallpaperPickerDialog picker = new WallpaperPickerDialog(
                            dlg, baseDir, settings, panel, delegate
                            {
                                // 选好后 picker 已写好 settings（含 GlassMode = "we"）。
                                // 不吞异常：让选择窗口显示“应用失败”，避免假成功。
                                if (panel != null) panel.ApplyGlassSetting();
                                customNoticeText = "";
                                commit();
                                refreshMode();
                                refreshAutomatic();
                            });
                        picker.Show();
                    }
                    catch (Exception ex) { Ui.LogError(ex, "打开壁纸选择窗口"); }
                };
                bWe = MakeChip("WE 壁纸", delegate
                {
                    if (settings.GlassMode == "we" || string.IsNullOrEmpty(settings.WeWallpaperId)) { chooseWe(); return; }
                    settings.GlassMode = "we";
                    customNoticeText = "";
                    commit(); refreshMode(); refreshAutomatic();
                });
                bWe.ToolTip = "选择独立的图片或视频，不影响桌面壁纸；可手动指定 WE 目录";
                modeRow.Children.Add(bWe);
                foreach (UIElement item in modeRow.Children)
                    ((FrameworkElement)item).Margin = new Thickness(0, 0, Ui.S.Sm, Ui.S.Sm);

                // ---- 当前来源与更换操作；切换来源不删除已导入图片 ----
                customRow = new Grid();
                customRow.ColumnDefinitions.Add(new ColumnDefinition());
                customRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                customRow.Margin = new Thickness(0, 0, 0, Ui.S.Sm);

                customPathText = Ui.T("", 12, Ui.Sub);
                customPathText.VerticalAlignment = VerticalAlignment.Center;
                customPathText.TextWrapping = TextWrapping.Wrap;
                customRow.Children.Add(customPathText);

                btnChange = MakeChip("更换", delegate
                {
                    try
                    {
                        if (settings.GlassMode == "we") { chooseWe(); return; }
                        if (!DoImportCustom(dlg, baseDir, panel)) return;
                        customNoticeText = "";
                        if (settings != null) settings.GlassMode = "custom";
                        InvalidateCustomCache(panel);
                        commit();
                        refreshMode(); refreshAutomatic();
                    }
                    catch (Exception ex) { Ui.LogError(ex, "更换自定义背景"); }
                });
                // 右侧让出浮动滚动条的轨道，按钮不被压住（其余行保持满宽，预设胶囊不换行）。
            btnChange.Margin = new Thickness(Ui.S.Sm, 0, Ui.S.Md, 0);
                Grid.SetColumn(btnChange, 1);
                customRow.Children.Add(btnChange);

                body.Children.Add(customRow);

                // ---- 自定义背景的放置提示层（常驻）----
                //
                // 复用 DropHint（不新建第二套提示控件），样式令牌一个不改。
                // 约束行由 DropSpec.BackgroundHintText() 从常量生成，
                // 格式列表和 3840 都取自 core，与真正导入时的判定同源。
                //
                // ★ 只挂在「自定义图片」这一块，不是整个窗口：
                //   窗口还有主题、毛玻璃参数、WE 壁纸等区域，全窗铺一个
                //   提示层会让用户以为"往哪拖都行"。
                DropHint customDropHint = new DropHint("把文件拖到这里",
                    DropSpec.BackgroundHintText());
                customDropHint.Root.Margin = new Thickness(0, 0, 0, Ui.S.Lg);
                body.Children.Add(customDropHint.Root);
                body.Children.Add(manualSettings);
                body.Children.Add(manualBody);

                // ---- 拖放接线（只做高亮 + Drop 后校验，不接管任何现有事件）----
                //
                // 窗口级而不是 chip 级：拖文件时鼠标可能落在提示层、chip、
                // 或空白处，挂窗口级才能稳定收到 Enter/Leave。
                // 高亮只驱动 customDropHint，不影响其它控件。
                dlg.AllowDrop = true;

                // 本窗口自己的提示位。
                //
                // ★ 为什么不用主面板的 toastHost：本窗口是模态（ShowDialog），
                //   toastHost 挂在 PanelWindow 上，被模态窗整个挡住 —— 用户看不到。
                //   所以在这里把提示写进本窗口的 customPathText（就在 chip 下方，
                //   正是用户刚操作过的位置）。文案仍由 DropSpec.BuildSummary 生成，
                //   不另写一套措辞。
                Action<string> showCustomNotice = delegate(string text)
                {
                    try
                    {
                        if (string.IsNullOrEmpty(text)) return;
                        customNoticeText = text;

                        if (customPathText == null) return;
                        customPathText.Text = text;
                        customPathText.Foreground = Ui.AccentText;
                        if (fitContent != null) fitContent();
                    }
                    catch { }
                };

                dlg.DragEnter += delegate(object s, DragEventArgs e)
                {
                    try
                    {
                        if (!HasFileDrop(e)) return;
                        customDropHint.SetActive(true);
                        e.Effects = DragDropEffects.Copy;
                        e.Handled = true;
                    }
                    catch (Exception ex) { Ui.LogError(ex, "背景图 DragEnter"); }
                };

                dlg.DragOver += delegate(object s, DragEventArgs e)
                {
                    try
                    {
                        if (!HasFileDrop(e)) return;
                        // 不重复 SetActive：DragOver 高频触发，反复启停动画会闪
                        e.Effects = DragDropEffects.Copy;
                        e.Handled = true;
                    }
                    catch { }
                };

                dlg.DragLeave += delegate(object s, DragEventArgs e)
                {
                    try
                    {
                        // 不信任事件本身：拖过子元素边界时会派发假 Leave。
                        // 以光标是否真在窗口内为准。
                        if (IsCursorInsideWindow(dlg)) { e.Handled = true; return; }
                        customDropHint.SetActive(false);
                    }
                    catch (Exception ex) { Ui.LogError(ex, "背景图 DragLeave"); }
                };

                dlg.Drop += delegate(object s, DragEventArgs e)
                {
                    try
                    {
                        customDropHint.SetActive(false);

                        string[] paths = null;
                        try { paths = e.Data.GetData(DataFormats.FileDrop) as string[]; }
                        catch { }
                        e.Handled = true;
                        if (paths == null || paths.Length == 0) return;

                        // ---- 走 DropSpec 校验（与真正导入同一份规则）----
                        DropSpec spec = DropSpec.ForBackground();
                        DropSpec.Validation v = spec.Validate(paths);

                        if (!v.AnyAccepted)
                        {
                            // 全被拒：复用步骤 2 的 BuildSummary 生成文案
                            string msg = DropSpec.BuildSummary(0, v.RejectedItems);
                            if (!string.IsNullOrEmpty(msg))
                            {
                                // 模态窗里没有 toastHost（它在主面板上，被本窗挡住），
                                // 所以写到本窗口自己的提示位（customPathText 上方）。
                                showCustomNotice(msg);
                                Ui.Log("背景图拖入被拒: " + msg);
                            }
                            return;
                        }

                        // 只取第一个（背景图 MaxFiles = 1）
                        string picked = v.Accepted[0];
                        string err;
                        string saved = BackgroundStore.Import(baseDir, picked, out err);

                        if (string.IsNullOrEmpty(saved))
                        {
                            MessageBox.Show(dlg,
                                "无法读取该图片。\r\n\r\n" + (err ?? "未知原因"),
                                AppBrand.Text("四叶草 · 背景图片"),
                                MessageBoxButton.OK, MessageBoxImage.Warning);
                            return;
                        }

                        if (settings != null) settings.GlassMode = "custom";
                        InvalidateCustomCache(panel);
                        refreshMode();
                        commit();
                        refreshAutomatic();
                        showCustomNotice("已设为背景：" + System.IO.Path.GetFileName(saved));
                        Ui.Log("拖入背景图: " + picked + " → " + saved);
                    }
                    catch (Exception ex) { Ui.LogError(ex, "背景图 Drop"); }
                };

                refreshMode();



                // ===== 文字清晰保底 =====
                manualBody.Children.Add(SectionLabel("文字清晰"));

                Button guardChip = null;
                TextBlock guardHint = null;
                Action refreshGuard = null;
                refreshGuard = delegate
                {
                    try
                    {
                        bool on = settings == null || settings.TextContrastGuard;
                        if (guardChip != null)
                        {
                            SetChipActive(guardChip, on);
                            guardChip.Content = on ? "文字保护已开启" : "文字保护已关闭";
                        }
                        // 触发时显示灰色小字（提示用户背景被自动补偿了）
                        if (guardHint != null)
                        {
                            double alpha = panel == null ? 0 : panel.CurrentGuardAlpha;
                            if (on && alpha > 0.001)
                            {
                                bool dark = Ui.AppliedTheme == Ui.ThemeMode.Dark;
                                guardHint.Text = "已自动" + (dark ? "加深" : "提亮")
                                    + "以保证文字清晰（补偿 " + (alpha * 100).ToString("F0") + "%）";
                                guardHint.Visibility = Visibility.Visible;
                            }
                            else
                            {
                                guardHint.Visibility = Visibility.Collapsed;
                            }
                        }
                    }
                    catch { }
                };

                guardChip = MakeChip("文字清晰保底", delegate
                {
                    try
                    {
                        if (settings != null) settings.TextContrastGuard = !settings.TextContrastGuard;
                        refreshGuard();
                        commit();
                    }
                    catch (Exception ex) { Ui.LogError(ex, "切换文字保底"); }
                });
                guardChip.ToolTip = "背景太亮/太暗时，自动在文字区域叠一层极淡的压暗或提亮，让文字达到 WCAG 对比度";
                guardChip.HorizontalAlignment = HorizontalAlignment.Left;
                guardChip.Margin = new Thickness(0, Ui.S.Sm, 0, 0);
                manualBody.Children.Add(guardChip);

                guardHint = Ui.T("", 10.5, Ui.Sub);
                guardHint.Margin = new Thickness(0, Ui.S.Xs, 0, Ui.S.Lg);
                guardHint.Visibility = Visibility.Collapsed;
                manualBody.Children.Add(guardHint);

                refreshers.Add(refreshGuard);
                refreshers.Add(delegate
                {
                    Ui.ThemeMode selected = Ui.ParseTheme(settings.Theme);
                    Ui.ThemeMode[] modes = { Ui.ThemeMode.System, Ui.ThemeMode.Light, Ui.ThemeMode.Dark };
                    for (int i = 0; i < modes.Length; i++) SetChipActive(themeChips[i], modes[i] == selected);
                });
                refreshers.Add(refreshMode);
                refreshers.Add(refreshAutomatic);
                refreshAutomatic();
                DispatcherTimer automaticStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                automaticStatusTimer.Tick += delegate { refreshAutomatic(); };
                automaticStatusTimer.Start();
                dlg.Closed += delegate { automaticStatusTimer.Stop(); };

                // ---- 统一的「从 settings 刷新全部 UI」----
                refreshAll = delegate
                {
                    try
                    {
                        foreach (Action a in refreshers) { try { a(); } catch { } }
                        refreshPresetButtons();
                    }
                    catch { }
                };

                // 首次刷新
                refreshAll();

                // ===== 底部按钮 =====
                Grid footer = new Grid();
                footer.ColumnDefinitions.Add(new ColumnDefinition());
                footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                footer.Margin = new Thickness(Ui.S.Xl, Ui.S.Sm, Ui.S.Xl, Ui.S.Lg);
                StackPanel footerStart = new StackPanel { Orientation = Orientation.Horizontal };
                TextBlock savedHint = Ui.T("修改即时生效", 11, Ui.Sub);
                savedHint.VerticalAlignment = VerticalAlignment.Center;
                savedHint.Margin = new Thickness(Ui.S.Md, 0, 0, 0);

                reset = MakeChip("恢复默认", delegate
                {
                    try
                    {
                        if (settings != null && settings.AutoAppearance)
                        {
                            if (panel != null) panel.RecalculateAutomaticAppearance();
                            refreshAutomatic();
                            return;
                        }
                        AppearancePresets.RestoreDefaults(settings);
                        refreshAll();
                        commit();
                    }
                    catch (Exception ex) { Ui.LogError(ex, "恢复默认"); }
                });
                reset.HorizontalAlignment = HorizontalAlignment.Left;
                reset.ToolTip = "自动模式重新适配当前背景；手动模式恢复当前预设的参数";
                footerStart.Children.Add(reset);
                footerStart.Children.Add(savedHint);
                footer.Children.Add(footerStart);

                Button done = MakeChip("完成", delegate { dlg.Close(); });
                done.Background = Ui.Accent;
                done.Foreground = Brushes.White;
                done.MinWidth = 76;
                Grid.SetColumn(done, 1);
                footer.Children.Add(done);

                Grid.SetRow(footer, 2);
                layout.Children.Add(footer);

                // Compact by default; custom import help only belongs to that source.
                customDropHint.Root.Visibility = settings != null && settings.GlassMode == "custom"
                    ? Visibility.Visible : Visibility.Collapsed;
                Action oldRefreshMode = refreshMode;
                refreshMode = delegate
                {
                    oldRefreshMode();
                    customDropHint.Root.Visibility = settings != null && settings.GlassMode == "custom"
                        ? Visibility.Visible : Visibility.Collapsed;
                    if (fitContent != null) fitContent();
                };
                // refreshers captured the old delegate earlier; add the final source
                // visibility refresh as well for reset/import callbacks.
                refreshers.Add(refreshMode);
                root.Child = layout;
                DialogChrome.UseCloseOnlyTitleBar(dlg, root);
                // Keep position/width memory, but derive height from current content.
                // This intentionally replaces obsolete tall automatic-mode records.
                DispatcherOperation fitOperation = null;
                fitContent = delegate
                {
                    if (fitOperation != null && fitOperation.Status == DispatcherOperationStatus.Pending) return;
                    fitOperation = dlg.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate
                    {
                        if (!dlg.IsVisible || dlg.WindowState != WindowState.Normal) return;
                        double bodyWidth = Math.Max(1, dlg.ActualWidth - Ui.S.Xl * 2 - 20);
                        body.Measure(new Size(bodyWidth, double.PositiveInfinity));
                        double contentHeight = body.DesiredSize.Height + footer.ActualHeight
                            + 36 + scroll.Margin.Top + scroll.Margin.Bottom + footer.Margin.Top + footer.Margin.Bottom + 4;
                        // Long manual forms should scroll instead of filling a tall
                        // monitor; automatic mode only occupies its natural height.
                        double heightLimit = Math.Min(dlg.MaxHeight, 760);
                        dlg.Height = Math.Max(dlg.MinHeight, Math.Min(heightLimit, contentHeight));
                        if (settings != null && settings.AutoAppearance) scroll.ScrollToTop();
                    }));
                };
                dlg.Loaded += delegate { fitContent(); autoMode.Focus(); };
                dlg.SizeChanged += delegate(object sender, SizeChangedEventArgs e)
                {
                    savedHint.Visibility = dlg.ActualWidth < 440 ? Visibility.Collapsed : Visibility.Visible;
                    if (e.WidthChanged) fitContent();
                };
                refreshAutomatic();

                // ---- 边缘拖拽 ----
                //
                // 无边框窗口（WindowStyle.None）没有系统非客户区，
                // 而且 root 有 14px 外边距 —— 边缘那一圈是空白的透明区，
                // 里面没有任何 WPF 元素，WPF 热区铺不到那里。
                //
                // 所以在 WM_NCHITTEST 里统一判断：命中窗口最外圈 6px 就返回
                // HTLEFT/HTRIGHT/HTTOP/HTBOTTOM/四角，系统自动接管缩放与光标。

                // ---- 跨屏后重算上限 ----
                //
                // 用户把窗口拖到另一块显示器时，MaxWidth/MaxHeight 要跟着变。
                // 用延迟合并，避免拖动过程中反复计算。
                DispatcherTimer limitTimer = new DispatcherTimer();
                limitTimer.Interval = TimeSpan.FromMilliseconds(120);
                limitTimer.Tick += delegate
                {
                    limitTimer.Stop();
                    double previousMaxHeight = dlg.MaxHeight;
                    ApplyWorkAreaLimits(dlg);
                    if (dlg.MaxHeight != previousMaxHeight) fitContent();
                };
                Action scheduleLimits = delegate
                {
                    limitTimer.Stop();
                    limitTimer.Start();
                };
                dlg.LocationChanged += delegate { scheduleLimits(); };
                dlg.SizeChanged += delegate { scheduleLimits(); };
                dlg.Closed += delegate
                {
                    limitTimer.Stop();
                    if (fitOperation != null && fitOperation.Status == DispatcherOperationStatus.Pending) fitOperation.Abort();
                };

                // ---- 关窗：写盘一次 ----
                dlg.Closing += delegate
                {
                    try
                    {
                        previewTimer.Stop();
                        if (settings != null) settings.Save();
                        if (panel != null) panel.ApplyGlassSetting();
                    }
                    catch (Exception ex) { Ui.LogError(ex, "外观关窗"); }
                };

                AppWindows.Escape(dlg, null);

                DialogChrome.Attach(dlg);
                AppWindows.ShowWorkspace("appearance", dlg);
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "打开外观窗口");
                // 兜底：至少不要让面板打不开
                try
                {
                    if (panel != null) panel.ApplyGlassSetting();
                }
                catch { }
            }
        }

        // ========== 小控件 ==========

    }
}
