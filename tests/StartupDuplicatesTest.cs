using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Clover
{
    static class StartupDuplicatesTest
    {
        static int failed;
        static void Check(bool ok, string name) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name); if (!ok) failed++; }
        internal sealed class Fake : StartupDuplicates.IPlatform, StartupManager.IPlatform
        {
            internal readonly StartupManager.Inventory Items = new StartupManager.Inventory();
            internal int Deletes, Backups, FailDeleteAt;
            internal bool FailBackup, ReplaceKeepAfterBackup;
            internal string KeepId;
            internal ManualResetEvent BackupGate;
            internal StartupManager.Entry Add(ManagedStartup.Plan plan, DateTime date)
            {
                StartupManager.Entry e = new StartupManager.Entry { Id = "task|" + ManagedStartup.Prefix + plan.Id, Location = ManagedStartup.Prefix + plan.Id,
                    Kind = StartupManager.Kind.Task, State = StartupManager.State.Enabled, StateToken = "Enabled", UserSid = plan.UserSid };
                WindowsStartupPlatform.FillTask(e, ManagedStartup.TaskXml(plan), plan.UserSid); e.CreatedUtc = date; Items.Entries.Add(e); return e;
            }
            public StartupManager.Inventory Scan() { StartupManager.Inventory inventory = new StartupManager.Inventory(); inventory.Entries.AddRange(Items.Entries.Select(e => e.Copy())); inventory.Warnings.AddRange(Items.Warnings); return inventory; }
            public StartupManager.Entry Read(string id) { StartupManager.Entry e = Items.Entries.FirstOrDefault(i => i.ManagedPlan != null && i.ManagedPlan.Id == id); return e == null ? null : e.Copy(); }
            public StartupManager.Entry Read(StartupManager.Entry e) { return Items.Entries.FirstOrDefault(i => i.Id == e.Id); }
            public void Create(ManagedStartup.Plan p) { Add(p, DateTime.UtcNow); }
            public void Update(StartupManager.Entry e, ManagedStartup.Plan p) { throw new NotSupportedException(); }
            public void SetEnabled(StartupManager.Entry e, bool enabled) { throw new NotSupportedException(); }
            public void Remove(StartupManager.Entry e) { if (FailDeleteAt > 0 && Deletes + 1 == FailDeleteAt) throw new IOException("模拟删除失败"); Deletes++; Items.Entries.RemoveAll(i => i.Id == e.Id); }
            public void Backup(StartupManager.Entry e, string directory)
            {
                Interlocked.Increment(ref Backups); if (BackupGate != null && !BackupGate.WaitOne(3000)) throw new IOException("测试备份未释放");
                if (FailBackup) throw new IOException("模拟备份失败");
                JsonIO.WriteResult write = JsonIO.WriteAtomicStrict(Path.Combine(directory, e.ManagedPlan.Id + ".xml"), ManagedStartup.TaskXml(e.ManagedPlan));
                if (!write.Success) throw new IOException(write.ErrorMessage);
                if (ReplaceKeepAfterBackup) Items.Entries.First(i => i.Id == KeepId).Fingerprint = "external-change";
            }
        }
        static void Main()
        {
            string temp = Path.Combine(Path.GetTempPath(), "clover-startup-duplicates-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(temp);
            try
            {
                string exe = Path.Combine(temp, "different-app.exe"), runner = Path.Combine(temp, "CloverStart.exe");
                File.WriteAllBytes(exe, new byte[] { 77, 90, 1 }); File.WriteAllBytes(runner, new byte[] { 77, 90, 1 });
                ManagedStartup.Plan first = new ManagedStartup.Plan { Name = "任意软件", Executable = exe, Runner = runner, WorkingDirectory = temp,
                    UserSid = ManagedStartup.CurrentSid(), FileHash = ManagedStartup.FileHash(exe) };
                ManagedStartup.Plan latest = first.Copy(); latest.Id = Guid.NewGuid().ToString("N"); latest.Window = ManagedStartup.Display.Minimized; latest.DelaySeconds = 90;
                Fake f = new Fake(); StartupManager.Entry old = f.Add(first, DateTime.UtcNow.AddMinutes(-1)), keep = f.Add(latest, DateTime.UtcNow);
                f.Items.Entries.Add(new StartupManager.Entry { Id = "vendor", Kind = StartupManager.Kind.Run, Executable = "\"" + exe + "\"", State = StartupManager.State.Enabled });
                Check(StartupDuplicates.Find(f.Items).Count == 1 && StartupDuplicates.Find(f.Items)[0].Entries.Count == 3, "任意软件归一化目标分组，包含原有入口，不限QQ");
                Check(StartupDuplicates.For(f.Items, keep).Recommended.Id == keep.Id, "推荐已启用中最新创建项，不合并不同方式");
                Check(StartupDuplicates.SameTarget(exe, Path.Combine(temp, ".", "different-app.exe")) && !StartupDuplicates.SameTarget(exe, Path.Combine(temp, "other.exe")), "路径点段与大小写归一化，不按名称误并其他EXE");
                Check(!StartupDuplicates.SameTarget("sample.exe", "sample.exe") && !StartupDuplicates.SameTarget("shell:AppsFolder", "shell:AppsFolder"), "未知或非本地目标不猜重复身份");
                StartupManager.Inventory hosts = new StartupManager.Inventory();
                hosts.Entries.Add(new StartupManager.Entry { Id = "script-a", Kind = StartupManager.Kind.Task, Executable = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", Arguments = "-File a.ps1" });
                hosts.Entries.Add(new StartupManager.Entry { Id = "script-b", Kind = StartupManager.Kind.Task, Executable = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", Arguments = "-File b.ps1" });
                Check(StartupDuplicates.Find(hosts).Count == 0, "不同PowerShell脚本不能仅凭同宿主EXE判为重复应用");
                StartupDuplicates.Result result = StartupDuplicates.RemoveExtras(f, keep.Copy(), new[] { old.Copy() }, temp);
                Check(result.Success && f.Deletes == 1 && f.Items.Entries.Any(e => e.Id == "vendor") && f.Read(latest.Id).ManagedPlan.DelaySeconds == 90, "自有去重保留所选方式和延迟，原有入口不删除");
                Check(File.Exists(Path.Combine(result.BackupDirectory, first.Id + ".xml")) && File.Exists(Path.Combine(result.BackupDirectory, "manifest.json")), "删除前导出任务XML与清单，备份持久可恢复");
                f = new Fake { FailBackup = true }; old = f.Add(first, DateTime.UtcNow); keep = f.Add(latest, DateTime.UtcNow);
                Check(!StartupDuplicates.RemoveExtras(f, keep, new[] { old }, temp).Success && f.Deletes == 0, "备份失败在第一次删除前停止");
                f = new Fake(); old = f.Add(first, DateTime.UtcNow); keep = f.Add(latest, DateTime.UtcNow); StartupManager.Entry saved = old.Copy(); old.Fingerprint = "replacement";
                Check(!StartupDuplicates.RemoveExtras(f, keep, new[] { saved }, temp).Success && f.Backups == 0 && f.Deletes == 0, "快照外部改写在备份和删除前停止");
                f = new Fake { ReplaceKeepAfterBackup = true }; old = f.Add(first, DateTime.UtcNow); keep = f.Add(latest, DateTime.UtcNow); f.KeepId = keep.Id;
                Check(!StartupDuplicates.RemoveExtras(f, keep.Copy(), new[] { old }, temp).Success && f.Deletes == 0, "备份期间保留项被改写也停止删除");
                f = new Fake(); old = f.Add(first, DateTime.UtcNow); keep = f.Add(latest, DateTime.UtcNow); keep.State = StartupManager.State.Disabled; keep.StateToken = "Disabled";
                Check(!StartupDuplicates.RemoveExtras(f, keep, new[] { old }, temp).Success && f.Deletes == 0, "禁用保留项不能替代已启用重复项造成关闭");
                f = new Fake(); old = f.Add(first, DateTime.UtcNow); keep = f.Add(latest, DateTime.UtcNow); f.Items.Warnings.Add("不完整");
                Check(!StartupDuplicates.RemoveExtras(f, keep, new[] { old }, temp).Success && f.Deletes == 0, "不完整扫描拒绝去重");
                f.Items.Warnings.Clear(); StartupManager.Entry vendor = new StartupManager.Entry { Id = "vendor", Kind = StartupManager.Kind.Run, Executable = exe };
                Check(!StartupDuplicates.RemoveExtras(f, keep, new[] { vendor }, temp).Success && f.Deletes == 0, "软件和系统原有入口不能作为自动删除候选");
                ManagedStartup.Plan third = first.Copy(); third.Id = Guid.NewGuid().ToString("N"); f = new Fake { FailDeleteAt = 2 };
                old = f.Add(first, DateTime.UtcNow); keep = f.Add(latest, DateTime.UtcNow); StartupManager.Entry other = f.Add(third, DateTime.UtcNow);
                result = StartupDuplicates.RemoveExtras(f, keep, new[] { old, other }, temp);
                Check(!result.Success && result.Removed.Count == 1 && f.Read(latest.Id) != null && f.Read(third.Id) != null && f.Backups == 2, "部分删除明确记录已完成，保留项不回写，不重试剩余");
                using (StartupDuplicates.EnterTarget(exe, first.UserSid))
                {
                    bool rejected = Task.Run(delegate { try { using (StartupDuplicates.EnterTarget(exe, first.UserSid)) { return false; } } catch (IOException) { return true; } }).Result;
                    Check(rejected, "同目标并发操作互斥，避免不同任务ID重复登记");
                    Check(Task.Run(delegate { using (StartupDuplicates.EnterTarget(Path.Combine(temp, "other.exe"), first.UserSid)) return true; }).Result, "不同目标操作不误锁为重复");
                }
            }
            catch (Exception ex) { Check(false, "未预期异常：" + ex); }
            finally { string full = Path.GetFullPath(temp), root = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\') + "\\"; if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(full).StartsWith("clover-startup-duplicates-")) Directory.Delete(full, true); }
            Environment.ExitCode = failed == 0 ? 0 : 1;
        }
    }
}
