using System;
using System.Threading.Tasks;
using System.IO;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>
    /// 任务栏里的独立按钮：44x48，跟随任务栏图标组末尾，样式与原生任务栏按钮一致。
    /// </summary>
    partial class TriggerWindow : Window
    {
        void ShowMenu()
        {
            ContextMenu cm = new ContextMenu();

            // ================================================================
            //  菜单结构（一级，**无级联子菜单**）
            //
            //    外观…
            //    ─────────
            //    ☑ 开机自启
            //    ─────────
            //    [Shift] 诊断信息…
            //    [Shift] 一键回滚…
            //    设置…
            //    退出
            //
            // 为什么只剩这些：
            //   · 只剩动作（扫描/退出）和「开机自启」一个开关
            //   · 其余配置全收进「设置…」—— 之前有 4 个级联子菜单，
            //     找一个开关要点三层，菜单还越来越长
            //   · 诊断/回滚是"出问题才用"，按住 Shift 才显示
            //   · 打开面板不再占菜单项 —— 托盘图标左键单击就是它
            // ================================================================

            // ---- 外观… ----
            MenuItem appearanceItem = new MenuItem();
            appearanceItem.Header = "外观…";
            appearanceItem.ToolTip = "主题、毛玻璃预设、浓度、模糊、染色、亮度、强调色";
            appearanceItem.IsEnabled = GlassBackdrop.Supported;
            if (!GlassBackdrop.Supported)
            {
                appearanceItem.ToolTip = "当前为软件渲染（无硬件加速），毛玻璃会自动拖慢界面，已禁用。";
            }
            appearanceItem.Click += delegate
            {
                    try { AppearanceDialog.Show(this, baseDir, settings, panel, null); }
                catch (Exception ex) { ErrorLog.Warn("打开外观窗口失败: " + ex.Message); }
            };
            cm.Items.Add(appearanceItem);

            cm.Items.Add(new Separator());

            // ---- 开机自启（勾选开关）----
            MenuItem auto = new MenuItem();
            auto.Header = "开机自启";
            auto.IsCheckable = true;
            auto.IsEnabled = false;
            auto.ToolTip = "正在读取 Windows 启动状态…";
            StartupRefreshBinding menuRefresh = new StartupRefreshBinding(this, async delegate
            {
                Autostart.State state = await StartupManager.RunSta(readStartup);
                if (!cm.IsOpen) return;
                auto.IsChecked = state.Enabled;
                auto.IsEnabled = state.Known && !autostartBusy;
                auto.ToolTip = state.Known ? "只控制归位自身 · " + state.Mode + "\n" + state.ConfigurationIssue
                    : "状态未知：" + state.Error;
            }, delegate { return autostartBusy; });
            if (activeStartupMenu != null) activeStartupMenu.Dispose();
            activeStartupMenu = menuRefresh;
            auto.Click += async delegate
            {
                bool enabled = auto.IsChecked;
                auto.IsEnabled = false;
                await SetAutostartPublicAsync(enabled);
                menuRefresh.Request();
            };
            cm.Items.Add(auto);

            cm.Items.Add(new Separator());

            // ---- Shift 隐藏项：诊断 / 回滚 ----
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            if (shift)
            {
                MenuItem diagItem = new MenuItem();
                diagItem.Header = "诊断信息…";
                diagItem.ToolTip = "任务栏定位、运行状态、崩溃计数";
                diagItem.Click += delegate { OpenSettings(SettingsWindow.Section.Maintenance); };
                cm.Items.Add(diagItem);

                MenuItem rollbackItem = new MenuItem();
                rollbackItem.Header = "一键回滚…";
                rollbackItem.ToolTip = "撤销本程序对系统做过的所有改动";
                rollbackItem.Click += delegate { PromptRollback(); };
                cm.Items.Add(rollbackItem);

                cm.Items.Add(new Separator());
            }

            // ---- 设置… ----
            MenuItem settingsItem = new MenuItem();
            settingsItem.Header = "设置…";
            settingsItem.ToolTip = "常规 / 任务栏 / 维护";
            settingsItem.Click += delegate { OpenSettings(SettingsWindow.Section.General); };
            cm.Items.Add(settingsItem);

            // ---- 退出 ----
            MenuItem exit = new MenuItem();
            exit.Header = "退出";
            exit.Click += delegate
            {
                TaskbarVisibility.RestoreSystemState("用户退出");
                Application.Current.Shutdown();
            };
            cm.Items.Add(exit);

            cm.Placement = PlacementMode.Bottom;
            cm.PlacementTarget = root;
            cm.Closed += delegate
            {
                menuRefresh.Dispose();
                if (ReferenceEquals(activeStartupMenu, menuRefresh)) activeStartupMenu = null;
                if (root.IsVisible) root.Focus();
            };
            cm.IsOpen = true;
            menuRefresh.Request();

            // 供 MenuStructureTest 反射读取（生产代码不用它）
            lastMenu = cm;
        }

        // ========== 供 SettingsWindow 调用的公开入口 ==========
        //
        // 设置窗口和右键菜单共用同一批开关，修改后重新读取系统状态。
        // 把底层逻辑集中在这里，两边都调同一份实现，避免两处各写一遍。

        bool autostartBusy;
        public async Task<Autostart.Result> SetAutostartPublicAsync(bool enabled)
        {
            if (autostartBusy) return new Autostart.Result { Message = "正在修改启动状态，请等待。" };
            autostartBusy = true;
            try
            {
                Autostart.Result result = await writeStartup(enabled);
                if (!result.Success) MessageBox.Show(result.Message, "归位 · 开机自启", MessageBoxButton.OK, MessageBoxImage.Warning);
                else ErrorLog.Log(result.Message);
                return result;
            }
            finally
            {
                autostartBusy = false;
                // 修改可能来自设置窗口；仍打开的托盘菜单也要排空忙碌期间的补读。
                if (activeStartupMenu != null) activeStartupMenu.Request();
            }
        }

        /// <summary>设置「隐藏系统任务栏」（供设置窗口调用）。</summary>
        public void SetHideTaskbarPublic(bool on)
        {
            try
            {
                if (!settings.EffectiveTaskbarHiding && on) return;
                if (on)
                {
                    // 先启用心跳和看门狗，再修改系统状态。若随后隐藏任务栏时主进程出错，
                    // 子进程已经有能力恢复，而不是留下不可见任务栏。
                    Heartbeat.Start(baseDir);
                    Guard.SetRequired(baseDir, true);
                    hideTaskbar = true;
                    settings.HideTaskbar = true;
                    settings.Save();
                    TaskbarVisibility.Apply(true);

                    StartButtonWindow start = EnsureStartButton();
                    if (start != null) start.Show();
                }
                else
                {
                    // 先恢复系统任务栏，再停安全网。顺序反过来会产生一个没有看门狗保护、
                    // 任务栏仍不可见的窗口期。
                    TaskbarVisibility.Apply(false);
                    hideTaskbar = false;
                    settings.HideTaskbar = false;
                    settings.Save();
                    if (startWin != null) startWin.Hide();

                    Guard.SetRequired(baseDir, false);
                    Heartbeat.Stop();
                    Heartbeat.Cleanup(baseDir);
                }

                lastLeft = double.NaN;
                lastTop = double.NaN;
                Reposition();
                OverlayGate.Refresh();
                Ui.Log("隐藏系统任务栏 -> " + on);
            }
            catch (Exception ex) { ErrorLog.Warn("设置隐藏系统任务栏失败: " + ex.Message); }
        }

        /// <summary>一键回滚的确认与执行（供设置窗口调用）。</summary>
        public void PromptRollbackPublic(Window owner)
        {
            try
            {
                PromptRollback();
            }
            catch (Exception ex) { ErrorLog.Warn("一键回滚失败: " + ex.Message); }
        }

        /// <summary>打开设置窗口（单例，可定位到指定区块）。</summary>
        internal void ShowRestoreSettings() { OpenSettings(SettingsWindow.Section.Maintenance); }

        void OpenSettings(SettingsWindow.Section section)
        {
            WithPanel(delegate(PanelWindow ready)
            {
                try { SettingsWindow.Open(this, settings, ready, baseDir, section); }
                catch (Exception ex) { ErrorLog.Warn("打开设置窗口失败: " + ex.Message); }
            });
        }

        /// <summary>
        /// 一键回滚的确认与执行。
        ///
        /// 为什么放在菜单最底部并要二次确认：这是个"撤销所有系统改动"的重操作，
        /// 误点代价高（任务栏会被放回来、开机自启被删掉）。原先只有命令行能触发，
        /// 界面上没有任何入口，反而容易让人以为没这个功能。
        /// </summary>
        void PromptRollback()
        {
            try
            {
                bool yes = TextPromptDialog.Confirm(this,
                    "一键回滚",
                    "将撤销本程序对系统做过的所有改动：\r\n"
                    + "  · 恢复系统任务栏（可见性与透明样式）\r\n"
                    + "  · 移除开机自启（登录任务与兼容快捷方式）\r\n"
                    + "  · 停止看门狗进程\r\n"
                    + "  · 清除崩溃保护状态（退出安全模式）\r\n\r\n"
                    + "你的设置、应用清单、使用记录、快捷键备份都会**保留**。\r\n\r\n"
                    + "回滚完成后本程序会退出。继续吗？",
                    "确认回滚", true);

                if (!yes) return;

                string exe = Path.Combine(baseDir, "app", "CloverStart.exe");
                if (!File.Exists(exe))
                {
                    MessageBox.Show("找不到 " + exe + "\r\n无法执行回滚。", AppBrand.Text("四叶草"));
                    return;
                }

                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "--reset-all --keep-config",
                    UseShellExecute = false
                });

                Ui.Log("用户从菜单触发一键回滚（--reset-all --keep-config）");

                MessageBox.Show(
                    "回滚已启动，本程序即将退出。\r\n\r\n"
                    + "回滚结果可在 config\\error.log 里查看（搜索「一键回滚」）。",
                    AppBrand.Text("四叶草"));

                // 让子进程先跑起来，再退出自己（否则它可能被本进程的退出清理干扰）
                TaskbarVisibility.RestoreSystemState("一键回滚（用户触发）");
                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "一键回滚");
            }
        }

        /// <summary>
        /// 显示任务栏定位状态。
        ///
        /// 为什么要给这个入口：定位降级（推断不出任务栏几何、或 UIAutomation
        /// 没能精确校准）时按钮会偏几个像素，用户只觉得"位置怪怪的"，
        /// 但原因只写在日志里。这里把来源和是否精确校准直接摆出来。
        /// </summary>
        void ShowLocationStatus()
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
                string sourceName = TaskbarGeometry.SourceDisplayName(snapshot.Source);
                string calibration = snapshot.TaskButtonsLocated
                    ? "应用按钮组已校准（UIAutomation）"
                    : (snapshot.StartLocated
                        ? "开始按钮已校准（UIAutomation）"
                        : "未校准，使用原生几何估算");

                Rect s = TaskbarGeometry.StartCell;
                Rect c = ActualWindowRect();
                string calibrated = LastLayoutCalibrated == DateTime.MinValue
                    ? "尚未成功"
                    : LastLayoutCalibrated.ToString("yyyy-MM-dd HH:mm:ss");

                string msg =
                    "任务栏位置：" + edgeName + "，厚度 " + Math.Round(TaskbarGeometry.Thickness) + " px\r\n"
                    + "几何来源：" + sourceName + "\r\n"
                    + "精确校准：" + calibration
                    + "\r\n"
                    + "DPI 缩放：" + TaskbarGeometry.ScaleFactor().ToString("0.##") + "\r\n"
                    + "\r\n"
                    + "开始按钮格：" + Fmt(s) + "\r\n"
                    + AppBrand.Text("四叶草实际窗口：") + Fmt(c) + "\r\n"
                    + "按钮定位来源：" + PositionSource + "\r\n"
                    + "最后按钮组校准：" + calibrated + "\r\n"
                    + "\r\n";

                if (snapshot.Source == "fallback")
                {
                    msg += "⚠ 几何推断失败，已回退到底部 48px。\r\n"
                        + "按钮位置可能不准。常见原因：任务栏刚重建、或被第三方任务栏工具接管。\r\n"
                        + "程序会自动重试，通常几秒后恢复。";
                }
                else if (!TaskbarGeometry.HasPreciseCalibration(snapshot))
                {
                    msg += "说明：尚未取得原生开始按钮的精确矩形，当前是估算位置。\r\n"
                        + "按钮仍可正常点击，只是可能横向偏几像素。";
                }
                else
                {
                    msg += "定位正常。";
                }

                MessageBox.Show(msg, AppBrand.Text("任务栏定位 · 四叶草"));
            }
            catch (Exception ex)
            {
                MessageBox.Show("读取定位状态失败：" + ex.Message, AppBrand.Text("四叶草"));
            }
        }

        /// <summary>
        /// 显示运行状态（崩溃计数、安全模式、内存句柄），并提供退出安全模式。
        ///
        /// 「退出安全模式」原先只有 `--reset-all` 命令行能触发：
        /// CrashGuard.ClearSafeMode() 的注释写着"用户在安全模式面板里点恢复正常模式"，
        /// 但那个界面入口一直没做。进了安全模式就只能手改 JSON 或走命令行。
        /// </summary>
        void ShowHealthStatus()
        {
            try
            {
                string msg = "";
                bool safeInFile = false;

                // 崩溃计数 / 安全模式
                try
                {
                    string p = Path.Combine(baseDir, "config", "crash-guard.json");
                    if (File.Exists(p))
                    {
                        JavaScriptSerializer ser = new JavaScriptSerializer();
                        Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(
                            File.ReadAllText(p, System.Text.Encoding.UTF8));
                        if (d != null)
                        {
                            object v;
                            int crashes = 0;
                            if (d.TryGetValue("crashes", out v) && v != null)
                            {
                                foreach (object o in JsonIO.AsArray(v))
                                    crashes++;
                            }
                            safeInFile = d.TryGetValue("safeMode", out v) && v != null && Convert.ToBoolean(v);

                            msg += "异常退出记录（2 分钟内累计到 3 次会进安全模式）：\r\n"
                                + "  文件记录 " + crashes + " 次\r\n\r\n";
                        }
                    }
                    else
                    {
                        msg += "异常退出记录：无（crash-guard.json 不存在）\r\n\r\n";
                    }
                }
                catch (Exception ex)
                {
                    msg += "读崩溃记录失败：" + ex.Message + "\r\n\r\n";
                }

                // 运行时真实状态（比只看文件准：--safe-mode 强制时文件里可能没标记）
                bool safeNow = Settings.SafeModeActive;
                msg += "安全模式：" + (safeNow ? "**本次运行处于安全模式**" : "否") + "\r\n";
                if (safeNow)
                {
                    msg += "  已临时停用：隐藏任务栏、迷你任务栏、自动移走桌面快捷方式、全屏检测\r\n"
                        + "  你的设置**没有被改动**，退出安全模式后即刻恢复\r\n";
                }
                else if (safeInFile)
                {
                    msg += "  （文件里有标记，但本次运行未进入；下次启动会重新判定）\r\n";
                }
                msg += "\r\n";

                // 内存 / 句柄
                try
                {
                    System.Diagnostics.Process self = System.Diagnostics.Process.GetCurrentProcess();
                    msg += "当前进程：\r\n"
                        + "  内存 " + Math.Round(self.WorkingSet64 / 1024.0 / 1024.0) + " MB（阈值 400 MB 时自动清缓存）\r\n"
                        + "  句柄 " + self.HandleCount + " 个（阈值 3000 个）\r\n"
                        + "  启动于 " + self.StartTime.ToString("MM-dd HH:mm") + "\r\n\r\n";
                }
                catch { }

                // 看门狗
                try
                {
                    if (!hideTaskbar)
                    {
                        msg += "看门狗：按需待机（仅隐藏系统任务栏时运行）\r\n\r\n";
                    }
                    else
                    {
                        string hb = Path.Combine(baseDir, "config", "heartbeat");
                        if (File.Exists(hb))
                        {
                            DateTime t = File.GetLastWriteTime(hb);
                            double age = (DateTime.Now - t).TotalSeconds;
                            msg += "看门狗心跳：" + t.ToString("HH:mm:ss") + "（" + Math.Round(age) + " 秒前）\r\n"
                                + "  " + (age < 30 ? "正常" : "⚠ 心跳偏旧，看门狗可能重启过程序") + "\r\n\r\n";
                        }
                        else
                        {
                            msg += "看门狗心跳：尚未建立（隐藏模式应自动重试）\r\n\r\n";
                        }
                    }
                }
                catch { }

                // 隐藏 / 分类
                try
                {
                    if (panel != null)
                    {
                        msg += "应用：隐藏 " + panel.HiddenCount() + " 个，当前分类「"
                            + panel.CurrentCategory() + "」";
                    }
                }
                catch { }

                // ---- 退出安全模式 ----
                // 只是清 crash-guard.json 里的标记；本次运行已经生效的功能降级要重启才恢复，
                // 所以提示里说清楚。用户设置本身从未被改动（见 Settings.SafeModeActive 的说明）。
                if (Settings.SafeModeActive || safeInFile)
                {
                    msg += "\r\n\r\n是否现在退出安全模式？\r\n"
                        + "（会清掉崩溃计数与安全模式标记。由于相关功能在本次启动时已停用，\r\n"
                        + "　需要重启程序才会完全恢复。）";

                    bool yes = TextPromptDialog.Confirm(this, "退出安全模式", msg, "退出安全模式");
                    if (yes)
                    {
                        CrashGuard.ClearSafeMode();
                        Settings.SafeModeActive = false;
                        Ui.Log("用户手动退出安全模式");
                        MessageBox.Show(
                            "已退出安全模式。\r\n\r\n"
                            + "重启程序后，隐藏任务栏 / 迷你任务栏 / 全屏检测等功能会按你的设置恢复。\r\n"
                            + "（你的设置文件从未被安全模式改动过）",
                            AppBrand.Text("四叶草"));
                    }
                    return;
                }

                MessageBox.Show(msg.TrimEnd(), AppBrand.Text("运行状态 · 四叶草"));
            }
            catch (Exception ex)
            {
                MessageBox.Show("读取运行状态失败：" + ex.Message, AppBrand.Text("四叶草"));
            }
        }

        static string Fmt(Rect r)
        {
            if (r.IsEmpty) return "(空)";
            return "(" + Math.Round(r.X) + ", " + Math.Round(r.Y) + ")  "
                + Math.Round(r.Width) + "×" + Math.Round(r.Height);
        }

        void ApplyTaskbarVisibility(bool hide)
        {
            TaskbarVisibility.Apply(hide);
        }

        /// <summary>
        /// 切换主题并保存。
        ///
        /// 为什么不需要重建窗口：颜色刷子是**共享对象**，改 .Color 后
        /// 所有引用它们的控件会自动重绘。只有那些把颜色**写死**在
        /// 构造函数里的地方（如悬浮窗的背景、投影）需要显式重画，
        /// 由 Ui.ThemeChanged 回调通知。
        /// 菜单项自己的勾选状态由下次打开菜单时重建，不用手动同步。
        /// </summary>
        void ApplyThemeAndSave(Ui.ThemeMode mode)
        {
            try
            {
                settings.Theme = Ui.ThemeToString(mode);
                settings.Save();
                Ui.ApplyTheme(mode);
                Ui.Log("主题 -> " + Ui.ThemeDisplayName(mode)
                    + "（实际 " + Ui.ThemeDisplayName(Ui.AppliedTheme) + "）");

                // 让三个悬浮窗和面板重画写死的颜色
                try { RefreshWindowsForTheme(); } catch { }
            }
            catch (Exception ex)
            {
                ErrorLog.Warn("切换主题失败: " + ex.Message);
            }
        }

        /// <summary>主题变了以后，通知各窗口重画那些不能自动跟随的颜色。</summary>
        void RefreshWindowsForTheme()
        {
            // 面板：颜色全走 Ui 刷子会**自动跟随**，但 rootBorder 的投影是
            // 构建时创建的固定黑色效果，深色底上会几乎看不见 —— 需要重设。
            try { if (panel != null) panel.ApplyTheme(); } catch { }

            // 三个悬浮窗**不用动**：它们的 HoverBg/IdleBg 是半透明白色浮层
            // （alpha 46 / 1），本意就是叠在任务栏上，深浅主题都成立
            // （Windows 自己的任务栏悬停高亮也是浅色浮层）。
        }

    }
}
