using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Reflection;

namespace Clover
{
    static class FileTransferSafetyTest
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        static string StreamText(string path, string write = null)
        {
            using (SafeFileHandle handle = CreateFile(path, write == null ? 0x80000000u : 0x40000000u, 7, IntPtr.Zero, write == null ? 3u : 2u, 0, IntPtr.Zero))
            {
                if (handle.IsInvalid) throw new IOException("无法建立附加流夹具 " + Marshal.GetLastWin32Error());
                using (FileStream stream = new FileStream(handle, write == null ? FileAccess.Read : FileAccess.Write))
                {
                    if (write != null) { byte[] bytes = System.Text.Encoding.UTF8.GetBytes(write); stream.Write(bytes, 0, bytes.Length); return write; }
                    using (StreamReader reader = new StreamReader(stream)) return reader.ReadToEnd();
                }
            }
        }
        static int passed, failed;
        static void Check(bool ok, string name, string detail = "")
        { if (ok) { passed++; Console.WriteLine("PASS  " + name); } else { failed++; Console.WriteLine("FAIL  " + name + " " + detail); } }
        static string NewRoot()
        { string root = Path.Combine(Path.GetTempPath(), "clover-transfer-safety-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root); return root; }
        static void Case(Action<string> work)
        {
            string root = NewRoot();
            try { work(root); }
            catch (Exception ex) { Check(false, "测试异常", ex.ToString()); }
            finally
            {
                VerifiedFileMove.TestStage = delegate { }; VerifiedFileMove.ForceCopyForTest = false; DeskMigrationJournal.TestStage = delegate { };
                // Exact, unique OS-temp test root; never contains user files.
                try { Directory.Delete(root, true); } catch { }
            }
        }
        static void CrossMoves(string root)
        {
            VerifiedFileMove.ForceCopyForTest = true;
            string src = Path.Combine(root, "source.txt"), dst = Path.Combine(root, "target.txt");
            File.WriteAllText(src, "important");
            DateTime modified = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc); File.SetLastWriteTimeUtc(src, modified);
            bool writerBlocked = false, renameBlocked = false, targetBlocked = false;
            VerifiedFileMove.TestStage = (stage, path) =>
            {
                if (stage == "copied")
                {
                    try { File.WriteAllText(src, "different"); } catch (IOException) { writerBlocked = true; }
                    try { File.Move(src, src + ".renamed"); } catch (IOException) { renameBlocked = true; }
                }
                if (stage == "published") { try { File.WriteAllText(dst, "bad"); } catch (IOException) { targetBlocked = true; } }
            };
            VerifiedFileMove.Result moved = VerifiedFileMove.Move(src, dst);
            Check(moved.Ok && !File.Exists(src) && File.ReadAllText(dst) == "important", "跨卷路径：按持有身份删源且内容相同", moved.Message);
            Check(writerBlocked && renameBlocked && targetBlocked, "跨卷路径：源改写／替换与目标改写被阻止");
            Check(File.GetLastWriteTimeUtc(dst) == modified, "跨卷复制保留文件修改时间");
            VerifiedFileMove.TestStage = delegate { };
            src = Path.Combine(root, "folder"); dst = Path.Combine(root, "folder-out");
            Directory.CreateDirectory(Path.Combine(src, "nested", "empty"));
            File.WriteAllText(Path.Combine(src, "nested", "file.txt"), "nested-content");
            moved = VerifiedFileMove.Move(src, dst);
            Check(moved.Ok && !Directory.Exists(src) && Directory.Exists(Path.Combine(dst, "nested", "empty")), "跨卷嵌套目录及空目录成功", moved.Message);
            Check(File.ReadAllText(Path.Combine(dst, "nested", "file.txt")) == "nested-content", "跨卷目录内容一致");
        }
        static void Races(string root)
        {
            VerifiedFileMove.ForceCopyForTest = true;
            string src = Path.Combine(root, "source.txt"), dst = Path.Combine(root, "target.txt");
            File.WriteAllText(src, "aaaa");
            VerifiedFileMove.TestStage = (stage, path) => { if (stage == "copied") File.WriteAllText(path, "bbbb"); };
            VerifiedFileMove.Result moved = VerifiedFileMove.Move(src, dst);
            Check(!moved.Ok && File.ReadAllText(src) == "aaaa" && !File.Exists(dst), "同大小临时内容篡改：SHA256拒绝并保留源");
            Check(Directory.GetFileSystemEntries(root, ".clover-move-*").Length == 0, "校验失败清理本次临时副本");
            VerifiedFileMove.TestStage = (stage, path) => { if (stage == "copied") File.WriteAllText(dst, "external"); };
            moved = VerifiedFileMove.Move(src, dst);
            Check(!moved.Ok && File.ReadAllText(src) == "aaaa" && File.ReadAllText(dst) == "external", "发布前目标竞争不覆盖、不删源");
            Check(!moved.TargetPublished && !moved.TargetVerified, "外部目标竞争不计为本次发布");
            src = Path.Combine(root, "dir"); dst = Path.Combine(root, "dir-out");
            Directory.CreateDirectory(src); File.WriteAllText(Path.Combine(src, "known.txt"), "known");
            VerifiedFileMove.TestStage = (stage, path) => { if (stage == "published") File.WriteAllText(Path.Combine(src, "new.txt"), "new-data"); };
            moved = VerifiedFileMove.Move(src, dst);
            Check(!moved.Ok && moved.SourceStillExists && File.ReadAllText(Path.Combine(src, "new.txt")) == "new-data", "目录新增竞争：非递归删源保留新增文件", moved.Message);
            Check(File.ReadAllText(Path.Combine(dst, "known.txt")) == "known", "部分删源失败保留已确认目标");
            Check(moved.TargetPublished && moved.TargetVerified && moved.Identity != "" && moved.Fingerprint != "", "部分删源失败结构化保留目标身份与内容凭证");
        }
        static List<string> Desks(string root, out string oldRoot, out string newRoot)
        {
            oldRoot = Path.Combine(root, "old"); newRoot = Path.Combine(root, "new");
            Directory.CreateDirectory(newRoot);
            foreach (string name in new[] { "one", "two" })
            { Directory.CreateDirectory(Path.Combine(oldRoot, name)); File.WriteAllText(Path.Combine(oldRoot, name, "file.txt"), name); }
            return new List<string> { "one", "two" };
        }
        static void Interrupted(string root, string stage)
        {
            string oldRoot, newRoot; List<string> names = Desks(root, out oldRoot, out newRoot);
            DeskMigrationJournal.TestStage = s => { if (s == stage) throw new IOException("模拟进程中断"); };
            DeskRootChange.Result result = DeskRootChange.Migrate(oldRoot, newRoot, names, root);
            Check(!result.AllOk && File.Exists(DeskMigrationJournal.PathOf(root)), "迁移" + stage + "中断保留持久记录");
            DeskMigrationJournal.TestStage = delegate { };
            string recovery = DeskMigrationJournal.Recover(root);
            Check(recovery == null && File.ReadAllText(Path.Combine(oldRoot, "one", "file.txt")) == "one"
                && File.ReadAllText(Path.Combine(oldRoot, "two", "file.txt")) == "two", "迁移" + stage + "启动核对恢复旧位置", recovery);
            Check(!Directory.Exists(Path.Combine(newRoot, "one")) && !Directory.Exists(Path.Combine(newRoot, "two")), "迁移" + stage + "无遗漏内容");
            Check(DeskMigrationJournal.Recover(root) == null, "迁移恢复幂等不重复操作");
        }
        static void Conflicts(string root, bool sameSize)
        {
            string oldRoot, newRoot; List<string> names = Desks(root, out oldRoot, out newRoot);
            DeskMigrationJournal.TestStage = s => { if (s == "after-move") throw new IOException("模拟中断"); };
            DeskRootChange.Migrate(oldRoot, newRoot, names, root); DeskMigrationJournal.TestStage = delegate { };
            if (sameSize) File.WriteAllText(Path.Combine(newRoot, "one", "file.txt"), "bad");
            else { Directory.CreateDirectory(Path.Combine(oldRoot, "one")); File.WriteAllText(Path.Combine(oldRoot, "one", "external.txt"), "external"); }
            string recovery = DeskMigrationJournal.Recover(root);
            Check(recovery != null && Directory.Exists(Path.Combine(newRoot, "one")), "恢复拒绝" + (sameSize ? "同大小改写" : "两处同名冲突"));
            Check(sameSize ? File.ReadAllText(Path.Combine(newRoot, "one", "file.txt")) == "bad"
                : File.ReadAllText(Path.Combine(oldRoot, "one", "external.txt")) == "external", "冲突内容不覆盖、不合并、不删除");
            Check(!DeskRootChange.Migrate(oldRoot, newRoot, new List<string> { "two" }, root).AllOk, "未解决迁移记录拒绝后续迁移");
        }
        static void Committed(string root)
        {
            string oldRoot, newRoot; List<string> names = Desks(root, out oldRoot, out newRoot);
            Check(DeskRootChange.Migrate(oldRoot, newRoot, names, root).AllOk, "迁移完整后等待根目录提交");
            JsonIO.WriteAtomicStrict(Path.Combine(root, "config", "virtual-desks.json"), new JavaScriptSerializer().Serialize(new { root = newRoot }));
            Check(DeskMigrationJournal.Recover(root) == null && !Directory.Exists(Path.Combine(oldRoot, "one"))
                && File.ReadAllText(Path.Combine(newRoot, "one", "file.txt")) == "one", "根目录已落盘：恢复确认新位置、不回滚");
            Check(File.ReadAllText(DeskMigrationJournal.PathOf(root)).Contains("completed"), "补记迁移完成阶段");
        }
        static void InvalidRecords(string root)
        {
            string oldRoot, newRoot; List<string> names = Desks(root, out oldRoot, out newRoot);
            Directory.CreateDirectory(Path.Combine(root, "config"));
            File.WriteAllText(DeskMigrationJournal.PathOf(root), "broken");
            Check(DeskMigrationJournal.Recover(root) != null && !DeskRootChange.Migrate(oldRoot, newRoot, names, root).AllOk, "损坏记录恢复与新迁移均拒绝");
            Check(File.ReadAllText(Path.Combine(oldRoot, "one", "file.txt")) == "one", "损坏记录不移动任何源内容");
        }
        static void SpecialFiles(string root)
        {
            string src = Path.Combine(root, "stream.txt"), dst = Path.Combine(root, "out.txt"); File.WriteAllText(src, "data");
            StreamText(src + ":extra", "named-content");
            Check(!VerifiedFileMove.Copy(src, dst).Ok && StreamText(src + ":extra") == "named-content" && !File.Exists(dst), "附加数据流拒绝流式复制，不静默丢失数据");
            Check(VerifiedFileMove.Move(src, dst).Ok && StreamText(dst + ":extra") == "named-content", "同卷原子移动保留附加数据流");
            string state = Path.Combine(root, "config", "file-operation-state.json"); Directory.CreateDirectory(Path.GetDirectoryName(state)); File.WriteAllText(state, "broken");
            FileOperationLifetime.Init(root);
            Check(!VerifiedFileMove.Copy(dst, src).Ok && File.ReadAllText(state) == "broken", "损坏操作状态保留原记录并拒绝新文件任务");
        }
        static void WriteFailure(string root)
        {
            string oldRoot, newRoot; List<string> names = Desks(root, out oldRoot, out newRoot);
            File.WriteAllText(Path.Combine(root, "config"), "not-a-directory");
            Check(!DeskRootChange.Migrate(oldRoot, newRoot, names, root).AllOk && Directory.Exists(Path.Combine(oldRoot, "one"))
                && !Directory.Exists(Path.Combine(newRoot, "one")), "记录无法落盘时拒绝开始迁移");
        }
        static void Limit(string root)
        {
            string source = Path.Combine(root, "large"), target = Path.Combine(root, "large-out"); Directory.CreateDirectory(source);
            for (int i = 0; i < 4096; i++) File.WriteAllText(Path.Combine(source, i + ".txt"), "");
            VerifiedFileMove.ForceCopyForTest = true;
            Check(!VerifiedFileMove.Move(source, target).Ok && Directory.GetFiles(source).Length == 4096 && !Directory.Exists(target), "超过4096项拒绝跨卷搬运，全部源项目保留");
        }
        static void Shutdown(string root)
        {
            string state = Path.Combine(root, "config", "file-operation-state.json");
            JsonIO.WriteAtomicStrict(state, "{\"pending\":[{\"operation\":\"previous-run\",\"status\":\"pending\"}],\"history\":[]}");
            FileOperationLifetime.Init(root);
            Check(File.ReadAllText(state).Contains("interrupted"), "启动保留上次未完成批次为中断记录、不自动重试");
            ManualResetEvent entered = new ManualResetEvent(false), release = new ManualResetEvent(false);
            string src = Path.Combine(root, "shutdown.txt"), dst = Path.Combine(root, "shutdown-out.txt"); File.WriteAllText(src, "keep");
            VerifiedFileMove.ForceCopyForTest = true;
            VerifiedFileMove.TestStage = (stage, path) => { if (stage == "copied") { entered.Set(); release.WaitOne(5000); } };
            Task<VerifiedFileMove.Result> task = FileOperationLifetime.RunStaAsync("受控搬运", () => VerifiedFileMove.Move(src, dst));
            try
            {
                Check(entered.WaitOne(3000) && !FileOperationLifetime.WaitForPending(10), "搬运已登记，关停有限等待不提前完成");
                Check(File.ReadAllText(Path.Combine(root, "config", "file-operation-state.json")).Contains("pending"), "未完成批次在操作前持久登记");
                Check(File.ReadAllText(state).Contains(src) || File.ReadAllText(state).Contains(src.Replace("\\", "\\\\")), "批次记录含已开始项目的源目标路径");
                object persistenceGate = typeof(FileOperationLifetime).GetField("gate", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                ManualResetEvent locked = new ManualResetEvent(false), unlock = new ManualResetEvent(false);
                Thread blocker = new Thread(delegate() { lock (persistenceGate) { locked.Set(); unlock.WaitOne(3000); } }); blocker.IsBackground = true; blocker.Start();
                try
                {
                    Check(locked.WaitOne(1000), "模拟持久化锁被阻塞");
                    Stopwatch watch = Stopwatch.StartNew(); FileOperationLifetime.RequestShutdown();
                    Check(!FileOperationLifetime.WaitForPending(20) && watch.ElapsedMilliseconds < 500, "写盘锁阻塞不延长关停与等待期限");
                }
                finally { unlock.Set(); blocker.Join(1000); }
                Check(FileOperationLifetime.RunStaAsync("不能开始", () => true).IsCanceled, "关停拒绝新STA工作");
            }
            finally { release.Set(); }
            Check(task.Wait(5000) && !task.Result.Ok && File.Exists(src) && !File.Exists(dst), "跨卷搬运协作取消，源保留目标未发布");
            Check(FileOperationLifetime.WaitForPending(3000), "后台收尾不依赖UI回调，批次排空");
            Check(File.ReadAllText(Path.Combine(root, "config", "file-operation-state.json")).Contains("stopped-check-results"), "停止状态持久保存供核对");
            Check(!VerifiedFileMove.Move(src, dst).Ok && File.Exists(src), "同步搬运也拒绝关停后的新任务");
            RecycleRestore.Result restored = RecycleRestore.Execute(new List<RecycleReceipt> { new RecycleReceipt() }, p => false,
                r => true, r => { throw new Exception("不得请求还原"); }, r => false, delegate { }, 0);
            Check(restored.Unconfirmed == 1 && restored.Restored == 0, "关停后撤销不再提交到Shell");
        }
        static int Main()
        {
            Case(CrossMoves); Case(Races);
            foreach (string stage in new[] { "prepared", "before-move", "after-move", "ready" }) Case(root => Interrupted(root, stage));
            Case(root => Conflicts(root, true)); Case(root => Conflicts(root, false)); Case(Committed); Case(InvalidRecords); Case(WriteFailure);
            Case(Limit); Case(SpecialFiles); Case(Shutdown); // Lifetime shutdown is deliberately one-way, so this is last.
            Console.WriteLine("通过 " + passed + " / 失败 " + failed); return failed == 0 ? 0 : 1;
        }
    }
}
