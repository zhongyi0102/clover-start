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
        void ApplyWorkAreaLimits()
        {
            try
            {
                Rect area = WindowPos.WorkAreaDip(dlg);
                double maxWidth = Math.Max(1, area.Width);
                double maxHeight = Math.Max(1, area.Height);
                dlg.MinWidth = Math.Min(420, maxWidth);
                dlg.MinHeight = Math.Min(400, maxHeight);
                dlg.MaxWidth = maxWidth;
                dlg.MaxHeight = maxHeight;
                if (dlg.Width > maxWidth) dlg.Width = maxWidth;
                if (dlg.Height > maxHeight) dlg.Height = maxHeight;
            }
            catch (Exception ex) { Ui.LogError(ex, "设置窗口工作区限制"); }
        }

        // ========== 逻辑 ==========

        bool AutostartEnabled()
        {
            try
            {
                return Autostart.Inspect(Autostart.ExecutablePath(baseDir)).Enabled;
            }
            catch { return false; }
        }

        internal CheckBox TestAutostart { get { return chkAutostart; } }
        internal string TestStartupStatus { get { return autostartStatus.Text; } }
        internal Window TestDialog { get { return dlg; } }
        internal async Task RefreshStartupAsync()
        {
            if (startupClosed || startupBusy) return;
            startupBusy = true; chkAutostart.IsEnabled = false;
            try
            {
                Autostart.State state = await StartupManager.RunSta(readStartup);
                if (startupClosed) return;
                syncingStartup = true;
                try { chkAutostart.IsChecked = state.Enabled; } finally { syncingStartup = false; }
                autostartStatus.Text = state.Known ? (state.Enabled ? "已启用 · " + state.Mode : "已禁用／未设置")
                    + (string.IsNullOrEmpty(state.ConfigurationIssue) ? "" : "\n" + state.ConfigurationIssue)
                    : "状态未知：" + state.Error + "；请核对，未修改系统配置。";
                chkAutostart.ToolTip = autostartStatus.Text;
                chkAutostart.IsEnabled = state.Known;
            }
            catch (Exception ex) { if (!startupClosed) autostartStatus.Text = "状态未知：" + ex.Message; }
            finally { startupBusy = false; if (!startupClosed) startupRefresh.Resume(); }
        }

        async Task SetStartupAsync(bool enabled)
        {
            if (startupBusy || startupClosed) return;
            startupBusy = true; chkAutostart.IsEnabled = false; autostartStatus.Text = "正在核对并修改归位自启…";
            startupWriting = true;
            string error = null;
            try { Autostart.Result result = await writeStartup(enabled); if (!result.Success) error = result.Message; }
            catch (Exception ex) { error = ex.Message; }
            finally { startupBusy = false; startupWriting = false; }
            if (startupClosed) return;
            await RefreshStartupAsync();
            if (error != null) autostartStatus.Text += "\n" + error;
            startupRefresh.Resume();
        }

        void SetHideTaskbar(bool on)
        {
            try
            {
                // 开启时弹一次确认，说明如何恢复
                if (on)
                {
                    MessageBoxResult r = MessageBox.Show(dlg,
                        AppBrand.Text("隐藏系统任务栏后，四叶草会接管任务栏位置。\r\n\r\n")
                        + "如何恢复：\r\n"
                        + "  · 关闭本窗口里的「隐藏系统任务栏」开关\r\n"
                        + AppBrand.Text("  · 或右键四叶草 →「退出」\r\n")
                        + "  · 或运行 app\\CloverStart.exe --reset-all\r\n\r\n"
                        + "继续吗？",
                        AppBrand.Text("四叶草 · 隐藏系统任务栏"),
                        MessageBoxButton.OKCancel, MessageBoxImage.Warning,
                        MessageBoxResult.Cancel);   // 默认焦点在「取消」

                    if (r != MessageBoxResult.OK)
                    {
                        if (chkHideTaskbar != null) chkHideTaskbar.IsChecked = false;
                        return;
                    }
                }

                if (owner != null) owner.SetHideTaskbarPublic(on);

                if (chkHideTaskbar != null) chkHideTaskbar.IsChecked = on;
                RefreshValues();
            }
            catch (Exception ex) { Ui.LogError(ex, "切换隐藏系统任务栏"); }
        }

        /// <summary>刷新诊断文字。</summary>
        void RefreshValues()
        {
            try
            {
                if (locationValue != null)
                    locationValue.Text = BuildLocationDisplay();
                if (healthValue != null)
                    healthValue.Text = BuildHealthSummary();
                if (hotkeyValue != null)
                    hotkeyValue.Text = BuildHotkeyStatus();
                if (openingShortcutStatus != null && !shortcutEditingError) openingShortcutStatus.Text = BuildHotkeyStatus();
                if (statusValue != null)
                {
                    bool required = owner != null ? owner.HideTaskbar : settings.EffectiveHideTaskbar;
                    statusValue.Text = Settings.SafeModeActive ? "安全模式 · 系统接管已停用"
                        : (required ? "系统接管中 · 防护" + ((Guard.IsRunning || WatchdogRunning()) ? "运行中" : "正在启动")
                            : "运行中 · 系统接管未启用");
                }

                // 同步两个与菜单共用的开关
                if (startupRefresh != null) startupRefresh.Request();
                if (chkMiniTaskbar != null) chkMiniTaskbar.IsChecked = settings.MiniTaskbar;
                if (chkHideTaskbar != null) chkHideTaskbar.IsChecked = settings.HideTaskbar;
                if (deskRootValue != null)
                {
                    deskRootValue.Text = CurrentDeskRoot();
                    deskRootValue.ToolTip = deskRootValue.Text;
                }
            }
            catch (Exception ex) { Ui.LogError(ex, "刷新设置窗口"); }
        }

        // ========== 桌面存放目录 ==========

        /// <summary>当前存放目录；panel 没起来时回退到默认值。</summary>
        string CurrentDeskRoot()
        {
            try
            {
                if (panel != null)
                {
                    string r = panel.DeskRootPath();
                    if (!string.IsNullOrEmpty(r)) return r;
                }
                return VirtualDesks.DefaultRoot(baseDir);
            }
            catch { return ""; }
        }

        /// <summary>「更改…」：选目录 → 交给 panel 校验 / 盘点 / 三选一 / 迁移。</summary>
        async void ChangeDeskRoot()
        {
            try
            {
                if (panel != null && panel.DeskTransferPending) return;
                if (panel == null)
                {
                    MessageBox.Show(dlg, "主面板还没准备好，稍后再试。", AppBrand.Text("四叶草 · 桌面收纳"),
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                string picked = PickFolder(CurrentDeskRoot());
                if (string.IsNullOrEmpty(picked)) return;   // 用户取消

                // 提前校验一次：选错层级（比如选成了某个桌面文件夹本身）当场说清，
                // 不要等到三选一弹窗之后再报错。
                DeskRootChange.Check pre = DeskRootChange.Validate(picked, CurrentDeskRoot());
                if (!pre.Ok)
                {
                    MessageBox.Show(dlg, pre.Message, AppBrand.Text("四叶草 · 桌面收纳"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                string err = await RunDeskRootChange(picked);
                if (!dlg.IsVisible || ErrorLog.ShuttingDown) return;
                if (err == null) return;            // 用户取消了三选一，不必提示

                if (err.Length == 0)
                {
                    RefreshValues();
                    MessageBox.Show(dlg, "存放目录已改为：\r\n" + CurrentDeskRoot(),
                        AppBrand.Text("四叶草 · 桌面收纳"), MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    MessageBox.Show(dlg, err, AppBrand.Text("四叶草 · 桌面收纳"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    RefreshValues();
                }
            }
            catch (Exception ex) { Ui.LogError(ex, "更改桌面存放目录"); }
        }

        /// <summary>「打开目录」：在资源管理器里打开当前存放根目录。</summary>
        void OpenDeskRoot()
        {
            try
            {
                string root = CurrentDeskRoot();
                if (string.IsNullOrEmpty(root)) return;

                string issue = panel == null ? DeskStorage.Problem(root) : panel.DeskRootIssue();
                if (issue != null)
                {
                    MessageBox.Show(dlg, issue + "。\n\n原位置：" + root + "\n\n请到「桌面收纳」重新检查或定位。", "归位 · 收纳位置");
                    return;
                }
                System.Diagnostics.Process.Start("explorer.exe", "\"" + root + "\"");
            }
            catch (Exception ex) { Ui.LogError(ex, "打开桌面存放目录"); }
        }

        /// <summary>「恢复默认」：回到程序目录下的 desks（同样走三选一）。</summary>
        void ResetDeskRoot()
        {
            try
            {
                string def = VirtualDesks.DefaultRoot(baseDir);
                if (string.IsNullOrEmpty(def)) return;

                if (string.Equals(DeskRootChange.SafeFull(def),
                    DeskRootChange.SafeFull(CurrentDeskRoot()),
                    StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(dlg, "已经是默认目录了。", AppBrand.Text("四叶草 · 桌面收纳"),
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                ChangeDeskRootTo(def);
            }
            catch (Exception ex) { Ui.LogError(ex, "恢复默认桌面存放目录"); }
        }

        /// <summary>与 ChangeDeskRoot 相同，但目标目录已确定（「恢复默认」用）。</summary>
        async void ChangeDeskRootTo(string target)
        {
            try
            {
                if (panel == null) return;
                if (panel.DeskTransferPending) return;

                DeskRootChange.Check pre = DeskRootChange.Validate(target, CurrentDeskRoot());
                if (!pre.Ok)
                {
                    MessageBox.Show(dlg, pre.Message, AppBrand.Text("四叶草 · 桌面收纳"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                string err = await RunDeskRootChange(target);
                if (!dlg.IsVisible || ErrorLog.ShuttingDown) return;
                if (err == null) return;

                if (err.Length == 0)
                {
                    RefreshValues();
                    MessageBox.Show(dlg, "存放目录已改为：\r\n" + CurrentDeskRoot(),
                        AppBrand.Text("四叶草 · 桌面收纳"), MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    MessageBox.Show(dlg, err, AppBrand.Text("四叶草 · 桌面收纳"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    RefreshValues();
                }
            }
            catch (Exception ex) { Ui.LogError(ex, "更改桌面存放目录"); }
        }

        async System.Threading.Tasks.Task<string> RunDeskRootChange(string target)
        {
            deskChangeButton.IsEnabled = deskResetButton.IsEnabled = false;
            deskOperationStatus.Text = "正在盘点／迁移…内容在后台核对，请勿重复操作";
            deskOperationStatus.Visibility = Visibility.Visible;
            try
            {
                string result = await panel.ChangeDeskRoot(dlg, target);
                if (dlg.IsVisible && !ErrorLog.ShuttingDown)
                {
                    deskOperationStatus.Text = result == "" ? "存放目录已更新" : result == null ? "已取消，存放目录未改变" : result;
                }
                return result;
            }
            finally { if (dlg.IsVisible && !ErrorLog.ShuttingDown) deskChangeButton.IsEnabled = deskResetButton.IsEnabled = true; }
        }

        /// <summary>系统自带选目录对话框，从当前存放目录的位置打开。</summary>
        string PickFolder(string startAt)
        { return ChooseFolder(startAt, "选择「桌面收纳」的存放目录（所有收纳桌面会建在它下面）", true); }

        internal static string ChooseFolder(string startAt, string description, bool allowNew)
        {
            try
            {
                using (System.Windows.Forms.FolderBrowserDialog fbd =
                    new System.Windows.Forms.FolderBrowserDialog())
                {
                    fbd.Description = description;
                    fbd.ShowNewFolderButton = allowNew;

                    try
                    {
                        if (!string.IsNullOrEmpty(startAt) && Directory.Exists(startAt))
                            fbd.SelectedPath = startAt;
                    }
                    catch { }

                    if (fbd.ShowDialog() != System.Windows.Forms.DialogResult.OK) return null;
                    return fbd.SelectedPath;
                }
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "选目录对话框");
                MessageBox.Show("打不开选目录对话框：" + ex.Message,
                    AppBrand.Text("四叶草 · 桌面收纳"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return null;
            }
        }

    }
}
