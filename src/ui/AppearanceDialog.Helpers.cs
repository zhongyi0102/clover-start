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
        static TextBlock SectionLabel(string text)
        {
            TextBlock t = Ui.T(text, 12, Ui.Sub, FontWeights.SemiBold);
            t.Margin = new Thickness(0, Ui.S.Md, 0, 0);
            return t;
        }

        /// <summary>
        /// 把窗口的最大尺寸限制到它**所在那块**显示器的工作区。
        ///
        /// ── 为什么按所在屏幕算 ──
        ///
        /// 主屏 2560 宽、副屏 1920 宽时，固定用主屏尺寸当上限，
        /// 窗口拖到副屏就能超出边界。这里用 WinForms 的 Screen，
        /// 从窗口中心点找所在屏幕；找不到就退回主屏。
        ///
        /// ── 为什么要减一点余量 ──
        ///
        /// 工作区已经排除了任务栏，但无边框窗口的阴影/圆角仍会贴边，
        /// 留 16px 让视觉上不"顶死"屏幕。
        /// </summary>
        /// <summary>默认打开尺寸（记录无效时用）。</summary>
        const double DefaultW = 520;
        const double DefaultH = 340;

        /// <summary>
        /// 把恢复出来的尺寸收回到合理范围。
        ///
        /// 记录里可能存着最大化时的尺寸（= 整个工作区）。那种尺寸一打开就满屏，
        /// 而且看起来"像最大化"，用户会以为窗口不能缩放。
        /// 超过工作区 80% 就回落到默认大小。
        /// </summary>
        static void ClampToReasonableSize(Window w)
        {
            try
            {
                if (w == null) return;

                double maxW = (w.MaxWidth > 0 && !double.IsInfinity(w.MaxWidth))
                    ? w.MaxWidth : SystemParameters.WorkArea.Width;
                double maxH = (w.MaxHeight > 0 && !double.IsInfinity(w.MaxHeight))
                    ? w.MaxHeight : SystemParameters.WorkArea.Height;

                double limitW = Math.Max(w.MinWidth, maxW * 0.8);
                double limitH = Math.Max(w.MinHeight, maxH * 0.8);

                if (w.Width <= limitW && w.Height <= limitH) return;

                w.Width = Math.Min(Math.Max(DefaultW, w.MinWidth), limitW);
                w.Height = Math.Min(Math.Max(DefaultH, w.MinHeight), limitH);

                Ui.Log("外观窗口记录尺寸过大，已回落到 " + w.Width + "x" + w.Height);
            }
            catch { }
        }

        static void ApplyWorkAreaLimits(Window w)
        {
            try
            {
                if (w == null) return;

                Rect area = WindowPos.WorkAreaDip(w);
                double maxW = area.Width;
                double maxH = area.Height;

                // 上限不能小于下限，否则 WPF 会抛异常
                if (maxW < w.MinWidth) maxW = w.MinWidth;
                if (maxH < w.MinHeight) maxH = w.MinHeight;

                w.MaxWidth = maxW;
                w.MaxHeight = maxH;
            }
            catch { }
        }

        /// <summary>
        /// 在 WM_NCHITTEST 里实现四边四角缩放。
        ///
        /// ── 为什么必须走钩子，不能用 WPF 热区 ──
        ///
        /// WindowStyle.None 的窗口没有系统非客户区；同时 root 有 14px 外边距，
        /// 窗口最外那一圈是纯透明空白，没有任何 WPF 元素。
        /// WPF 命中测试在那里什么都不返回，最终落到 HTCLIENT ——
        /// 所以既没有缩放光标，按下也不会开始缩放。
        ///
        /// 实测证据（改之前）：style 含 WS_THICKFRAME、ResizeMode=CanResizeWithGrip，
        /// 但四边四角的 WM_NCHITTEST 全部返回 1 (HTCLIENT)。
        ///
        /// ── 判定 ──
        ///
        /// 用屏幕坐标和窗口矩形比较，命中最外圈 6px 就返回对应 HT 码。
        /// 不依赖任何子元素布局，边距/阴影怎么改都仍然有效。
        /// </summary>
        static void AttachResizeHook(Window w)
        {
            try
            {
                if (w == null) return;

                w.SourceInitialized += delegate
                {
                    try
                    {
                        IntPtr h = new System.Windows.Interop.WindowInteropHelper(w).Handle;
                        if (h == IntPtr.Zero) return;
                        System.Windows.Interop.HwndSource src =
                            System.Windows.Interop.HwndSource.FromHwnd(h);
                        if (src != null) src.AddHook(ResizeHitTest);
                    }
                    catch { }
                };
            }
            catch { }
        }

        /// <summary>窗口最外圈多宽算缩放区（设备无关单位）。</summary>
        const double ResizeBand = 6;

        static IntPtr ResizeHitTest(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_NCHITTEST = 0x0084;
            if (msg != WM_NCHITTEST) return IntPtr.Zero;

            try
            {
                long lp = lParam.ToInt64();
                int sx = (short)(lp & 0xFFFF);
                int sy = (short)((lp >> 16) & 0xFFFF);

                Native.RECT r;
                if (!Native.GetWindowRectPhysical(hwnd, out r)) return IntPtr.Zero;

                System.Windows.Interop.HwndSource src =
                    System.Windows.Interop.HwndSource.FromHwnd(hwnd);
                if (src == null || src.RootVisual == null) return IntPtr.Zero;

                System.Windows.Point p = src.RootVisual.PointFromScreen(
                    new System.Windows.Point(sx, sy));

                FrameworkElement fe = src.RootVisual as FrameworkElement;
                double w = fe != null ? fe.ActualWidth : (r.Right - r.Left);
                double h = fe != null ? fe.ActualHeight : (r.Bottom - r.Top);

                if (w <= 0 || h <= 0) return IntPtr.Zero;

                // ── 让路给项目标题栏 ──
                //
                // 项目标题栏顶部 36px 内含关闭按钮和拖动区域。若这里返回
                // HTTOP/HTRIGHT，会吞掉按钮点击。所以：
                //   1. 顶部（y < 标题栏高）不由这个兼容钩子接管；
                //   2. 其余三边只在窗口最外圈 6px 接管。
                double titleBarH = 36;
                double relY = p.Y;
                double relX = p.X;
                double band = ResizeBand;

                bool left   = relX <= band && relY > titleBarH;
                bool right  = relX >= w - band && relY > titleBarH;
                bool top    = false;   // 顶部由 WindowChrome 处理
                bool bottom = relY >= h - band;
                // 只有点落在「边缘带 ∩ 透明边距区」才接管缩放；
                // 否则会把贴边控件（如标题栏关闭按钮）的点击也吞掉。

                int ht = 0;
                if (left && top) ht = Native.HTTOPLEFT;
                else if (left && bottom) ht = Native.HTBOTTOMLEFT;
                else if (right && bottom) ht = Native.HTBOTTOMRIGHT;
                else if (left) ht = Native.HTLEFT;
                else if (right) ht = Native.HTRIGHT;
                else if (top) ht = Native.HTTOP;
                else if (bottom) ht = Native.HTBOTTOM;

                if (ht == 0) return IntPtr.Zero;

                handled = true;
                return new IntPtr(ht);
            }
            catch { }

            return IntPtr.Zero;
        }

        /// <summary>设置胶囊的选中态（选中 = 强调色底 + 白字）。</summary>
        static void SetChipActive(Button chip, bool on)
        {
            try
            {
                if (chip == null) return;
                chip.Background = on ? Ui.AccentSoft : Ui.SearchBg;
                chip.BorderBrush = on ? Ui.Accent : Ui.Line;
                chip.Foreground = on ? Ui.AccentText : Ui.Fg;
                System.Windows.Automation.AutomationProperties.SetItemStatus(chip, on ? "已选择" : "未选择");
            }
            catch { }
        }

        /// <summary>文件大小显示（KB / MB）。</summary>
        static string FormatSize(string path)
        {
            try
            {
                long len = new System.IO.FileInfo(path).Length;
                if (len >= 1024 * 1024) return (len / 1024.0 / 1024.0).ToString("0.0") + " MB";
                if (len >= 1024) return (len / 1024.0).ToString("0") + " KB";
                return len + " B";
            }
            catch { return ""; }
        }

        /// <summary>
        /// 拉起文件选择 + 导入。
        ///
        /// 导入失败（格式不支持 / 解码失败 / 写盘失败）→ 弹提示，**不改动现有设置**。
        /// 成功 → 返回 true，调用方负责切到 custom 模式并刷新。
        /// </summary>
        sealed class FileDialogOwner : System.Windows.Forms.IWin32Window
        {
            public IntPtr Handle { get; private set; }
            public FileDialogOwner(Window owner)
            { Handle = new System.Windows.Interop.WindowInteropHelper(owner).Handle; }
        }

        static bool DoImportCustom(Window owner, string baseDir, PanelWindow panel)
        {
            try
            {
                string picked = null;
                using (System.Windows.Forms.OpenFileDialog dlg = new System.Windows.Forms.OpenFileDialog())
                {
                    dlg.Title = "选择背景图片";
                    dlg.Filter = "图片文件|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.webp;*.tif;*.tiff"
                        + "|所有文件|*.*";
                    dlg.CheckFileExists = true;
                    dlg.Multiselect = false;

                    FileDialogOwner fileOwner = new FileDialogOwner(owner);
                    if (dlg.ShowDialog(fileOwner) != System.Windows.Forms.DialogResult.OK) return false;
                    picked = dlg.FileName;
                }

                if (string.IsNullOrWhiteSpace(picked)) return false;

                string err;
                string saved = BackgroundStore.Import(baseDir, picked, out err);

                if (string.IsNullOrEmpty(saved))
                {
                    MessageBox.Show("无法读取该图片。\r\n\r\n" + (err ?? "未知原因")
                        + "\r\n\r\n支持的格式：jpg / png / bmp / gif / webp / tif",
                        AppBrand.Text("四叶草 · 背景图片"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "导入背景图片");
                try
                {
                    MessageBox.Show("导入失败：" + ex.Message,
                        AppBrand.Text("四叶草 · 背景图片"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                catch { }
                return false;
            }
        }

        /// <summary>让 GlassBackdrop 丢弃已缓存的自定义图（导入/清除后必须调）。</summary>
        static void InvalidateCustomCache(PanelWindow panel)
        {
            try
            {
                if (panel != null) panel.InvalidateCustomBackground();
            }
            catch { }
        }

        /// <summary>这次拖拽里有没有文件（只看存在性，不读内容 —— DragOver 高频）。</summary>
        static bool HasFileDrop(DragEventArgs e)
        {
            try
            {
                return e != null && e.Data != null
                    && e.Data.GetDataPresent(DataFormats.FileDrop);
            }
            catch { return false; }
        }

        /// <summary>
        /// 光标是否真的在窗口矩形内（屏幕坐标）。
        ///
        /// 为什么需要：拖过子元素边界时系统会派发假的 DragLeave。
        /// 只信事件会让高亮在拖过 chip 时闪一下。
        /// </summary>
        static bool IsCursorInsideWindow(Window w)
        {
            try
            {
                if (w == null) return false;

                Native.POINT p;
                if (!Native.GetCursorPos(out p)) return false;

                Native.RECT r;
                IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
                if (!Native.GetWindowRectPhysical(hwnd, out r)) return false;

                return p.X >= r.Left && p.X <= r.Right
                    && p.Y >= r.Top && p.Y <= r.Bottom;
            }
            catch { return false; }
        }

        static Button MakeChip(string label, Action onClick)
        {
            Button b = new Button();
            b.Height = 36;
            b.Template = MakeAppearanceButtonTemplate();
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            b.VerticalContentAlignment = VerticalAlignment.Center;
            b.Padding = new Thickness(14, 0, 14, 0);
            b.Cursor = Cursors.Hand;
            b.Background = Ui.SearchBg;
            b.BorderBrush = Ui.Line;
            b.BorderThickness = new Thickness(1);

            b.Content = label;
            b.FontFamily = Ui.YaHei;
            b.FontSize = 12;
            b.Foreground = Ui.Fg;
            b.Click += delegate { if (onClick != null) onClick(); };
            return b;
        }

        static ControlTemplate MakeAppearanceButtonTemplate()
        {
            return UiButtons.Template(Ui.R.Sm);
        }

        /// <summary>
        /// 一行「标签 + 滑块 + 数值」。
        /// </summary>
        static FrameworkElement MakeSlider(
            string label, double min, double max, double step,
            Func<double> getter, Action<double> setter,
            Func<double, string> formatter, string tooltip,
            Action schedulePreview, Action commit,
            Action refreshPresetButtons, List<Action> refreshers)
        {
            Grid row = new Grid();
            row.Margin = new Thickness(0, Ui.S.Sm, 0, 0);
            row.ColumnDefinitions.Add(new ColumnDefinition());                          // 标签
            row.ColumnDefinitions.Add(new ColumnDefinition());                          // 滑块
            row.ColumnDefinitions.Add(new ColumnDefinition());                          // 数值
            row.ColumnDefinitions[0].Width = new GridLength(64);
            row.ColumnDefinitions[2].Width = new GridLength(52);

            TextBlock lab = Ui.T(label, 12, Ui.Fg);
            lab.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(lab, 0);
            row.Children.Add(lab);

            Slider sl = new Slider();
            sl.Minimum = min;
            sl.Maximum = max;
            sl.SmallChange = step;
            sl.LargeChange = step * 4;
            sl.TickFrequency = step;
            sl.IsSnapToTickEnabled = step >= 1;
            sl.VerticalAlignment = VerticalAlignment.Center;
            sl.ToolTip = tooltip;
            System.Windows.Automation.AutomationProperties.SetName(sl, label);
            Grid.SetColumn(sl, 1);
            row.Children.Add(sl);

            TextBlock val = Ui.T("", 12, Ui.Sub);
            val.VerticalAlignment = VerticalAlignment.Center;
            val.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(val, 2);
            row.Children.Add(val);

            bool updating = false;

            sl.ValueChanged += delegate
            {
                if (updating) return;
                try
                {
                    val.Text = formatter(sl.Value);
                    setter(sl.Value);
                    if (refreshPresetButtons != null) refreshPresetButtons();
                    if (schedulePreview != null) schedulePreview();
                }
                catch (Exception ex) { Ui.LogError(ex, "外观滑块"); }
            };

            // 松手：立刻全尺寸重算 + 写盘
            sl.AddHandler(Thumb.DragCompletedEvent,
                new DragCompletedEventHandler(delegate { if (commit != null) commit(); }));
            // 键盘/点击轨道也要提交（DragCompleted 不触发）
            sl.MouseLeftButtonUp += delegate { if (commit != null) commit(); };
            sl.KeyUp += delegate { if (commit != null) commit(); };

            // 刷新器：从 settings 读回值（不触发 ValueChanged 的副作用）
            refreshers.Add(delegate
            {
                try
                {
                    updating = true;
                    sl.Value = getter();
                    val.Text = formatter(sl.Value);
                }
                finally { updating = false; }
            });

            return row;
        }

        /// <summary>
        /// 一行「标签 + 色板 + #RRGGBB 输入框 + 清除」。
        ///
        /// 色板是原生 Button（不引入取色控件）。
        /// </summary>
        static FrameworkElement MakeColorRow(
            string label, Settings settings,
            Func<string> getter, Action<string> setter,
            string tooltip,
            string hint,          // 可选：标签下方的灰色说明（null = 不显示）
            Action schedulePreview, Action commit,
            Action refreshPresetButtons, List<Action> refreshers)
        {
            StackPanel wrap = new StackPanel();
            wrap.Margin = new Thickness(0, Ui.S.Sm, 0, 0);

            Grid row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions[0].Width = new GridLength(64);
            row.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);

            TextBlock lab = Ui.T(label, 12, Ui.Fg);
            lab.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(lab, 0);
            row.Children.Add(lab);

            WrapPanel swatches = new WrapPanel();
            Grid.SetColumn(swatches, 1);
            row.Children.Add(swatches);

            // 一排预设色 + 「清除」
            string[] palette = new string[]
            {
                "",          // 空 = 用默认
                "#172A30", "#4FC3D9", "#388C48", "#7FA8B8",
                "#DCE4E8", "#FFFFFF", "#FF8800", "#C0392B",
                "#8E44AD", "#2C3E50", "#000000"
            };

            List<Button> chips = new List<Button>();
            TextBox input = null;
            Action refreshChips = null;
            refreshChips = delegate
            {
                try
                {
                    string cur = (getter() ?? "").ToUpperInvariant();
                    foreach (Button c in chips)
                    {
                        string tag = c.Tag as string;
                        string tagU = (tag ?? "").ToUpperInvariant();
                        bool on = tagU == cur;
                        c.BorderBrush = on ? Ui.Accent : Ui.Line;
                        c.BorderThickness = new Thickness(on ? 2 : 1);
                        System.Windows.Automation.AutomationProperties.SetItemStatus(c, on ? "已选择" : "未选择");
                    }
                }
                catch { }
            };

            foreach (string hex in palette)
            {
                string value = hex;
                Button chip = MakeChip("", null);
                chip.Width = 26;
                chip.Height = 26;
                chip.Padding = new Thickness(0);
                chip.Margin = new Thickness(0, 0, Ui.S.Sm, Ui.S.Sm);
                chip.Cursor = Cursors.Hand;
                chip.Tag = value;
                chip.BorderBrush = Ui.Line;
                chip.BorderThickness = new Thickness(1);
                chip.ToolTip = string.IsNullOrEmpty(value) ? "清除（用默认）" : value;
                System.Windows.Automation.AutomationProperties.SetName(chip, label + " " + chip.ToolTip);

                if (string.IsNullOrEmpty(value))
                {
                    // 「清除」用斜线图标表示
                    chip.Background = Ui.SearchBg;
                    TextBlock x = Ui.T("\uE711", 9, Ui.Sub);
                    x.FontFamily = Ui.Mdl;
                    x.HorizontalAlignment = HorizontalAlignment.Center;
                    x.VerticalAlignment = VerticalAlignment.Center;
                    chip.Content = x;
                }
                else
                {
                    byte r, g, b;
                    if (Settings.TryParseHexColor(value, out r, out g, out b))
                        chip.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
                    else
                        chip.Background = Ui.SearchBg;
                }

                chip.Click += delegate
                {
                    try
                    {
                        setter(value);
                        if (input != null) input.Text = value;
                        refreshChips();
                        if (refreshPresetButtons != null) refreshPresetButtons();
                        if (schedulePreview != null) schedulePreview();
                        if (commit != null) commit();
                    }
                    catch (Exception ex) { Ui.LogError(ex, "选颜色"); }
                };

                swatches.Children.Add(chip);
                chips.Add(chip);
            }

            // 手动输入 #RRGGBB
            input = new TextBox();
            input.Width = 96;
            input.Height = 26;
            input.FontFamily = Ui.YaHei;
            input.FontSize = 11.5;
            input.Foreground = Ui.Fg;
            input.Background = Ui.SearchBg;
            input.BorderBrush = Ui.Line;
            input.BorderThickness = new Thickness(1);
            input.Padding = new Thickness(6, 0, 6, 0);
            input.VerticalContentAlignment = VerticalAlignment.Center;
            input.ToolTip = tooltip;
            System.Windows.Automation.AutomationProperties.SetName(input, label + "十六进制颜色");
            input.Margin = new Thickness(0, 0, Ui.S.Sm, Ui.S.Sm);

            TextBlock colorError = Ui.T("请输入 #RRGGBB 格式的颜色，或留空使用默认值。", 11, Ui.Sub);
            colorError.TextWrapping = TextWrapping.Wrap;
            colorError.Margin = new Thickness(64, 0, 0, Ui.S.Sm);
            colorError.Visibility = Visibility.Collapsed;
            input.TextChanged += delegate { colorError.Visibility = Visibility.Collapsed; };
            // 输入框回车/失焦时应用；错误保留输入并就地解释，不静默丢弃。
            Action applyInput = delegate
            {
                try
                {
                    string text = (input.Text ?? "").Trim();
                    if (text.Length > 0 && !text.StartsWith("#")) text = "#" + text;
                    if (text.Length > 0 && !Settings.IsHexColor(text))
                    {
                        colorError.Visibility = Visibility.Visible;
                        return;
                    }
                    colorError.Visibility = Visibility.Collapsed;
                    if (string.Equals(text, getter() ?? "", StringComparison.OrdinalIgnoreCase)) return;
                    setter(text);
                    refreshChips();
                    if (refreshPresetButtons != null) refreshPresetButtons();
                    if (schedulePreview != null) schedulePreview();
                    if (commit != null) commit();
                }
                catch (Exception ex) { Ui.LogError(ex, "输入颜色"); }
            };
            input.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Enter) { applyInput(); e.Handled = true; }
            };
            input.LostFocus += delegate { applyInput(); };
            swatches.Children.Add(input);

            wrap.Children.Add(row);
            wrap.Children.Add(colorError);

            // 可选说明（灰色小字，复用 Ui.Sub 样式）
            if (!string.IsNullOrEmpty(hint))
            {
                TextBlock hintText = Ui.T(hint, 10.5, Ui.Sub);
                hintText.Margin = new Thickness(64, 2, 0, 0);   // 与标签列对齐
                hintText.TextWrapping = TextWrapping.Wrap;
                wrap.Children.Add(hintText);
            }

            // 刷新器
            refreshers.Add(delegate
            {
                try
                {
                    string cur = getter() ?? "";
                    input.Text = cur;
                    refreshChips();
                }
                catch { }
            });

            return wrap;
        }
    }
}
