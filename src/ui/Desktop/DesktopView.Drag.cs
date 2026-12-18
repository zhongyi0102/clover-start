using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>
    /// 虚拟桌面的图标视图：大图标 + 名称、**自由摆放**、框选、多选。
    ///
    /// ── 为什么用 Canvas 而不是 WrapPanel ──
    ///
    /// 桌面图标的本质是「每个图标有独立坐标」，WrapPanel 会自动排列，
    /// 和「拖到哪停在哪」根本冲突。Canvas 天然支持绝对定位。
    ///
    /// ── 坐标存哪 ──
    ///
    /// `VirtualDesks` 里按「文件名 → (x,y)」。本控件只管画和改，
    /// 写盘由调用方（PanelWindow）在拖动结束/整理后统一 Save。
    ///
    /// ── 交互 ──
    ///
    ///   · 拖动图标   自由移动，松手写坐标
    ///   · 框选       空白处按下拖动出选框
    ///   · Ctrl 点选  切换单项
    ///   · Shift 连选 按列表顺序范围选择
    ///   · Ctrl+A     全选当前可见项
    ///   · 双击       打开
    ///   · 右键       空白 / 图标 两套菜单
    ///
    /// ── 已知边界 ──
    ///
    /// 面板内部拖动只改布局；离开窗口才交给系统拖放。
    /// Ctrl+Z 只撤销摆放，不撤销系统或跨目录文件移动。
    /// </summary>
    partial class DesktopView
    {
        void HookInput()
        {
            try
            {
                canvas.Focusable = true;
                // 空白处：框选 / 清空选择
                canvas.MouseLeftButtonDown += OnCanvasDown;
                canvas.MouseMove += OnCanvasMove;
                canvas.MouseLeftButtonUp += OnCanvasUp;
                canvas.LostMouseCapture += OnCaptureLost;

                canvas.MouseRightButtonUp += OnCanvasRightUp;

                canvas.PreviewKeyDown += OnKey;
            }
            catch (Exception ex) { Ui.LogError(ex, "挂接桌面视图输入"); }
        }

        void OnCaptureLost(object sender, MouseEventArgs e)
        {
            if (canvas.IsMouseCaptured) return;
            if (dragging && !dragOutStarted) { ClearDragPreview(); ResetDragState(); }
            if (bandSelecting) { bandSelecting = false; HideBand(); }
        }

        void OnCanvasDown(object s, MouseButtonEventArgs e)
        {
            try
            {
                if (TransferPending) { e.Handled = true; return; }
                Item hit = HitItem(e.GetPosition(canvas));

                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                bool ctrl2 = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

                // 上一次按下之后有没有真的拖动过。
                //
                // 这是防「拖动被误判成双击」的关键：用户拖图标时经常
                // 「按下 → 停顿 → 再拖」，两次按下若在系统双击时间内
                // （默认 500ms），WPF 会报 ClickCount=2。
                // 传 true 告诉判定函数「上一次已经在拖了，这次不是双击」。
                bool prevDragMoved = dragging && dragMoved;

                // 三条路径的统一判定（core 纯函数，可单测）：
                //   空白处 → 框选 / 图标双击 → 打开 / 其余 → 拖动准备
                DeskClickAction.Action act = DeskClickAction.Resolve(
                    hit != null, e.ClickCount, shift, ctrl2, prevDragMoved);

                if (act == DeskClickAction.Action.BandSelect)
                {
                    // 空白处 → 开始框选（先清空选择，除非按着 Ctrl）
                    if (!ctrl2) ClearSelection();

                    bandSelecting = true;
                    bandStart = e.GetPosition(canvas);
                    ShowBand(bandStart, bandStart);
                    canvas.CaptureMouse();
                    e.Handled = true;
                    return;
                }

                // ---- 双击打开 ----
                //
                // 类注释里一直写着「双击 打开」，但此前**从未实现**：
                // OnCanvasUp 的单击分支只保留选择、不执行动作，
                // OpenItem 也只挂在右键菜单上。所以双击 html/图片/文档
                // 全都没反应，只能右键 →「打开」。
                //
                // 用 ClickCount == 2 而不是自己记两次点击的时间差：
                // WPF 已按系统双击间隔（GetDoubleClickTime）算好了。
                if (act == DeskClickAction.Action.Open)
                {
                    // 双击时不再进入拖动流程 —— 否则第二次按下会捕获鼠标、
                    // 抬起时又走一遍 OnCanvasUp，选择状态被重算一次。
                    try { canvas.ReleaseMouseCapture(); } catch { }
                    ResetDragState();
                    OpenItem(hit);
                    e.Handled = true;
                    return;
                }

                // ---- 拖动准备 ----
                //
                // ★ 这里必须先 ResetDragState()：上一次按下可能因为
                //   「拖动被误判成双击」提前 return 过，dragging 等标志
                //   还残留着旧值。不清掉会让这次拖动的 dragStart /
                //   dragOrigins 混进上一次的数据，表现为「图标跳到别处」。
                ResetDragState();

                if (shift) SelectRange(hit);
                else if (ctrl2) ToggleSelect(hit);
                else if (!hit.IsSelected) SelectOnly(hit);
                else { currentItem = rangeAnchor = hit; deferredSelectOnly = true; }

                dragging = true;
                dragMoved = false;
                dragOutStarted = false;
                dragPreviewDx = 0;
                dragPreviewDy = 0;
                dragPressTime = DateTime.Now;
                dragAnchor = hit;
                dragStart = e.GetPosition(canvas);
                dragOrigins.Clear();

                foreach (Item it in items)
                {
                    if (it.IsSelected) dragOrigins[it.Name] = new Point(it.X, it.Y);
                }

                canvas.CaptureMouse();
                e.Handled = true;
            }
            catch (Exception ex) { Ui.LogError(ex, "桌面按下"); }
        }

        void OnCanvasMove(object s, MouseEventArgs e)
        {
            try
            {
                if (bandSelecting)
                {
                    ShowBand(bandStart, e.GetPosition(canvas));
                    return;
                }

                if (!dragging) return;

                Point p = e.GetPosition(canvas);
                double dx = p.X - dragStart.X;
                double dy = p.Y - dragStart.Y;

                double minDx = SystemParameters.MinimumHorizontalDragDistance;
                double minDy = SystemParameters.MinimumVerticalDragDistance;
                if (!dragMoved && (Math.Abs(dx) >= minDx || Math.Abs(dy) >= minDy))
                    dragMoved = true;
                if (!dragMoved) return;

                // ---- 面板内自由摆放 → 拖出 ----
                //
                // ★ 判据是「指针真的离开面板窗口」，不是「离开原格子」。
                //
                // 旧实现（B 方案）用「离开按下时的格子超过半格」，
                // 结果面板内根本没法自由摆放：想挪图标到旁边，一动就被
                // 系统拖放接管，用户感知就是"拖不动"。
                //
                // 现在的行为与 Windows 桌面一致：
                //   · 面板内拖动 → 自由摆放（图标跟指针走，松手停在新位置）
                //   · 拖到面板外 → 转系统拖放（拖到桌面 / 资源管理器）
                bool leftWindow = HasPointerLeftWindow();

                if (!dragOutStarted && leftWindow)
                {
                    dragOutStarted = true;

                    // 保留当前预览偏移，让图标停在当前位置；系统拖放结束后再恢复。
                    dragPreviewDx = dx;
                    dragPreviewDy = dy;
                    ApplyDragPreview(dx, dy);
                    SetDraggedOpacity(0.55);

                    try { canvas.ReleaseMouseCapture(); } catch { }
                    BeginDragOut();

                    SetDraggedOpacity(1.0);
                    ClearDragPreview();
                    ResetDragState();
                    return;
                }
                // 面板内部仍是自由摆放，但只更新 RenderTransform：
                // 它在布局之后由合成层处理，不会像 Canvas.SetLeft/Top 一样每帧重排。
                dragPreviewDx = dx;
                dragPreviewDy = dy;
                ApplyDragPreview(dx, dy);
            }
            catch (Exception ex) { Ui.LogError(ex, "桌面拖动"); }
        }

        /// <summary>
        /// 指针是否已离开面板窗口（屏幕坐标）。
        ///
        /// 用 `GetCursorPos` 而不是 `e.GetPosition(canvas)`：后者在指针离开
        /// 画布后仍会给出相对坐标（可能超出边界），但拿不到窗口真实边界。
        /// 屏幕坐标 + 窗口矩形是最直接的判据。
        /// </summary>
        bool HasPointerLeftWindow()
        {
            try
            {
                if (owner == null) return false;

                Native.POINT p;
                if (!Native.GetCursorPos(out p)) return false;

                IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
                if (hwnd == IntPtr.Zero) return false;

                Native.RECT r;
                if (!Native.GetWindowRectPhysical(hwnd, out r)) return false;

                return DesktopDragGesture.HasLeftWindow(
                    p.X, p.Y, r.Left, r.Top, r.Right, r.Bottom);
            }
            catch { return false; }
        }

        /// <summary>只更新合成层位移，不触发布局重排。</summary>
        void ApplyDragPreview(double dx, double dy)
        {
            try
            {
                foreach (Item it in items)
                {
                    if (!it.IsSelected || it.DragTransform == null) continue;
                    it.DragTransform.X = dx;
                    it.DragTransform.Y = dy;
                }
            }
            catch { }
        }

        /// <summary>系统拖放期间淡化原位图标，表示它正在被拖走。</summary>
        void SetDraggedOpacity(double opacity)
        {
            try
            {
                foreach (Item it in items)
                {
                    if (!it.IsSelected || it.Host == null) continue;
                    it.Host.Opacity = opacity;
                }
            }
            catch { }
        }

        /// <summary>清除所有选中图标的合成层拖动预览。</summary>
        void ClearDragPreview()
        {
            try
            {
                foreach (Item it in items)
                {
                    if (it.DragTransform == null) continue;
                    it.DragTransform.X = 0;
                    it.DragTransform.Y = 0;
                }
            }
            catch { }
        }

        /// <summary>结束一次拖动，防止 DoDragDrop 返回后 MouseUp 再提交旧坐标。</summary>
        void ResetDragState()
        {
            dragging = false;
            dragMoved = false;
            dragOutStarted = false;
            dragPreviewDx = 0;
            dragPreviewDy = 0;
            dragAnchor = null;
            deferredSelectOnly = false;
            dragOrigins.Clear();
        }

        /// <summary>
        /// 发起系统拖拽（拖出面板）。
        ///
        /// ── 铁律：本方法绝不删除任何源文件 ──
        ///
        /// 早期版本在拖完后"补删源文件"，理由是 DoDragDrop 返回 Copy 时
        /// 认为对方只做了复制。实测发现：桌面根本没接收文件，
        /// 而源文件被我们删掉了 —— 用户文件凭空消失。
        ///
        /// 现在的策略：
        ///   · 给 DataObject 加 Preferred DropEffect = Move，让系统执行移动
        ///   · 拖完只核对源文件还在不在：
        ///       还在   → 保留图标，什么都不做
        ///       不在了 → 对方真的移走了，移除图标
        ///   · 桌面拒收时兜底是右键「放回桌面」，不在这里补救
        /// </summary>
        void BeginDragOut()
        {
            try
            {
                if (TransferPending || !CheckCurrentStorage()) return;
                List<string> paths = new List<string>();
                List<string> names = new List<string>();
                List<long> sizes = new List<long>();
                foreach (Item it in items)
                {
                    if (!it.IsSelected || it.Host.Visibility != Visibility.Visible) continue;
                    if (!File.Exists(it.FullPath) && !Directory.Exists(it.FullPath)) continue;
                    if (DeskStorage.SourceIssue(File.GetAttributes(it.FullPath)) != null) continue;
                    paths.Add(it.FullPath);
                    names.Add(it.Name);
                    try { sizes.Add(it.IsFolder ? -1 : new FileInfo(it.FullPath).Length); }
                    catch { sizes.Add(-2); }
                }

                if (paths.Count == 0) return;

                DataObject data = new DataObject();
                data.SetData(DataFormats.FileDrop, paths.ToArray());
                data.SetData(DesktopDragGesture.InternalDataFormat, "1");

                // 告诉目标"这是移动"：桌面和资源管理器读到 Preferred DropEffect
                // 会自己执行移动。缺了这一项，系统不知道该复制还是移动。
                try
                {
                    System.IO.MemoryStream ms = new System.IO.MemoryStream();
                    System.IO.BinaryWriter bw = new System.IO.BinaryWriter(ms);
                    bw.Write((int)DragDropEffects.Move);
                    bw.Flush();
                    data.SetData("Preferred DropEffect", ms);
                }
                catch (Exception ex) { Ui.Log("设置 Preferred DropEffect 失败: " + ex.Message); }

                // DoDragDrop 返回后光标仍停在目标上。
                //
                // ★ 一次调用同时拿句柄和类型：原来这里是 RootWindowAtCursor()
                //   + KindAtCursor() 两次，每次都 GetCursorPos + WindowFromPoint，
                //   而这段正好在用户松手那一刻执行 —— 是拖出「松手后一顿」的
                //   来源之一。
                Ui.Log("拖出开始: 文件数=" + paths.Count + "（半格/0.3秒触发）");

                DragDropEffects eff = DragDrop.DoDragDrop(canvas, data,
                    DragDropEffects.Copy | DragDropEffects.Move);

                IntPtr targetHwnd;
                DropTarget.Kind kind = DropTarget.ResolveAtCursor(out targetHwnd);
                string targetDir = DropTargetPath.Resolve(kind, targetHwnd);

                // ---- 只核对，绝不删源 ----
                //
                // ★ 日志按批写一条，不再「每拖一个文件写一行」：
                //   Ui.Log 是 File.AppendAllText，每行都开关一次文件句柄。
                //   拖 20 个文件就是 20 次开关，松手瞬间明显卡顿。
                int goneCount = 0;
                List<string> goneNames = new List<string>();
                int unverified = 0;

                for (int i = 0; i < paths.Count; i++)
                {
                    string path = paths[i];
                    string name = names[i];

                    bool stillThere = false;
                    try { stillThere = File.Exists(path) || Directory.Exists(path); }
                    catch { }

                    if (stillThere) continue;   // 源还在 → 保留图标，不必逐条记日志

                    string targetPath = string.IsNullOrEmpty(targetDir)
                        ? "" : Path.Combine(targetDir, name);
                    bool targetVerified = VerifyMovedTarget(targetPath, sizes[i]);

                    desks.RemovePos(deskName, name);
                    goneCount++;
                    goneNames.Add(name);
                    if (!targetVerified) unverified++;
                }

                // 一条日志说明整批结果
                Ui.Log("拖出结束: effects=" + eff + " 落点=" + kind
                    + " 移走=" + goneCount + "/" + paths.Count
                    + " 保留=" + (paths.Count - goneCount)
                    + (unverified > 0 ? " 目标未核对=" + unverified : "")
                    + (string.IsNullOrEmpty(targetDir) ? " 目标路径未知" : " 目标目录=" + targetDir));

                if (goneCount > 0)
                {
                    if (OnLayoutChanged != null) { try { OnLayoutChanged(); } catch { } }

                    // ★ 增量移除，不做全量 Load()。
                    //
                    //   Load() 会 canvas.Children.Clear() 再重建所有图标
                    //   （每个图标都要取一次图标、做一次文本布局），
                    //   拖走 1 个文件却重建 20 个 —— 松手后那一顿就是它。
                    //   这里只把真正移走的图标从画布上摘掉。
                    RemoveGoneTiles(goneNames);

                    // 提示层要跟着「还有没有内容」更新，但不重建图标
                    if (OnItemCountChanged != null)
                    {
                        try { OnItemCountChanged(items.Count + unavailableEntries); } catch { }
                    }
                }
            }
            catch (Exception ex) { Ui.LogError(ex, "拖出面板"); }
        }

        /// <summary>
        /// 把已经移走的图标从画布上摘掉（增量，不重建其它图标）。
        ///
        /// 为什么单独一个方法：`Load()` 的重建代价与图标数量成正比，
        /// 而拖出通常只涉及 1~3 个 —— 增量移除是 O(k) 而不是 O(n)。
        /// </summary>
        void RemoveGoneTiles(List<string> goneNames)
        {
            try
            {
                if (goneNames == null || goneNames.Count == 0) return;

                HashSet<string> gone = new HashSet<string>(
                    goneNames, StringComparer.OrdinalIgnoreCase);

                List<Item> keep = new List<Item>();
                foreach (Item it in items)
                {
                    if (!gone.Contains(it.Name))
                    {
                        keep.Add(it);
                        continue;
                    }

                    // 从画布摘掉
                    try { if (it.Host != null) canvas.Children.Remove(it.Host); }
                    catch { }
                }

                items.Clear();
                items.AddRange(keep);

                // 选择集也要同步（否则后续操作会引用已消失的项）
                foreach (string n in goneNames)
                {
                    try { selected.Remove(n); } catch { }
                }
                UpdateCanvasExtent();
                if (OnSelectionChanged != null) OnSelectionChanged();
            }
            catch (Exception ex) { Ui.LogError(ex, "移除已拖出的图标"); }
        }
        /// <summary>
        /// 核对系统拖放后的目标：文件存在且大小一致；文件夹存在。
        /// expectedSize = -1 表示文件夹；-2 表示源大小读取失败，此时不宣称已核对。
        /// </summary>
        static bool VerifyMovedTarget(string targetPath, long expectedSize)
        {
            try
            {
                if (string.IsNullOrEmpty(targetPath)) return false;
                if (expectedSize == -1) return Directory.Exists(targetPath);
                if (expectedSize < 0) return false;
                return File.Exists(targetPath) && new FileInfo(targetPath).Length == expectedSize;
            }
            catch { return false; }
        }

        void OnCanvasUp(object s, MouseButtonEventArgs e)
        {
            try
            {
                if (bandSelecting)
                {
                    bandSelecting = false;
                    try { canvas.ReleaseMouseCapture(); } catch { }
                    ApplyBandSelection(bandStart, e.GetPosition(canvas));
                    HideBand();
                    e.Handled = true;
                    return;
                }

                if (dragging)
                {
                    dragging = false;
                    try { canvas.ReleaseMouseCapture(); } catch { }

                    if (dragMoved && !dragOutStarted)
                    {
                        layoutUndo = new Dictionary<string, Point>(dragOrigins, StringComparer.OrdinalIgnoreCase);
                        double safeDx = dragPreviewDx, safeDy = dragPreviewDy;
                        foreach (Point point in dragOrigins.Values)
                        {
                            safeDx = Math.Max(safeDx, -point.X);
                            safeDy = Math.Max(safeDy, -point.Y);
                        }
                        // RenderTransform 只负责预览；松手时一次性写入真实 Canvas 坐标。
                        foreach (Item it in items)
                        {
                            if (!it.IsSelected) continue;

                            Point origin;
                            if (!dragOrigins.TryGetValue(it.Name, out origin)) continue;

                            it.X = origin.X + safeDx;
                            it.Y = origin.Y + safeDy;
                            if (it.Host != null)
                            {
                                Canvas.SetLeft(it.Host, it.X);
                                Canvas.SetTop(it.Host, it.Y);
                            }
                            desks.SetPos(deskName, it.Name, it.X, it.Y);
                        }
                        UpdateCanvasExtent();
                        if (OnLayoutChanged != null) { try { OnLayoutChanged(); } catch { } }
                    }
                    else if (dragAnchor != null && !dragMoved)
                    {
                        if (deferredSelectOnly) SelectOnly(dragAnchor);
                        // 单击（没拖动）—— 保留选择，不执行额外动作。
                        //
                        // 双击由 WPF 的 MouseLeftButtonDown 的 ClickCount==2
                        // 单独处理（见 OnCanvasDown），不走这里 ——
                        // 否则"第二次按下→抬起"会被当成又一次单击。
                    }

                    ClearDragPreview();
                    ResetDragState();
                    e.Handled = true;
                }
            }
            catch (Exception ex) { Ui.LogError(ex, "桌面松手"); }
        }

        void OnCanvasRightUp(object s, MouseButtonEventArgs e)
        {
            try
            {
                if (TransferPending) { e.Handled = true; return; }
                Item hit = HitItem(e.GetPosition(canvas));

                if (hit != null)
                {
                    if (!hit.IsSelected) SelectOnly(hit);
                    ShowItemMenu(hit);
                }
                else
                {
                    ShowBlankMenu();
                }
                e.Handled = true;
            }
            catch (Exception ex) { Ui.LogError(ex, "桌面右键"); }
        }

    }
}
