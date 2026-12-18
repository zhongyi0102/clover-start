using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Clover
{
    /// <summary>
    /// 长期使用的文件 / 文件夹分类管理视图。
    ///
    /// 交互心智：桌面保留给临时文件，长期高频使用的文件夹和文档按分类固定在这里
    /// （默认只保存路径引用，不移动或删除磁盘原文件；兼容「已收纳」分类查看物理收纳文件）。
    /// </summary>
    sealed partial class PinnedFilesView
    {
        void WireItemEvents(Border host, PinnedFilesStore.Item item)
        {
            Point downPt = new Point();
            bool tracking = false;

            host.MouseEnter += delegate { host.Background = Ui.TileHover; };
            host.MouseLeave += delegate { host.Background = Brushes.Transparent; };
            host.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                host.Background = Ui.TilePressed;
                if (e.ClickCount == 2)
                {
                    tracking = false;
                    OpenItem(item);
                    e.Handled = true;
                    return;
                }
                downPt = e.GetPosition(host);
                tracking = true;
            };
            host.MouseLeftButtonUp += delegate
            {
                tracking = false;
                host.Background = host.IsMouseOver ? Ui.TileHover : Brushes.Transparent;
            };
            host.MouseMove += delegate(object s, MouseEventArgs e)
            {
                if (!tracking || e.LeftButton != MouseButtonState.Pressed) return;
                Point cur = e.GetPosition(host);
                if (Math.Abs(cur.X - downPt.X) < SystemParameters.MinimumHorizontalDragDistance
                    && Math.Abs(cur.Y - downPt.Y) < SystemParameters.MinimumVerticalDragDistance)
                    return;
                tracking = false;
                if (!File.Exists(item.Path) && !Directory.Exists(item.Path)) return;
                try
                {
                    DataObject data = new DataObject();
                    StringCollection files = new StringCollection();
                    files.Add(item.Path);
                    data.SetFileDropList(files);
                    // 标记为面板内部拖出，防止经过自身分类区或画布时误触发拖入高亮。
                    data.SetData(DesktopDragGesture.InternalDataFormat, item.Path);
                    DragDrop.DoDragDrop(host, data, DragDropEffects.Copy | DragDropEffects.Link);
                }
                catch { }
            };
            host.MouseRightButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                e.Handled = true;
                ShowItemMenu(item, host);
            };
        }

        void OpenItem(PinnedFilesStore.Item item)
        {
            if (item == null) return;
            if (!File.Exists(item.Path) && !Directory.Exists(item.Path))
            {
                Notify("找不到原路径：" + item.Path + "（可在右键菜单中从面板移除）");
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true });
                if (OnItemOpened != null) OnItemOpened();
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "打开固定文件");
                Notify("打开失败：" + ex.Message);
            }
        }

        void ShowItemMenu(PinnedFilesStore.Item item, FrameworkElement anchor)
        {
            ContextMenu cm = new ContextMenu();
            cm.PlacementTarget = anchor;

            MenuItem open = new MenuItem { Header = "打开" };
            open.Click += delegate { OpenItem(item); };
            cm.Items.Add(open);

            MenuItem reveal = new MenuItem { Header = "打开所在位置" };
            reveal.Click += delegate
            {
                try
                {
                    if (File.Exists(item.Path) || Directory.Exists(item.Path))
                    {
                        Process.Start("explorer.exe", "/select,\"" + item.Path + "\"");
                        if (OnItemOpened != null) OnItemOpened();
                    }
                    else
                        Notify("原文件或文件夹已不存在。");
                }
                catch (Exception ex) { Ui.LogError(ex, "打开所在位置"); }
            };
            cm.Items.Add(reveal);

            MenuItem copy = new MenuItem { Header = "复制路径" };
            copy.Click += delegate
            {
                try
                {
                    string err;
                    if (ClipboardService.TrySetText(item.Path, out err)) Notify("已复制路径：" + item.Name);
                    else if (!string.IsNullOrEmpty(err)) Notify(err);
                }
                catch { }
            };
            cm.Items.Add(copy);

            cm.Items.Add(new Separator());

            MenuItem pinItem = new MenuItem { Header = item.Pinned ? "取消置顶" : "置顶" };
            pinItem.Click += delegate
            {
                if (store.SetPinned(item.Path, !item.Pinned))
                    RebuildItems();
            };
            cm.Items.Add(pinItem);

            MenuItem renameDisplay = new MenuItem { Header = "改显示名…（不改原文件）" };
            renameDisplay.Click += delegate
            {
                WithDialogGuard(delegate
                {
                    string next = TextPromptDialog.Ask(owner, "修改显示名", "面板显示名称（留空恢复原文件名，不修改磁盘文件）", item.Name);
                    if (next == null) return;
                    if (store.RenameDisplay(item.Path, next))
                        RebuildItems();
                });
            };
            cm.Items.Add(renameDisplay);

            MenuItem move = new MenuItem { Header = "移动到分类" };
            foreach (string cat in store.Categories)
            {
                string target = cat;
                MenuItem sub = new MenuItem
                {
                    Header = target,
                    IsChecked = string.Equals(item.Category, target, StringComparison.OrdinalIgnoreCase)
                };
                sub.Click += delegate
                {
                    if (store.MoveItem(item.Path, target))
                    {
                        Rebuild();
                        Notify("已将「" + item.Name + "」移至「" + target + "」");
                    }
                };
                move.Items.Add(sub);
            }
            cm.Items.Add(move);

            cm.Items.Add(new Separator());

            bool missing = !IsPathAvailable(item.Path);
            if (missing)
            {
                MenuItem relink = new MenuItem { Header = "重新定位…" };
                relink.Click += delegate { RelinkItem(item); };
                cm.Items.Add(relink);

                MenuItem cleanMissing = new MenuItem { Header = "清理当前分类失效项" };
                cleanMissing.Click += delegate
                {
                    int n = store.RemoveMissingIn(activeCategory);
                    if (n > 0)
                    {
                        Rebuild();
                        if (OnCategoryChanged != null) OnCategoryChanged();
                        Notify("已清理 " + n + " 个失效引用（不影响磁盘文件）");
                    }
                };
                cm.Items.Add(cleanMissing);
            }

            MenuItem remove = new MenuItem { Header = "从面板移除（保留原文件）" };
            remove.Click += delegate
            {
                if (store.RemoveItem(item.Path))
                {
                    Rebuild();
                    Notify("已从面板移除「" + item.Name + "」（原文件未受影响）");
                }
            };
            cm.Items.Add(remove);

            cm.IsOpen = true;
        }

        void ShowCategoryMenu(string category, FrameworkElement anchor)
        {
            ContextMenu cm = new ContextMenu();
            cm.PlacementTarget = anchor;

            MenuItem rename = new MenuItem { Header = "重命名分类…" };
            rename.Click += delegate
            {
                WithDialogGuard(delegate
                {
                    string next = TextPromptDialog.Ask(owner, "重命名分类", "新分类名（最多 12 字）", category);
                    if (next == null) return;
                    string err = store.RenameCategory(category, next);
                    if (err != null) { Notify(err); return; }
                    activeCategory = store.LastCategory;
                    Rebuild();
                    if (OnCategoryChanged != null) OnCategoryChanged();
                });
            };
            cm.Items.Add(rename);

            MenuItem remove = new MenuItem { Header = "删除分类" };
            remove.IsEnabled = store.Categories.Count > 1;
            remove.Click += delegate
            {
                string err = store.RemoveCategory(category);
                if (err != null) { Notify(err); return; }
                activeCategory = store.LastCategory;
                Rebuild();
                if (OnCategoryChanged != null) OnCategoryChanged();
                Notify("已删除分类「" + category + "」，其中条目已移入其他分类（原文件不受影响）");
            };
            cm.Items.Add(remove);

            cm.IsOpen = true;
        }

        void CreateCategory()
        {
            WithDialogGuard(delegate
            {
                string name = TextPromptDialog.Ask(owner, "新建文件分类", "分类名（例如：项目、模板、素材，最多 12 字）", "");
                if (name == null) return;
                string err = store.AddCategory(name);
                if (err != null) { Notify(err); return; }
                SelectCategory(PinnedFilesStore.SanitizeCategory(name));
            });
        }

        void ShowAddMenu()
        {
            ContextMenu cm = new ContextMenu();
            MenuItem addFiles = new MenuItem { Header = "添加文件…" };
            addFiles.Click += delegate { PickFiles(); };
            cm.Items.Add(addFiles);

            MenuItem addFolder = new MenuItem { Header = "添加文件夹…" };
            addFolder.Click += delegate { PickFolder(); };
            cm.Items.Add(addFolder);

            cm.IsOpen = true;
        }

        void PickFiles()
        {
            WithDialogGuard(delegate
            {
                try
                {
                    Microsoft.Win32.OpenFileDialog dlg = new Microsoft.Win32.OpenFileDialog();
                    dlg.Title = "选择要固定到面板的长期文件（不移动原文件）";
                    dlg.Multiselect = true;
                    dlg.CheckFileExists = true;
                    if (dlg.ShowDialog(owner) != true) return;
                    PinPaths(dlg.FileNames);
                }
                catch (Exception ex) { Ui.LogError(ex, "添加固定文件"); }
            });
        }

        void PickFolder()
        {
            WithDialogGuard(delegate
            {
                try
                {
                    string folder = SettingsWindow.ChooseFolder(null, "选择要固定到面板的常用文件夹（不移动原文件夹）", false);
                    if (string.IsNullOrEmpty(folder)) return;
                    PinPaths(new string[] { folder });
                }
                catch (Exception ex) { Ui.LogError(ex, "添加固定文件夹"); }
            });
        }

        void PinPaths(string[] paths)
        {
            if (paths == null || paths.Length == 0) return;
            string target = IsSpecificPinnedCategory ? activeCategory : (store.Categories.Count > 0 ? store.Categories[0] : "工作");
            int added = 0;
            foreach (string p in paths)
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                if (store.AddItem(p, target)) added++;
            }
            if (IsStoredOnly) activeCategory = target;
            Rebuild();
            if (OnCategoryChanged != null) OnCategoryChanged();
            Notify(added > 0
                ? "已固定 " + added + " 项到「" + target + "」（原文件位置不变）"
                : "已更新到「" + target + "」分类");
        }

        void ToggleViewMode()
        {
            store.ViewMode = store.ViewMode == "list" ? "grid" : "list";
            store.Save();
            UpdateViewToggleLabel();
            RebuildItems();
        }

        void UpdateViewToggleLabel()
        {
            viewToggleButton.Content = Ui.T(store.ViewMode == "list" ? "网格" : "列表", 11.5, Ui.Fg);
        }

        void RelinkItem(PinnedFilesStore.Item item)
        {
            if (item == null) return;
            WithDialogGuard(delegate
            {
                try
                {
                    string next = null;
                    if (item.IsFolder)
                    {
                        next = SettingsWindow.ChooseFolder(null, "重新选择「" + item.Name + "」的文件夹位置", false);
                    }
                    else
                    {
                        Microsoft.Win32.OpenFileDialog dlg = new Microsoft.Win32.OpenFileDialog();
                        dlg.Title = "重新定位「" + item.Name + "」";
                        dlg.CheckFileExists = true;
                        if (dlg.ShowDialog(owner) == true) next = dlg.FileName;
                    }
                    if (string.IsNullOrEmpty(next)) return;
                    if (store.RelinkItem(item.Path, next))
                    {
                        Rebuild();
                        if (OnCategoryChanged != null) OnCategoryChanged();
                        Notify("已重新定位到：" + next);
                    }
                }
                catch (Exception ex) { Ui.LogError(ex, "重新定位固定文件"); }
            });
        }

        void OnBodyDragOver(object sender, DragEventArgs e)
        {
            bool internalDrag = e.Data != null && e.Data.GetDataPresent(DesktopDragGesture.InternalDataFormat);
            if (OnExternalDragState != null) OnExternalDragState(true);
            if (!internalDrag && e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Link;
                bodyHost.BorderBrush = Ui.Accent;
                bodyHost.Background = Ui.AccentSoft;
            }
            else
            {
                e.Effects = DragDropEffects.None;
            }
            e.Handled = true;
        }

        void OnBodyDragLeave(object sender, DragEventArgs e)
        {
            bodyHost.BorderBrush = Brushes.Transparent;
            bodyHost.Background = Brushes.Transparent;
            if (OnExternalDragState != null) OnExternalDragState(false);
        }

        void OnBodyDrop(object sender, DragEventArgs e)
        {
            bodyHost.BorderBrush = Brushes.Transparent;
            bodyHost.Background = Brushes.Transparent;
            if (OnExternalDragState != null) OnExternalDragState(false);
            if (e.Data == null || e.Data.GetDataPresent(DesktopDragGesture.InternalDataFormat)
                || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            bool copy = (e.KeyStates & DragDropKeyStates.ControlKey) != 0;
            string targetCat = IsSpecificPinnedCategory
                ? activeCategory
                : (store.Categories.Count > 0 ? store.Categories[0] : "工作");
            if (OnDropDesktopItems != null && OnDropDesktopItems(paths, targetCat, copy))
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                return;
            }
            PinPaths(paths);
            e.Handled = true;
        }

        Button MakeActionButton(string label, string tip, Action onClick)
        {
            Button b = new Button();
            b.Height = 28;
            b.Padding = new Thickness(10, 0, 10, 0);
            b.Background = Ui.SearchBg;
            b.BorderBrush = Ui.Edge;
            b.BorderThickness = new Thickness(1);
            b.Template = UiButtons.Template(b.Height / 2);
            b.Cursor = Cursors.Hand;
            b.ToolTip = tip;
            b.Content = Ui.T(label, 11.5, Ui.Fg);
            b.MouseEnter += delegate { b.Background = Ui.Hover; };
            b.MouseLeave += delegate { b.Background = Ui.SearchBg; };
            b.Click += delegate { if (onClick != null) onClick(); };
            return b;
        }

        void Notify(string message)
        {
            if (OnNotice != null) OnNotice(message);
        }
    }
}
