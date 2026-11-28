using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Clover
{
    static class FileOperationReliabilityTest
    {
        static int passed, failed;
        static void Check(bool value, string name)
        {
            if (value) passed++; else failed++;
            Console.WriteLine((value ? "PASS  " : "FAIL  ") + name);
        }
        static void Pump() { Dispatcher.CurrentDispatcher.Invoke(new Action(delegate { }), DispatcherPriority.ApplicationIdle); }
        static bool Until(Func<bool> done)
        {
            DateTime limit = DateTime.UtcNow.AddSeconds(5);
            while (!done() && DateTime.UtcNow < limit) { Pump(); Thread.Sleep(5); }
            Pump(); return done();
        }
        sealed class BlockingFs : FileOps.IFileSystem, FileOps.IRecycleResults, FileOps.IElevatedRecycleResults
        {
            internal readonly ManualResetEvent Entered = new ManualResetEvent(false);
            internal readonly ManualResetEvent Release = new ManualResetEvent(false);
            internal int Calls, ElevatedCalls;
            internal bool Denied;
            internal ApartmentState Apartment;
            internal List<string> Requested;
            public List<FileOps.ItemResult> RecycleWithResults(List<string> paths, IntPtr owner)
            {
                Interlocked.Increment(ref Calls);
                Apartment = Thread.CurrentThread.GetApartmentState();
                Requested = new List<string>(paths);
                Entered.Set();
                if (!Release.WaitOne(5000)) throw new TimeoutException("fake barrier");
                List<FileOps.ItemResult> results = new List<FileOps.ItemResult>();
                foreach (string path in paths) results.Add(new FileOps.ItemResult { Path = path,
                    Outcome = Denied ? FileOps.ItemOutcome.Failed : FileOps.ItemOutcome.Succeeded,
                    ErrorCode = Denied ? unchecked((int)0x80070005) : 0 });
                return results;
            }
            public List<FileOps.ItemResult> RecycleElevatedWithResults(List<string> paths, IntPtr owner)
            { ElevatedCalls++; return RecycleWithResults(paths, owner); }
            public bool DeleteToRecycleBin(List<string> paths, IntPtr owner, out string error) { error = "unexpected legacy"; return false; }
            public bool MoveWithinVolume(string a, string b, out string error) { error = "unused"; return false; }
            public bool MoveAcrossVolume(string a, string b, IntPtr owner, out string error) { error = "unused"; return false; }
            public bool CreateDirectory(string p, out string error) { error = "unused"; return false; }
            public bool FileExists(string p) { return File.Exists(p); }
            public bool DirectoryExists(string p) { return Directory.Exists(p); }
            public bool PathExists(string p) { return FileExists(p) || DirectoryExists(p); }
            public bool IsSameVolume(string a, string b) { return true; }
            public string VolumeRoot(string p) { return Path.GetPathRoot(p); }
            public DriveType GetDriveType(string p) { return DriveType.Fixed; }
        }

        [STAThread]
        static int Main()
        {
            string root = Path.Combine(Path.GetTempPath(), "CloverReliability-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            FileOps.IFileSystem previous = FileOps.Fs;
            Application app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Window window = null;
            FilesTabView view = null;
            BlockingFs fs = null;
            try
            {
                string folder = Path.Combine(root, "files"); Directory.CreateDirectory(folder);
                string first = Path.Combine(folder, "a.txt"), second = Path.Combine(folder, "b.txt");
                File.WriteAllText(first, "a"); File.WriteAllText(second, "b");
                FileOps.Init(root);
                fs = new BlockingFs(); FileOps.Fs = fs;
                List<string> paths = new List<string> { first };
                Task<FileOps.OpResult> operation = FileOps.DeleteAsync(paths, null, IntPtr.Zero);
                bool entered = Until(() => fs.Entered.WaitOne(0));
                Check(entered && !operation.IsCompleted, "阻塞文件系统不阻塞调用方");
                Check(fs.Apartment == ApartmentState.STA, "预检与Shell操作在STA线程执行");
                paths.Clear(); paths.Add(second);
                Check(!FileOps.WaitForPending(0), "挂起操作可查询且不无限等待");
                fs.Release.Set();
                Check(Until(() => operation.IsCompleted) && operation.Result.Ok, "后台操作完成返回逐项成功");
                Check(fs.Requested.Count == 1 && fs.Requested[0] == first, "异步入口快照不受调用方修改影响");
                Check(FileOps.WaitForPending(100) && FileOps.LogCount() == 1, "任务完成前日志已落盘且退出等待清零");
                int calls = fs.Calls;
                operation = FileOps.DeleteAsync(new List<string> { first }, null, IntPtr.Zero, true, () => true);
                Check(Until(() => operation.IsCompleted) && operation.Result.Status == FileOps.OpStatus.Canceled
                    && fs.Calls == calls && fs.ElevatedCalls == 0, "提交前取消不调用Shell或提权");

                string logRoot = Path.Combine(root, "logs"); FileOps.Init(logRoot);
                int writes = 0, lastSize = 0;
                FileOps.LogBatchWritten = size => { writes++; lastSize = size; };
                List<string> batch = new List<string>();
                List<FileOps.ItemResult> reported = new List<FileOps.ItemResult>();
                for (int i = 0; i < 500; i++)
                { string path = "batch-" + i; batch.Add(path); reported.Add(new FileOps.ItemResult { Path = path, Outcome = FileOps.ItemOutcome.Succeeded }); }
                FileOps.OpResult reconciled = FileOps.ReconcileDelete(batch, reported);
                Check(reconciled.Count == 500 && writes == 1 && lastSize == 500 && FileOps.LogCount() == 500,
                    "500项删除日志只读改写一次，保留逐项结果");
                Task[] writers = new Task[8];
                for (int n = 0; n < writers.Length; n++)
                {
                    int id = n;
                    writers[n] = Task.Run(delegate
                    {
                        List<string> requested = new List<string>();
                        List<FileOps.ItemResult> results = new List<FileOps.ItemResult>();
                        for (int i = 0; i < 50; i++)
                        { string p = "parallel-" + id + "-" + i; requested.Add(p); results.Add(new FileOps.ItemResult { Path = p, Outcome = FileOps.ItemOutcome.Failed }); }
                        FileOps.ReconcileDelete(requested, results);
                    });
                }
                Check(Task.WaitAll(writers, 5000) && writes == 9 && FileOps.LogCount() == 900,
                    "8路并发批日志串行落盘，不丢记录");
                string log = File.ReadAllText(Path.Combine(logRoot, "config", "file-ops-log.json"));
                bool all = true;
                for (int n = 0; n < 8; n++) all &= log.Contains("parallel-" + n + "-49");
                Check(all, "每个并发批次最新记录均保留");
                FileOps.ReconcileDelete(batch, reported);
                Check(FileOps.LogCount() == 1000 && writes == 10, "一次批写裁剪到最近1000条");
                FileOps.Init(first); // config cannot be created beneath a regular file.
                Check(FileOps.ReconcileDelete(batch, reported).Count == 500, "日志写失败不改变成功回执");
                FileOps.LogBatchWritten = delegate { };

                FileFolders folders = FileFolders.Load(root); folders.Add(folder);
                Settings settings = Settings.Load(root); settings.FilesSort = "name:asc";
                StackPanel content = new StackPanel(), list = new StackPanel();
                WrapPanel chips = new WrapPanel(), extensions = new WrapPanel();
                TextBlock notice = new TextBlock(); TextBox focus = new TextBox { Text = "新页面焦点" };
                content.Children.Add(chips); content.Children.Add(extensions); content.Children.Add(notice);
                content.Children.Add(list); content.Children.Add(focus);
                window = new Window { Content = content, Width = 500, Height = 400 };
                window.Show(); Ui.ApplyTheme(Ui.ThemeMode.Light);
                view = new FilesTabView(null, settings, root, chips, extensions, list, notice, null);
                view.OnEnter(); view.Refresh(true);
                Check(Until(() => view.Status != "更新中…") && view.TestRowCount() == 2, "真实文件页夹具完成异步扫描");
                view.HandleKey(Key.Down, ModifierKeys.None);
                fs = new BlockingFs(); FileOps.Fs = fs;
                view.ConfirmAndDelete();
                Check(Until(() => fs.Entered.WaitOne(0)) && view.DeletePending && view.Status.Contains("回收站"),
                    "文件页挂起删除期间有忙状态，消息泵可继续处理");
                view.ConfirmAndDelete();
                Check(fs.Calls == 1, "挂起删除期间重复Delete不重入");
                view.ApplyFilter("b.txt"); view.HandleKey(Key.Down, ModifierKeys.None);
                view.OnLeave(); focus.Focus();
                fs.Release.Set();
                Check(Until(() => !view.DeletePending), "离开页面后的删除结果完成收尾");
                HashSet<string> selected = (HashSet<string>)typeof(FilesTabView).GetField("selected",
                    BindingFlags.Instance | BindingFlags.NonPublic).GetValue(view);
                Check(selected.Contains(second) && selected.Count == 1 && focus.IsKeyboardFocused,
                    "迟到成功回执不覆盖新选择或抢回旧页面焦点");

                view.OnEnter(); view.ApplyFilter("a.txt"); view.HandleKey(Key.Down, ModifierKeys.None);
                fs = new BlockingFs { Denied = true }; FileOps.Fs = fs;
                view.ConfirmAndDelete(); Until(() => fs.Entered.WaitOne(0));
                view.OnLeave(); fs.Release.Set();
                Check(Until(() => !view.DeletePending) && fs.ElevatedCalls == 0,
                    "离开页面后权限失败不弹提权或启动第二批");

                view.OnEnter(); view.ApplyFilter("a.txt"); view.HandleKey(Key.Down, ModifierKeys.None);
                fs = new BlockingFs(); FileOps.Fs = fs;
                view.ConfirmAndDelete(); Until(() => fs.Entered.WaitOne(0));
                view.Dispose(); fs.Release.Set();
                Check(Until(() => !view.DeletePending) && fs.ElevatedCalls == 0,
                    "页面Dispose后的回执仅完成后台日志，不再访问已清理控件");
                view = new FilesTabView(null, settings, root, chips, extensions, list, notice, null);
                view.OnEnter(); view.Refresh(true); Until(() => view.Status != "更新中…");

                FaultRecovery recovery = new FaultRecovery(); List<string> stages = new List<string>();
                recovery.Handle(() => stages.Add("record"), () => stages.Add("stop"), () => stages.Add("restore"),
                    delegate { stages.Add("choose"); recovery.Handle(null, null, null, null, () => stages.Add("duplicate")); return true; },
                    () => stages.Add("shutdown"));
                Check(string.Join(",", stages.ToArray()) == "record,stop,restore,choose,shutdown"
                    && recovery.IsFaulted && recovery.RestartRequested, "故障恢复严格先停止还原，再选择退出，只运行一次");
                FaultRecovery broken = new FaultRecovery(); bool restored = false, shut = false;
                broken.Handle(() => { throw new Exception(); }, () => { throw new Exception(); }, () => restored = true,
                    () => { throw new Exception(); }, () => shut = true);
                Check(restored && shut && !broken.RestartRequested, "日志、停止或恢复框失败仍关闭实例，不继续损坏UI");
                CrashGuard.Init(root); CrashGuard.BeginRun(); CrashGuard.RecordCrash(); CrashGuard.EndRun("界面异常后退出");
                string crash = File.ReadAllText(Path.Combine(root, "config", "crash-guard.json"));
                Check(!CrashGuard.BeginRun() && crash.Contains("crashes"), "异常退出清除运行标记但不残留重复计数");
                CrashGuard.RecordCrash(); CrashGuard.EndRun("异常退出");
                CrashGuard.BeginRun(); CrashGuard.RecordCrash();
                Check(CrashGuard.ShouldEnterSafeMode(root, false), "异常退出后保留崩溃历史，连续三次触发安全模式");
                CrashGuard.EndRun("测试结束");

                bool sawExitFocus = false;
                DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
                timer.Tick += delegate
                {
                    foreach (Window dialog in app.Windows)
                    {
                        if (dialog.Title != AppBrand.Caption("异常恢复")) continue;
                        Button exit = Keyboard.FocusedElement as Button;
                        sawExitFocus = exit != null && Convert.ToString(exit.Content) == "退出" && exit.IsCancel;
                        StackPanel body = (StackPanel)dialog.Content;
                        StackPanel actions = (StackPanel)body.Children[2];
                        dialog.UpdateLayout();
                        RenderTargetBitmap image = new RenderTargetBitmap((int)Math.Ceiling(dialog.ActualWidth),
                            (int)Math.Ceiling(dialog.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                        image.Render(dialog); PngBitmapEncoder encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(image));
                        using (FileStream output = File.Create(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                            "fault-recovery.png"))) encoder.Save(output);
                        timer.Stop(); ((Button)actions.Children[1]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); break;
                    }
                };
                timer.Start(); bool restartChosen;
                try { restartChosen = FaultRecovery.ChooseRestart(); } finally { timer.Stop(); }
                Check(restartChosen && sawExitFocus, "恢复对话框默认退出，可通过原生按钮选择安全重启");

                string repo = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", ".."));
                string program = File.ReadAllText(Path.Combine(repo, "src", "ui", "Program.cs"));
                Check(program.IndexOf("instanceMutex.Dispose()", StringComparison.Ordinal)
                    < program.IndexOf("if (ErrorLog.Recovery.RestartRequested)", StringComparison.Ordinal)
                    && program.Contains("--safe-mode --show"), "安全重启命令在旧实例释放互斥锁之后");
                Check(program.Contains("ErrorLog.Recovery.RestartRequested && drained"), "未排空文件工作时不自动重启新实例");

                bool persisted = false, restoreUi = false; ApartmentState persistApartment = ApartmentState.Unknown;
                ErrorLog.ShuttingDown = true;
                UndoBar.RestoreReceiptsAsync(new List<RecycleReceipt> { null }, Dispatcher.CurrentDispatcher,
                    r => restoreUi = true, delegate(RecycleRestore.Result r) { persistApartment = Thread.CurrentThread.GetApartmentState(); persisted = true; });
                Check(Until(() => persisted) && FileOperationLifetime.WaitForPending(1000)
                    && persistApartment == ApartmentState.STA && !restoreUi, "撤销后台持久收尾不依赖关停后的UI回调");
                ErrorLog.ShuttingDown = false;

                fs = new BlockingFs(); FileOps.Fs = fs;
                view.OnEnter(); view.ApplyFilter("a.txt"); view.HandleKey(Key.Down, ModifierKeys.None);
                view.ConfirmAndDelete(); Until(() => fs.Entered.WaitOne(0));
                ErrorLog.ShuttingDown = true; FileOps.RequestShutdown(); fs.Release.Set();
                Check(Until(() => !view.DeletePending) && fs.ElevatedCalls == 0, "关停期间结果不再更新UI或提权");
                operation = FileOps.DeleteAsync(new List<string> { first }, null, IntPtr.Zero, true);
                Check(operation.IsCompleted && operation.Result.Status == FileOps.OpStatus.Canceled && fs.Calls == 1,
                    "关停后拒绝新文件批次且不调用Shell");
            }
            catch (Exception ex) { failed++; Console.WriteLine("FAIL  " + ex); }
            finally
            {
                if (fs != null) fs.Release.Set(); FileOps.WaitForPending(5000);
                FileOps.Fs = previous; FileOps.LogBatchWritten = delegate { };
                if (view != null) view.Dispose(); if (window != null) window.Close();
                ErrorLog.ShuttingDown = false; app.Shutdown();
                // root is an explicit unique test directory under the OS temp directory.
                try { Directory.Delete(root, true); } catch { }
            }
            Console.WriteLine("通过 " + passed + " / 失败 " + failed);
            return failed == 0 ? 0 : 1;
        }
    }
}
