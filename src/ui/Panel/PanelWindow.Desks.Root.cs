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
        /// <summary>当前「桌面文件」存放根目录；未初始化时返回默认值。</summary>
        public string DeskRootPath()
        {
            try
            {
                EnsureVirtualDesks();
                if (virtualDesks == null) return "";
                return virtualDesks.Root ?? "";
            }
            catch { return ""; }
        }

        internal string DeskRootIssue()
        {
            EnsureVirtualDesks();
            return virtualDesks == null ? "收纳位置尚未载入" : DeskStorage.Problem(virtualDesks.Root, virtualDesks.VolumeId);
        }


        /// <summary>所有已登记的桌面名（内置 + 自定义标签），用于盘点与迁移。</summary>
        List<string> DeskNamesSnapshot()
        {
            List<string> names = new List<string>();
            try
            {
                EnsureVirtualDesks();
                if (virtualDesks != null)
                {
                    foreach (KeyValuePair<string, VirtualDesks.Desk> kv in virtualDesks.Desks)
                        if (!string.IsNullOrEmpty(kv.Key)) names.Add(kv.Key);
                }

                // 标签在 nav-tabs 里但还没登记成桌面的，也算 —— 它们的目录同样要跟着走
                if (customTabs != null)
                {
                    foreach (NavTabs.Tab t in customTabs.Items)
                    {
                        if (t == null || string.IsNullOrEmpty(t.Name)) continue;
                        bool exists = false;
                        foreach (string n in names)
                        {
                            if (string.Equals(n, t.Name, StringComparison.OrdinalIgnoreCase))
                            { exists = true; break; }
                        }
                        if (!exists) names.Add(t.Name);
                    }
                }

                bool hasBuiltin = false;
                foreach (string n in names)
                {
                    if (string.Equals(n, VirtualDesktopCategory, StringComparison.OrdinalIgnoreCase))
                    { hasBuiltin = true; break; }
                }
                if (!hasBuiltin) names.Add(VirtualDesktopCategory);
            }
            catch { }
            return names;
        }


        /// <summary>
        /// 切换「桌面文件」存放目录（带三选一弹窗）。
        ///
        /// 流程：校验 → 盘点（几个桌面 / 几个文件）→ 三选一 → 迁移或只改指针 → 刷新。
        ///
        /// 返回：
        ///   null = 用户取消（调用方什么都不用做，不必提示）
        ///   ""   = 成功
        ///   其他 = 失败原因（原样给用户看）
        /// </summary>
        public async System.Threading.Tasks.Task<string> ChangeDeskRoot(Window owner, string newRoot)
        {
            try
            {
                if (DeskTransferPending) return "正在搬运内容，请完成后再更改目录。";
                if (DeskStorageReadOnly) return "目录迁移待核对，当前只读；请先核对 config\\desk-migration.json 中的新旧位置。";
                EnsureVirtualDesks();
                if (virtualDesks == null) return "存放目录还没初始化，稍后再试。";

                string oldRoot = virtualDesks.Root;

                DeskRootChange.Check check = DeskRootChange.Validate(newRoot, oldRoot);
                if (!check.Ok) return check.Message;
                string targetVolume = DeskStorage.Volume(check.Full);

                List<string> names = DeskNamesSnapshot();
                DeskTransferPending = true;
                virtualDesks.WriteSuspended = true;
                settings.DesktopOperationsSuspended = true;
                UpdateDeskSelectionActions();
                SetDeskNotice("正在盘点目录…请勿重复操作");
                try
                {
                    DeskRootChange.Plan plan = await FileOperationLifetime.RunStaAsync("盘点收纳目录", () => DeskRootChange.Inspect(oldRoot, names));
                    plan.TargetVolume = targetVolume;
                    if (panelClosed || ErrorLog.ShuttingDown || (owner != null && !owner.IsVisible)) return null;
                    DeskRootDialog.Choice choice = DeskRootDialog.Ask(owner, oldRoot, check.Full, plan);
                    if (choice == DeskRootDialog.Choice.Cancel) return null;
                    virtualDesks.WriteSuspended = false;
                    DeskTransferPending = false;
                    return await ApplyDeskRootChangeAsync(oldRoot, check.Full, names, plan, choice);
                }
                finally { settings.DesktopOperationsSuspended = false; virtualDesks.WriteSuspended = false; DeskTransferPending = false; if (!panelClosed && !ErrorLog.ShuttingDown) UpdateDeskSelectionActions(); }
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "切换桌面存放目录");
                return "切换失败：" + ex.Message;
            }
        }


        /// <summary>
        /// 三选一已经定下来的执行部分（不弹窗，可被测试直接调用）。
        ///
        /// 返回约定同 <see cref="ChangeDeskRoot"/>。
        /// </summary>
        internal string ApplyDeskRootChange(string oldRoot, string newRoot,
            List<string> names, DeskRootChange.Plan plan, DeskRootDialog.Choice choice)
        {
            if (DeskTransferPending) return "正在搬运内容，请完成后再更改目录。";
            if (names == null) names = DeskNamesSnapshot();
            string result = ExecuteDeskRootChange(virtualDesks, oldRoot, newRoot, names, plan, choice);
            RefreshDeskRootView();
            return result;
        }

        internal async System.Threading.Tasks.Task<string> ApplyDeskRootChangeAsync(string oldRoot, string newRoot,
            List<string> names, DeskRootChange.Plan plan, DeskRootDialog.Choice choice)
        {
            if (DeskTransferPending || panelClosed || ErrorLog.ShuttingDown) return "正在搬运或已停止，请勿重复操作";
            if (DeskStorageReadOnly) return "目录迁移待核对，当前只读";
            if (choice == DeskRootDialog.Choice.Cancel) return null;
            VirtualDesks snapshot = virtualDesks.Snapshot();
            DeskTransferPending = true;
            virtualDesks.WriteSuspended = true;
            settings.DesktopOperationsSuspended = true;
            UpdateDeskSelectionActions();
            SetDeskNotice("正在迁移目录…正在核对内容，请勿重复操作");
            try
            {
                string result = await FileOperationLifetime.RunStaAsync("更改收纳根目录", () => ExecuteDeskRootChange(snapshot, oldRoot, newRoot, names, plan, choice));
                if (!panelClosed && !ErrorLog.ShuttingDown)
                {
                    virtualDesks.Root = snapshot.Root;
                    virtualDesks.VolumeId = snapshot.VolumeId;
                    virtualDesks.Desks = snapshot.Desks;
                    if (result == "" && choice == DeskRootDialog.Choice.Migrate)
                    {
                        if (pinnedFilesView != null) pinnedFilesView.RelinkPrefix(oldRoot, newRoot);
                        else
                        {
                            PinnedFilesStore pinnedStore = new PinnedFilesStore(baseDir);
                            pinnedStore.Load();
                            pinnedStore.RelinkPrefix(oldRoot, newRoot);
                        }
                    }
                    RefreshDeskRootView();
                    SetDeskNotice(result == "" ? "存放目录已更新" : result);
                }
                return result;
            }
            finally { settings.DesktopOperationsSuspended = false; virtualDesks.WriteSuspended = false; DeskTransferPending = false; if (!panelClosed && !ErrorLog.ShuttingDown) UpdateDeskSelectionActions(); }
        }

        void RefreshDeskRootView()
        {
            if (panelClosed || ErrorLog.ShuttingDown) return;
            try { if (IsDeskTab(current)) { if (deskView != null) deskView.Load(current); RebuildDeskToolRow(); } } catch { }
        }

        string ExecuteDeskRootChange(VirtualDesks storage, string oldRoot, string newRoot,
            List<string> names, DeskRootChange.Plan plan, DeskRootDialog.Choice choice)
        {
            FileOperationLifetime.Scope operation = null;
            try
            {
                if (storage == null) return "存放目录还没初始化，稍后再试。";
                if (storage.IsReadOnly) return "目录迁移待核对，当前只读；请先核对新旧位置。";
                if (choice == DeskRootDialog.Choice.Cancel) return null;
                operation = FileOperationLifetime.Enter("更改收纳根目录 " + oldRoot + " → " + newRoot);
                if (plan == null) plan = new DeskRootChange.Plan();
                if (names == null) names = new List<string>();
                string targetVolume = plan.TargetVolume ?? DeskStorage.Volume(newRoot);
                DeskStorage.RequireDirectory(newRoot, targetVolume);

                if (choice == DeskRootDialog.Choice.Migrate)
                {
                    string unavailable = DeskStorage.Problem(oldRoot, storage.VolumeId);
                    if (unavailable != null) { operation.Fail(); return unavailable + "，没有搬运文件。"; }
                    foreach (string name in names)
                    {
                        if (!storage.Desks.ContainsKey(name)) continue;
                        string missing = storage.StorageProblem(name);
                        if (missing != null) { operation.Fail(); return "「" + name + "」：" + missing + "。没有搬运文件。"; }
                    }
                    DeskRootChange.Result r = DeskRootChange.Migrate(oldRoot, newRoot, plan.Desks, baseDir, storage.VolumeId, targetVolume);
                    if (!r.AllOk)
                    {
                        operation.Fail();
                        string msg = "迁移没有完成，存放目录保持不变。";
                        for (int i = 0; i < r.Failed.Count && i < 6; i++)
                        {
                            msg += "\r\n  · " + r.Failed[i];
                            if (i < r.Reasons.Count && !string.IsNullOrEmpty(r.Reasons[i]))
                                msg += "（" + r.Reasons[i] + "）";
                        }
                        try { Log.Warn("切换桌面存放目录失败: " + msg.Replace("\r\n", " ")); } catch { }
                        return msg;
                    }
                }

                // 到这里才动 root：前面任何一步失败都不会留下「半搬」状态
                string previousVolume = storage.VolumeId;
                storage.Root = newRoot;
                storage.VolumeId = targetVolume;
                if (!(choice == DeskRootDialog.Choice.Migrate ? storage.SaveMigrationCommit() : storage.SaveChecked(true)))
                {
                    storage.Root = oldRoot;
                    storage.VolumeId = previousVolume;
                    operation.Fail();
                    return "新根目录保存失败；迁移记录保留，启动时会核对恢复。请核对新旧位置。";
                }
                if (choice == DeskRootDialog.Choice.Migrate) DeskMigrationJournal.Complete(baseDir, newRoot);

                // 新目录下补齐每个桌面的文件夹（迁移时已存在，只改指针时是新建）
                foreach (string n in names)
                {
                    try { storage.EnsureDesk(n, true); } catch { }
                }
                if (!storage.SaveChecked(true)) { operation.Fail(); return "根目录已更新，但桌面记录保存失败；请核对配置。"; }

                try
                {
                    Log.Info("桌面存放目录已切换: " + oldRoot + " → " + newRoot
                        + "（" + (choice == DeskRootDialog.Choice.Migrate
                            ? "已迁移 " + plan.DeskCount + " 个桌面 / " + plan.Files + " 个文件"
                            : "只改指针，文件留在原处") + "）");
                }
                catch { }

                return "";
            }
            catch (Exception ex)
            {
                if (operation != null) operation.Fail();
                Log.Warn("执行桌面存放目录切换：" + ex.Message);
                return "切换失败：" + ex.Message;
            }
            finally { if (operation != null) operation.Dispose(); }
        }


    }
}
