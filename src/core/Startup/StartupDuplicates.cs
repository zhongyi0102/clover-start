using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Clover
{
    /// <summary>同目标只是候选重复；只有用户选定的可核对自有任务允许删除。</summary>
    static class StartupDuplicates
    {
        internal interface IPlatform : ManagedStartup.IPlatform
        {
            void Backup(StartupManager.Entry expected, string directory);
        }
        internal sealed class Group
        {
            public string Target;
            public readonly List<StartupManager.Entry> Entries = new List<StartupManager.Entry>();
            public StartupManager.Entry Recommended
            {
                get { return Entries.Where(e => e.ManagedPlan != null).OrderByDescending(e => e.State == StartupManager.State.Enabled)
                    .ThenByDescending(e => e.CreatedUtc).ThenBy(e => e.Id, StringComparer.Ordinal).FirstOrDefault(); }
            }
        }
        internal sealed class Result
        {
            public bool Success;
            public string Message = "", BackupDirectory = "";
            public readonly List<string> Removed = new List<string>();
        }
        internal static string TargetKey(string executable)
        {
            try { return ManagedStartup.ExecutablePath(executable).TrimEnd('\\'); }
            catch { return ""; }
        }
        internal static bool SameTarget(string a, string b)
        { string key = TargetKey(a); return key.Length != 0 && string.Equals(key, TargetKey(b), StringComparison.OrdinalIgnoreCase); }
        internal static List<Group> Find(StartupManager.Inventory inventory)
        {
            return inventory.Entries.Where(e => e.Kind == StartupManager.Kind.Run || e.Kind == StartupManager.Kind.StartupFolder || e.Kind == StartupManager.Kind.Task)
                .Select(e => new { Entry = e, Key = TargetKey(e.Executable) }).Where(e => e.Key.Length != 0)
                .GroupBy(e => CandidateKey(e.Entry, e.Key), StringComparer.OrdinalIgnoreCase).Where(g => g.Select(e => e.Entry.Id).Distinct().Count() > 1)
                .Select(g => { Group result = new Group { Target = g.First().Key }; result.Entries.AddRange(g.Select(e => e.Entry).GroupBy(e => e.Id).Select(e => e.First())); return result; }).ToList();
        }
        static string CandidateKey(StartupManager.Entry entry, string target)
        {
            string name = Path.GetFileName(target).ToLowerInvariant();
            // A command host is not the app it starts. Different scripts/DLLs must not appear as one application.
            bool host = name == "powershell.exe" || name == "pwsh.exe" || name == "cmd.exe" || name == "rundll32.exe"
                || name == "wscript.exe" || name == "cscript.exe" || name == "mshta.exe" || name == "regsvr32.exe";
            return host && entry.ManagedPlan == null ? target + "|host|" + StartupManager.Hash(entry.Arguments ?? "") + "|" + entry.UserSid + "|" + entry.AllUsers : target;
        }
        internal static Group For(StartupManager.Inventory inventory, StartupManager.Entry entry)
        { return entry == null ? null : Find(inventory).FirstOrDefault(g => g.Entries.Any(e => e.Id == entry.Id)); }
        internal static string Policy(StartupManager.Entry entry)
        {
            ManagedStartup.Plan p = entry.ManagedPlan;
            return entry.Name + " · " + entry.Status + (p == null ? " · 原有／未核对入口" : " · " + ManagedStartup.Mode(p)
                + " · 延迟 " + p.DelaySeconds + " 秒 · " + (p.KeepRunning ? "保持运行" : "失败恢复") + " " + p.RestartCount + " 次 · 参数：" + (p.Arguments.Length == 0 ? "无" : p.Arguments))
                + "\n" + entry.Location;
        }
        // Serializes registration of the same local target across the main process and the UAC helper.
        internal static IDisposable EnterTarget(string executable, string sid)
        {
            Mutex mutex = new Mutex(false, "Local\\CloverStart.StartupTarget." + StartupManager.Hash(sid + "|" + TargetKey(executable).ToUpperInvariant()).Replace('/', '_').Replace('+', '-'));
            bool acquired = false;
            try { try { acquired = mutex.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new IOException("同一程序的自启操作正在进行，请等待后刷新；不重复登记。");
                return new MutexScope(mutex); }
            catch { mutex.Dispose(); throw; }
        }
        sealed class MutexScope : IDisposable
        {
            Mutex mutex;
            internal MutexScope(Mutex mutex) { this.mutex = mutex; }
            public void Dispose() { if (mutex != null) { mutex.ReleaseMutex(); mutex.Dispose(); mutex = null; } }
        }
        internal static Result RemoveExtras(IPlatform platform, StartupManager.Entry keep, IEnumerable<StartupManager.Entry> extra, string backupRoot)
        {
            Result result = new Result();
            try
            {
                StartupManager.Entry[] victims = extra.Select(e => e.Copy()).ToArray();
                if (keep == null || keep.ManagedPlan == null || keep.Kind != StartupManager.Kind.Task || keep.Location != ManagedStartup.Prefix + keep.ManagedPlan.Id
                    || victims.Length == 0 || victims.Length > 200
                    || victims.Select(e => e.Id).Distinct().Count() != victims.Length) throw new IOException("请选择可核对的归位保留入口和1至200条重复任务。");
                ManagedStartup.Validate(keep.ManagedPlan);
                foreach (StartupManager.Entry victim in victims) ManagedStartup.Validate(victim.ManagedPlan);
                if (victims.Any(e => e.ManagedPlan == null || e.Kind != StartupManager.Kind.Task || e.Id == keep.Id
                    || e.Location != ManagedStartup.Prefix + e.ManagedPlan.Id || e.ManagedPlan.UserSid != keep.ManagedPlan.UserSid
                    || e.ManagedPlan.Runner != keep.ManagedPlan.Runner || !SameTarget(e.Executable, keep.Executable)))
                    throw new IOException("只允许去除同一目标、账户与运行器的归位自有任务；原有／未知入口不能自动删除。");
                if (keep.State == StartupManager.State.Unknown || victims.Any(e => e.State == StartupManager.State.Unknown)
                    || keep.State != StartupManager.State.Enabled && victims.Any(e => e.State == StartupManager.State.Enabled))
                    throw new IOException("不能用禁用／未知入口替代已启用入口，请选定已启用的保留项。");
                lock (StartupStateHub.Gate)
                using (EnterTarget(keep.Executable, keep.ManagedPlan.UserSid))
                {
                    StartupManager.Inventory inventory = platform.Scan();
                    if (inventory.Warnings.Count != 0) throw new IOException("部分来源未完整读取，停止去重；请刷新核对。");
                    RequireSame(platform, keep);
                    foreach (StartupManager.Entry victim in victims) RequireSame(platform, victim);
                    string root = Path.GetFullPath(backupRoot);
                    if (!Path.IsPathRooted(backupRoot) || root.StartsWith("\\\\", StringComparison.Ordinal)) throw new IOException("备份位置必须是完整本地目录。");
                    result.BackupDirectory = Path.Combine(root, "startup-dedup-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(result.BackupDirectory);
                    // Finish all recoverable exports before the first removal. A failed backup never authorizes deletion.
                    foreach (StartupManager.Entry victim in victims) platform.Backup(victim, result.BackupDirectory);
                    JsonIO.WriteResult manifest = JsonIO.WriteAtomicStrict(Path.Combine(result.BackupDirectory, "manifest.json"),
                        new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(new { Keep = keep.Location, RemovedCandidates = victims.Select(e => e.Location).ToArray(), CreatedUtc = DateTime.UtcNow }));
                    if (!manifest.Success) throw new IOException("去重备份清单保存失败：" + manifest.ErrorMessage);
                    foreach (StartupManager.Entry victim in victims)
                    {
                        RequireSame(platform, keep); RequireSame(platform, victim);
                        StartupManager.Result removed = ManagedStartup.Remove(platform, victim);
                        if (!removed.Success) throw new IOException(victim.Location + "：" + removed.Message);
                        result.Removed.Add(victim.Id);
                    }
                    RequireSame(platform, keep);
                    inventory = platform.Scan();
                    if (inventory.Warnings.Count > 0 || victims.Any(v => inventory.Entries.Any(e => e.Id == v.Id))) throw new IOException("去重后清单未完整确认，请刷新核对；不重复执行。");
                    result.Success = true;
                    result.Message = "已移除 " + result.Removed.Count + " 条归位重复任务，保留所选策略与启用状态；原有入口未改动。";
                }
            }
            catch (Exception ex) { result.Message = "去重停止：" + ex.GetBaseException().Message + " 已确认移除 " + result.Removed.Count + " 条；不回写或重做。"; }
            if (result.BackupDirectory.Length != 0) result.Message += "\n任务XML备份：" + result.BackupDirectory;
            return result;
        }
        static void RequireSame(IPlatform platform, StartupManager.Entry expected)
        {
            StartupManager.Entry actual = platform.Read(expected.ManagedPlan.Id);
            if (!StartupManager.SameSnapshot(expected, actual) || actual.ManagedPlan == null
                || ManagedStartup.Serialize(expected.ManagedPlan) != ManagedStartup.Serialize(actual.ManagedPlan))
                throw new IOException("保留项或重复任务已被外部修改，停止去重：" + expected.Location);
        }
    }
}
