using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Clover
{
    partial class PanelWindow
    {
        /// <summary>放回桌面默认只操作所选；全部必须走单独入口并确认。</summary>
        Button deskBackButton;
        Button deskCollectButton;
        internal bool DeskTransferPending;
        internal bool DeskStorageReadOnly { get { return DeskMigrationJournal.IsPending(baseDir); } }
        public void ShowDesktopForDrag()
        {
            ShowPanel();
            SwitchCategory(VirtualDesktopCategory);
            dragOverPanel = true;
            StartDragWatch();
        }
        internal void TestDeskSelectAll() { if (deskView != null) deskView.SelectAllVisible(); }
        public void PutBackSelectedDesktopItems() { PutBackToDesktopBatch(); }

        void UpdateDeskSelectionActions()
        {
            if (deskCollectButton != null) deskCollectButton.IsEnabled = !DeskTransferPending && !DeskStorageReadOnly && !DeskLocationUnavailable;
            if (deskBackButton == null) return;
            int count = deskView == null ? 0 : deskView.SelectedPaths().Count;
            deskBackButton.IsEnabled = !DeskTransferPending && !DeskStorageReadOnly && !DeskLocationUnavailable && count > 0;
            string label = count == 0 ? "放回桌面" : "放回桌面（" + count + "）";
            TextBlock text = deskBackButton.Content as TextBlock;
            if (text != null) text.Text = label;
            AutomationProperties.SetName(deskBackButton, label);
        }

        void UpdateDeskFooter()
        {
            if (!IsDeskTab(current) || footerCount == null) return;
            footerCount.ToolTip = null;

            if (pinnedFilesView != null && pinnedFilesView.IsSpecificPinnedCategory)
            {
                int vis = pinnedFilesView.VisiblePinnedCount;
                int tot = pinnedFilesView.ActiveCategoryTotalCount;
                footerCount.Text = pinnedFilesView.HasSearchQuery
                    ? "找到 " + vis + " / " + tot + " 项"
                    : tot + " 项（" + pinnedFilesView.ActiveCategory + "）";
                return;
            }

            string storedText = deskView == null || DeskLocationUnavailable ? "" : deskView.VisibleCountText();
            if (pinnedFilesView != null && !pinnedFilesView.IsStoredOnly && pinnedFilesView.TotalPinnedCount > 0)
            {
                string pinnedText = pinnedFilesView.HasSearchQuery
                    ? "常用 " + pinnedFilesView.VisiblePinnedCount + " / " + pinnedFilesView.TotalPinnedCount + " 项"
                    : "常用 " + pinnedFilesView.TotalPinnedCount + " 项";
                footerCount.Text = string.IsNullOrEmpty(storedText) ? pinnedText : pinnedText + " · 已收纳 " + storedText;
                return;
            }

            footerCount.Text = storedText;
        }

        internal void RunModalGuard(Action action)
        {
            if (action == null) return;
            bool prev = taskMenuOpen;
            taskMenuOpen = true;
            suppressDeactivate = DateTime.Now.AddSeconds(3);
            try { action(); }
            finally
            {
                suppressDeactivate = DateTime.Now.AddMilliseconds(450);
                taskMenuOpen = prev;
            }
        }

        internal void RelinkPinnedPath(string oldPath, string newPath)
        {
            if (pinnedFilesView == null) return;
            pinnedFilesView.RelinkMovedPaths(new List<DeskCollector.MoveEntry>
            {
                new DeskCollector.MoveEntry { From = oldPath, To = newPath }
            });
        }

        internal void RefreshPinnedAvailability()
        {
            if (pinnedFilesView != null) pinnedFilesView.RefreshAvailability();
        }

        internal List<string> PinnedFileCategories()
        {
            if (pinnedFilesView != null) return pinnedFilesView.CategoriesSnapshot();
            PinnedFilesStore s = new PinnedFilesStore(baseDir);
            s.Load();
            return new List<string>(s.Categories);
        }

        internal void PinDesktopItemsToCategory(List<string> paths, string category)
        {
            if (paths == null || paths.Count == 0) return;
            if (pinnedFilesView != null)
            {
                pinnedFilesView.PinExternal(paths, category);
                UpdateDeskFooter();
                return;
            }
            PinnedFilesStore s = new PinnedFilesStore(baseDir);
            s.Load();
            foreach (string p in paths) if (!string.IsNullOrWhiteSpace(p)) s.AddItem(p, category);
        }

        internal void QuickCreateOrganizeRuleForFile(string filePath)
        {
            try
            {
                EnsureVirtualDesks();
                string targetDesk = current;
                if (virtualDesks != null && !virtualDesks.Desks.ContainsKey(targetDesk ?? ""))
                {
                    foreach (string key in virtualDesks.Desks.Keys) { targetDesk = key; break; }
                }
                DeskRuleQuickBuilder.Result res = DeskRuleQuickBuilder.AddExtensionRule(baseDir, filePath, targetDesk);
                ShowToast(res.Message);
                SetDeskNotice(res.Message);
            }
            catch (Exception ex) { Ui.LogError(ex, "沉淀整理规则"); }
        }

        void PutBackToDesktopBatch(bool allItems = false)
        {
            try
            {
                string dir = CurrentDeskFolder();
                string volume = virtualDesks == null ? null : virtualDesks.VolumeId;
                string issue = DeskStorage.Problem(dir, volume);
                if (DeskLocationUnavailable || issue != null)
                {
                    MessageBox.Show(this, (issue ?? "当前桌面没有可用的存放目录") + "。", AppBrand.Text("四叶草 · 放回桌面"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                List<string> paths = new List<string>();

                List<string> sel = deskView == null ? null : deskView.SelectedPaths();
                if (!allItems && sel != null && sel.Count > 0)
                {
                    paths.AddRange(sel);
                }
                else if (allItems)
                {
                    foreach (string f in Directory.GetFiles(dir)) paths.Add(f);
                    foreach (string d in Directory.GetDirectories(dir)) paths.Add(d);
                }

                if (paths.Count == 0 || DeskTransferPending) return;
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolderOption.DoNotVerify);

                if (!TextPromptDialog.Confirm(this, "放回桌面",
                    (allItems ? "将当前收纳的全部 " : "将选中的 ") + paths.Count + " 项放回真实桌面？\r\n\r\n"
                    + "同名项目会自动改名，不会覆盖现有文件。放回项将设为例外，不会立即再次收纳。"
                    + (DeskStorage.IsOneDrivePath(desktop) ? "\r\n\r\n这些文件可能会同步到其他设备。" : ""),
                    "放回桌面")) return;

                DesktopWorkspace workspace = Workspace();
                RunDeskTransfer("放回桌面", delegate { return workspace.PutBack(paths, desktop, DeskStorage.Guard(dir, volume)); }, delegate(DeskCollector.MoveResult r)
                {
                    if (pinnedFilesView != null && r != null) pinnedFilesView.RelinkMovedPaths(r.Moved);
                    ReportMoveResult("放回桌面", r, desktop);
                    RefreshDeskAfterMove();
                });
            }
            catch (Exception ex) { Ui.LogError(ex, "放回桌面"); }
        }


        /// <summary>搬运结果汇总提示。</summary>
        void ReportMoveResult(string action, DeskCollector.MoveResult r, string where)
        {
            try
            {
                string msg = action + "：成功 " + r.MovedCount + " 个。";
                if (!r.AllOk)
                {
                    msg += "\r\n\r\n" + r.Failed.Count + " 个跳过：";
                    for (int i = 0; i < r.Failed.Count && i < 6; i++)
                    {
                        msg += "\r\n  · " + r.Failed[i];
                        if (i < r.Reasons.Count && !string.IsNullOrEmpty(r.Reasons[i]))
                            msg += "（" + r.Reasons[i] + "）";
                    }
                }
                if (!string.IsNullOrEmpty(where)) msg += "\r\n\r\n位置：" + where;

                if (r.AllOk) { ShowToast(msg); return; }
                MessageBox.Show(this, msg, AppBrand.Text("四叶草 · ") + action,
                    MessageBoxButton.OK,
                    r.AllOk ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            catch { }
        }


        /// <summary>搬运后刷新图标列表与工具行。</summary>
        void RefreshDeskAfterMove()
        {
            try
            {
                if (deskView != null && IsDeskTab(current)) deskView.Load(current);
                if (virtualDesks != null) virtualDesks.Save();
                RebuildDeskToolRow();
                SetDeskNotice("");
            }
            catch (Exception ex) { Ui.LogError(ex, "刷新桌面"); }
        }

        async void RunDeskTransfer<T>(string action, Func<T> work, Action<T> completed)
        {
            if (DeskTransferPending || panelClosed || ErrorLog.ShuttingDown) return;
            if (DeskStorageReadOnly || DeskLocationUnavailable) { SetDeskNotice("收纳位置暂不可用，请先核对存放目录"); return; }
            DeskTransferPending = true;
            UpdateDeskSelectionActions();
            SetDeskNotice(action + "中…正在核对内容，请勿重复操作");
            try
            {
                T result = await FileOperationLifetime.RunStaAsync(action, work);
                if (!panelClosed && !ErrorLog.ShuttingDown && completed != null) completed(result);
            }
            catch (OperationCanceledException) { if (!panelClosed && !ErrorLog.ShuttingDown) SetDeskNotice(action + "已停止，未处理项目留在原处"); }
            catch (Exception ex) { Ui.LogError(ex, action); if (!panelClosed && !ErrorLog.ShuttingDown) SetDeskNotice(action + "失败：" + ex.Message); }
            finally { DeskTransferPending = false; if (!panelClosed && !ErrorLog.ShuttingDown) UpdateDeskSelectionActions(); }
        }


        /// <summary>
        /// 渲染一个虚拟桌面：显示它对应磁盘文件夹里的文件图标。
        ///
        /// 首次进入时懒创建 VirtualDesks / DesktopView。
        /// </summary>
        void RenderDeskTab(string name)
        {
            try
            {
                double deskScrollTarget;
                if (!scrollOffsets.TryGetValue(current, out deskScrollTarget)) deskScrollTarget = 0;
                deskScrollTarget = Math.Max(0, deskScrollTarget);
                string deskCategory = current;
                StopDeferredRendering();
                EnsureDeskSurface();
                ShowContentLayer(ContentLayer.Desks);
                if (searchResults != null) searchResults.Clear();
                if (footerCount != null) { footerCount.Text = ""; footerCount.ToolTip = null; }

                if (deskCanvas == null || deskOverlay == null) return;

                // 首次：建存储与视图（复用统一初始化）
                EnsureVirtualDesks();
                name = current;

                if (deskView == null)
                {
                    deskView = new DesktopView(this, deskCanvas, deskOverlay, virtualDesks, name);
                    deskView.OnLayoutChanged = delegate
                    {
                        try { if (virtualDesks != null) virtualDesks.Save(); } catch { }
                    };
                    deskView.OnItemCountChanged = delegate(int count)
                    {
                        try { UpdateDeskDropHint(count); } catch { }
                        if (pinnedFilesView != null) pinnedFilesView.SetStoredCount(count);
                        UpdateDeskFooter();
                    };
                    deskView.OnSelectionChanged = UpdateDeskSelectionActions;
                    Closed += delegate { deskView.Dispose(); };
                }

                // 确保磁盘文件夹存在
                virtualDesks.EnsureDesk(name);

                // 尺寸变了才能算空位，先跑一次布局
                deskCanvas.UpdateLayout();
                deskView.Load(name);
                string deskQuery = searchBox == null ? "" : searchBox.Text;
                deskView.ApplyFilter(deskQuery);
                if (pinnedFilesView != null)
                {
                    pinnedFilesView.SetStoredCount(deskView.Count);
                    pinnedFilesView.ApplyFilter(deskQuery);
                    pinnedFilesView.RefreshAvailability();
                }
                SyncDeskCategoryVisibility();
                UpdateDeskFooter();

                RebuildDeskToolRow();

                if (DeskStorageReadOnly) SetDeskNotice("目录迁移待核对，当前只读；请核对 config\\desk-migration.json 中的新旧位置");

                // ScrollViewer 会沿用上一个页面的偏移。桌面页若没有自己的记录，
                // 必须明确回到顶部，否则从长应用列表切来时顶部工具行会被滚出视口。
                RestoreScrollOffset();
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
                    new Action(delegate
                    {
                        try
                        {
                            if (panelClosed || current != deskCategory || contentScroll == null) return;
                            suppressScrollRecord = true;
                            try
                            {
                                contentScroll.UpdateLayout();
                                contentScroll.ScrollToVerticalOffset(deskScrollTarget);
                                contentScroll.UpdateLayout();
                                scrollOffsets[deskCategory] = contentScroll.VerticalOffset;
                            }
                            finally { suppressScrollRecord = false; }
                        }
                        catch (Exception ex) { Ui.LogError(ex, "恢复桌面页滚动位置"); }
                    }));

                // 旧标签迁移冲突：进这个页时提示一次，说明为什么没合并。
                if (!string.IsNullOrEmpty(deskMigrationNotice))
                {
                    SetDeskNotice(deskMigrationNotice);
                    string notice = deskMigrationNotice;
                    deskMigrationNotice = null;
                    try
                    {
                        MessageBox.Show(this, notice, AppBrand.Text("四叶草 · 旧桌面未自动合并"),
                            MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    catch { }
                }
                MarkFirstContentReady();
            }
            catch (Exception ex) { Ui.LogError(ex, "渲染虚拟桌面"); }
        }


        internal bool TestDeskSurfaceCreated()
        {
            return deskPanel != null;
        }


        /// <summary>测试用：读取桌面收纳页顶部操作按钮的显示文字。</summary>
        internal List<string> TestDeskToolLabels()
        {
            List<string> labels = new List<string>();
            try
            {
                foreach (Button button in TestDeskToolButtons())
                {
                    TextBlock text = button.Content as TextBlock;
                    if (text != null) labels.Add(text.Text ?? "");
                }
            }
            catch { }
            return labels;
        }


        /// <summary>测试用：读取桌面收纳页顶部的原生操作按钮。</summary>
        internal List<Button> TestDeskToolButtons()
        {
            List<Button> buttons = new List<Button>();
            try
            {
                if (deskToolRow == null) return buttons;
                foreach (UIElement child in deskToolRow.Children)
                {
                    Button button = child as Button;
                    if (button != null) buttons.Add(button);
                }
            }
            catch { }
            return buttons;
        }


        /// <summary>测试用：桌面页与图标画布的实际高度。</summary>
        void SyncDeskCategoryVisibility()
        {
            if (deskCanvas == null) return;
            bool hideCanvas = pinnedFilesView != null && pinnedFilesView.IsSpecificPinnedCategory;
            deskCanvas.Visibility = hideCanvas ? Visibility.Collapsed : Visibility.Visible;
            if (deskDropHint != null)
            {
                if (hideCanvas) deskDropHint.Root.Visibility = Visibility.Collapsed;
                else if (deskView != null) UpdateDeskDropHint(deskView.Count);
            }
            if (IsDeskTab(current) && footerHint != null)
            {
                if (hideCanvas)
                    footerHint.Text = "双击打开 · 拖入文件固定（不移原文件）· 拖出可发送 · 右键管理分类";
                else
                    UpdateContextChrome();
            }
        }

        internal double[] TestDeskHeights()
        {
            try
            {
                return new double[]
                {
                    contentScroll == null ? 0 : contentScroll.ViewportHeight,
                    deskPanel == null ? 0 : deskPanel.ActualHeight,
                    deskCanvas == null ? 0 : deskCanvas.ActualHeight
                };
            }
            catch { return new double[] { 0, 0, 0 }; }
        }


        /// <summary>
        /// 桌面清理器移除快捷方式后的轻提示（不抢焦点）。
        ///
        /// 单个：「已移除桌面快捷方式：xxx  [保留] [撤销]」
        /// 批量：「已移除 N 个桌面快捷方式  [撤销]」（不给「保留」，批量保留语义不清）
        /// </summary>
        internal void ShowDesktopRemovedTip(List<Dictionary<string, object>> removed)
        {
            try
            {
                if (removed == null || removed.Count == 0) return;

                UndoBar generalBar = EnsureGeneralUndoBar();
                if (generalBar == null) return;

                List<string> paths = new List<string>();
                foreach (Dictionary<string, object> d in removed)
                {
                    string p = d.ContainsKey("lnkPath") ? Convert.ToString(d["lnkPath"]) : null;
                    if (!string.IsNullOrWhiteSpace(p)) paths.Add(p);
                }
                if (paths.Count == 0) return;
                List<RecycleReceipt> receipts = new List<RecycleReceipt>();
                foreach (Dictionary<string, object> record in removed) receipts.Add(RecycleReceipt.FromRecord(record));
                Action restore = delegate
                {
                    UndoBar.RestoreReceiptsAsync(receipts, Dispatcher, delegate(RecycleRestore.Result result)
                    {
                        if (result.Failed + result.Unconfirmed > 0 && IsVisible)
                            MessageBox.Show(this, result.Message, AppBrand.Text("四叶草 · 恢复"), MessageBoxButton.OK, MessageBoxImage.Warning);
                        if (deskView != null && IsVisible && IsDeskTab(current)) deskView.Load(current);
                    });
                };

                if (removed.Count == 1)
                {
                    string name = removed[0].ContainsKey("name")
                        ? Convert.ToString(removed[0]["name"]) : "";

                    string onePath = paths[0];

                    // 「撤销」：先登记一次性豁免，再还原（否则还原动作又触发 Created 被移除）
                    Action undo = delegate
                    {
                        try
                        {
                            DesktopWorkspace.Keep(settings, onePath);
                            if (watcher != null && watcher.DesktopCleaner != null)
                                watcher.DesktopCleaner.GrantExemption(onePath);

                            restore();
                        }
                        catch (Exception ex) { Ui.LogError(ex, "撤销桌面移除"); }
                    };

                    // 「保留」：先加名单，再登记豁免，再还原
                    Action keep = delegate
                    {
                        try
                        {
                            if (settings != null)
                            {
                                lock (settings)
                                {
                                DesktopKeep.Add(settings.DesktopKeepTargets, onePath);
                                if (!settings.SaveChecked("desktopKeepTargets")) throw new IOException("保留例外未能保存，未还原");
                                }
                            }
                            if (watcher != null && watcher.DesktopCleaner != null)
                                watcher.DesktopCleaner.GrantExemption(onePath);

                            restore();
                        }
                        catch (Exception ex) { Ui.LogError(ex, "保留桌面快捷方式"); }
                    };

                    generalBar.Show("已移除桌面快捷方式：" + name, undo, keep);
                }
                else
                {
                    List<string> all = new List<string>(paths);
                    Action undo = delegate
                    {
                        try
                        {
                            foreach (string path in all) DesktopWorkspace.Keep(settings, path);
                            if (watcher != null && watcher.DesktopCleaner != null)
                                foreach (string p in all) watcher.DesktopCleaner.GrantExemption(p);

                            restore();
                        }
                        catch (Exception ex) { Ui.LogError(ex, "撤销桌面移除"); }
                    };

                    generalBar.Show("已移除 " + removed.Count + " 个桌面快捷方式", undo);
                }
            }
            catch (Exception ex) { Ui.LogError(ex, "显示桌面移除提示"); }
        }


        /// <summary>某个目标路径是否已在保留名单里。</summary>
        bool IsKeptOnDesktop(string targetPath)
        {
            try
            {
                if (settings == null || settings.DesktopKeepTargets == null) return false;
                string key = DesktopKeep.NormalizeKey(targetPath);
                if (string.IsNullOrEmpty(key)) return false;

                foreach (string k in settings.DesktopKeepTargets)
                    if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
            catch { return false; }
        }


        /// <summary>
        /// 「保留在桌面 / 取消保留在桌面」的切换。
        ///
        /// ── 关键顺序（需求补充第 1 条）──
        ///
        /// 加入保留时**先把目标路径写进名单，再创建桌面 .lnk**。
        /// 顺序反了的话，watcher 会在文件刚创建时把它当新快捷方式移走。
        /// </summary>
        void ToggleKeepOnDesktop(AppItem a, string targetPath, bool currentlyKept)
        {
            try
            {
                if (settings == null) return;
                lock (settings)
                {
                if (settings.DesktopKeepTargets == null)
                    settings.DesktopKeepTargets = new List<string>();

                string key = DesktopKeep.NormalizeKey(targetPath);
                if (string.IsNullOrEmpty(key)) return;

                if (currentlyKept)
                {
                    // ---- 取消保留 ----
                    DesktopKeep.RemoveKey(settings.DesktopKeepTargets, key);
                    settings.Save();
                    Ui.Log("取消保留在桌面: " + targetPath);
                    return;
                }

                // ---- 加入保留 ----
                // ★ 第一步：先登记，再做任何文件操作
                DesktopKeep.AddKey(settings.DesktopKeepTargets, key);
                if (!settings.SaveChecked("desktopKeepTargets")) throw new IOException("保留例外未能保存，未创建快捷方式");
                }

                // ★ 第二步：桌面上没有就创建一个（此时已在名单里，watcher 不会移走）
                try
                {
                    if (!DesktopShortcutExists(targetPath))
                        CreateDesktopShortcut(a, targetPath);
                }
                catch (Exception ex) { Ui.LogError(ex, "创建桌面快捷方式"); }
            }
            catch (Exception ex) { Ui.LogError(ex, "切换保留在桌面"); }
        }


        /// <summary>桌面上是否已有指向该目标的快捷方式。</summary>
        bool DesktopShortcutExists(string targetPath)
        {
            try
            {
                string want = DesktopKeep.NormalizeKey(targetPath);
                if (string.IsNullOrEmpty(want)) return false;

                foreach (string dir in DesktopKeep.DesktopDirs())
                {
                    try
                    {
                        if (!Directory.Exists(dir)) continue;
                        foreach (string f in Directory.GetFiles(dir, "*.*", SearchOption.TopDirectoryOnly))
                        {
                            try
                            {
                                string ext = (Path.GetExtension(f) ?? "").ToLowerInvariant();
                                if (ext != ".lnk") continue;

                                string t = DesktopKeep.ResolveTarget(f);
                                if (string.IsNullOrEmpty(t)) continue;
                                if (DesktopKeep.NormalizeKey(t) == want) return true;
                            }
                            catch { }
                        }
                    }
                    catch { }
                }
                return false;
            }
            catch { return false; }
        }


        /// <summary>在用户桌面创建指向目标的 .lnk。</summary>
        void CreateDesktopShortcut(AppItem a, string targetPath)
        {
            object shell = null;
            object shortcut = null;
            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (string.IsNullOrWhiteSpace(desktop)) return;

                string name = (a != null && !string.IsNullOrWhiteSpace(a.Name))
                    ? a.Name : Path.GetFileNameWithoutExtension(targetPath);
                if (string.IsNullOrWhiteSpace(name)) name = "快捷方式";

                // 去非法字符
                foreach (char c in Path.GetInvalidFileNameChars())
                    name = name.Replace(c, '_');

                string lnk = Path.Combine(desktop, name + ".lnk");

                // 已存在同名 → 加序号
                int n = 2;
                while (File.Exists(lnk))
                {
                    lnk = Path.Combine(desktop, name + " (" + n + ").lnk");
                    n++;
                    if (n > 99) break;
                }

                Type t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) return;

                shell = Activator.CreateInstance(t);
                if (shell == null) return;

                shortcut = t.InvokeMember("CreateShortcut",
                    System.Reflection.BindingFlags.InvokeMethod, null, shell,
                    new object[] { lnk });
                if (shortcut == null) return;

                shortcut.GetType().InvokeMember("TargetPath",
                    System.Reflection.BindingFlags.SetProperty, null, shortcut,
                    new object[] { targetPath });
                shortcut.GetType().InvokeMember("Save",
                    System.Reflection.BindingFlags.InvokeMethod, null, shortcut, null);

                Ui.Log("已在桌面创建快捷方式: " + lnk);
            }
            catch (Exception ex) { Ui.LogError(ex, "创建桌面快捷方式"); }
            finally
            {
                try { if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut); } catch { }
                try { if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell); } catch { }
            }
        }
    }
}
