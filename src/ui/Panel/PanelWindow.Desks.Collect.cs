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
        /// <summary>
        /// 当前标签是不是一个虚拟桌面（内置「桌面文件」或用户额外创建的桌面）。
        ///
        /// 「常用 / 全部 / 文件」不是；内置「桌面文件」永远是；
        /// 其余只有确实存在 customTabs 里的才算。
        /// </summary>
        bool IsDeskTab(string name)
        {
            try
            {
                if (string.IsNullOrEmpty(name)) return false;
                if (name == VirtualDesktopCategory) return true;
                if (name == "常用") return false;
                if (name == SoftwareCategory) return false;
                if (customTabs == null) return false;
                return customTabs.FindIndex(name) >= 0;
            }
            catch { return false; }
        }


        /// <summary>
        /// 重建「桌面收纳」页顶部的按钮行。
        /// 旧的收纳/放回入口保持不变；智能整理作为显式的“规则 + 预览”入口补充。
        /// </summary>
        void RebuildDeskToolRow()
        {
            try
            {
                if (deskToolRow == null) return;
                deskToolRow.Children.Clear();

                deskCollectButton = MakeDeskToolButton(
                    "收纳桌面", "文档移入收纳，面板已有的应用快捷方式移到回收站", delegate { CollectDesktop(); }, true);
                deskToolRow.Children.Add(deskCollectButton);
                deskBackButton = null;

                Button more = null;
                more = MakeDeskToolButton("更多", "桌面设置、处理记录与全部放回", delegate
                {
                    if (!DeskTransferPending) more.ContextMenu.IsOpen = true;
                });
                ContextMenu tools = new ContextMenu { PlacementTarget = more };
                MenuItem configure = new MenuItem { Header = "桌面设置…" };
                configure.Click += delegate { ShowDesktopSettings(); };
                tools.Items.Add(configure);

                MenuItem smartOrg = new MenuItem
                {
                    Header = "智能整理预览…",
                    IsEnabled = !DeskLocationUnavailable && !DeskStorageReadOnly
                };
                smartOrg.Click += delegate { SmartOrganizeDesktop(); };
                tools.Items.Add(smartOrg);

                MenuItem rulesItem = new MenuItem { Header = "整理规则管理…" };
                rulesItem.Click += delegate { ManageOrganizeRules(); };
                tools.Items.Add(rulesItem);

                tools.Items.Add(new Separator());
                MenuItem all = new MenuItem { Header = "全部放回桌面…", IsEnabled = !DeskLocationUnavailable };
                all.Click += delegate { if (!DeskTransferPending) PutBackToDesktopBatch(true); };
                tools.Items.Add(all);
                more.ContextMenu = tools;
                deskToolRow.Children.Add(more);

                Border statusPill = new Border
                {
                    Background = settings.DesktopKeepEmptyEnabled ? Ui.AccentSoft : Ui.GlassStrip,
                    BorderBrush = settings.DesktopKeepEmptyEnabled ? Ui.Accent : Ui.Edge,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(Ui.R.Sm),
                    Padding = new Thickness(8, 2, 8, 2),
                    Margin = new Thickness(Ui.S.Sm, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = "仅自动处理用户桌面的稳定文件；例外、文件夹、公共桌面及未知入口留待手动处理。"
                };
                TextBlock status = Ui.T(
                    settings.DesktopKeepEmptyEnabled ? "自动保持桌面空 · 已开启" : "自动保持桌面空 · 未开启",
                    10.5,
                    settings.DesktopKeepEmptyEnabled ? Ui.AccentText : Ui.Sub,
                    settings.DesktopKeepEmptyEnabled ? FontWeights.Medium : FontWeights.Normal);
                status.TextTrimming = TextTrimming.CharacterEllipsis;
                status.MaxWidth = 220;
                statusPill.Child = status;
                deskToolRow.Children.Add(statusPill);
                UpdateDeskSelectionActions();
            }
            catch (Exception ex) { Ui.LogError(ex, "重建桌面工具行"); }
        }


        Dictionary<string, string> OrganizeDeskTargets()
        {
            Dictionary<string, string> result =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                EnsureVirtualDesks();
                if (virtualDesks == null) return result;

                foreach (KeyValuePair<string, VirtualDesks.Desk> kv in virtualDesks.Desks)
                {
                    if (virtualDesks.StorageProblem(kv.Key) == null) result[kv.Key] = virtualDesks.FolderOf(kv.Key);
                }
            }
            catch (Exception ex) { Ui.LogError(ex, "读取智能整理目标"); }
            return result;
        }


        void ManageOrganizeRules()
        {
            try
            {
                DesktopOrganizeRulesDialog dialog = new DesktopOrganizeRulesDialog(
                    this, baseDir, OrganizeDeskTargets());
                dialog.Show();
            }
            catch (Exception ex) { Ui.LogError(ex, "管理智能整理规则"); }
        }


        void SmartOrganizeDesktop()
        {
            if (DeskTransferPending || DeskStorageReadOnly) { SetDeskNotice("收纳正在搬运或迁移待核对，当前不能整理"); return; }
            try
            {
                DesktopOrganizeRules rules = DesktopOrganizeRules.Load(baseDir);
                bool hasEnabled = false;
                foreach (DesktopOrganizeRule rule in rules.Items)
                    if (rule != null && rule.Enabled) { hasEnabled = true; break; }

                if (!hasEnabled)
                {
                    if (TextPromptDialog.Confirm(this, "智能整理",
                        "还没有启用的整理规则。\r\n\r\n先新建规则，再回来预览执行。",
                        "打开规则管理")) ManageOrganizeRules();
                    return;
                }

                DesktopOrganizeScan scan = DesktopOrganizePlanner.Scan(DeskCollector.DesktopDirs());
                if (scan.Paths.Count == 0)
                {
                    MessageBox.Show(this, "桌面上没有可整理的顶层项目。",
                        AppBrand.Text("四叶草 · 智能整理"), MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                DesktopOrganizePlan plan = DesktopOrganizePlanner.Build(
                    scan.Paths, rules.Items, OrganizeDeskTargets());
                string storageRoot = virtualDesks == null ? null : virtualDesks.Root;
                string storageVolume = virtualDesks == null ? null : virtualDesks.VolumeId;
                string syncNotice = plan.Items.Exists(item => item.Executable && item.Action == DesktopRuleAction.Move && DeskStorage.IsOneDrivePath(item.Source))
                    ? "从 OneDrive 桌面移动文件会同步移除原位置；需要保留原文件时，请使用复制规则。" : null;
                DesktopOrganizePreviewDialog preview = new DesktopOrganizePreviewDialog(
                    this, plan, scan.Skipped.Count, syncNotice);
                if (!preview.ShowDialog()) return;

                RunDeskTransfer("智能整理", delegate { return DesktopOrganizeExecutor.Execute(plan.Items,
                    path => DeskStorage.Under(storageRoot, path) ? DeskStorage.Problem(path, storageVolume) : null); }, delegate(DesktopOrganizeExecution done)
                {
                    ReportOrganizeResult(done);
                    RefreshDeskAfterMove();
                });
            }
            catch (Exception ex) { Ui.LogError(ex, "智能整理桌面"); }
        }


        void ReportOrganizeResult(DesktopOrganizeExecution result)
        {
            try
            {
                if (result == null) return;
                string message = "智能整理：成功 " + result.Succeeded + " 项。";
                if (result.Failed > 0)
                {
                    message += "\r\n\r\n失败 " + result.Failed + " 项：";
                    int shown = 0;
                    foreach (DesktopOrganizeExecutionItem item in result.Items)
                    {
                        if (item == null || item.Ok) continue;
                        message += "\r\n  · "
                            + (item.PlanItem == null ? "未知项目" : item.PlanItem.Name)
                            + "（" + (item.Message ?? "失败") + "）";
                        if (++shown >= 6) break;
                    }
                    if (result.Failed > shown)
                        message += "\r\n  · 还有 " + (result.Failed - shown) + " 项…";
                }
                MessageBox.Show(this, message, AppBrand.Text("四叶草 · 智能整理"),
                    MessageBoxButton.OK,
                    result.Failed == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            catch { }
        }


        Button MakeDeskToolButton(string label, string tip, Action onClick, bool primary = false)
        {
            Button b = new Button();
            b.Height = 26;
            b.Padding = new Thickness(12, 0, 12, 0);
            b.Margin = new Thickness(0, 0, Ui.S.Sm, 0);
            b.Cursor = Cursors.Hand;
            b.Background = primary ? Ui.Accent : Ui.GlassStrip;
            b.BorderBrush = primary ? Ui.Accent : Ui.Line;
            b.BorderThickness = new Thickness(primary ? 0 : 1);
            b.Template = MakeButtonTemplate(b.Height / 2);
            b.ToolTip = tip;
            AutomationProperties.SetName(b, label);
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            b.VerticalContentAlignment = VerticalAlignment.Center;
            AutomationProperties.SetHelpText(b, tip);

            TextBlock t = Ui.T(label, 11.5, primary ? Brushes.White : Ui.Sub,
                primary ? FontWeights.SemiBold : FontWeights.Normal);
            t.VerticalAlignment = VerticalAlignment.Center;
            // Shared chrome forwards Padding; no second content margin.
            b.Content = t;

            b.MouseEnter += delegate
            {
                if (primary) b.Opacity = 0.84;
                else if (!b.IsKeyboardFocused) b.Background = Ui.Hover;
            };
            b.MouseLeave += delegate
            {
                b.Opacity = 1;
                if (!primary)
                    b.Background = b.IsKeyboardFocused ? Ui.AccentSoft : Ui.GlassStrip;
            };
            b.GotKeyboardFocus += delegate
            {
                if (primary) b.Opacity = 0.84;
                else b.Background = Ui.AccentSoft;
            };
            b.LostKeyboardFocus += delegate
            {
                if (primary) b.Opacity = b.IsMouseOver ? 0.84 : 1;
                else b.Background = b.IsMouseOver ? Ui.Hover : Ui.GlassStrip;
            };
            b.Click += delegate { if (onClick != null) onClick(); };
            return b;
        }


        void SetDeskNotice(string text)
        {
            try
            {
                if (deskNotice == null) return;
                deskNotice.Text = text ?? "";
                deskNotice.Visibility = string.IsNullOrEmpty(text)
                    ? Visibility.Collapsed : Visibility.Visible;
            }
            catch { }
        }


        /// <summary>当前桌面标签对应的磁盘目录。</summary>
        string CurrentDeskFolder()
        {
            try
            {
                EnsureVirtualDesks();
                if (virtualDesks == null) return null;
                return virtualDesks.FolderOf(current);
            }
            catch { return null; }
        }

        DesktopWorkspace localDesktopWorkspace;
        DesktopWorkspace Workspace()
        {
            if (watcher != null) return watcher.DesktopWorkspace;
            if (localDesktopWorkspace == null)
            {
                AppWatcher localWatcher = new AppWatcher(baseDir, this, settings);
                localDesktopWorkspace = localWatcher.DesktopWorkspace;
            }
            return localDesktopWorkspace;
        }

        internal void ShowDesktopSettings()
        {
            new OrganizeDialog(this, baseDir, settings, watcher, this,
                delegate { RebuildDeskToolRow(); }, OrganizeDialog.Tab.Desktop).Show();
        }

        internal void DesktopWorkspaceUpdated(DesktopWorkspace.Result result)
        {
            if (panelClosed) return;
            if (pinnedFilesView != null && result != null && result.Files != null)
                pinnedFilesView.RelinkMovedPaths(result.Files.Moved);
            if (IsDeskTab(current) && !DeskTransferPending && deskView != null) deskView.Load(current);
            ShowToast("桌面处理：收纳 " + result.Files.MovedCount + " 项，回收应用快捷方式 " + result.Recycled.Count + " 个");
        }


        /// <summary>收纳桌面：先扫描并弹窗确认，再搬运。</summary>
        async void CollectDesktop()
        {
            try
            {
                if (DeskTransferPending || DeskStorageReadOnly) { SetDeskNotice("收纳正在搬运或迁移待核对，当前不能收纳"); return; }
                string dest = CurrentDeskFolder();
                string expectedVolume = virtualDesks == null ? null : virtualDesks.VolumeId;
                var destinationProblem = DeskDestinationCheck(dest, expectedVolume);
                string unavailable = destinationProblem();
                if (unavailable != null) { ReportDeskLocation(current, dest, unavailable); return; }
                if (string.IsNullOrEmpty(dest))
                {
                    MessageBox.Show(this, "当前桌面没有可用的存放目录。", AppBrand.Text("四叶草 · 收纳桌面"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                DesktopWorkspace workspace = Workspace();
                DeskCollector.ScanResult scan;
                DeskTransferPending = true;
                UpdateDeskSelectionActions();
                SetDeskNotice("正在检查 Windows 桌面…");
                try { scan = await StartupManager.RunSta(() => workspace.Preview()); }
                finally { DeskTransferPending = false; UpdateDeskSelectionActions(); SetDeskNotice(""); }
                if (panelClosed || ErrorLog.ShuttingDown) return;
                if (scan.Items.Count == 0)
                {
                    string msg = scan.Unavailable.Count == 0 ? "桌面上没有可处理的项目。" : "没有找到可处理的项目，部分桌面没有读到。";
                    if (scan.Skipped.Count > 0)
                        msg += "\r\n\r\n保留了 " + scan.Skipped.Count + " 个例外、临时或未确认项目，桌面并非完全清空。";
                    string issues = DescribeDeskScan(scan);
                    if (issues.Length != 0) msg += "\r\n\r\n" + issues;
                    MessageBox.Show(this, msg, AppBrand.Text("四叶草 · 收纳桌面"),
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                List<string> paths = ConfirmCollect(scan, dest);
                if (paths == null || paths.Count == 0) return;
                RunDeskTransfer("收纳桌面", delegate { return workspace.Execute(paths, dest, false, destinationProblem); }, delegate(DesktopWorkspace.Result r)
                {
                    if (pinnedFilesView != null && r != null && r.Files != null)
                        pinnedFilesView.RelinkMovedPaths(r.Files.Moved);
                    RefreshDeskAfterMove();
                    string message = "收纳 " + r.Files.MovedCount + " 项；回收应用快捷方式 " + r.Recycled.Count + " 个。";
                    int retained = r.Retained.Count + r.Files.Failed.Count + scan.Skipped.Count
                        + scan.Items.Count - paths.Count;
                    if (retained > 0) message += " 保留或未处理 " + retained + " 项。";
                    if (scan.Unavailable.Count > 0) message += " 有桌面未能读取。";
                    SetDeskNotice(message);
                    if (r.Retained.Count > 0 || !r.Files.AllOk)
                    {
                        string details = message;
                        for (int i = 0; i < r.Retained.Count && i < 6; i++) details += "\r\n" + r.Retained[i] + "：" + r.Reasons[i];
                        for (int i = 0; i < r.Files.Failed.Count && i < 6; i++) details += "\r\n" + r.Files.Failed[i] + "：" + r.Files.Reasons[i];
                        MessageBox.Show(this, details, AppBrand.Text("四叶草 · 桌面处理结果"), MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else ShowToast(message);
                });
            }
            catch (Exception ex) { Ui.LogError(ex, "收纳桌面"); }
        }


        /// <summary>确认弹窗：列出将被收纳的文件名。</summary>
        List<string> ConfirmCollect(DeskCollector.ScanResult scan, string dest)
        {
            try
            {
                Window dlg = AppWindows.Create(AppWindowKind.Confirmation);
                dlg.Title = "收纳桌面";
                dlg.Width = 520;
                dlg.Height = 460;
                dlg.Owner = this;
                dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                dlg.ResizeMode = ResizeMode.CanResize;
                dlg.ShowInTaskbar = false;
                dlg.Background = Ui.Bg;

                Grid root = new Grid();
                root.Margin = new Thickness(Ui.S.Xl);
                root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                root.RowDefinitions.Add(new RowDefinition());
                root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                TextBlock title = Ui.T("将收纳 " + scan.Items.Count + " 个文件到「"
                    + DisplayCategoryName(VirtualDesktopCategory) + "」", 14, Ui.Fg, FontWeights.SemiBold);
                Grid.SetRow(title, 0);
                root.Children.Add(title);

                bool fromOneDrive = scan.Items.Exists(candidate => DeskStorage.IsOneDrivePath(candidate.Path));
                TextBlock path = Ui.T("收纳位置：" + dest + "\r\n文档移动；应用仅回收快捷方式，不删除软件。公共桌面默认不选；同名不覆盖。"
                    + (fromOneDrive ? "\r\n从 OneDrive 移出的项目也可能从其他设备的桌面移除。" : ""), 10.5, Ui.Sub);
                path.TextWrapping = TextWrapping.Wrap;
                path.Margin = new Thickness(0, Ui.S.Xs, 0, Ui.S.Sm);
                Grid.SetRow(path, 1);
                root.Children.Add(path);

                StackPanel choices = new StackPanel();
                List<CheckBox> checks = new List<CheckBox>();
                foreach (DeskCollector.Candidate c in scan.Items)
                {
                    CheckBox check = new CheckBox {
                        Content = (c.ApplicationShortcut ? "回收快捷方式：" : "移入收纳：") + Path.GetFileName(c.Path) + "   （" + c.Source + "）",
                        Tag = c.Path, IsChecked = c.Source != "公共桌面", Foreground = Ui.Fg,
                        Margin = new Thickness(0, Ui.S.Xs, 0, Ui.S.Xs), ToolTip = c.Path
                    };
                    checks.Add(check);
                    choices.Children.Add(check);
                }

                string issues = DescribeDeskScan(scan);
                if (issues.Length != 0)
                {
                    var issueText = Ui.T(issues, 12, Ui.Sub);
                    issueText.TextWrapping = TextWrapping.Wrap;
                    choices.Children.Add(issueText);
                }
                if (scan.Skipped.Count > 0)
                {
                    TextBlock skipped = Ui.T("保留 " + scan.Skipped.Count + " 个例外、临时或未确认项目；公共桌面需手动勾选。", 11, Ui.Sub);
                    skipped.TextWrapping = TextWrapping.Wrap;
                    skipped.Margin = new Thickness(0, Ui.S.Sm, 0, 0);
                    choices.Children.Add(skipped);
                }

                ScrollViewer list = new ScrollViewer { Content = choices };
                list.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                list.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
                list.Background = Ui.SearchBg;
                list.Padding = new Thickness(Ui.S.Sm);
                Grid.SetRow(list, 2);
                root.Children.Add(list);

                bool ok = false;
                StackPanel btns = new StackPanel();
                btns.Orientation = Orientation.Horizontal;
                btns.HorizontalAlignment = HorizontalAlignment.Right;
                btns.Margin = new Thickness(0, Ui.S.Md, 0, 0);

                Button cancel = MakeDeskToolButton("取消", "不做任何改动", delegate { dlg.Close(); });

                Button confirm = MakeDeskToolButton("确认收纳",
                    "把这些文件移进当前收纳目录", delegate { ok = true; dlg.Close(); }, true);
                Action updateSelection = delegate
                {
                    int count = checks.FindAll(check => check.IsChecked == true).Count;
                    title.Text = "处理选中的 " + count + " 项（按下方标明的动作）";
                    confirm.IsEnabled = count > 0;
                };
                foreach (CheckBox check in checks)
                {
                    check.Checked += delegate { updateSelection(); };
                    check.Unchecked += delegate { updateSelection(); };
                }
                updateSelection();
                dlg.Loaded += delegate { cancel.Focus(); };

                btns.Children.Add(cancel);
                btns.Children.Add(confirm);
                Grid.SetRow(btns, 3);
                root.Children.Add(btns);

                dlg.Content = root;
                DialogChrome.Attach(dlg); dlg.ShowDialog();
                return ok ? checks.FindAll(check => check.IsChecked == true).ConvertAll(check => (string)check.Tag) : null;
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "收纳确认弹窗");
                return null;
            }
        }


    }
}
