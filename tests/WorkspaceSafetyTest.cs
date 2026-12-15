using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Clover
{
    static class WorkspaceSafetyTest
    {
        static int passed, failed;
        static void Check(bool value, string label)
        { if (value) passed++; else failed++; Console.WriteLine((value ? "PASS  " : "FAIL  ") + label); }
        static void Pump() { Dispatcher.CurrentDispatcher.Invoke(new Action(delegate { }), DispatcherPriority.ApplicationIdle); }
        static bool Until(Func<bool> ready)
        { Stopwatch watch = Stopwatch.StartNew(); while (!ready() && watch.ElapsedMilliseconds < 5000) { Pump(); Thread.Sleep(5); } return ready(); }
        static Dictionary<string, object> Record(string from, VerifiedFileMove.Result moved)
        { return new Dictionary<string, object> { { "from", from }, { "to", moved.Target }, { "identity", moved.Identity }, { "fingerprint", moved.Fingerprint }, { "partial", false } }; }
        static void Saves(string root)
        {
            Settings settings = Settings.Load(root);
            Check(settings.SaveChecked(), "配置首次保存反馈成功");
            string path = Path.Combine(root, "config", "settings.json");
            Dictionary<string, object> data = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
            data["future"] = new Dictionary<string, object> { { "nested", "keep" } };
            JsonIO.WriteAtomic(path, new JavaScriptSerializer().Serialize(data));
            Settings first = Settings.Load(root), second = Settings.Load(root);
            first.Theme = "dark"; second.MiniTaskbar = true;
            bool one = false, two = false;
            Parallel.Invoke(() => { one = first.SaveChecked(); }, () => { two = second.SaveChecked(); });
            Settings loaded = Settings.Load(root);
            Check(one && two && loaded.Theme == "dark" && loaded.MiniTaskbar, "两个配置实例并发保存各自改动，不覆盖未修改字段");
            Check(File.ReadAllText(path).Contains("keep"), "并发读改写保留未知嵌套字段");
            int saveFailures = 0;
            Parallel.For(0, 24, i => { lock (settings) { settings.DesktopKeepPaths.Add(Path.Combine(root, "keep-" + i)); if (!settings.SaveChecked()) Interlocked.Increment(ref saveFailures); } });
            Check(saveFailures == 0 && Settings.Load(root).DesktopKeepPaths.Count == 24, "同实例列表修改与快照保存互斥，无丢项或集合异常");
            Check(Directory.GetFiles(Path.GetDirectoryName(path), "*.journal-*").Length == 0, "并发写清理各自唯一临时文件");
            string original = File.ReadAllText(path);
            using (FileStream held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            { settings.Theme = "light"; Check(!settings.SaveChecked() && File.ReadAllText(path) == original, "目标被占用保存明确失败，原配置不截断"); }
            Check(settings.SaveChecked() && Settings.Load(root).Theme == "light", "失败不推进快照基线，解除占用可重试");
        }
        static void Undo(string root)
        {
            Settings settings = Settings.Load(root);
            string from = Path.Combine(root, "original.txt"), to = Path.Combine(root, "moved.txt");
            File.WriteAllText(from, "abcd");
            VerifiedFileMove.Result moved = VerifiedFileMove.Move(from, to);
            Dictionary<string, object> record = Record(from, moved); settings.DesktopMoves.Add(record); settings.Save();
            Check(moved.Ok && moved.Identity != "" && moved.Fingerprint != "", "移动记录包含目标身份和SHA256凭证");
            File.Move(to, to + ".old"); File.WriteAllText(to, "abcd");
            VerifiedFileMove.Result result = DesktopWorkspace.RestoreMove(settings, record, true);
            Check(!result.Ok && File.ReadAllText(to) == "abcd" && !File.Exists(from), "同名同内容的新文件仍因身份不同拒绝还原");
            Check(!DesktopWorkspace.IsKept(Settings.Load(root), from), "身份核对失败收回本次例外");
            File.Delete(to); File.Move(to + ".old", to); File.WriteAllText(to, "wxyz");
            result = DesktopWorkspace.RestoreMove(settings, record, true);
            Check(!result.Ok && !File.Exists(from) && File.ReadAllText(to) == "wxyz", "同身份同大小内容改写由SHA256拒绝");
            File.WriteAllText(to, "abcd"); File.WriteAllText(from, "external");
            result = DesktopWorkspace.RestoreMove(settings, record, true);
            Check(!result.Ok && File.ReadAllText(from) == "external" && File.ReadAllText(to) == "abcd"
                && Directory.GetFiles(root, "original*").Length == 1, "原位置冲突停止，不覆盖、不自动改名");
            File.Delete(from);
            bool heldSource = false;
            VerifiedFileMove.TestStage = (stage, path) => { if (stage == "copied") { try { File.WriteAllText(to, "bad"); } catch (IOException) { heldSource = true; } } };
            result = DesktopWorkspace.RestoreMove(settings, record, true); VerifiedFileMove.TestStage = delegate { };
            Check(result.Ok && heldSource && !File.Exists(to) && File.ReadAllText(from) == "abcd", "还原全过程持有匹配源身份，阻止核对后替换");
            Check(Settings.Load(root).DesktopMoves.Count == 0 && DesktopWorkspace.IsKept(Settings.Load(root), from), "还原工作线程持久删除记录并保留桌面例外");
            record = new Dictionary<string, object> { { "from", to }, { "to", from } };
            Check(!DesktopWorkspace.RestoreMove(settings, record, false).Ok && File.Exists(from), "缺少凭证的旧移动记录拒绝自动还原");
        }
        static void Partial(string root)
        {
            string desktop = Path.Combine(root, "desktop"), storage = Path.Combine(root, "storage");
            Directory.CreateDirectory(desktop); Directory.CreateDirectory(storage);
            string source = Path.Combine(storage, "partial.txt"); File.WriteAllText(source, "keep");
            Settings settings = Settings.Load(root);
            DesktopWorkspace workspace = new DesktopWorkspace(settings, () => storage, p => false, p => false, new List<string> { desktop }, desktop);
            VerifiedFileMove.ForceCopyForTest = true;
            VerifiedFileMove.TestStage = (stage, path) => { if (stage == "published") throw new IOException("模拟删源前失败"); };
            DeskCollector.MoveResult result = workspace.PutBack(new List<string> { source }, desktop);
            VerifiedFileMove.TestStage = delegate { }; VerifiedFileMove.ForceCopyForTest = false;
            string target = Path.Combine(desktop, "partial.txt");
            Check(result.Failed.Count == 1 && result.Moved.Count == 0 && result.Partial.Count == 1
                && File.ReadAllText(source) == "keep" && File.ReadAllText(target) == "keep", "目标已发布、源未清完归部分完成，不冒充成功");
            Check(DesktopWorkspace.IsKept(Settings.Load(root), target), "部分发布保留已落盘目标例外");
            Dictionary<string, object> record = Settings.Load(root).DesktopMoves[0] as Dictionary<string, object>;
            Check(Convert.ToString(record["from"]) == source && Convert.ToString(record["to"]) == target && Convert.ToBoolean(record["partial"]), "部分完成记录持久保留两处路径");
            Check(!DesktopWorkspace.RestoreMove(settings, record, false).Ok && File.Exists(target), "部分完成不能当普通移动自动撤销");
            string race = Path.Combine(storage, "race.txt"); File.WriteAllText(race, "source");
            VerifiedFileMove.ForceCopyForTest = true;
            VerifiedFileMove.TestStage = (stage, path) => { if (stage == "copied") File.WriteAllText(Path.Combine(desktop, "race.txt"), "external"); };
            result = workspace.PutBack(new List<string> { race }, desktop);
            VerifiedFileMove.TestStage = delegate { }; VerifiedFileMove.ForceCopyForTest = false;
            Check(result.Partial.Count == 0 && !DesktopWorkspace.IsKept(Settings.Load(root), Path.Combine(desktop, "race.txt")), "外部竞争目标不是本次发布，不误保留例外");
            workspace.Dispose();
            string blockedRoot = Path.Combine(root, "blocked"); Directory.CreateDirectory(blockedRoot);
            File.WriteAllText(Path.Combine(blockedRoot, "config"), "not-directory");
            Settings blocked = Settings.Load(blockedRoot);
            string blockedFile = Path.Combine(storage, "blocked.txt"); File.WriteAllText(blockedFile, "source");
            workspace = new DesktopWorkspace(blocked, () => storage, p => false, p => false, new List<string> { desktop }, desktop);
            result = workspace.PutBack(new List<string> { blockedFile }, desktop);
            Check(result.Failed.Count == 1 && File.Exists(blockedFile) && !File.Exists(Path.Combine(desktop, "blocked.txt")), "例外落盘失败即停止，不发布桌面文件");
            workspace.Dispose();
        }
        static void ReadOnly(string root)
        {
            VirtualDesks storage = new VirtualDesks(root) { Root = Path.Combine(root, "old") };
            storage.EnsureDesk("桌面文件"); storage.Save();
            string newRoot = Path.Combine(root, "new"); Directory.CreateDirectory(newRoot);
            DeskMigrationJournal journal = DeskMigrationJournal.Prepare(root, storage.Root, newRoot, new List<string> { "桌面文件" });
            journal.Before("桌面文件"); Directory.Move(Path.Combine(storage.Root, "桌面文件"), Path.Combine(newRoot, "桌面文件")); journal.After("桌面文件");
            string config = Path.Combine(root, "config", "virtual-desks.json"), original = File.ReadAllText(config);
            Check(storage.IsReadOnly && storage.EnsureDesk("桌面文件") != null && !Directory.Exists(Path.Combine(storage.Root, "桌面文件")), "待核对EnsureDesk返回已有记录但不制造旧侧空目录");
            Check(storage.EnsureDesk("新桌面") == null && !Directory.Exists(Path.Combine(storage.Root, "新桌面")), "待核对不自动注册或创建新目录");
            storage.Root = newRoot;
            Check(!storage.SaveChecked(true) && File.ReadAllText(config) == original, "待核对普通严格保存也不能改根目录指针");
            storage.Root = Path.Combine(root, "old");
            PanelWindow panel = new PanelWindow(root, null, Settings.Load(root));
            try
            {
                panel.TestSwitchCategory("桌面文件"); Pump();
                Check(!Directory.Exists(Path.Combine(storage.Root, "桌面文件")) && File.ReadAllText(config) == original, "待核对渲染收纳页不建旧目录、不重写配置");
                MethodInfo legacy = typeof(PanelWindow).GetMethod("MigrateLegacyVirtualDesktop", BindingFlags.Instance | BindingFlags.NonPublic);
                legacy.Invoke(panel, null);
                Check(File.ReadAllText(config) == original && !Directory.Exists(Path.Combine(storage.Root, "桌面文件")), "待核对禁止旧桌面自动迁移");
                Check(panel.ApplyDeskRootChange(storage.Root, Path.Combine(root, "other"), new List<string>(), new DeskRootChange.Plan(), DeskRootDialog.Choice.PointerOnly) != "", "待核对不能通过只改指针绕过保护");
            }
            finally { panel.Close(); }
            Check(DeskMigrationJournal.Recover(root) == null && !storage.IsReadOnly && Directory.Exists(Path.Combine(storage.Root, "桌面文件")), "受控恢复仍能执行，核对完成解除只读");
        }
        static void AsyncMigration(string root)
        {
            Settings settings = Settings.Load(root);
            PanelWindow panel = new PanelWindow(root, null, settings);
            ManualResetEvent entered = new ManualResetEvent(false), release = new ManualResetEvent(false);
            try
            {
                string oldRoot = panel.DeskRootPath();
                File.WriteAllText(Path.Combine(oldRoot, "桌面文件", "data.txt"), "content");
                string newRoot = Path.Combine(root, "new");
                var check = DeskRootChange.Validate(newRoot, oldRoot);
                Check(check.Ok && Directory.Exists(newRoot), "更改目录预检准备并确认真实目标位置");
                List<string> names = new List<string> { "桌面文件" };
                DeskRootChange.Plan plan = DeskRootChange.Inspect(oldRoot, names);
                plan.TargetVolume = DeskStorage.Volume(newRoot);
                ApartmentState apartment = ApartmentState.Unknown;
                DeskMigrationJournal.TestStage = stage => { if (stage == "prepared") { apartment = Thread.CurrentThread.GetApartmentState(); entered.Set(); if (!release.WaitOne(5000)) throw new IOException("barrier timeout"); } };
                Task<string> task = panel.ApplyDeskRootChangeAsync(oldRoot, newRoot, names, plan, DeskRootDialog.Choice.Migrate);
                Check(Until(() => entered.WaitOne(0)) && !task.IsCompleted && panel.DeskTransferPending && apartment == ApartmentState.STA, "根目录迁移实际在STA后台执行并标记忙碌");
                bool tick = false; Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() => tick = true)); Pump();
                Check(tick, "迁移阻塞时UI仍响应Dispatcher消息");
                Task<string> duplicate = panel.ApplyDeskRootChangeAsync(oldRoot, newRoot, names, plan, DeskRootDialog.Choice.Migrate);
                Check(duplicate.IsCompleted && duplicate.Result != "", "后台迁移拒绝重复请求");
                panel.Close(); release.Set();
                Check(Until(() => task.IsCompleted) && task.Result == "", "关窗后后台迁移仍独立完成配置提交");
                VirtualDesks loaded = new VirtualDesks(root); loaded.Load();
                Check(loaded.Root == newRoot && File.ReadAllText(Path.Combine(newRoot, "桌面文件", "data.txt")) == "content"
                    && !loaded.IsReadOnly && !Directory.Exists(Path.Combine(oldRoot, "桌面文件")), "后台收尾持久写根目录与完成阶段，无迟到UI依赖");
            }
            finally { release.Set(); DeskMigrationJournal.TestStage = delegate { }; if (panel.IsVisible) panel.Close(); entered.Dispose(); release.Dispose(); }
        }

        static void OfflineStorage(string root)
        {
            var storage = new VirtualDesks(root) { Root = VirtualDesks.DefaultRoot(root) };
            string desk = PanelWindow.VirtualDesktopCategory;
            storage.EnsureDesk(desk);
            string path = storage.FolderOf(desk), offline = path + "-离线";
            File.WriteAllText(Path.Combine(path, "记事.txt"), "keep");
            storage.SetPos(desk, "记事.txt", 50, 60);
            storage.SaveChecked(true);
            Directory.Move(path, offline);
            var panel = new PanelWindow(root, null, Settings.Load(root));
            try
            {
                panel.TestSwitchCategory(desk); panel.Show(); Pump();
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var text = (TextBlock)typeof(PanelWindow).GetField("deskRecoveryPath", flags).GetValue(panel);
                var retry = (Button)typeof(PanelWindow).GetField("deskRetry", flags).GetValue(panel);
                Check(panel.DeskLocationUnavailable && retry.IsVisible && retry.IsEnabled && text.Text.Contains(path)
                    && !Directory.Exists(path), "离线收纳页显示原路径和重新检查，不把缺目录显示成空目录");
                Directory.Move(offline, path);
                retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
                storage.Load();
                double x, y;
                Check(!panel.DeskLocationUnavailable && !retry.IsVisible && storage.TryGetPos(desk, "记事.txt", out x, out y)
                    && File.ReadAllText(Path.Combine(path, "记事.txt")) == "keep", "重新检查能回到实际文件，位置坐标未因离线丢失");
            }
            finally { panel.Close(); }
        }
        static void AsyncUndo(string root)
        {
            Settings settings = Settings.Load(root);
            string from = Path.Combine(root, "original.txt"), to = Path.Combine(root, "moved.txt"); File.WriteAllText(from, "content");
            Dictionary<string, object> record = Record(from, VerifiedFileMove.Move(from, to)); settings.DesktopMoves.Add(record); settings.Save();
            Window host = new Window { ShowInTaskbar = false, Width = 100, Height = 100 };
            ManualResetEvent entered = new ManualResetEvent(false), release = new ManualResetEvent(false);
            try
            {
                ApartmentState apartment = ApartmentState.Unknown;
                VerifiedFileMove.TestStage = (stage, path) => { if (stage == "copied") { apartment = Thread.CurrentThread.GetApartmentState(); entered.Set(); if (!release.WaitOne(5000)) throw new IOException("barrier timeout"); } };
                host.Show();
                Task<VerifiedFileMove.Result> task = FileOperationLifetime.RunStaAsync("测试后台还原", () => DesktopWorkspace.RestoreMove(settings, record, true));
                Check(Until(() => entered.WaitOne(0)) && !task.IsCompleted && apartment == ApartmentState.STA, "还原文件核对在STA后台执行");
                bool tick = false; Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() => tick = true)); Pump();
                Check(tick, "还原核对阻塞时界面仍响应消息");
                VerifiedFileMove.Result duplicate = DesktopWorkspace.RestoreMove(settings, record, true);
                Check(!duplicate.Ok && duplicate.Message.Contains("正在还原"), "同一移动记录拒绝并发重复还原");
                host.Close(); release.Set();
                Check(Until(() => task.IsCompleted) && task.Result.Ok && Settings.Load(root).DesktopMoves.Count == 0
                    && DesktopWorkspace.IsKept(Settings.Load(root), from), "关闭窗口后还原仍持久收尾记录与例外");
            }
            finally { release.Set(); VerifiedFileMove.TestStage = delegate { }; if (host.IsVisible) host.Close(); entered.Dispose(); release.Dispose(); }
        }
        static void ShutdownUndo(string root)
        {
            FileOperationLifetime.Init(root);
            Settings settings = Settings.Load(root);
            string from = Path.Combine(root, "original.txt"), to = Path.Combine(root, "moved.txt"); File.WriteAllText(from, "content");
            Dictionary<string, object> record = Record(from, VerifiedFileMove.Move(from, to)); settings.DesktopMoves.Add(record); settings.Save();
            ManualResetEvent entered = new ManualResetEvent(false), release = new ManualResetEvent(false);
            try
            {
                VerifiedFileMove.TestStage = (stage, path) => { if (stage == "copied") { entered.Set(); if (!release.WaitOne(5000)) throw new IOException("barrier timeout"); } };
                Task<VerifiedFileMove.Result> task = FileOperationLifetime.RunStaAsync("关停还原", () => DesktopWorkspace.RestoreMove(settings, record, true));
                Check(Until(() => entered.WaitOne(0)), "关停夹具已进入后台还原");
                FileOperationLifetime.RequestShutdown(); release.Set();
                Check(Until(() => task.IsCompleted) && !task.Result.Ok && File.Exists(to) && !File.Exists(from), "关停协作取消未发布还原，不删除源项目");
                Settings loaded = Settings.Load(root);
                Check(loaded.DesktopMoves.Count == 1 && !DesktopWorkspace.IsKept(loaded, from), "关停还原保留原记录并持久收回本次例外");
                Check(FileOperationLifetime.WaitForPending(1000) && File.ReadAllText(Path.Combine(root, "config", "file-operation-state.json")).Contains("stopped-check-results"), "关停状态持久收尾且有限等待排空");
            }
            finally { release.Set(); VerifiedFileMove.TestStage = delegate { }; entered.Dispose(); release.Dispose(); }
        }
        [STAThread]
        static int Main()
        {
            string root = Path.Combine(Path.GetTempPath(), "clover-workspace-safety-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
            Application app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Ui.ApplyTheme(Ui.ThemeMode.Light);
            try
            {
                Action<string>[] cases = { Saves, Undo, Partial, ReadOnly, OfflineStorage, AsyncMigration, AsyncUndo, ShutdownUndo };
                for (int i = 0; i < cases.Length; i++)
                {
                    string directory = Path.Combine(root, i.ToString()); Directory.CreateDirectory(directory);
                    try { cases[i](directory); } catch (Exception ex) { Check(false, ex.ToString()); }
                    finally { VerifiedFileMove.TestStage = delegate { }; VerifiedFileMove.ForceCopyForTest = false; DeskMigrationJournal.TestStage = delegate { }; }
                }
            }
            finally { app.Shutdown(); try { Directory.Delete(root, true); } catch { } }
            Console.WriteLine("通过 " + passed + " / 失败 " + failed); return failed == 0 ? 0 : 1;
        }
    }
}
