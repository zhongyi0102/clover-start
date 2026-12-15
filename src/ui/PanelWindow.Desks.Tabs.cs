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
        /// <summary>自定义标签的右键菜单：重命名 / 删除。</summary>
        void ShowTabMenu(string name, FrameworkElement anchor)
        {
            try
            {
                if (DeskTransferPending || DeskStorageReadOnly) return;
                ContextMenu cm = new ContextMenu();
                MenuItem rename = new MenuItem();
                rename.Header = "重命名…";
                rename.Click += delegate
                {
                    try
                    {
                        if (DeskTransferPending || DeskStorageReadOnly) return;
                        string nn = TextPromptDialog.Ask(this, "重命名标签", "新名字（最多 12 字）", name);
                        if (nn == null) return;
                        string err = customTabs.Rename(name, nn);
                        if (err != null)
                        {
                            MessageBox.Show(this, err, AppBrand.Text("四叶草 · 重命名标签"),
                                MessageBoxButton.OK, MessageBoxImage.Information);
                            return;
                        }
                        string renamed = NavTabs.SanitizeName(nn);
                        bool wasCurrent = (current == name);
                        RebuildNav();
                        if (wasCurrent) SwitchCategory(renamed);
                        Ui.Log("重命名标签: " + name + " -> " + renamed);
                    }
                    catch (Exception ex) { Ui.LogError(ex, "重命名标签"); }
                };
                cm.Items.Add(rename);
                MenuItem del = new MenuItem();
                del.Header = "删除";
                del.Click += delegate { DeleteTabWithFiles(name); };
                cm.Items.Add(del);
                cm.PlacementTarget = anchor;
                cm.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                cm.IsOpen = true;
            }
            catch (Exception ex) { Ui.LogError(ex, "标签右键菜单"); }
        }


        /// <summary>
        /// 删除一个自定义标签，并处理它文件夹里的文件。
        ///
        ///   1. 文件夹为空 / 不存在 → 不弹窗，直接删
        ///   2. 「放回桌面」→ 搬文件，全成功才删空文件夹与标签
        ///   3. 「保留在存放文件夹」→ 只删标签与坐标
        ///
        /// 有文件搬不走（被占用等）时**不删标签**，汇总提示后保持现状。
        /// </summary>
        void DeleteTabWithFiles(string name)
        {
            try
            {
                if (DeskTransferPending || DeskStorageReadOnly) return;
                if (customTabs == null) return;
                EnsureVirtualDesks();
                string dir = virtualDesks == null ? null : virtualDesks.FolderOf(name);
                string volume = virtualDesks == null ? null : virtualDesks.VolumeId;
                string issue = virtualDesks == null ? "收纳位置尚未载入" : virtualDesks.StorageProblem(name);
                if (issue != null) { MessageBox.Show(this, issue + "。请先重新连接收纳位置。", "归位 · 删除标签"); return; }

                if (!DeskRemoval.HasContent(dir))
                {
                    DoRemoveTab(name);
                    try
                    {
                        if (DeskStorage.Problem(dir, volume) == null
                            && Directory.GetFileSystemEntries(dir).Length == 0)
                            Directory.Delete(dir, false);
                    }
                    catch { }
                    return;
                }

                DeskDeleteDialog.Choice choice = DeskDeleteDialog.Ask(this, name, dir);
                if (choice == DeskDeleteDialog.Choice.Cancel) return;

                if (choice == DeskDeleteDialog.Choice.KeepInPlace)
                {
                    DoRemoveTab(name);
                    MessageBox.Show(this,
                        "标签已删除。\r\n\r\n文件保留在：\r\n" + dir,
                        AppBrand.Text("四叶草 · 删除标签"),
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    Ui.Log("删除标签（保留文件）: " + name + " -> " + dir);
                    return;
                }

                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolderOption.DoNotVerify);
                DeskRemoval.Result r = DeskRemoval.MoveToDesktop(dir, desktop, volume);

                if (!r.AllOk)
                {
                    string detail = "";
                    for (int i = 0; i < r.Failed.Count && i < 5; i++)
                    {
                        detail += "\r\n  · " + r.Failed[i];
                        if (i < r.Reasons.Count && !string.IsNullOrEmpty(r.Reasons[i]))
                            detail += "（" + r.Reasons[i] + "）";
                    }
                    if (r.Failed.Count > 5) detail += "\r\n  · 还有 " + (r.Failed.Count - 5) + " 项…";

                    MessageBox.Show(this,
                        r.Failed.Count + " 个文件未能放回，仍保留在：\r\n" + dir
                        + "\r\n" + detail
                        + "\r\n\r\n标签暂未删除，请关闭占用这些文件的程序后重试。",
                        AppBrand.Text("四叶草 · 删除标签"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    Ui.Log("删除标签失败（有文件未放回）: " + name + " 失败 " + r.Failed.Count + " 项");
                    return;
                }

                DoRemoveTab(name);
                if (pinnedFilesView != null)
                {
                    pinnedFilesView.RelinkPrefix(dir, desktop);
                    pinnedFilesView.RefreshAvailability();
                }
                Ui.Log("删除标签（已放回桌面 " + r.Moved + " 项）: " + name);
            }
            catch (Exception ex) { Ui.LogError(ex, "删除标签"); }
        }


        /// <summary>只删标签记录与坐标（不动磁盘）。</summary>
        void DoRemoveTab(string name)
        {
            try
            {
                string err = customTabs.Remove(name);
                if (err != null)
                {
                    MessageBox.Show(this, err, AppBrand.Text("四叶草 · 删除标签"),
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                if (virtualDesks != null) virtualDesks.ForgetDesk(name);
                bool wasCurrent = (current == name);
                RebuildNav();
                if (wasCurrent) SwitchCategory("常用");
            }
            catch (Exception ex) { Ui.LogError(ex, "移除标签记录"); }
        }


        /// <summary>
        /// 把历史名称的桌面安全迁移为内置「桌面文件」。
        ///
        /// 依次尝试「虚拟桌面」「桌面」两个旧名。
        /// 只有在目标目录/记录都不存在时才改名；若目标已存在且非空，
        /// 不合并、不覆盖，保留旧目录并记录冲突原因（供面板提示一次）。
        /// </summary>
        void MigrateLegacyVirtualDesktop()
        {
            if (DeskStorageReadOnly) return;
            try
            {
                if (customTabs == null || virtualDesks == null) return;

                if (DeskStorage.Problem(virtualDesks.Root, virtualDesks.VolumeId) != null) return;
                string targetDir = virtualDesks.FolderOf(VirtualDesktopCategory);
                bool targetHasContent = !string.IsNullOrEmpty(targetDir)
                    && Directory.Exists(targetDir)
                    && Directory.GetFileSystemEntries(targetDir).Length > 0;

                foreach (string legacy in LegacyDesktopNames)
                {
                    bool asCustom = customTabs.FindIndex(legacy) >= 0;
                    bool asDesk = virtualDesks.Desks.ContainsKey(legacy);
                    if (!asCustom && !asDesk) continue;

                    string oldDir = virtualDesks.FolderOf(legacy);
                    bool oldHasContent = !string.IsNullOrEmpty(oldDir)
                        && Directory.Exists(oldDir)
                        && Directory.GetFileSystemEntries(oldDir).Length > 0;

                    // 上一次迁移可能已把文件和坐标接管到新名称，但在清理旧标签前
                    // 异常退出，留下“目标有内容 + 旧目录为空”的半收尾状态。
                    // 这时不能重新创建旧桌面再尝试改名；只清理确认无内容的旧壳。
                    if (targetHasContent && !oldHasContent)
                    {
                        try
                        {
                            if (asDesk) virtualDesks.ForgetDesk(legacy);
                            if (!string.IsNullOrEmpty(oldDir) && Directory.Exists(oldDir)
                                && Directory.GetFileSystemEntries(oldDir).Length == 0)
                                Directory.Delete(oldDir, false);

                            RemoveLegacyNavRecord(legacy);
                            Ui.Log("已清理迁移完成后残留的旧标签「" + legacy + "」");
                        }
                        catch (Exception ex)
                        {
                            Ui.LogError(ex, "清理旧桌面残留");
                        }
                        continue;
                    }

                    // 目标已有内容 → 绝不合并。保留旧目录与旧标签，并留下提示。
                    if (targetHasContent && oldHasContent)
                    {
                        string signature = legacy + "|" + oldDir + "|" + targetDir;
                        bool show = deskMigrationNoticeStore == null
                            || deskMigrationNoticeStore.ShouldShow(signature);
                        if (show)
                        {
                            deskMigrationNotice =
                                "「" + legacy + "」和「" + VirtualDesktopCategory + "」里都有文件，"
                                + "为避免覆盖没有自动合并。\r\n\r\n"
                                + "旧文件保留在：\r\n" + oldDir;
                        }
                        Ui.Log("旧标签「" + legacy + "」未迁移：目标「" + VirtualDesktopCategory
                            + "」非空，保留旧目录 " + oldDir
                            + (show ? "（本次提示）" : "（已提示过，不再弹窗）"));
                        continue;
                    }

                    bool targetExists = virtualDesks.Desks.ContainsKey(VirtualDesktopCategory)
                        || (!string.IsNullOrEmpty(targetDir) && Directory.Exists(targetDir));

                    if (targetExists && !targetHasContent)
                    {
                        // 目标目录/记录存在但为空：可以安全接管旧目录。
                        // RenameDesk 会因目标记录已存在而拒绝，因此先移除空记录和空目录。
                        try
                        {
                            virtualDesks.ForgetDesk(VirtualDesktopCategory);
                            if (Directory.Exists(targetDir)
                                && Directory.GetFileSystemEntries(targetDir).Length == 0)
                                Directory.Delete(targetDir, false);
                        }
                        catch (Exception ex)
                        {
                            deskMigrationNotice =
                                "自动迁移失败：无法清理空的目标目录。\r\n\r\n" + targetDir
                                + "\r\n" + ex.Message;
                            Ui.Log("旧标签「" + legacy + "」迁移失败：清空目标目录失败 " + ex.Message);
                            continue;
                        }
                    }

                    // 旧版本可能只有磁盘目录、尚未写入 virtual-desks.json；先纳入记录。
                    if (virtualDesks.EnsureDesk(legacy) == null)
                    {
                        Ui.Log("旧标签「" + legacy + "」迁移失败：无法读取旧目录，保留原数据");
                        continue;
                    }

                    string err = virtualDesks.RenameDesk(legacy, VirtualDesktopCategory);
                    if (err != null)
                    {
                        Ui.Log("旧标签「" + legacy + "」迁移失败（保留原数据）: " + err);
                        continue;
                    }

                    // 只有目标确认存在、源确认消失后，才移除旧标签记录。
                    bool sourceGone = string.IsNullOrEmpty(oldDir) || !Directory.Exists(oldDir);
                    if (!sourceGone)
                    {
                        try
                        {
                            if (Directory.GetFileSystemEntries(oldDir).Length == 0)
                            {
                                Directory.Delete(oldDir, false);
                                sourceGone = !Directory.Exists(oldDir);
                            }
                        }
                        catch { }
                    }
                    bool moved = !string.IsNullOrEmpty(targetDir) && Directory.Exists(targetDir)
                        && sourceGone;
                    if (!moved)
                    {
                        Ui.Log("旧标签「" + legacy + "」迁移后核对失败：保留旧标签记录，请检查 " + targetDir);
                        continue;
                    }

                    RemoveLegacyNavRecord(legacy);

                    targetHasContent = true;
                    Ui.Log("旧标签「" + legacy + "」已迁移为内置「" + VirtualDesktopCategory + "」");
                }
            }
            catch (Exception ex) { Ui.LogError(ex, "迁移旧虚拟桌面"); }
        }


        /// <summary>确保 virtualDesks 已初始化（多处共用）。</summary>
        void EnsureVirtualDesks()
        {
            try
            {
                if (virtualDesksReady) return;
                if (virtualDesks == null)
                {
                    virtualDesks = new VirtualDesks(baseDir);
                    virtualDesks.Load();
                }
                if (string.IsNullOrEmpty(virtualDesks.Root))
                    virtualDesks.Root = VirtualDesks.DefaultRoot(baseDir);

                deskMigrationNoticeStore = new DeskMigrationNotice(baseDir);
                deskMigrationNoticeStore.Load();

                // 这些步骤过去在 PanelWindow 构造函数里执行，会在用户从未使用
                // 桌面收纳时也访问磁盘。现在统一随 VirtualDesks 首次需求执行。
                if (!virtualDesks.IsReadOnly)
                {
                    if (DeskStorage.Problem(virtualDesks.Root, virtualDesks.VolumeId) == null)
                    {
                        MigrateLegacyVirtualDesktop();
                        legacyDeskMigrationChecked = true;
                    }
                    if (virtualDesks.EnsureDesk(VirtualDesktopCategory) != null) virtualDesks.Save();
                }

                // 上次停在旧别名，而别名已成功迁移时，当前页也跟着切到新名称。
                if (IsLegacyDesktopName(current)
                    && (customTabs == null || customTabs.FindIndex(current) < 0))
                {
                    current = VirtualDesktopCategory;
                    SaveLastCategory();
                }

                virtualDesksReady = true;
                if (navStack != null) RebuildNav();
            }
            catch (Exception ex) { Ui.LogError(ex, "初始化虚拟桌面存储"); }
        }


        static bool IsLegacyDesktopName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (string legacy in LegacyDesktopNames)
                if (string.Equals(name, legacy, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }


        /// <summary>
        /// 清理 nav-tabs.json 里的旧别名。通常直接改当前 customTabs；若测试或
        /// 其他临时界面正在使用未保存的标签快照，再从磁盘加载一份做幂等清理。
        /// </summary>
        void RemoveLegacyNavRecord(string legacy)
        {
            try
            {
                if (customTabs != null && customTabs.FindIndex(legacy) >= 0)
                {
                    string err = customTabs.Remove(legacy);
                    if (err == null) return;
                    Ui.Log("清理旧标签「" + legacy + "」失败: " + err);
                }

                NavTabs persisted = new NavTabs(baseDir);
                persisted.Load();
                if (persisted.FindIndex(legacy) < 0) return;
                string persistedError = persisted.Remove(legacy);
                if (persistedError != null)
                    Ui.Log("清理磁盘旧标签「" + legacy + "」失败: " + persistedError);
            }
            catch (Exception ex) { Ui.LogError(ex, "清理旧桌面标签记录"); }
        }


        // ========== 存放目录（设置窗口用）==========

    }
}
