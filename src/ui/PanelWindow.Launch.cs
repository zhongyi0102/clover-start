using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>
    /// 主面板。为便于排查，按职责拆成 partial 文件：
    ///   PanelWindow.cs         窗口生命周期、显示/隐藏、布局存取、启动应用
    ///   PanelWindow.Ui.cs      控件搭建（BuildUi 及通用小控件）
    ///   PanelWindow.Nav.cs     分类切换、键盘导航与内容层协调
    ///   PanelWindow.Search.cs  搜索防抖与搜索状态
    ///   PanelWindow.Tiles.cs   应用磁贴渲染、图标与右键菜单
    ///   PanelWindow.TileDrag.cs 磁贴拖拽排序与动画
    ///   PanelWindow.Desks.cs   桌面收纳与自定义桌面
    ///   PanelWindow.Tasks.cs   左侧“任务栏”列表（当前打开的窗口）
    ///   PanelWindow.Data.cs    目录/配置加载、刷新、对外接口
    /// </summary>
    partial class PanelWindow : Window
    {
        public void HidePanel()
        {
            if (softwareView != null && softwareView.Busy) return;
            if (searchDebounce != null) searchDebounce.Stop();
            if (searchResults != null) searchResults.Clear();
            CancelTileDrag();
            Ui.Log("HidePanel, visible=" + IsVisible);
            CancelVisibleContentLoad();
            if (!IsVisible) return;

            // 开始收起就暂停视频，不等淡出完成，也不浪费后台解码。
            try { if (videoBackdrop != null) videoBackdrop.ApplyPolicy(false, false, VideoBackdrop.IsOnBattery()); }
            catch { }
            SaveLayout();
            if (Ui.ReducedMotion)
            {
                BeginAnimation(OpacityProperty, null);
                Opacity = 1;
                if (showShift != null)
                {
                    showShift.BeginAnimation(TranslateTransform.YProperty, null);
                    showShift.Y = 0;
                }
                Hide();
                return;
            }
            // 复用单个动画对象，避免每次隐藏都新建 DoubleAnimation + Clock
            // （实测反复开关面板会造成托管堆持续增长）。
            if (hideAnim == null)
            {
                // EaseIn：慢起快收，走得干脆（出场比入场略快，观感上"收"得利落）
                hideAnim = Ui.ReusableExit(0, 110);
                hideAnim.Completed += delegate
                {
                    BeginAnimation(OpacityProperty, null);
                    Hide();
                };
            }
            hideAnim.From = Opacity;
            BeginAnimation(OpacityProperty, hideAnim);

            // 收起时向下方滑出一点，与弹出的上移对称（观感上"缩回去"而不是"凭空消失"）。
            //
            // 注意：目标值是 +ShowShiftPx（往下），不是 0 —— 静止位置本来就是 0，
            // 动画到 0 等于什么都没做。滑走停在下方，下次 ShowPanel 再从 +ShowShiftPx
            // 动画回 0，两边首尾相接。
            if (showShift != null)
            {
                if (hideShiftAnim == null)
                {
                    hideShiftAnim = Ui.ReusableExit(0, 110);
                }
                hideShiftAnim.From = showShift.Y;
                hideShiftAnim.To = ShowShiftPx;
                showShift.BeginAnimation(TranslateTransform.YProperty, hideShiftAnim);
            }
        }

        DoubleAnimation hideAnim;

        void ToggleExpand()
        {
            try
            {
                if (!expanded)
                {
                    normalRect = new Rect(Left, Top, Width, Height);
                    IntPtr h = new WindowInteropHelper(this).Handle;
                    hasNormalRectPx = h != IntPtr.Zero
                        && Native.GetWindowRectPhysical(h, out normalRectPx)
                        && normalRectPx.Right > normalRectPx.Left
                        && normalRectPx.Bottom > normalRectPx.Top;
                    expanded = true;
                    edgeMargin = 0;
                    rootBorder.Margin = new Thickness(0);
                    rootBorder.CornerRadius = new CornerRadius(0);
                    // 最大化时铺满工作区：外层也要去掉投影，否则阴影会溢出到屏幕外
                    // （外层没有 Margin，投影会画在窗口边界之外，看起来像屏幕边缘发黑）
                    SetShadowHostEffect(false);
                    Native.MONITORINFO monitor;
                    if (h != IntPtr.Zero && Native.TryGetMonitorInfoForWindow(h, out monitor))
                        TaskbarGeometry.PositionWindow(this, h, monitor.rcWork, true);
                    else
                    {
                        TaskbarGeometry.Snapshot s = TaskbarGeometry.Current;
                        TaskbarGeometry.PositionWindow(this, h, s.WorkPx, true);
                    }
                    maxBtn.Content = MakeGlyph("\uE923");
                    maxBtn.ToolTip = "还原";
                    AutomationProperties.SetName(maxBtn, "还原面板");
                    Ui.Log("expand -> " + Width + "x" + Height);
                }
                else
                {
                    expanded = false;
                    edgeMargin = 16;
                    rootBorder.Margin = new Thickness(16);
                    rootBorder.CornerRadius = new CornerRadius(Ui.R.Lg);
                    // 还原：恢复双层投影
                    SetShadowHostEffect(true);
                    IntPtr h = new WindowInteropHelper(this).Handle;
                    if (hasNormalRectPx && h != IntPtr.Zero)
                        TaskbarGeometry.PositionWindow(this, h, ClampPhysicalLayout(normalRectPx), true);
                    else
                    {
                        Left = normalRect.X;
                        Top = normalRect.Y;
                        Width = normalRect.Width;
                        Height = normalRect.Height;
                        WindowPos.EnsureVisible(this);
                    }
                    maxBtn.Content = MakeGlyph("\uE922");
                    maxBtn.ToolTip = "最大化";
                    AutomationProperties.SetName(maxBtn, "最大化面板");
                    Ui.Log("restore -> " + Left + "," + Top + " " + Width + "x" + Height);
                }
            }
            catch { }
        }

        bool LoadLayout()
        {
            try
            {
                if (!File.Exists(layoutPath)) return false;
                System.Web.Script.Serialization.JavaScriptSerializer ser = new System.Web.Script.Serialization.JavaScriptSerializer();
                string layoutJson = JsonIO.Read(layoutPath);
                if (string.IsNullOrEmpty(layoutJson)) return false;
                Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(layoutJson);
                double l = Convert.ToDouble(d["left"]);
                double t = Convert.ToDouble(d["top"]);
                double w = Convert.ToDouble(d["width"]);
                double h = Convert.ToDouble(d["height"]);
                if (w < MinWidth || h < MinHeight) return false;
                Width = w;
                Height = h;
                Left = l;
                Top = t;
                object pl, pt, pw, ph;
                if (d.TryGetValue("physicalLeft", out pl)
                    && d.TryGetValue("physicalTop", out pt)
                    && d.TryGetValue("physicalWidth", out pw)
                    && d.TryGetValue("physicalHeight", out ph))
                {
                    savedLayoutPx = new Native.RECT
                    {
                        Left = Convert.ToInt32(pl),
                        Top = Convert.ToInt32(pt),
                        Right = Convert.ToInt32(pl) + Convert.ToInt32(pw),
                        Bottom = Convert.ToInt32(pt) + Convert.ToInt32(ph)
                    };
                    hasSavedLayoutPx = savedLayoutPx.Right > savedLayoutPx.Left
                        && savedLayoutPx.Bottom > savedLayoutPx.Top;
                    if (hasSavedLayoutPx) savedLayoutPx = ClampPhysicalLayout(savedLayoutPx);
                }
                if (!hasSavedLayoutPx) ClampToScreen();
                return true;
            }
            catch { return false; }
        }

        void SaveLayout()
        {
            try
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["left"] = expanded ? normalRect.X : Left;
                d["top"] = expanded ? normalRect.Y : Top;
                d["width"] = expanded ? normalRect.Width : Width;
                d["height"] = expanded ? normalRect.Height : Height;

                Native.RECT physical = new Native.RECT();
                bool physicalOk = false;
                if (expanded && hasNormalRectPx)
                {
                    physical = normalRectPx;
                    physicalOk = true;
                }
                else
                {
                    IntPtr hwnd = new WindowInteropHelper(this).Handle;
                    physicalOk = hwnd != IntPtr.Zero
                        && Native.GetWindowRectPhysical(hwnd, out physical)
                        && physical.Right > physical.Left && physical.Bottom > physical.Top;
                }
                if (physicalOk)
                {
                    d["physicalLeft"] = physical.Left;
                    d["physicalTop"] = physical.Top;
                    d["physicalWidth"] = physical.Right - physical.Left;
                    d["physicalHeight"] = physical.Bottom - physical.Top;
                    int dpi = 0;
                    try
                    {
                        IntPtr hwnd = new WindowInteropHelper(this).Handle;
                        if (hwnd != IntPtr.Zero) dpi = Native.GetDpiForWindow(hwnd);
                    }
                    catch { }
                    d["dpi"] = dpi > 0 ? dpi : 96;
                    savedLayoutPx = physical;
                    hasSavedLayoutPx = true;
                }
                System.Web.Script.Serialization.JavaScriptSerializer ser = new System.Web.Script.Serialization.JavaScriptSerializer();
                JsonIO.WriteAtomic(layoutPath, ser.Serialize(d));

                // 位置已落盘 → 以后不再自动定位（尊重用户的选择）。
                // 用户拖动面板会走到这里，此后 GeometryRefined 回调不再重定位。
                needPosition = false;
            }
            catch { }
        }

        void ClampToScreen()
        {
            WindowPos.EnsureVisible(this);
        }

        void RefitPanelToScreen()
        {
            if (!expanded) { WindowPos.EnsureVisible(this); return; }
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            Native.MONITORINFO monitor;
            if (hwnd == IntPtr.Zero || !Native.TryGetMonitorInfoForWindow(hwnd, out monitor)) return;
            Native.RECT actual;
            var work = monitor.rcWork;
            if (Native.GetWindowRectPhysical(hwnd, out actual) && actual.Left == work.Left && actual.Top == work.Top
                && actual.Right == work.Right && actual.Bottom == work.Bottom) return;
            TaskbarGeometry.PositionWindow(this, hwnd, work, true);
        }

        void ApplySavedPhysicalLayout()
        {
            try
            {
                if (!hasSavedLayoutPx) return;
                savedLayoutPx = ClampPhysicalLayout(savedLayoutPx);
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                TaskbarGeometry.PositionWindow(this, hwnd, savedLayoutPx, true);
            }
            catch { }
        }

        static Native.RECT ClampPhysicalLayout(Native.RECT rect)
        {
            try
            {
                Native.MONITORINFO info;
                if (!Native.TryGetMonitorInfoForRect(rect, out info)) return rect;
                Native.RECT wa = info.rcWork;
                Rect fit = WindowPos.FitPhysical(new Rect(rect.Left, rect.Top,
                    Math.Max(1, rect.Right - rect.Left), Math.Max(1, rect.Bottom - rect.Top)),
                    new Rect(wa.Left, wa.Top, Math.Max(1, wa.Right - wa.Left), Math.Max(1, wa.Bottom - wa.Top)));
                return new Native.RECT
                {
                    Left = (int)fit.Left, Top = (int)fit.Top, Right = (int)fit.Right, Bottom = (int)fit.Bottom
                };
            }
            catch { return rect; }
        }


        async void Launch(AppItem a)
        {
            if (a == null || string.IsNullOrWhiteSpace(a.Path)) return;
            Ui.Log("Launch: " + a.Name + " path=" + a.Path);
            string launchKey = AppPaths.Normalize(a.Path);
            long launchAt = Stopwatch.GetTimestamp();
            if (pendingEntryLaunches.Contains(launchKey) || launchThrottle.IsBlocked(launchKey, launchAt))
            { ShowLaunchNotice("已发送启动请求：" + (a.Name ?? "应用") + "，请稍候"); return; }
            try
            {
                if (LaunchEntries.IsCustom(a))
                {
                    pendingEntryLaunches.Add(launchKey);
                    using (var custom = await StartupManager.RunSta(delegate { return LaunchEntries.Prepare(a); }))
                    {
                        if (panelClosed) return;
                        Process.Start(custom.Info); launchThrottle.MarkSent(launchKey, Stopwatch.GetTimestamp()); RecordAppUsage(a.Path); HidePanel(); return;
                    }
                }

                // ---- 商店应用：走 explorer.exe shell:AppsFolder\<AUMID> ----
                //
                // 为什么不能直接 Process.Start(shell:AppsFolder\xxx)：
                // UseShellExecute=true 对 shell: 协议的处理不稳定
                // （实测直接启动有时静默失败），而 explorer.exe 明确支持
                // 用 shell 命名空间路径打开应用。
                //
                // 判断依据用 Aumid 字段（去重时已填好），而不是解析 Path 字符串 ——
                // 更可靠，也不依赖路径格式。
                if (AppPaths.IsShellPath(a.Path))
                {
                    string aumid = string.IsNullOrEmpty(a.Aumid)
                        ? AppPaths.ExtractAumid(a.Path)
                        : a.Aumid;

                    if (string.IsNullOrEmpty(aumid))
                    {
                        MessageBox.Show("这个商店应用缺少 AppUserModelID，无法启动。\r\n" + a.Path,
                            AppBrand.Text("四叶草面板"));
                        return;
                    }

                    ProcessStartInfo spsi = new ProcessStartInfo("explorer.exe");
                    spsi.Arguments = AppPaths.ShellAppsPrefix + aumid;
                    spsi.UseShellExecute = true;
                    Process.Start(spsi);

                    launchThrottle.MarkSent(launchKey, Stopwatch.GetTimestamp());
                    RecordAppUsage(a.Path);
                    HidePanel();
                    return;
                }

                string targetPath = (!string.IsNullOrEmpty(a.DefaultEntryPath) && File.Exists(a.DefaultEntryPath))
                    ? a.DefaultEntryPath
                    : a.Path;
                ProcessStartInfo psi = new ProcessStartInfo(targetPath);
                psi.UseShellExecute = true;
                Process.Start(psi);
                launchThrottle.MarkSent(launchKey, Stopwatch.GetTimestamp());
                RecordAppUsage(a.Path);
                HidePanel();
            }
            catch (Exception ex)
            {
                Ui.Log("Launch error: " + ex.Message);
                MessageBox.Show("无法启动 " + a.Name + "\r\n" + ex.Message, AppBrand.Text("四叶草面板"));
            }
            finally { pendingEntryLaunches.Remove(launchKey); }
        }

        void LaunchAsAdmin(AppItem a)
        {
            if (a == null || string.IsNullOrWhiteSpace(a.Path) || AppPaths.IsShellPath(a.Path)) return;
            try
            {
                string targetPath = LaunchEntries.IsCustom(a)
                    ? a.LaunchExecutable
                    : (!string.IsNullOrEmpty(a.DefaultEntryPath) && File.Exists(a.DefaultEntryPath))
                        ? a.DefaultEntryPath
                        : a.Path;
                ProcessStartInfo psi = new ProcessStartInfo(targetPath) { UseShellExecute = true, Verb = "runas" };
                if (LaunchEntries.IsCustom(a))
                {
                    if (!string.IsNullOrEmpty(a.LaunchArguments)) psi.Arguments = a.LaunchArguments;
                    if (!string.IsNullOrEmpty(a.LaunchDirectory)) psi.WorkingDirectory = a.LaunchDirectory;
                }
                Process.Start(psi);
                RecordAppUsage(a.Path);
                HidePanel();
            }
            catch (System.ComponentModel.Win32Exception) { /* 用户取消 UAC */ }
            catch (Exception ex)
            {
                Ui.Log("LaunchAsAdmin error: " + ex.Message);
                MessageBox.Show("无法以管理员身份启动 " + a.Name + "\r\n" + ex.Message, AppBrand.Text("四叶草面板"));
            }
        }

        void LaunchVariant(AppItem owner, AppEntryVariant variant)
        {
            if (owner == null || variant == null || string.IsNullOrWhiteSpace(variant.Path)) return;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(variant.Path);
                psi.UseShellExecute = true;
                Process.Start(psi);
                RecordAppUsage(owner.Path);
                HidePanel();
            }
            catch (Exception ex)
            {
                Ui.Log("LaunchVariant error: " + ex.Message);
                MessageBox.Show("无法启动 " + variant.Name + "\r\n" + ex.Message, AppBrand.Text("四叶草面板"));
            }
        }

        void ShowLaunchNotice(string message)
        {
            try
            {
                UndoBar bar = EnsureGeneralUndoBar();
                if (bar != null) bar.Show(message, null, 1500);
            }
            catch { }
        }


        /// <summary>
        /// 所有应用启动入口共用的记录路径。除写 usage.json 外，还会清除
        /// 「最近常用」的移除标记，让用户下一次真实启动后自然看到它回来。
        /// </summary>
        void RecordAppUsage(string appPath)
        {
            try
            {
                if (string.IsNullOrEmpty(appPath)) return;
                if (usage != null) usage.Record(appPath);

                AppItem app = FindAppByPath(appPath);
                if (app != null && usage != null)
                {
                    app.Usage = usage.GetCount(app.Path);
                    app.LastUsed = usage.GetLast(app.Path);
                    foreach (string alias in app.AliasPaths) { app.Usage += usage.GetCount(alias); app.LastUsed = Math.Max(app.LastUsed, usage.GetLast(alias)); }
                }

                bool settingsChanged = false;
                if (settings != null) lock (settings)
                { if (settings.CommonDismissed != null) settingsChanged = settings.CommonDismissed.Remove(appPath); }
                if (settingsChanged) settings.Save();

                unchecked { usageRevision++; }
                renderedSig = "";
            }
            catch (Exception ex) { Ui.LogError(ex, "记录应用启动"); }
        }
    }
}
