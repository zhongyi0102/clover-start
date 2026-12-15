using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace Clover
{
    static class DesktopContinuityTest
    {
        static int failed;
        static void Check(bool pass, string name) { if (!pass) failed++; Console.WriteLine((pass ? "PASS  " : "FAIL  ") + name); }
        static bool Rejected(Action action) { try { action(); return false; } catch (Exception) { return true; } }
        static string Folder(string root, string name) { return Directory.CreateDirectory(Path.Combine(root, name)).FullName; }
        static string Setting(string root, string name) { return Path.Combine(root, "config", name); }

        [STAThread]
        static int Main()
        {
            string root = Folder(Path.GetTempPath(), "clover-continuity-" + Guid.NewGuid().ToString("N"));
            try
            {
                FileOperationLifetime.Init(root);
                Storage(Folder(root, "storage"));
                Backup(Folder(root, "profile"));
                LargeBackup(Folder(root, "large"));
                StartLink(Folder(root, "shortcut"));
            }
            catch (Exception ex) { Check(false, ex.ToString()); }
            finally { Directory.Delete(root, true); }
            return failed == 0 ? 0 : 1;
        }

        static void Storage(string root)
        {
            var desks = new VirtualDesks(root) { Root = Path.Combine(root, "旧收纳") };
            const string desk = "桌面文件";
            Check(desks.EnsureDesk(desk) != null, "初次使用可以创建真正的收纳目录");
            desks.SetPos(desk, "笔记.txt", 17, 29);
            File.WriteAllText(Path.Combine(desks.FolderOf(desk), "笔记.txt"), "记得保留");
            Check(desks.SaveChecked(true) && !string.IsNullOrEmpty(desks.VolumeId), "配置保存原收纳盘标识");
            string oldRoot = desks.Root, newRoot = Path.Combine(root, "换位置了");
            Directory.Move(oldRoot, newRoot);
            desks = new VirtualDesks(root); desks.Load();
            Check(desks.EnsureDesk(desk) == null && desks.StorageProblem(desk) != null && !Directory.Exists(oldRoot), "重新载入缺失路径时保留原记录，不做空目录");
            Check(desks.Relink(newRoot, desk, "OTHER-VOLUME") != null && desks.Root == oldRoot, "同名目录在另一卷时不能冒充原位置");
            Check(desks.Relink(newRoot, desk, desks.VolumeId) == null && desks.StorageProblem(desk) == null, "重新定位只关联已存在的原位置");
            double x, y;
            Check(desks.TryGetPos(desk, "笔记.txt", out x, out y) && x == 17 && y == 29 && File.Exists(Path.Combine(desks.FolderOf(desk), "笔记.txt")), "重新定位保留文件和摆放坐标");

            string dest = Path.Combine(root, "未连接的目标"), source = Path.Combine(root, "未搬动.txt");
            File.WriteAllText(source, "保留");
            var guard = DeskStorage.Guard(dest, desks.VolumeId);
            var moved = DeskCollector.Collect(new List<string> { source }, dest, guard);
            var dropped = DeskImporter.Import(new[] { source }, dest, null, DeskImporter.ImportMode.Move, guard);
            Check(!moved.AllOk && dropped.ImportedCount == 0 && File.Exists(source) && !Directory.Exists(dest), "收纳和拖放在目标离线时均不重建目录");
            Directory.CreateDirectory(dest);
            var putBack = new DesktopWorkspace(Settings.Load(root), () => dest, null, null);
            Check(!putBack.PutBack(new List<string> { source }, dest, DeskStorage.Guard(desks.FolderOf(desk), "OTHER-VOLUME")).AllOk
                && File.Exists(source) && Directory.GetFileSystemEntries(dest).Length == 0, "放回前收纳卷不符，桌面和源文件不动");

            bool disconnected = false;
            VerifiedFileMove.ForceCopyForTest = true;
            VerifiedFileMove.TestStage = (phase, path) => { if (phase == "copied") disconnected = true; };
            try
            {
                var interrupted = VerifiedFileMove.Move(source, Path.Combine(dest, "未搬动.txt"), () => disconnected ? "收纳盘离线" : null);
                Check(!interrupted.Ok && !interrupted.TargetPublished && File.Exists(source) && Directory.GetFileSystemEntries(dest).Length == 0, "复制中卷失效，发布目标前停止并保留源文件");
            }
            finally { VerifiedFileMove.ForceCopyForTest = false; VerifiedFileMove.TestStage = delegate { }; }

            var legacy = new VirtualDesks(Folder(root, "legacy"));
            legacy.Root = Path.Combine(root, "遗失的旧根目录");
            legacy.SaveChecked(true);
            legacy.Load();
            Check(legacy.EnsureDesk(desk) == null && !Directory.Exists(legacy.Root), "旧配置即使没有卷号和标签，已保存的缺失根目录也不会被重建");

            string syncDesk = Folder(root, "OneDrive"), syncFile = Path.Combine(syncDesk, "云盘笔记.txt");
            File.WriteAllText(syncFile, "仅供测试");
            string previous = Environment.GetEnvironmentVariable("OneDrive");
            try
            {
                Environment.SetEnvironmentVariable("OneDrive", syncDesk);
                var workspace = new DesktopWorkspace(Settings.Load(root), () => dest, null, null, new List<string> { syncDesk }, syncDesk);
                Check(workspace.Preview(true).Items.Count == 0 && workspace.Preview().Items.Count == 1 && File.Exists(syncFile), "自动收纳跳过 OneDrive 桌面，本地文件仍可手动预览");
                Check(DeskStorage.SourceIssue(FileAttributes.Offline).Contains("仅在线") && DeskStorage.SourceIssue(FileAttributes.ReparsePoint) != null,
                    "在线占位和链接都有明确的跳过原因");
            }
            finally { Environment.SetEnvironmentVariable("OneDrive", previous); }
        }

        static void Backup(string root)
        {
            string old = Folder(root, "origin"), here = Folder(root, "destination"), backups = Folder(root, "backups");
            var desks = new VirtualDesks(old) { Root = VirtualDesks.DefaultRoot(old) };
            desks.EnsureDesk("桌面文件");
            string documents = desks.FolderOf("桌面文件");
            string report = Path.Combine(documents, "报告.txt");
            File.WriteAllText(report, "明天见");
            Folder(documents, "空目录");
            desks.SetPos("桌面文件", "报告.txt", 50, 70);
            desks.SaveChecked(true);
            var serializer = new JavaScriptSerializer();
            JsonIO.WriteAtomicStrict(Setting(old, "settings.json"), "{\"theme\":\"dark\",\"hideTaskbar\":true,\"desktopKeepEmptyEnabled\":true,\"panelShortcut\":\"Ctrl+Shift+F8\",\"glassMode\":\"custom\"}");
            string oldProgram = Path.Combine(old, "example.exe"), newProgram = Path.Combine(here, "new-example.exe");
            File.Copy(typeof(DesktopContinuityTest).Assembly.Location, oldProgram);
            File.Copy(oldProgram, newProgram);
            var entry = LaunchEntries.Save(old, new LaunchEntries.Entry { Name = "工具", Purpose = "备用", Owner = oldProgram,
                Executable = oldProgram, Directory = old, Arguments = "--sample" }, null);
            string backup = ProfileBackup.Create(old, desks, backups, true, true);
            var plan = ProfileBackup.Inspect(backup);
            Check(plan.HasSettings && plan.HasDesks && File.ReadAllText(report) == "明天见", "备份清单同时包含设置和实际收纳，原文件保留");
            File.Delete(oldProgram);
            Check(ProfileBackup.CheckPaths(plan, null).Any(p => p.OldPath == oldProgram && p.Reason != null), "迁机预览列出找不到的旧程序路径");
            var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { oldProgram, newProgram } };
            Check(ProfileBackup.CheckPaths(plan, replacements).Any(p => p.OldPath == oldProgram && p.NewPath == newProgram && p.Reason == null), "相同内容的 EXE 可以重新定位并核对");
            var existing = new VirtualDesks(here) { Root = VirtualDesks.DefaultRoot(here) };
            existing.EnsureDesk("桌面文件"); existing.SaveChecked(true);
            string currentFile = Path.Combine(existing.FolderOf("桌面文件"), "报告.txt");
            File.WriteAllText(currentFile, "本机的文件");
            const string original = "{\"theme\":\"light\",\"hideTaskbar\":false,\"desktopKeepEmptyEnabled\":false,\"glassMode\":\"fixed\",\"futureKey\":17}";
            JsonIO.WriteAtomicStrict(Setting(here, "settings.json"), original);
            ProfileBackup.Queue(here, plan, true, false, null, replacements);
            Check(File.ReadAllText(Setting(here, "settings.json")) == original && ProfileBackup.HasPending(here), "等待重启前不影响当前运行的设置");
            Check(ProfileBackup.ApplyQueued(here).StartsWith("备份已恢复") && !ProfileBackup.HasPending(here), "设置单独恢复并完成事务");
            var settings = Settings.Load(here);
            var restoredEntry = LaunchEntries.Load(here).Single();
            var saved = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(Setting(here, "settings.json")));
            Check(settings.Theme == "dark" && !settings.HideTaskbar && !settings.DesktopKeepEmptyEnabled && settings.GlassMode == "fixed" && (int)saved["futureKey"] == 17
                && settings.PanelShortcut == "Ctrl+Shift+F8", "恢复面板偏好，保留本机系统接管、壁纸来源和其他设置");
            Check(restoredEntry.Executable == newProgram && restoredEntry.Owner == newProgram && restoredEntry.Directory == here && restoredEntry.Arguments == "--sample"
                && restoredEntry.Fingerprint == LaunchEntries.Fingerprint(newProgram) && entry.Fingerprint != restoredEntry.Fingerprint, "重定位后只为内容匹配的 EXE 更新身份凭证");
            Check(File.ReadAllText(currentFile) == "本机的文件" && Directory.GetFiles(Setting(here, "恢复前的设置"), "settings.json", SearchOption.AllDirectories).Any(p => File.ReadAllText(p) == original), "仅恢复设置不动已收纳文件，原配置可找回");

            string oldSettings = File.ReadAllText(Setting(here, "settings.json"));
            string output = ProfileBackup.Queue(here, plan, false, true, here, null);
            string staging = output + "-离线";
            Directory.Move(output, staging);
            string unavailable = ProfileBackup.ApplyQueued(here);
            Check(unavailable.StartsWith("备份尚未恢复") && ProfileBackup.HasPending(here) && File.Exists(currentFile) && !Directory.Exists(output), "目标盘或目录不可用时保留待恢复记录，不切换原收纳");
            Directory.Move(staging, output);
            Check(ProfileBackup.ApplyQueued(here).StartsWith("备份已恢复"), "重新连接后可以用同一记录恢复");
            existing.Load();
            double x, y;
            Check(existing.Root == output && File.ReadAllText(Path.Combine(existing.FolderOf("桌面文件"), "报告.txt")) == "明天见"
                && Directory.Exists(Path.Combine(existing.FolderOf("桌面文件"), "空目录")) && existing.TryGetPos("桌面文件", "报告.txt", out x, out y) && x == 50 && y == 70
                && File.ReadAllText(currentFile) == "本机的文件" && File.ReadAllText(Setting(here, "settings.json")) == oldSettings,
                "仅恢复文件：收纳布局和空目录可用，保留当前设置与原有收纳文件");

            string second = ProfileBackup.Queue(here, plan, true, true, here, replacements);
            string changedReport = Path.Combine(second, "桌面文件", "报告.txt");
            File.WriteAllText(changedReport, "改三字");
            Check(ProfileBackup.ApplyQueued(here).Contains("内容有变化") && ProfileBackup.HasPending(here), "切换前复核恢复副本，相同长度的内容变化也会拦下");
            Check(!ProfileBackup.CancelQueued(here) && !ProfileBackup.HasPending(here) && File.ReadAllText(changedReport) == "改三字", "取消恢复保留已复制的文件");

            ProfileBackup.Queue(here, plan, true, false, null, replacements);
            string pending = Setting(here, "profile-restore-pending.json");
            var job = serializer.Deserialize<ProfileBackup.Transaction>(File.ReadAllText(pending));
            job.Previous = job.Next.Keys.ToDictionary(name => name, name => File.Exists(Setting(here, name)) ? File.ReadAllText(Setting(here, name)) : null);
            job.Next["settings.json"] = "{\"theme\":\"light\"}";
            JsonIO.WriteAtomicStrict(pending, serializer.Serialize(job));
            JsonIO.WriteAtomicStrict(Setting(here, "settings.json"), job.Next["settings.json"]);
            Check(ProfileBackup.CancelQueued(here) && ProfileBackup.HasPending(here) && Settings.Load(here).Theme == "light", "已部分写入的恢复可安排安全取消，运行期不覆盖设置");
            Check(ProfileBackup.ApplyQueued(here).StartsWith("已取消") && File.ReadAllText(Setting(here, "settings.json")) == oldSettings && !ProfileBackup.HasPending(here), "重启后撤回中断恢复里已写入的设置");

            string backupReport = Path.Combine(backup, "收纳文件", "桌面文件", "报告.txt");
            File.WriteAllText(backupReport, "改三字");
            Check(Rejected(() => ProfileBackup.Queue(here, plan, false, true, here, null)) && !ProfileBackup.HasPending(here), "原备份收纳被改写时不能建立待恢复项");
            File.WriteAllText(Path.Combine(backup, "设置", "settings.json"), "{}");
            Check(Rejected(() => ProfileBackup.Inspect(backup)) && Settings.Load(here).Theme == "dark", "设置清单校验不通过时拒绝损坏备份");
        }

        static void LargeBackup(string root)
        {
            string source = Folder(root, "source"), target = Path.Combine(root, "target");
            for (int i = 0; i < 4100; i++) Folder(source, i.ToString("D4"));
            string fingerprint = VerifiedFileMove.CopyBackupTree(source, target, null, DeskStorage.Guard(root, DeskStorage.Volume(root)));
            Check(Directory.GetDirectories(target).Length == 4100 && fingerprint == VerifiedFileMove.BackupTreeFingerprint(target), "收纳备份可复制和校验超过 4096 项的目录");
        }

        static void StartLink(string root)
        {
            string programs = Folder(root, "Programs"), executable = Path.Combine(root, "CloverStart.exe");
            File.Copy(typeof(DesktopContinuityTest).Assembly.Location, executable);
            string link = PanelStartShortcut.PathIn(programs);
            PanelStartShortcut.Install(executable, programs);
            byte[] created = File.ReadAllBytes(link);
            PanelStartShortcut.Install(executable, programs);
            Check(File.ReadAllBytes(link).SequenceEqual(created), "开始菜单入口可安装并可重复执行，测试仅写隔离目录");
            PanelStartShortcut.Remove(Path.Combine(Folder(root, "other"), "CloverStart.exe"), programs);
            Check(File.Exists(link), "其他安装位置不能删除此开始菜单入口");
            PanelStartShortcut.Remove(executable, programs);
            File.WriteAllText(link, "原来的同名链接");
            Check(Rejected(() => PanelStartShortcut.Install(executable, programs)) && File.ReadAllText(link) == "原来的同名链接", "开始菜单同名项的原内容保留");
        }
    }
}
