using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Clover
{
    partial class DesktopCleaner
    {
        // ========== 处理 ==========

        void ProcessBatch(List<string> batch)
        {
            if (DeskMigrationJournal.IsPending(settings.BaseDirectory)) return;
            FileOperationLifetime.Scope scope;
            try { scope = FileOperationLifetime.Enter("回收桌面快捷方式"); } catch (Exception) { return; }
            using (scope)
            {
            List<Dictionary<string, object>> removedOk = new List<Dictionary<string, object>>();

            foreach (string path in batch)
            {
                try
                {
                    if (DeskStorage.IsOneDrivePath(path) || !ProcessOne(path, removedOk)) continue;
                }
                catch (Exception ex)
                {
                    try { Log.Warn("处理桌面快捷方式失败: " + path + " -> " + ex.Message); } catch { }
                }
            }

            if (removedOk.Count > 0)
            {
                SaveSettings();
                NotifyShell();

                try
                {
                    if (!FileOperationLifetime.Stopping && OnRemoved != null) OnRemoved(removedOk);
                }
                catch (Exception ex)
                {
                    try { Log.Warn("桌面移除回调失败: " + ex.Message); } catch { }
                }
            }
            }
        }

        // 显式收纳不依赖自动开关，但复用同样的身份核对与回收站安全路径。
        public bool CleanManual(string path)
        {
            FileOperationLifetime.Scope scope;
            try { scope = FileOperationLifetime.Enter("回收桌面入口 " + path); } catch (Exception) { return false; }
            using (scope)
            {
            List<Dictionary<string, object>> removed = new List<Dictionary<string, object>>();
            bool ok = ProcessOne(path, removed);
            if (ok) { SaveSettings(); NotifyShell(); }
            return ok;
            }
        }

        /// <summary>处理单个文件。返回是否真的移除了。</summary>
        bool ProcessOne(string path, List<Dictionary<string, object>> removedOk)
        {
            try
            {
                if (settings.DesktopOperationsSuspended || DeskMigrationJournal.IsPending(settings.BaseDirectory)) return false;
                if (FileOperationLifetime.CancellationRequested) return false;
                if (!File.Exists(path)) return false;
                if (DeskStorage.SourceIssue(File.GetAttributes(path)) != null) return false;
                if (!IsTargetExt(path)) return false;
                if (IsTempFile(path)) return false;
                if (IsExempt(path)) return false;

                // ★ 保留名单：永远跳过
                lock (settings)
                {
                    if (DesktopKeep.IsKept(settings.DesktopKeepTargets, path)) return false;
                    if (settings.DesktopKeepPaths.Exists(p => string.Equals(DesktopKeep.NormalizeKey(p),
                        DesktopKeep.NormalizeKey(path), StringComparison.OrdinalIgnoreCase))) return false;
                }
                if (!WaitUnlocked(path)) return false;
                if (DesktopContentRules.Classify(path) != DesktopContentKind.Application) return false;
                string fingerprint = DesktopContentRules.Fingerprint(path);
                if (string.IsNullOrEmpty(fingerprint)) return false;
                // 桌面入口交接成功前绝不清理；未挂接登记器时安全地保留原处。
                if (EnsureApplicationEntry == null || !EnsureApplicationEntry(path)) return false;
                if (DesktopContentRules.Fingerprint(path) != fingerprint) return false;

                string target = DesktopKeep.ResolveTarget(path);
                bool isPublic = DesktopKeep.IsPublicDesktop(path);

                // ---- 移到回收站 ----
                FileOps.OpResult r = FileOps.Delete(
                    new List<string> { path }, null, IntPtr.Zero);

                if (!r.Ok)
                {
                    if (isPublic && !FileOperationLifetime.CancellationRequested)
                    {
                        // 公共桌面被拒：不自动提权、不弹 UAC，记为待处理
                        AddPending(path, target);
                        SaveSettings();
                    }
                    else
                    {
                        try { Log.Warn("移除桌面快捷方式被拒: " + path + " -> " + r.Message); } catch { }
                    }
                    return false;
                }

                // ---- 记录 ----
                Dictionary<string, object> rec = new Dictionary<string, object>();
                rec["name"] = SafeFileName(path);
                rec["lnkPath"] = path;
                rec["targetPath"] = target ?? "";
                rec["removedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                rec["fromPublic"] = isPublic;
                RecycleReceipt receipt = r.Items.Count == 1 ? r.Items[0].Receipt : null;
                if (receipt != null) receipt.Store(rec);

                lock (settings) { settings.DesktopRemoved.Add(rec); TrimRemoved(); }
                removedOk.Add(rec);

                return true;
            }
            catch (Exception ex)
            {
                try { Log.Warn("移除桌面快捷方式异常: " + path + " -> " + ex.Message); } catch { }
                return false;
            }
        }

        /// <summary>
        /// 等文件不再被占用（安装程序可能还在写）。
        /// 返回 false = 重试用尽仍被占用，本次跳过。
        /// </summary>
        bool WaitUnlocked(string path)
        {
            for (int i = 0; i < MaxRetries; i++)
            {
                if (FileOperationLifetime.CancellationRequested) return false;
                try
                {
                    using (FileStream fs = new FileStream(path, FileMode.Open,
                        FileAccess.Read, FileShare.None))
                    {
                        return true;   // 能独占打开 = 写完了
                    }
                }
                catch (FileNotFoundException) { return false; }
                catch (DirectoryNotFoundException) { return false; }
                catch
                {
                    // 被占用 → 等一下再试
                    if (i < MaxRetries - 1)
                    {
                        try { System.Threading.Thread.Sleep(RetryDelayMs); } catch { }
                    }
                }
            }
            return false;
        }

        void AddPending(string path, string target)
        {
            lock (settings)
            try
            {
                // 已有同路径的待处理项 → 不重复加
                foreach (object o in settings.DesktopPendingAdmin)
                {
                    Dictionary<string, object> d = o as Dictionary<string, object>;
                    if (d == null) continue;
                    string p = d.ContainsKey("lnkPath") ? Convert.ToString(d["lnkPath"]) : null;
                    if (string.Equals(p, path, StringComparison.OrdinalIgnoreCase)) return;
                }

                Dictionary<string, object> rec = new Dictionary<string, object>();
                rec["name"] = SafeFileName(path);
                rec["lnkPath"] = path;
                rec["targetPath"] = target ?? "";
                rec["removedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                rec["fromPublic"] = true;
                settings.DesktopPendingAdmin.Add(rec);
            }
            catch { }
        }

        void TrimRemoved()
        {
            try
            {
                while (settings.DesktopRemoved.Count > MaxRemovedRecords)
                    settings.DesktopRemoved.RemoveAt(0);   // 丢最旧
            }
            catch { }
        }

        // ========== 启动补扫 ==========

        /// <summary>
        /// 启动时补扫。**范围严格限定**，避免把用户早放好的东西清掉。
        ///
        /// 判定规则（按需求 4.2 + 4.5 的补充）：
        ///   · 开关关闭 → 不扫
        ///   · 子选项勾选（DesktopCleanExisting=true）→ 只处理创建时间晚于
        ///     `DesktopEnabledAt` 的（首次开启时「清理现有」已处理过旧的）
        ///   · 子选项未勾选 → 同样只处理晚于 `DesktopEnabledAt` 的
        ///     （现有的一律视为用户的）
        ///
        /// 两种情况都再叠加 `DesktopLastScan`：只处理晚于上次扫描的，
        /// 即"应用没运行期间新增的"。
        ///
        /// 最终取 `max(DesktopEnabledAt, DesktopLastScan)` 作为时间下限。
        /// </summary>
        public void SweepOnce(string reason)
        {
            if (settings != null && DeskMigrationJournal.IsPending(settings.BaseDirectory)) return;
            try
            {
                if (settings == null || !settings.DesktopCleanEnabled) return;

                // 先让保留名单跟随手动删除失效（用户自己删掉的条目）
                PruneKeepList();

                DateTime since = ComputeSweepSince();

                List<string> candidates = new List<string>();
                foreach (string dir in DesktopKeep.DesktopDirs())
                {
                    try
                    {
                        if (!Directory.Exists(dir)) continue;

                        string[] files;
                        try { files = Directory.GetFiles(dir, "*.*", SearchOption.TopDirectoryOnly); }
                        catch { continue; }   // 无权限目录直接跳过

                        foreach (string f in files)
                        {
                            try
                            {
                                if (!IsTargetExt(f)) continue;
                                if (IsTempFile(f)) continue;
                                if (DesktopKeep.IsKept(settings.DesktopKeepTargets, f)) continue;

                                // 只处理「新增」的：创建时间晚于下限
                                DateTime created;
                                try { created = File.GetCreationTime(f); }
                                catch { continue; }

                                if (created <= since) continue;   // 早就存在 → 不碰

                                candidates.Add(f);
                            }
                            catch { }
                        }
                    }
                    catch (Exception ex)
                    {
                        try { Log.Warn("补扫桌面目录失败: " + dir + " -> " + ex.Message); } catch { }
                    }
                }

                if (candidates.Count > 0)
                {
                    try { Log.Info("桌面补扫(" + reason + ")：处理 " + candidates.Count + " 个新增快捷方式"); }
                    catch { }
                    ProcessBatch(candidates);
                }

                // 记录本次扫描时间
                settings.DesktopLastScan = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                SaveSettings();
            }
            catch (Exception ex)
            {
                try { Log.Warn("桌面补扫失败: " + ex.Message); } catch { }
            }
        }

        /// <summary>
        /// 算出补扫的时间下限：取 `DesktopEnabledAt` 与 `DesktopLastScan` 的较大者。
        /// 两者都解析不出 → 用「现在」（等于不处理任何现有文件，最保守）。
        /// </summary>
        DateTime ComputeSweepSince()
        {
            DateTime a = ParseTime(settings.DesktopEnabledAt);
            DateTime b = ParseTime(settings.DesktopLastScan);

            if (a == DateTime.MinValue && b == DateTime.MinValue)
                return DateTime.Now;    // 都没记录 → 不碰任何现有文件

            if (a == DateTime.MinValue) return b;
            if (b == DateTime.MinValue) return a;
            return a > b ? a : b;
        }

        static DateTime ParseTime(string s)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(s)) return DateTime.MinValue;
                DateTime t;
                if (DateTime.TryParse(s, out t)) return t;
                return DateTime.MinValue;
            }
            catch { return DateTime.MinValue; }
        }

        // ========== 开关切换 ==========

        /// <summary>
        /// 总开关从关 → 开时调用。
        ///
        /// 记录 `DesktopEnabledAt`，并按子选项决定是否立即清理现有的。
        /// </summary>
        public void OnEnabled()
        {
            try
            {
                settings.DesktopCleanEnabled = true;
                settings.DesktopEnabledAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

                // 开启前先清理失效名单（用户自己删掉的条目）
                PruneKeepList();

                if (settings.DesktopCleanExisting)
                {
                    // 「同时清理现有的」→ 全部处理（不受创建时间限制）
                    CleanAllExisting();
                }

                settings.DesktopLastScan = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                SaveSettings();
                Start();
            }
            catch (Exception ex)
            {
                try { Log.Warn("开启桌面清理失败: " + ex.Message); } catch { }
            }
        }

        /// <summary>总开关关闭：停止监听，释放 watcher。</summary>
        public void OnDisabled()
        {
            try
            {
                settings.DesktopCleanEnabled = false;
                Stop();
                SaveSettings();
            }
            catch (Exception ex)
            {
                try { Log.Warn("关闭桌面清理失败: " + ex.Message); } catch { }
            }
        }

        /// <summary>清理桌面上**全部**现有快捷方式（忽略创建时间）。</summary>
        void CleanAllExisting()
        {
            try
            {
                List<string> all = new List<string>();
                foreach (string dir in DesktopKeep.DesktopDirs())
                {
                    try
                    {
                        if (!Directory.Exists(dir)) continue;
                        string[] files;
                        try { files = Directory.GetFiles(dir, "*.*", SearchOption.TopDirectoryOnly); }
                        catch { continue; }

                        foreach (string f in files)
                        {
                            try
                            {
                                if (!IsTargetExt(f)) continue;
                                if (IsTempFile(f)) continue;
                                if (DesktopKeep.IsKept(settings.DesktopKeepTargets, f)) continue;
                                all.Add(f);
                            }
                            catch { }
                        }
                    }
                    catch { }
                }

                if (all.Count > 0)
                {
                    try { Log.Info("桌面清理（现有）：处理 " + all.Count + " 个快捷方式"); } catch { }
                    ProcessBatch(all);
                }
            }
            catch (Exception ex)
            {
                try { Log.Warn("清理现有桌面快捷方式失败: " + ex.Message); } catch { }
            }
        }

        // ========== 公共桌面待处理 ==========

        /// <summary>
        /// 处理待处理的公共桌面快捷方式（用户在设置里点了「点此处理」之后调用）。
        ///
        /// 提权操作仍进入回收站，调用方应明确说明会显示 Windows 权限提示。
        /// </summary>
        public int ProcessPendingAdmin(out int failed)
        {
            failed = 0;
            int ok = 0;
            FileOperationLifetime.Scope scope = null;
            try
            {
                scope = FileOperationLifetime.Enter("提权回收桌面入口");
                List<object> pend = new List<object>(settings.DesktopPendingAdmin);
                List<object> stillFail = new List<object>();
                List<object> ready = new List<object>();
                List<string> paths = new List<string>();

                foreach (object o in pend)
                {
                    Dictionary<string, object> d = o as Dictionary<string, object>;
                    if (d == null) continue;

                    string path = d.ContainsKey("lnkPath") ? Convert.ToString(d["lnkPath"]) : null;
                    if (string.IsNullOrWhiteSpace(path)) continue;

                    string fingerprint = DesktopContentRules.Fingerprint(path);
                    if (DesktopContentRules.Classify(path) != DesktopContentKind.Application
                        || string.IsNullOrEmpty(fingerprint)
                        || EnsureApplicationEntry == null || !EnsureApplicationEntry(path)
                        || DesktopContentRules.Fingerprint(path) != fingerprint)
                    {
                        stillFail.Add(o);
                        failed++;
                        continue;
                    }
                    ready.Add(o);
                    paths.Add(path);
                }

                FileOps.OpResult recycled = paths.Count == 0 ? null
                    : FileOps.DeleteElevated(paths, null, IntPtr.Zero);
                for (int i = 0; i < ready.Count; i++)
                {
                    object o = ready[i];
                    Dictionary<string, object> d = o as Dictionary<string, object>;
                    string path = paths[i];
                    FileOps.ItemResult item = recycled == null ? null : recycled.Items.Find(delegate(FileOps.ItemResult value)
                    {
                        return value != null && string.Equals(value.Path, path, StringComparison.OrdinalIgnoreCase);
                    });
                    if (item == null || item.Outcome != FileOps.ItemOutcome.Succeeded)
                    {
                        failed++;
                        stillFail.Add(o);
                        continue;
                    }

                    ok++;
                    d["removedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    if (item.Receipt != null) item.Receipt.Store(d);
                    lock (settings) settings.DesktopRemoved.Add(d);
                }

                lock (settings) { settings.DesktopPendingAdmin = stillFail; TrimRemoved(); SaveSettings(); }

                if (ok > 0) NotifyShell();
            }
            catch (Exception ex)
            {
                try { Log.Warn("提权处理待办失败: " + ex.Message); } catch { }
            }
            finally { if (scope != null) { if (failed > 0) scope.Fail(); scope.Dispose(); } }
            return ok;
        }

        // ========== 通知资源管理器 ==========

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);

        const int SHCNE_ASSOCCHANGED = 0x08000000;
        const int SHCNE_UPDATEDIR = 0x00001000;
        const uint SHCNF_PATHW = 0x0005;
        const uint SHCNF_FLUSH = 0x1000;

        /// <summary>通知资源管理器刷新桌面。</summary>
        void NotifyShell()
        {
            try
            {
                foreach (string dir in DesktopKeep.DesktopDirs())
                {
                    try
                    {
                        SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW | SHCNF_FLUSH, dir, IntPtr.Zero);
                    }
                    catch { }
                }
            }
            catch { }
        }

        // ========== 辅助 ==========

        void SaveSettings()
        {
            try { if (settings != null) settings.Save(); }
            catch (Exception ex)
            {
                try { Log.Warn("保存桌面清理设置失败: " + ex.Message); } catch { }
            }
        }

        static string SafeFileName(string path)
        {
            try { return Path.GetFileName(path); }
            catch { return path ?? ""; }
        }
    }
}
