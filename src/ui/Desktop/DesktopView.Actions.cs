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
        void ShowBlankMenu(bool keyboard = false)
        {
            if (TransferPending) return;
            try
            {
                InvalidateItemMenu();
                int ticket = itemMenuGeneration;
                Func<bool> valid = delegate { return ticket == itemMenuGeneration && !disposed; };
                ContextMenu cm = new ContextMenu();
                MenuItem undo = new MenuItem { Header = "撤销最近摆放", IsEnabled = layoutUndo != null };
                undo.Click += delegate { if (valid()) UndoLayout(); };
                cm.Items.Add(undo);

                MenuItem refresh = new MenuItem();
                refresh.Header = "刷新";
                refresh.Click += delegate { if (valid()) Load(deskName); };
                cm.Items.Add(refresh);

                MenuItem newFolder = new MenuItem();
                newFolder.Header = "新建文件夹";
                newFolder.Click += delegate { if (valid()) CreateNew(true); };
                cm.Items.Add(newFolder);

                MenuItem newText = new MenuItem();
                newText.Header = "新建文本文档";
                newText.Click += delegate { if (valid()) CreateNew(false); };
                cm.Items.Add(newText);

                MenuItem arrange = new MenuItem();
                arrange.Header = "自动排列图标";
                arrange.Click += delegate { if (valid()) ArrangeAll(); };
                cm.Items.Add(arrange);

                cm.PlacementTarget = canvas;
                menuOpen = true;
                cm.Closed += delegate { menuOpen = false; if (keyboard && canvas.IsVisible && valid()) canvas.Focus(); };
                cm.Placement = keyboard ? System.Windows.Controls.Primitives.PlacementMode.Bottom
                    : System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                activeItemMenu = cm;
                cm.IsOpen = true;
            }
            catch (Exception ex) { Ui.LogError(ex, "桌面空白菜单"); }
        }

        ContextMenu activeItemMenu;
        int itemMenuGeneration;

        bool IsVisibleItem(Item item)
        {
            return item != null && items.Contains(item) && item.Host != null
                && item.Host.Visibility == Visibility.Visible;
        }

        internal void InvalidateItemMenu()
        {
            unchecked { itemMenuGeneration++; }
            ContextMenu previous = activeItemMenu;
            activeItemMenu = null;
            menuOpen = false;
            if (previous != null) previous.IsOpen = false;
        }

        bool IsMenuTargetCurrent(int ticket, Item item, HashSet<string> selection)
        {
            if (ticket != itemMenuGeneration || disposed || !IsVisibleItem(item)
                || !selected.SetEquals(selection)) return false;
            if (!File.Exists(item.FullPath) && !Directory.Exists(item.FullPath)) return false;
            foreach (Item target in items)
                if (selection.Contains(target.Name) && !File.Exists(target.FullPath)
                    && !Directory.Exists(target.FullPath)) return false;
            return true;
        }

        void ShowItemMenu(Item it, bool keyboard = false)
        {
            try
            {
                if (!IsVisibleItem(it)) return;
                InvalidateItemMenu();
                currentItem = it;
                int ticket = itemMenuGeneration;
                HashSet<string> selection = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
                Func<bool> valid = delegate { return IsMenuTargetCurrent(ticket, it, selection); };

                ContextMenu cm = new ContextMenu();

                MenuItem open = new MenuItem();
                open.Header = "打开";
                open.Click += delegate { if (valid()) OpenItem(it); };
                cm.Items.Add(open);

                MenuItem reveal = new MenuItem();
                reveal.Header = "打开所在位置";
                reveal.Click += delegate { if (valid()) RevealItem(it); };
                cm.Items.Add(reveal);

                cm.Items.Add(new Separator());

                MenuItem rename = new MenuItem();
                rename.Header = "重命名";
                rename.Click += delegate { if (valid()) RenameItem(it); };
                cm.Items.Add(rename);

                MenuItem back = new MenuItem();
                back.Header = "放回桌面（" + SelectedPaths().Count + " 项）";
                back.Click += delegate { if (valid() && owner != null) owner.PutBackSelectedDesktopItems(); };
                cm.Items.Add(back);

                if (owner != null)
                {
                    List<string> categories = owner.PinnedFileCategories();
                    if (categories != null && categories.Count > 0)
                    {
                        MenuItem pinTo = new MenuItem { Header = "固定到长期分类" };
                        foreach (string cat in categories)
                        {
                            string target = cat;
                            MenuItem sub = new MenuItem { Header = target };
                            sub.Click += delegate
                            {
                                if (valid()) owner.PinDesktopItemsToCategory(SelectedPaths(), target);
                            };
                            pinTo.Items.Add(sub);
                        }
                        cm.Items.Add(pinTo);
                    }

                    if (!Directory.Exists(it.FullPath))
                    {
                        string ext = DeskRuleQuickBuilder.NormalizeExtension(it.FullPath);
                        if (!string.IsNullOrEmpty(ext) && !DeskRuleQuickBuilder.IsBlockedExtension(ext))
                        {
                            MenuItem ruleItem = new MenuItem { Header = "按扩展名沉淀归类规则（" + ext + "）" };
                            ruleItem.Click += delegate
                            {
                                if (valid()) owner.QuickCreateOrganizeRuleForFile(it.FullPath);
                            };
                            cm.Items.Add(ruleItem);
                        }
                    }
                }

                MenuItem del = new MenuItem();
                del.Header = "移到回收站";
                del.Click += delegate { if (valid()) DeleteSelected(); };
                cm.Items.Add(del);

                cm.Items.Add(new Separator());

                MenuItem props = new MenuItem();
                props.Header = "属性";
                props.Click += delegate { if (valid()) ShowProperties(it); };
                cm.Items.Add(props);

                cm.PlacementTarget = it.Host;
                menuOpen = true;
                cm.Closed += delegate { menuOpen = false; if (keyboard && canvas.IsVisible && valid()) canvas.Focus(); };
                cm.Placement = keyboard ? System.Windows.Controls.Primitives.PlacementMode.Bottom
                    : System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                activeItemMenu = cm;
                cm.IsOpen = true;
            }
            catch (Exception ex) { Ui.LogError(ex, "桌面图标菜单"); }
        }

        // ========== 操作（第 1 步：基础文件操作） ==========

        void OpenItem(Item it)
        {
            try
            {
                if (it == null) return;
                if (!File.Exists(it.FullPath) && !Directory.Exists(it.FullPath)) return;

                // ★ 用 UseShellExecute=true 走 Shell 的默认动词，**不要**用
                //   `explorer.exe "<path>"`。
                //
                // 旧写法的问题：`explorer.exe "C:\x\a.html"` 的语义是
                // "在资源管理器里打开/定位这个路径"，对文件夹有效，对**文件**
                // 不可靠 —— 实测双击 html 什么都不发生（浏览器不启动）。
                //
                // UseShellExecute=true 会按文件关联调默认程序：
                //   · .html/.htm → 默认浏览器
                //   · .txt/.pdf/… → 对应程序
                //   · 文件夹 → 资源管理器（Shell 对目录的默认动词就是 open，
                //     效果与旧写法一致）
                System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo(it.FullPath)
                    {
                        UseShellExecute = true
                    });
            }
            catch (Exception ex) { Ui.LogError(ex, "打开桌面项目"); }
        }

        void RevealItem(Item it)
        {
            try
            {
                if (it == null) return;
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + it.FullPath + "\"");
            }
            catch (Exception ex) { Ui.LogError(ex, "打开所在位置"); }
        }

        void CreateNew(bool folder)
        {
            try
            {
                if (TransferPending) return;
                string dir = desks == null ? null : desks.FolderOf(deskName);
                if (!CheckCurrentStorage()) return;

                if (folder)
                {
                    FileOps.OpResult r = FileOps.NewFolder(dir);
                    if (r != null && !r.Ok)
                    {
                        MessageBox.Show(owner, r.Message, AppBrand.Text("四叶草 · 新建文件夹"),
                            MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }
                }
                else
                {
                    string path = DeskRemoval.MakeUniqueTarget(dir, "新建文本文档.txt", false);
                    using (File.Open(path, FileMode.CreateNew, FileAccess.Write)) { }
                }

                Load(deskName);
            }
            catch (Exception ex) { Ui.LogError(ex, "新建项目"); }
        }

        void RenameItem(Item it)
        {
            try
            {
                if (it == null || TransferPending || !CheckCurrentStorage()) return;

                string nn = null;
                if (owner != null) owner.RunModalGuard(delegate { nn = TextPromptDialog.Ask(owner, "重命名", "新名称", it.Name); });
                else nn = TextPromptDialog.Ask(owner, "重命名", "新名称", it.Name);
                if (nn == null) return;
                nn = nn.Trim();
                if (nn.Length == 0 || nn == it.Name || !CheckCurrentStorage()) return;

                string oldPath = it.FullPath;
                FileOps.OpResult r = FileOps.Rename(oldPath, nn, null);
                if (r != null && !r.Ok)
                {
                    if (r.Items.Count > 0) Load(deskName);
                    MessageBox.Show(owner, r.Message, AppBrand.Text("四叶草 · 重命名"),
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                // 坐标跟着改名
                double x, y;
                if (desks.TryGetPos(deskName, it.Name, out x, out y))
                {
                    desks.RemovePos(deskName, it.Name);
                    desks.SetPos(deskName, nn, x, y);
                }

                if (owner != null)
                {
                    string parentDir = Path.GetDirectoryName(oldPath) ?? "";
                    owner.RelinkPinnedPath(oldPath, Path.Combine(parentDir, nn));
                }

                Load(deskName);
            }
            catch (Exception ex) { Ui.LogError(ex, "重命名桌面项目"); }
        }

        async void DeleteSelected()
        {
            if (TransferPending || disposed || ErrorLog.ShuttingDown || !CheckCurrentStorage()) return;
            deletePending = true;
            if (owner != null) owner.DeskTransferPending = true;
            try
            {
                if (OnSelectionChanged != null) OnSelectionChanged();
                string originalDesk = deskName;
                List<string> targets = SelectedPaths();
                if (targets.Count == 0) return;

                string msg = targets.Count == 1
                    ? ("确定删除「" + Path.GetFileName(targets[0]) + "」？\r\n\r\n文件会移到回收站。")
                    : ("确定删除这 " + targets.Count + " 项？\r\n\r\n文件会移到回收站。");

                if (!TextPromptDialog.Confirm(owner, "删除", msg, "删除", true)) return;

                if (disposed || ErrorLog.ShuttingDown) return;
                IntPtr handle = owner == null ? IntPtr.Zero
                    : new System.Windows.Interop.WindowInteropHelper(owner).Handle;
                string root = desks.FolderOf(originalDesk), volume = desks.VolumeId;
                FileOps.OpResult r = await FileOps.DeleteAsync(targets, root, handle, false,
                    delegate { return disposed || ErrorLog.ShuttingDown; }, DeskStorage.Guard(root, volume));
                if (disposed || ErrorLog.ShuttingDown) return;

                // Don't reload or interrupt a different desk opened while Shell was busy.
                if (!string.Equals(originalDesk, deskName, StringComparison.OrdinalIgnoreCase)) return;
                Load(deskName);
                if (owner != null) owner.RefreshPinnedAvailability();

                if (r != null && !r.Ok)
                {
                    MessageBox.Show(owner, r.Message, AppBrand.Text("四叶草 · 删除"),
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

            }
            catch (Exception ex) { Ui.LogError(ex, "删除桌面项目"); }
            finally
            {
                deletePending = false;
                if (owner != null) owner.DeskTransferPending = false;
                if (!disposed && !ErrorLog.ShuttingDown && OnSelectionChanged != null) OnSelectionChanged();
            }
        }

        bool CheckCurrentStorage()
        {
            string issue = desks.StorageProblem(deskName);
            if (issue == null) return true;
            MarkUnavailable(deskName, desks.FolderOf(deskName), issue);
            return false;
        }

        /// <summary>
        /// 放回真实桌面（右键菜单，桌面拒收拖放时的兜底）。
        ///
        /// 这是程序自己移动用户文件，必须最保守：
        ///   1. 目标同名 → 自动改成「名称 (1)」，绝不覆盖
        ///   2. 移动后核对：目标存在且大小一致，才算成功
        ///   3. 核对失败 → 保留源文件、保留图标、报错
        ///   4. 只有核对通过才移除图标
        /// </summary>
        void PutBackToDesktop(Item it)
        {
            try
            {
                if (it == null) return;

                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (string.IsNullOrEmpty(desktop))
                {
                    MessageBox.Show(owner, "取不到桌面路径。", AppBrand.Text("四叶草 · 放回桌面"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                // 1. 目标同名时自动改名，绝不覆盖
                string target = DeskRemoval.MakeUniqueTarget(desktop, it.Name, it.IsFolder);

                // 2. 安全移动：先复制并核对目标，再删除源
                VerifiedFileMove.Result moved = VerifiedFileMove.Move(it.FullPath, target);
                if (!moved.Ok)
                {
                    Ui.Log("放回桌面失败: " + it.Name + " / " + moved.Message);
                    MessageBox.Show(owner,
                        "放回桌面失败：" + moved.Message + "\r\n\r\n"
                        + (moved.SourceStillExists
                            ? "文件仍在原处：" + it.FullPath
                            : "请检查目标：" + moved.Target),
                        AppBrand.Text("四叶草 · 放回桌面"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                // 3. 核对式移动成功后才移除图标
                desks.RemovePos(deskName, it.Name);
                if (OnLayoutChanged != null) { try { OnLayoutChanged(); } catch { } }
                Load(deskName);
                Ui.Log("放回桌面成功: " + it.Name + " -> " + target);
            }
            catch (Exception ex) { Ui.LogError(ex, "放回桌面"); }
        }
        void ShowProperties(Item it)
        {
            try
            {
                if (it == null) return;
                IntPtr hwnd = IntPtr.Zero;
                try
                {
                    if (owner != null)
                        hwnd = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
                }
                catch { }

                Native.ShowFileProperties(it.FullPath, hwnd);
            }
            catch (Exception ex) { Ui.LogError(ex, "显示属性"); }
        }

        /// <summary>
        /// 自动排列：按格子铺开（一次性整理，不改变自由摆放模式 ——
        /// 整理完用户仍可自由拖动）。
        /// </summary>
        /// <summary>
        /// 拖入文件后调用：重载列表，并让新出现的图标落在指定坐标。
        ///
        /// Load 会把"没有坐标的文件"自动排到空位；但拖入时用户已经
        /// 指明了位置（松手点），必须覆盖掉那个自动排布。
        /// </summary>
        public void ReloadAndPlace(string deskName, List<string> names, double dropX, double dropY)
        {
            try
            {
                // 先把坐标写进去，再 Load —— 这样 Load 不会再自动排位
                if (names != null && names.Count > 0)
                {
                    double x = Math.Max(PadX, dropX - CellW / 2);
                    double y = Math.Max(PadY, dropY - CellH / 2);

                    int i = 0;
                    List<Point> occupied = new List<Point>();
                    foreach (string n in names)
                    {
                        if (string.IsNullOrEmpty(n)) continue;

                        // 多个文件时按格子错开，避免叠在一起
                        double px = x + (i % 6) * CellW;
                        double py = y + (i / 6) * CellH;
                        while (!IsSlotFree(px, py) || occupied.Exists(point => Math.Abs(point.X - px) < CellW * 0.6
                            && Math.Abs(point.Y - py) < CellH * 0.6)) py += CellH;
                        occupied.Add(new Point(px, py));
                        desks.SetPos(deskName, n, px, py);
                        i++;
                    }
                }

                if (string.Equals(this.deskName, deskName, StringComparison.OrdinalIgnoreCase)) Load(deskName);
            }
            catch (Exception ex) { Ui.LogError(ex, "拖入后落位"); }
        }

        /// <summary>当前选中的完整路径（供「放回桌面」使用）。</summary>
        public List<string> SelectedPaths()
        {
            List<string> r = new List<string>();
            try
            {
                foreach (Item it in items)
                {
                    if (!it.IsSelected || it.Host.Visibility != Visibility.Visible) continue;
                    if (string.IsNullOrEmpty(it.FullPath)) continue;
                    r.Add(it.FullPath);
                }
            }
            catch { }
            return r;
        }

        internal void SelectAllVisible()
        {
            foreach (Item item in items) SetSelected(item, item.Host.Visibility == Visibility.Visible);
        }

        void UndoLayout()
        {
            if (layoutUndo == null || dragging || bandSelecting || TransferPending) return;
            foreach (Item item in items)
            {
                Point point;
                if (!layoutUndo.TryGetValue(item.Name, out point)) continue;
                item.X = point.X; item.Y = point.Y;
                desks.SetPos(deskName, item.Name, item.X, item.Y);
                Canvas.SetLeft(item.Host, item.X); Canvas.SetTop(item.Host, item.Y);
            }
            layoutUndo = null;
            UpdateCanvasExtent();
            if (OnLayoutChanged != null) OnLayoutChanged();
        }

        internal Border TestTile(string name)
        {
            foreach (Item item in items) if (item.Name == name) return item.Host;
            return null;
        }

        /// <summary>当前桌面名。</summary>
        public string CurrentDesk { get { return deskName; } }

        public void ArrangeAll()
        {
            try
            {
                if (TransferPending) return;
                layoutUndo = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
                foreach (Item item in items) layoutUndo[item.Name] = new Point(item.X, item.Y);
                double viewH = Math.Max(CellH, canvas.ActualHeight);

                double x = PadX, y = PadY;
                foreach (Item it in items)
                {
                    it.X = x;
                    it.Y = y;
                    Canvas.SetLeft(it.Host, x);
                    Canvas.SetTop(it.Host, y);
                    desks.SetPos(deskName, it.Name, x, y);

                    y += CellH;
                    if (y + CellH > viewH) { y = PadY; x += CellW; }
                }

                if (OnLayoutChanged != null) { try { OnLayoutChanged(); } catch { } }
                UpdateCanvasExtent();
            }
            catch (Exception ex) { Ui.LogError(ex, "自动排列"); }
        }

        /// <summary>供宿主查询：当前桌面有几个图标。</summary>
        public int Count { get { return items.Count; } }

        /// <summary>供宿主查询：当前选中的文件名。</summary>
        public List<string> SelectedNames
        {
            get
            {
                List<string> r = new List<string>();
                try
                {
                    foreach (Item it in items) if (it.IsSelected) r.Add(it.Name);
                }
                catch { }
                return r;
            }
        }
    }
}
