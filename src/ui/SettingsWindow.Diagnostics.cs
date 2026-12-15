using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace Clover
{
    /// <summary>
    /// 「设置」单例非模态窗口：分类导航、缓存页面与设置搜索。
    ///
    /// ── 为什么需要它 ──
    ///
    /// 右键菜单之前有 4 个级联子菜单（主题 / 任务栏 / 设置 / 维护与诊断），
    /// 配置项和动作混在一起，找一个开关要点三层。现在菜单只留动作 + 最常用的
    /// 两个开关，其余全收进这里。
    ///
    /// ── 风格 ──
    ///
    /// 单列纯色设置行、左侧名称说明与右侧原生开关；诊断详情默认折叠。
    /// 深浅色跟随主题（所有颜色走 Ui.* 刷子），修改即时生效。
    ///
    /// ── 单例 ──
    ///
    /// 重复点击「设置…」只激活已有窗口，不重复创建。
    ///
    /// ── 即时生效 ──
    ///
    /// 所有开关改动立即写盘并生效，没有「确定 / 应用」按钮。
    /// </summary>
    partial class SettingsWindow
    {
        string BuildLocationSummary()
        {
            try
            {
                TaskbarGeometry.Refresh();

                string edgeName;
                switch (TaskbarGeometry.CurrentEdge)
                {
                    case TaskbarGeometry.Edge.Top: edgeName = "顶部"; break;
                    case TaskbarGeometry.Edge.Left: edgeName = "左侧"; break;
                    case TaskbarGeometry.Edge.Right: edgeName = "右侧"; break;
                    default: edgeName = "底部"; break;
                }

                TaskbarGeometry.Snapshot snapshot = TaskbarGeometry.Current;
                string src = TaskbarGeometry.SourceDisplayName(snapshot.Source);
                string calibration = snapshot.TaskButtonsLocated
                    ? "应用按钮组已校准"
                    : (snapshot.StartLocated ? "开始按钮已校准" : "等待精确校准");

                return edgeName + "，" + Math.Round(TaskbarGeometry.Thickness) + " px"
                    + "（" + src + "，" + calibration + "）";
            }
            catch { return "读取失败"; }
        }

        /// <summary>维护区折叠详情中的任务栏定位信息。</summary>
        string BuildLocationDisplay()
        {
            try
            {
                Rect actual = owner != null ? owner.ActualWindowRect() : TaskbarGeometry.CloverRect();
                string source = owner != null ? owner.PositionSource : "任务栏几何估算（窗口未连接）";
                string calibrated = TriggerWindow.LastLayoutCalibrated == DateTime.MinValue
                    ? "尚未成功"
                    : TriggerWindow.LastLayoutCalibrated.ToString("HH:mm:ss");
                return BuildLocationSummary()
                    + "\r\n实际窗口 " + FmtRect(actual)
                    + "\r\n" + source + "；最后校准 " + calibrated;
            }
            catch { return "读取失败"; }
        }

        string BuildHealthSummary()
        {
            try
            {
                int crashes = ReadCrashCount();
                bool safe = Settings.SafeModeActive;
                bool required = owner != null ? owner.HideTaskbar : settings.EffectiveHideTaskbar;
                bool wd = Guard.IsRunning || WatchdogRunning();

                return "崩溃 " + crashes + " 次"
                    + (safe ? "（安全模式）" : "")
                    + "，看门狗" + (!required ? "按需待机" : (wd ? "运行中" : "正在启动"));
            }
            catch { return "读取失败"; }
        }

        string BuildHotkeyStatus()
        {
            return owner == null
                ? TriggerWindow.FormatHotkeyStatus(false, 0)
                : owner.HotkeyStatus;
        }

        /// <summary>读崩溃计数（crash-guard.json 的 crashes 数组长度）。</summary>
        int ReadCrashCount()
        {
            try
            {
                string p = Path.Combine(baseDir, "config", "crash-guard.json");
                if (!File.Exists(p)) return 0;

                string json = JsonIO.Read(p);
                if (string.IsNullOrEmpty(json)) return 0;

                System.Web.Script.Serialization.JavaScriptSerializer ser =
                    new System.Web.Script.Serialization.JavaScriptSerializer();
                ser.MaxJsonLength = int.MaxValue;
                Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(json);
                if (d == null) return 0;

                object arr;
                if (!d.TryGetValue("crashes", out arr) || arr == null) return 0;

                int n = 0;
                foreach (object o in JsonIO.AsArray(arr)) n++;
                return n;
            }
            catch { return 0; }
        }

        bool WatchdogRunning()
        {
            try
            {
                foreach (System.Diagnostics.Process p in System.Diagnostics.Process.GetProcesses())
                {
                    try
                    {
                        if (string.Equals(p.ProcessName, "CloverStart", StringComparison.OrdinalIgnoreCase)
                            && p.Id != System.Diagnostics.Process.GetCurrentProcess().Id)
                            return true;
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        string BuildAllDiagnostics()
        {
            try
            {
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                sb.AppendLine(AppBrand.Text("四叶草 · 诊断信息"));
                sb.AppendLine("时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine();
                sb.AppendLine("【任务栏定位】");
                sb.AppendLine(BuildLocationDetail());
                sb.AppendLine();
                sb.AppendLine("【运行状态】");
                sb.AppendLine(BuildHealthDetail());
                sb.AppendLine();
                sb.AppendLine("【全局快捷键】");
                sb.AppendLine("  " + BuildHotkeyStatus());
                sb.AppendLine();
                sb.AppendLine("【设置】");
                sb.AppendLine("  主题：" + settings.Theme);
                sb.AppendLine("  开机自启：" + AutostartEnabled());
                sb.AppendLine("  迷你任务栏：" + settings.MiniTaskbar);
                sb.AppendLine("  隐藏系统任务栏：" + settings.HideTaskbar);
                sb.AppendLine("  全屏隐藏：" + settings.FullscreenDetect);
                sb.AppendLine("  悬停唤出：" + settings.HoverReveal);
                return sb.ToString();
            }
            catch (Exception ex) { return "生成失败: " + ex.Message; }
        }

        string BuildLocationDetail()
        {
            try
            {
                TaskbarGeometry.Refresh();
                Rect s = TaskbarGeometry.StartCell;
                Rect c = owner != null ? owner.ActualWindowRect() : TaskbarGeometry.CloverRect();
                string source = owner != null ? owner.PositionSource : "任务栏几何估算（窗口未连接）";
                string calibrated = TriggerWindow.LastLayoutCalibrated == DateTime.MinValue
                    ? "尚未成功"
                    : TriggerWindow.LastLayoutCalibrated.ToString("yyyy-MM-dd HH:mm:ss");
                return "  " + BuildLocationSummary() + "\r\n"
                    + "  DPI 缩放：" + TaskbarGeometry.ScaleFactor().ToString("0.##") + "\r\n"
                    + "  开始按钮格：" + FmtRect(s) + "\r\n"
                    + AppBrand.Text("  四叶草实际窗口：") + FmtRect(c) + "\r\n"
                    + "  按钮定位来源：" + source + "\r\n"
                    + "  最后按钮组校准：" + calibrated;
            }
            catch { return "  读取失败"; }
        }

        string BuildHealthDetail()
        {
            try
            {
                bool required = owner != null ? owner.HideTaskbar : settings.EffectiveHideTaskbar;
                string watchdog = !required ? "按需待机（仅隐藏系统任务栏时运行）"
                    : ((Guard.IsRunning || WatchdogRunning()) ? "运行中" : "正在启动");
                return "  " + BuildHealthSummary() + "\r\n"
                    + "  安全模式：" + (Settings.SafeModeActive ? "是" : "否") + "\r\n"
                    + "  看门狗：" + watchdog + "\r\n"
                    + "  全局快捷键：" + BuildHotkeyStatus();
            }
            catch { return "  读取失败"; }
        }

        static string FmtRect(Rect r)
        {
            return "(" + Math.Round(r.X) + ", " + Math.Round(r.Y) + ") "
                + Math.Round(r.Width) + "×" + Math.Round(r.Height);
        }

        void CopyText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            string error;
            if (!ClipboardService.TrySetText(text, out error))
            {
                Ui.LogError(new InvalidOperationException(error), "复制诊断信息");
                MessageBox.Show(dlg, error, AppBrand.Text("四叶草 · 复制失败"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        void CopyAllDiagnostics()
        {
            string all = BuildAllDiagnostics();
            string error;
            if (ClipboardService.TrySetText(all, out error))
            {
                MessageBox.Show(dlg, "诊断信息已复制到剪贴板。", AppBrand.Text("四叶草 · 设置"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                Ui.LogError(new InvalidOperationException(error), "复制全部诊断信息");
                MessageBox.Show(dlg, error, AppBrand.Text("四叶草 · 复制失败"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        void DoRollback()
        {
            try
            {
                if (owner == null) return;
                owner.PromptRollbackPublic(dlg);
            }
            catch (Exception ex) { Ui.LogError(ex, "一键回滚"); }
        }

        void UpdateHoverEnabled()
        {
            try
            {
                if (chkHover == null || chkFullscreen == null) return;

                // 前者关闭时子选项置灰
                bool on = chkFullscreen.IsChecked == true;
                chkHover.IsEnabled = on;
                string hint = on ? "移开鼠标后再次隐藏。" : "需先开启“全屏时隐藏悬浮按钮”，此选项的设置会保留。";
                if (hoverHint != null) hoverHint.Text = hint;
                System.Windows.Automation.AutomationProperties.SetHelpText(chkHover, hint);
            }
            catch { }
        }

        void ScrollToSection(Section section)
        {
            if (navigation != null) { navigation.Select(section); return; }
            try
            {
                if (scroll == null) return;

                FrameworkElement anchor;
                if (!sectionAnchors.TryGetValue(section, out anchor) || anchor == null)
                {
                    scroll.ScrollToTop();
                    return;
                }

                if (section == Section.General)
                {
                    scroll.ScrollToTop();
                    return;
                }

                // 排到布局之后再滚。
                //
                // 为什么不能在 Loaded 里直接 BringIntoView：那时布局还没跑完，
                // 元素的最终位置未知，ScrollViewer 会把请求算成 0 —— 实测
                // 「点设置 ▸ 诊断」打开后仍停在顶部，看不到维护区块。
                dlg.Dispatcher.BeginInvoke(new Action(delegate { DoScrollTo(anchor); }),
                    System.Windows.Threading.DispatcherPriority.Loaded);
            }
            catch { }
        }

        /// <summary>按锚点在滚动内容里的实际位置滚过去（不依赖 BringIntoView 的时序）。</summary>
        void DoScrollTo(FrameworkElement anchor)
        {
            try
            {
                if (scroll == null || anchor == null) return;

                anchor.UpdateLayout();

                GeneralTransform t = anchor.TransformToAncestor(scroll);
                Point p = t.Transform(new Point(0, 0));

                double target = scroll.VerticalOffset + p.Y - Ui.S.Xs;
                if (target < 0) target = 0;

                scroll.ScrollToVerticalOffset(target);

                // 兜底：目标位置在视口里但被裁掉一点时，让 WPF 自己微调
                anchor.BringIntoView();
            }
            catch
            {
                try { if (anchor != null) anchor.BringIntoView(); } catch { }
            }
        }

        // ========== 测试钩子 ==========

        /// <summary>
        /// 构造一个设置窗口并返回它（**不 ShowDialog**），供验收测试检查控件树。
        ///
        /// 为什么不直接 `SettingsWindow.Open`：那是模态阻塞的，无人值守跑不了。
        /// 为什么不反射私有构造：私有签名一改，测试就静默失效 —— 宁可多一个
        /// `internal` 钩子，让它跟着编译一起报错。
        /// </summary>
        internal static Window BuildForTest(TriggerWindow owner, Settings settings,
            PanelWindow panel, string baseDir, Section section)
        {
            try
            {
                SettingsWindow w = new SettingsWindow(owner, settings, panel, baseDir, section);
                return w.dlg;
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "构造设置窗口（测试）");
                return null;
            }
        }
    }
}
