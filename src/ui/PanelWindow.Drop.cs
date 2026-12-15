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
        void OnPanelDragEnter(DragEventArgs e)
        {
            try
            {
                dragOverPanel = true;
                StopDragWatch();          // 已经进来了，不用再轮询

                bool internalDrag = HasInternalDesktopDrag(e);
                e.Effects = ResolveDropEffect(e, internalDrag);

                // 只有「这一页真的会接收」时才点亮 DropHint。
                // 否则在「常用」「全部」页拖文件进来，光标是禁止的、
                // 却有个提示框在说"松开即可放入"—— 自相矛盾。
                bool accepts = e.Effects != DragDropEffects.None;
                SetDropHighlight(!internalDrag && accepts);
                UpdateDeskDragPreview(e, e.Effects);

                e.Handled = true;
                Ui.Log(internalDrag ? "DragEnter（内部拖出，不高亮）" : "DragEnter");
            }
            catch (Exception ex) { Ui.LogError(ex, "DragEnter"); }
        }

        void OnPanelDragOver(DragEventArgs e)
        {
            try
            {
                dragOverPanel = true;

                // DragOver 在拖放期间每几十毫秒触发一次，**每次赋值 e.Effects
                // 都会让系统重画光标**。只在结果真的变了时才写 ——
                // 这是拖放循环里最容易被忽略的一处开销。
                DragDropEffects want = ResolveDropEffect(e, HasInternalDesktopDrag(e));
                if (e.Effects != want) e.Effects = want;

                SetDropHighlight(want != DragDropEffects.None);
                UpdateDeskDragPreview(e, want);
                e.Handled = true;
            }
            catch { }
        }

        bool IsAppDropTab(string tab)
        {
            return tab == "常用" || string.IsNullOrEmpty(tab);
        }

        /// <summary>处理「桌面收纳」与「常用 / 全部」的外部文件拖放。</summary>
        DragDropEffects ResolveDropEffect(DragEventArgs e, bool internalDrag)
        {
            try
            {
                if (internalDrag || !HasFiles(e)) return DragDropEffects.None;
                string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (paths == null || paths.Length == 0) return DragDropEffects.None;

                if (IsAppDropTab(current))
                {
                    if (!ManualAppImport.CanAccept(paths)) return DragDropEffects.None;
                    bool copy = (e.KeyStates & DragDropKeyStates.ControlKey) != 0;
                    bool willMove = ManualAppImport.WillMoveAnyFromDesktop(paths, copy);
                    if (willMove && (e.AllowedEffects & DragDropEffects.Move) != 0) return DragDropEffects.Move;
                    return (e.AllowedEffects & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : DragDropEffects.Link;
                }

                if (!IsDeskTab(current) || DeskTransferPending || DeskLocationUnavailable || DeskStorageReadOnly) return DragDropEffects.None;
                foreach (string path in paths)
                    if (!DeskImporter.IsFromDesktop(path)) return DragDropEffects.None;
                DropCursor.Effect effect = DropCursor.ResolveDesktop(true, DeskTransferPending,
                    (e.KeyStates & DragDropKeyStates.ControlKey) != 0,
                    (e.AllowedEffects & DragDropEffects.Copy) != 0,
                    (e.AllowedEffects & DragDropEffects.Move) != 0);
                return effect == DropCursor.Effect.Move ? DragDropEffects.Move
                    : effect == DropCursor.Effect.Copy ? DragDropEffects.Copy : DragDropEffects.None;
            }
            catch { return DragDropEffects.None; }
        }

        void UpdateDeskDragPreview(DragEventArgs e, DragDropEffects effect)
        {
            if (footerHint == null) return;
            if (effect == DragDropEffects.None) { UpdateContextChrome(); return; }
            string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths == null) return;

            if (IsAppDropTab(current))
            {
                bool copy = (e.KeyStates & DragDropKeyStates.ControlKey) != 0;
                bool willMove = ManualAppImport.WillMoveAnyFromDesktop(paths, copy);
                string appText = willMove
                    ? "收入应用面板 · " + paths.Length + " 项（桌面快捷方式移入托管目录） · Ctrl 保留桌面原图标"
                    : "添加到应用面板 · " + paths.Length + " 项（保留原文件位置）";
                if (footerHint.Text != appText) footerHint.Text = appText;
                return;
            }

            if (!IsDeskTab(current)) return;
            string text = (effect == DragDropEffects.Copy ? "复制到收纳" : "移入收纳")
                + " · " + paths.Length + " 项（支持文件、文件夹与快捷方式） · Ctrl 复制";
            if (footerHint.Text != text) footerHint.Text = text;
        }

        /// <summary>
        /// 拖拽离开。
        ///
        /// ★ 不信任事件本身：拖过子元素边界时系统会派发假的 DragLeave。
        /// 以光标是否真的在窗口矩形内为准 —— 在里面就当没离开。
        /// </summary>
        void OnPanelDragLeave(DragEventArgs e)
        {
            try
            {
                if (IsMouseOverPanel())
                {
                    // 还在面板上，忽略这次 Leave
                    e.Handled = true;
                    return;
                }

                // 内部拖出一旦离开窗口，马上清理自己的拖放状态；
                // 后续由 80ms 轮询等松手，面板不会中途消失。
                if (HasInternalDesktopDrag(e) && !IsMouseOverPanel())
                {
                    dragOverPanel = false;
                    SetDropHighlight(false);
                    StartDragWatch();
                    Ui.Log("DragLeave（内部拖出）");
                    e.Handled = true;
                    return;
                }

                // 左键还按着 → 外部拖入可能只是掠过边界，等松手再说
                if (Native.IsLeftButtonDown())
                {
                    e.Handled = true;
                    return;
                }

                dragOverPanel = false;
                SetDropHighlight(false);
                UpdateContextChrome();
                Ui.Log("DragLeave（真的离开）");
            }
            catch (Exception ex) { Ui.LogError(ex, "DragLeave"); }
        }

        void OnPanelDrop(DragEventArgs e)
        {
            try
            {
                dragOverPanel = false;
                StopDragWatch();
                SetDropHighlight(false);
                UpdateContextChrome();

                if (!HasFiles(e)) { e.Handled = true; return; }

                // 桌面收纳内部拖动由图标画布处理，避免再次导入。
                if (HasInternalDesktopDrag(e))
                {
                    Ui.Log("Drop 忽略：内部拖动（" + current + "）");
                    e.Handled = true;
                    return;
                }

                if (IsAppDropTab(current))
                {
                    string[] appPaths = null;
                    try { appPaths = e.Data.GetData(DataFormats.FileDrop) as string[]; }
                    catch { }
                    if (appPaths != null && appPaths.Length > 0 && ManualAppImport.CanAccept(appPaths))
                    {
                        bool copyApp = (e.KeyStates & DragDropKeyStates.ControlKey) != 0;
                        HandleAppPanelDrop(appPaths, copyApp);
                    }
                    else
                    {
                        ShowToast("应用面板仅支持拖入 .lnk 快捷方式或 .exe 程序");
                    }
                    e.Effects = DragDropEffects.None;
                    e.Handled = true;
                    return;
                }

                // 只在虚拟桌面标签里接收文件收纳
                if (!IsDeskTab(current) || deskView == null)
                {
                    Ui.Log("Drop 忽略：当前不是虚拟桌面标签（" + current + "）");
                    e.Handled = true;
                    return;
                }

                string[] paths = null;
                try { paths = e.Data.GetData(DataFormats.FileDrop) as string[]; }
                catch { }
                if (paths == null || paths.Length == 0) { e.Handled = true; return; }
                foreach (string path in paths)
                {
                    if (DeskImporter.IsFromDesktop(path)) continue;
                    ShowToast("桌面收纳只接收从 Windows 桌面拖入的内容");
                    e.Handled = true;
                    return;
                }
                if (DeskTransferPending || DeskLocationUnavailable || DeskStorageReadOnly) { e.Handled = true; return; }

                EnsureVirtualDesks();
                string dest = virtualDesks == null ? null : virtualDesks.FolderOf(current);
                if (string.IsNullOrEmpty(dest)) { e.Handled = true; return; }

                // 松手坐标（相对 canvas，已是 DIP）
                double dropX = 0, dropY = 0;
                try
                {
                    Point p = e.GetPosition(deskCanvas);
                    dropX = p.X;
                    dropY = p.Y;
                }
                catch { }

                DragDropEffects effect = ResolveDropEffect(e, false);
                if (effect == DragDropEffects.None) { e.Handled = true; return; }
                e.Effects = effect;
                bool copy = effect == DragDropEffects.Copy;
                if (!copy && Array.Exists(paths, DeskStorage.IsOneDrivePath))
                {
                    SetDeskNotice("移动 OneDrive 项目会同步到其他设备。请用「收纳桌面」确认移动，或按住 Ctrl 拖入以保留原文件。");
                    e.Effects = DragDropEffects.None; e.Handled = true; return;
                }
                string dropDesk = current;
                var destinationProblem = DeskDestinationCheck(dest, virtualDesks.VolumeId);
                RunDeskTransfer(copy ? "复制到收纳" : "移入收纳", delegate
                {
                    return DeskImporter.Import(paths, dest, DropSpec.ForManualDesk(),
                        copy ? DeskImporter.ImportMode.Copy : DeskImporter.ImportMode.Move, destinationProblem);
                }, delegate(DeskImporter.Result r)
                {
                Ui.Log("Drop 导入: 成功 " + r.ImportedCount
                    + " / 跳过 " + r.SkippedCount
                    + " / 失败 " + r.Failed.Count);

                if (r.AnyImported)
                {
                    deskView.ReloadAndPlace(dropDesk, r.Imported, dropX, dropY);
                    if (virtualDesks != null) virtualDesks.Save();
                    if (!copy && r.Moved != null && r.Moved.Count > 0)
                    {
                        if (pinnedFilesView != null) pinnedFilesView.RelinkMovedPaths(ToCollectorMoves(r.Moved));
                        bool relinkedEntry = false;
                        foreach (DeskImporter.MoveEntry mv in r.Moved)
                            if (AppEntryGroups.RelinkPath(baseDir, mv.From, mv.To)) relinkedEntry = true;
                        if (relinkedEntry)
                        {
                            CatalogPreloader.Invalidate();
                            RefreshCatalogQuiet();
                        }
                    }
                }

                // 失败才用模态框（少数场景，必须让用户看见）；
                // 被跳过（.exe/.lnk 等）改用底部提示条，非阻塞。
                if (!r.AllOk)
                {
                    string detail = "";
                    for (int i = 0; i < r.Failed.Count && i < 5; i++)
                    {
                        detail += "\r\n  · " + r.Failed[i];
                        if (i < r.Reasons.Count && !string.IsNullOrEmpty(r.Reasons[i]))
                            detail += "（" + r.Reasons[i] + "）";
                    }
                    MessageBox.Show(this,
                        r.Failed.Count + " 个文件未能移入：" + detail,
                        AppBrand.Text("四叶草 · 拖入"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }

                // ---- 被跳过的项：汇总成一句话，非阻塞 ----
                //
                // 这是**行为变化**：以前 .exe/.lnk 静默跳过，用户拖 5 个进来
                // 只出现 3 个会以为程序坏了。现在告知，但不逐个列文件名 ——
                // 拖 20 个快捷方式进来时逐条列会占满整屏。
                ShowDropSkipTip(r);
                SetDeskNotice((copy ? "已复制 " : "已移入 ") + r.ImportedCount + " 项"
                    + (r.SkippedCount > 0 ? "；裸可执行文件请拖到「全部」页" : ""));
                });

                // 核对式搬运由本程序的后台任务完整负责。
                // 不向拖出方返回 Move 承诺，否则它可能在核对完成前自行删除源。
                e.Effects = DragDropEffects.None;
                e.Handled = true;
            }
            catch (Exception ex) { Ui.LogError(ex, "Drop"); }
        }

        async void HandleAppPanelDrop(string[] paths, bool copy)
        {
            if (paths == null || paths.Length == 0 || panelClosed || ErrorLog.ShuttingDown) return;
            try
            {
                ManualAppImport.Result r = await FileOperationLifetime.RunStaAsync("拖入应用面板", delegate
                {
                    return ManualAppImport.Import(baseDir, paths, copy);
                });
                if (panelClosed || ErrorLog.ShuttingDown || r == null) return;

                if (r.AnyAdded)
                {
                    if (pinnedFilesView != null && r.Moved != null && r.Moved.Count > 0)
                        pinnedFilesView.RelinkMovedPaths(ToCollectorMoves(r.Moved));
                    CatalogPreloader.Invalidate();
                    SystemSearch.Invalidate();
                    Pinyin.ClearCache();
                    RefreshCatalogQuiet();
                }

                if (!r.AllOk)
                {
                    string detail = "";
                    for (int i = 0; i < r.Failed.Count && i < 5; i++)
                    {
                        detail += "\r\n  · " + r.Failed[i];
                        if (i < r.Reasons.Count && !string.IsNullOrEmpty(r.Reasons[i]))
                            detail += "（" + r.Reasons[i] + "）";
                    }
                    MessageBox.Show(this,
                        r.Failed.Count + " 项未能添加到应用面板：" + detail,
                        AppBrand.Text("四叶草 · 添加应用"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }

                if (r.AnyAdded)
                {
                    string msg = r.MovedFromDesktopCount > 0
                        ? "已收入应用面板 " + r.AddedCount + " 项（已清理桌面快捷方式 " + r.MovedFromDesktopCount + " 个）"
                        : "已添加到应用面板 " + r.AddedCount + " 项";
                    if (r.SkippedCount > 0) msg += "，跳过 " + r.SkippedCount + " 个非应用项";
                    ShowToast(msg);
                }
                else if (r.SkippedCount > 0)
                {
                    ShowToast("未添加应用：仅支持 .lnk 快捷方式与 .exe 程序");
                }
            }
            catch (Exception ex) { Ui.LogError(ex, "拖入应用面板"); }
        }

        /// <summary>
        /// 拖入「长期分类」或分类标签时：如果包含来自 Windows 桌面的项目且未按 Ctrl，
        /// 先核对式移入当前收纳目录（清理桌面），再把新路径自动归入目标分类。
        /// </summary>
        bool HandlePinnedDesktopDrop(string[] paths, string targetCategory, bool copy)
        {
            if (copy || paths == null || paths.Length == 0) return false;
            if (DeskTransferPending || DeskLocationUnavailable || DeskStorageReadOnly) return false;

            List<string> desktopPaths = new List<string>();
            List<string> otherPaths = new List<string>();
            foreach (string p in paths)
            {
                if (string.IsNullOrWhiteSpace(p) || (!File.Exists(p) && !Directory.Exists(p))) continue;
                if (DeskImporter.IsFromDesktop(p)) desktopPaths.Add(p);
                else otherPaths.Add(p);
            }
            if (desktopPaths.Count == 0) return false;
            if (desktopPaths.Exists(DeskStorage.IsOneDrivePath))
            {
                SetDeskNotice("移动 OneDrive 项目会同步到其他设备。请按住 Ctrl 拖入以保留原文件，或用「收纳桌面」确认移动。");
                return true;
            }

            EnsureVirtualDesks();
            string dropDesk = IsDeskTab(current) ? current : VirtualDesktopCategory;
            string dest = virtualDesks == null ? null : virtualDesks.FolderOf(dropDesk);
            if (string.IsNullOrEmpty(dest)) return false;

            var destinationProblem = DeskDestinationCheck(dest, virtualDesks.VolumeId);
            RunDeskTransfer("移入收纳并归类", delegate
            {
                return DeskImporter.Import(desktopPaths, dest, DropSpec.ForManualDesk(),
                    DeskImporter.ImportMode.Move, destinationProblem);
            }, delegate(DeskImporter.Result r)
            {
                List<string> toPin = new List<string>(otherPaths);
                bool relinkedEntry = false;
                if (r != null && r.Moved != null)
                {
                    foreach (DeskImporter.MoveEntry mv in r.Moved)
                    {
                        if (!string.IsNullOrWhiteSpace(mv.To)) toPin.Add(mv.To);
                        if (AppEntryGroups.RelinkPath(baseDir, mv.From, mv.To)) relinkedEntry = true;
                    }
                }
                if (r != null && r.AnyImported && deskView != null)
                {
                    deskView.Load(dropDesk);
                    if (virtualDesks != null) virtualDesks.Save();
                }
                if (relinkedEntry)
                {
                    CatalogPreloader.Invalidate();
                    RefreshCatalogQuiet();
                }
                if (toPin.Count > 0 && pinnedFilesView != null)
                {
                    pinnedFilesView.PinExternal(toPin, targetCategory);
                }
                if (r != null && r.AnyImported)
                {
                    string catName = string.IsNullOrEmpty(targetCategory) ? "常用文件" : targetCategory;
                    SetDeskNotice("已移出桌面并归类到「" + catName + "」：" + r.ImportedCount + " 项"
                        + (r.SkippedCount > 0 ? "；裸可执行文件请拖到「全部」页" : ""));
                }
                if (r != null && r.SkippedCount > 0) ShowDropSkipTip(r);
                UpdateDeskFooter();
            });
            return true;
        }

        static List<DeskCollector.MoveEntry> ToCollectorMoves(List<DeskImporter.MoveEntry> moved)
        {
            List<DeskCollector.MoveEntry> list = new List<DeskCollector.MoveEntry>();
            if (moved == null) return list;
            foreach (DeskImporter.MoveEntry mv in moved)
                if (mv != null) list.Add(new DeskCollector.MoveEntry { From = mv.From, To = mv.To });
            return list;
        }

        /// <summary>
        /// 弹一条底部提示（非阻塞，5 秒自动消失）。没有拒绝项时什么都不做。
        ///
        /// 文案由调用方用 `DropSpec.BuildSummary` 生成，这里只负责显示。
        /// </summary>
        void ShowToast(string text)
        {
            try
            {
                if (string.IsNullOrEmpty(text)) return;

                // 宿主：跨标签的 toastHost（「桌面文件」页也看得见）
                if (dropTipBar == null && toastHost != null)
                {
                    dropTipBar = new UndoBar(toastHost);
                    dropTipBar.OnFocusBack = delegate
                    {
                        try { if (deskCanvas != null) deskCanvas.Focus(); } catch { }
                    };
                    // 提示条消失后把容器命中关回去，别挡住底下的按钮
                    dropTipBar.OnVisibilityChanged = delegate(bool on)
                    {
                        try
                        {
                            if (toastHost == null) return;
                            bool otherVisible = undoBarForDesktop != null && undoBarForDesktop.IsVisible;
                            toastHost.IsHitTestVisible = on || otherVisible;
                        }
                        catch { }
                    };
                }
                if (dropTipBar == null) return;

                dropTipBar.Show(text, null);
                Ui.Log("提示: " + text);
            }
            catch (Exception ex) { Ui.LogError(ex, "显示提示条"); }
        }

        /// <summary>
        /// 把「被跳过的项」汇总成一条底部提示（不抢焦点，时长沿用 UndoBar 的 5 秒）。
        ///
        /// 没有任何跳过项时不显示 —— 全部成功不该弹一句「跳过 0 个」。
        /// 文案由 `DropSpec.BuildSummary` 生成（纯函数，可单测），这里只负责显示。
        /// </summary>
        void ShowDropSkipTip(DeskImporter.Result r)
        {
            try
            {
                if (r == null || r.SkippedReasons == null || r.SkippedReasons.Count == 0) return;

                // 还原成 DropSpec.Rejected 列表（BuildSummary 的入参类型）
                List<DropSpec.Rejected> rejected = new List<DropSpec.Rejected>();
                for (int i = 0; i < r.SkippedReasons.Count; i++)
                {
                    DropSpec.Rejected one = new DropSpec.Rejected();
                    one.Reason = r.SkippedReasons[i];
                    one.Name = i < r.Skipped.Count ? r.Skipped[i] : "";
                    one.Ext = i < r.SkippedExts.Count ? r.SkippedExts[i] : "";
                    rejected.Add(one);
                }

                string text = DropSpec.BuildSummary(r.ImportedCount, rejected);
                ShowToast(text);
            }
            catch (Exception ex) { Ui.LogError(ex, "显示拖入提示"); }
        }

        static bool HasInternalDesktopDrag(DragEventArgs e)
        {
            try
            {
                return e.Data != null
                    && e.Data.GetDataPresent(DesktopDragGesture.InternalDataFormat);
            }
            catch { return false; }
        }

        static bool HasFiles(DragEventArgs e)
        {
            try
            {
                return e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop);
            }
            catch { return false; }
        }

        void SetDropHighlight(bool on)
        {
            if (deskDropHint != null && deskDropHint.Visible) deskDropHint.SetActive(on);
        }

        /// <summary>
        /// 按「当前桌面有几项」决定空状态提示层的显隐。
        ///
        /// 有内容 → 隐藏（不然会盖在图标上）；0 项 → 显示。
        /// 只在「桌面文件」页有意义，切走时由 RenderDeskTab 的显隐逻辑一并处理。
        /// </summary>
        void UpdateDeskDropHint(int itemCount)
        {
            try
            {
                if (deskDropHint == null) return;

                bool empty = itemCount <= 0;
                deskDropHint.SetVisible(empty && !DeskLocationUnavailable);

                // 隐藏时 SetVisible 内部已经清掉高亮态；
                // 显示时如果正拖着文件进来，要立刻是高亮态。
                if (empty && dragOverPanel)
                    deskDropHint.SetActive(true);
            }
            catch (Exception ex) { Ui.LogError(ex, "更新放置提示"); }
        }
        bool IsMouseOverPanel()
        {
            try
            {
                Native.POINT p;
                if (!Native.GetCursorPos(out p)) return false;

                Native.RECT r;
                IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (!Native.GetWindowRectPhysical(hwnd, out r)) return false;

                return p.X >= r.Left && p.X <= r.Right
                    && p.Y >= r.Top && p.Y <= r.Bottom;
            }
            catch { return false; }
        }

    }
}
