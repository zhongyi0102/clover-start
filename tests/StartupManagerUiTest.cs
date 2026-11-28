using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Clover
{
    static class StartupManagerUiTest
    {
        static int failed;
        static void Check(bool ok, string name) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name); if (!ok) failed++; }
        sealed class Fake : StartupManager.IPlatform
        {
            public readonly ManualResetEvent ScanGate = new ManualResetEvent(false), WriteGate = new ManualResetEvent(true);
            public int Scans, Writes;
            public bool Deny;
            public StartupManager.Entry Current = new StartupManager.Entry { Id = "test", Kind = StartupManager.Kind.Run, Name = "隔离测试程序", Command = @"C:\Test\test.exe", Fingerprint = "identity", StateToken = "enabled", State = StartupManager.State.Enabled, CanChange = true };
            public StartupManager.Inventory Scan()
            { Interlocked.Increment(ref Scans); ScanGate.WaitOne(3000); StartupManager.Inventory inventory = new StartupManager.Inventory(); inventory.Entries.Add(Current.Copy()); inventory.Warnings.Add("模拟不可读来源"); return inventory; }
            public StartupManager.Entry Read(StartupManager.Entry e) { return Current.Copy(); }
            public void SetEnabled(StartupManager.Entry e, bool enabled)
            { if (Deny) throw new UnauthorizedAccessException(); Interlocked.Increment(ref Writes); WriteGate.WaitOne(3000); Current.State = enabled ? StartupManager.State.Enabled : StartupManager.State.Disabled; Current.StateToken = Current.State.ToString(); }
        }
        static void Pump(Func<bool> until)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (!until() && DateTime.UtcNow < deadline)
            {
                DispatcherFrame frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate { frame.Continue = false; }));
                Dispatcher.PushFrame(frame); Thread.Sleep(2);
            }
        }
        [STAThread]
        static void Main(string[] args)
        {
            try
            {
                Ui.ApplyTheme(Ui.ThemeMode.Light);
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                Fake f = new Fake(); int changes = 0, authorizations = 0;
                StartupManagerWindow window = new StartupManagerWindow(null, f, delegate { changes++; }, delegate(StartupManager.Entry e, bool enabled)
                { authorizations++; f.Deny = false; return StartupManager.RunSta(delegate { return StartupManager.Change(f, e, enabled); }); });
                Task refresh = window.RefreshAsync();
                bool dispatched = false; Dispatcher.CurrentDispatcher.BeginInvoke(new Action(delegate { dispatched = true; })); Pump(delegate { return dispatched && f.Scans > 0; });
                Check(window.Busy && dispatched && !refresh.IsCompleted, "慢扫描期间UI调度仍响应");
                Task duplicate = window.RefreshAsync(); Check(duplicate.IsCompleted && f.Scans == 1, "重复刷新不启动第二轮枚举");
                f.ScanGate.Set(); Pump(delegate { return refresh.IsCompleted; });
                Check(!window.Busy && window.List.Items.Count == 1 && window.Inventory.Warnings.Count == 1, "完成显示条目并保留不完整警告");
                window.List.SelectedIndex = 0;
                f.WriteGate.Reset(); Task change = window.ChangeSelectedAsync(false); Pump(delegate { return f.Writes > 0; });
                dispatched = false; Dispatcher.CurrentDispatcher.BeginInvoke(new Action(delegate { dispatched = true; })); Pump(delegate { return dispatched; });
                Check(window.Busy && dispatched && !change.IsCompleted, "慢修改期间UI响应且显示忙碌");
                Task second = window.ChangeSelectedAsync(false); Check(second.IsCompleted && f.Writes == 1, "重复修改被互斥");
                f.WriteGate.Set(); Pump(delegate { return change.IsCompleted; });
                Check(changes == 1 && window.List.Items.Count == 0 && window.Inventory.Entries[0].State == StartupManager.State.Disabled,
                    "禁用成功从默认列表移出但保留完整定义");
                Task undo = window.UndoAsync(); Pump(delegate { return undo.IsCompleted; });
                Check(changes == 2 && f.Current.State == StartupManager.State.Enabled && window.List.Items.Count == 1,
                    "UI撤销本次修改后启用项回到默认列表并刷新自身自启回调");
                window.Search.Text = "不存在"; Check(window.List.Items.Count == 0, "搜索空结果不伪造扫描为空");
                window.Search.Clear(); window.List.SelectedIndex = 0;
                // 模拟真实按钮可点击后才提交；先前修改通知可在方法返回后启动排队补读。
                Pump(delegate { return window.Ready; });
                f.Deny = true; Task denied = window.ChangeSelectedAsync(false); Pump(delegate { return denied.IsCompleted; });
                Check(authorizations == 0 && f.Current.State == StartupManager.State.Enabled && window.List.Items.Count == 1,
                    "首次权限不足不会自动UAC，未禁用项不会从默认列表消失");
                Task deniedRefresh = window.RefreshAsync(); Pump(delegate { return deniedRefresh.IsCompleted; });
                Pump(delegate { return !window.Busy; });
                // UI按钮在补读时被禁用；等待排队通知也完成后才模拟用户第二次点击。
                bool authorizationReady = false;
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate { authorizationReady = true; }));
                Pump(delegate { return authorizationReady && window.Ready; });
                Task authorized = window.ChangeSelectedAsync(false); Pump(delegate { return authorized.IsCompleted; });
                Check(authorizations == 1 && f.Current.State == StartupManager.State.Disabled, "补读同快照后主动第二次操作仍只授权指定项目");
                window.StateFilter.SelectedIndex = 0;
                window.Dialog.Show(); Pump(delegate { return !window.Busy; }); window.List.SelectedIndex = 0;
                window.Dialog.UpdateLayout();
                Check(!Ui.Fg.IsFrozen && !Ui.SearchBg.IsFrozen && !Ui.Line.IsFrozen, "列表模板不冻结共享主题刷子");
                Ui.ApplyTheme(Ui.ThemeMode.Dark); Ui.ApplyTheme(Ui.ThemeMode.Light);
                Check(!Ui.Fg.IsFrozen, "显示管理窗口后深浅主题仍可切换");
                Pump(delegate { return !window.Busy; });
                window.Search.Text = "隔离"; window.List.SelectedIndex = 0;
                Window focusHost = new Window { Width = 120, Height = 80, ShowInTaskbar = false };
                focusHost.Show(); focusHost.Activate();
                f.Current.State = StartupManager.State.Enabled; f.Current.StateToken = "external-enabled";
                int scansBeforeActivation = f.Scans;
                window.Dialog.Activate();
                Pump(delegate { return f.Scans > scansBeforeActivation && !window.Busy
                    && window.List.SelectedItem is StartupManager.Entry && ((StartupManager.Entry)window.List.SelectedItem).State == StartupManager.State.Enabled; });
                Check(f.Scans > scansBeforeActivation && window.Search.Text == "隔离" && window.List.SelectedItem is StartupManager.Entry
                    && ((StartupManager.Entry)window.List.SelectedItem).State == StartupManager.State.Enabled,
                    "管理窗口重新激活补读外部状态，保留搜索与选中身份");
                focusHost.Close(); window.Search.Clear();
                if (args.Length == 1)
                {
                    // 仅在显式指定的隔离预览目录输出模拟数据截图，不加载真实启动项。
                    string directory = System.IO.Path.GetFullPath(args[0]);
                    if (!directory.StartsWith(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
                        && !directory.StartsWith(@"E:\Caches\temp\clover-startup-preview-", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("预览路径必须为隔离临时目录。");
                    Preview(window, directory, "light", 860, 620, Ui.ThemeMode.Light);
                    Preview(window, directory, "dark", 860, 620, Ui.ThemeMode.Dark);
                    Preview(window, directory, "narrow", 620, 460, Ui.ThemeMode.Light);
                }
                window.Dialog.Close();
                TestDisabledVisibility();
                TestConfirmedChange();
                TestRefreshBinding();
                TestSettingsSync();
                TestTraySync();
                TestSetupWindow(args);
                TestDuplicatesUi();
            }
            catch (Exception ex) { Check(false, "未预期异常：" + ex); }
            Environment.ExitCode = failed == 0 ? 0 : 1;
        }
        static T FindVisual<T>(DependencyObject node) where T : DependencyObject
        {
            if (node is T) return (T)node;
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); i++)
            { T result = FindVisual<T>(System.Windows.Media.VisualTreeHelper.GetChild(node, i)); if (result != null) return result; }
            return null;
        }
        static void ClickConfirmation(StartupManagerWindow window, bool approve)
        {
            Pump(delegate
            {
                Wpf.Ui.Controls.ContentDialog active = FindVisual<Wpf.Ui.Controls.ContentDialog>(window.Dialog);
                return active != null && active.Template != null && active.Template.FindName(approve ? "PrimaryButton" : "CloseButton", active) != null;
            });
            Wpf.Ui.Controls.ContentDialog dialog = FindVisual<Wpf.Ui.Controls.ContentDialog>(window.Dialog);
            System.Windows.Controls.Button button = (System.Windows.Controls.Button)dialog.Template.FindName(approve ? "PrimaryButton" : "CloseButton", dialog);
            ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(button)
                .GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)).Invoke();
        }
        static void TestConfirmedChange()
        {
            Fake fake = new Fake(); fake.ScanGate.Set(); fake.Current.AllUsers = true; fake.Current.NeedsConfirmation = true;
            int authorized = 0;
            StartupManagerWindow window = new StartupManagerWindow(null, fake, null, delegate(StartupManager.Entry expected, bool enabled)
            { authorized++; fake.Deny = false; return StartupManager.RunSta(delegate { return StartupManager.Change(fake, expected, enabled); }); });
            try
            {
                window.Dialog.Show(); Pump(delegate { return window.Ready; }); window.List.SelectedIndex = 0;
                Task task = window.ChangeSelectedAsync();
                Pump(delegate { return FindVisual<Wpf.Ui.Controls.ContentDialog>(window.Dialog) != null; });
                Check(AppDialogs.Busy(window.Dialog) && fake.Writes == 0 && !task.IsCompleted, "机器级入口确认前不写入");
                Check(window.ChangeSelectedAsync().IsCompleted && fake.Writes == 0, "确认期间重复修改不绕过确认");
                StartupStateHub.Publish();
                ClickConfirmation(window, false); Pump(delegate { return task.IsCompleted && window.Ready; });
                Check(fake.Writes == 0 && fake.Current.State == StartupManager.State.Enabled, "真正点击取消不修改机器级模拟入口");
                window.List.SelectedIndex = 0; fake.Deny = true;
                task = window.ChangeSelectedAsync(); Pump(delegate { return AppDialogs.Busy(window.Dialog); });
                ClickConfirmation(window, true); Pump(delegate { return task.IsCompleted && window.Ready; });
                Check(authorized == 0 && fake.Writes == 0 && window.OperationStatus.Contains("尚未完成修改"),
                    "确认后权限不足明确未修改，不自动授权");
                StartupStateHub.Publish(); Pump(delegate { return window.Ready; });
                Check(window.OperationStatus.Contains("尚未完成修改"), "后台补读保留权限失败原因与下一步");
                window.List.SelectedIndex = 0;
                task = window.ChangeSelectedAsync(); Pump(delegate { return AppDialogs.Busy(window.Dialog); });
                Pump(delegate { return FindVisual<Wpf.Ui.Controls.ContentDialog>(window.Dialog) != null; });
                Check(FindVisual<Wpf.Ui.Controls.ContentDialog>(window.Dialog).PrimaryButtonText == "授权禁用此入口", "再次操作明确授权禁用动作");
                ClickConfirmation(window, true); Pump(delegate { return task.IsCompleted && window.Ready; });
                Check(authorized == 1 && fake.Writes == 1 && fake.Current.State == StartupManager.State.Disabled,
                    "真实确认按钮经主动授权修改并回读禁用状态");
                Check(window.OperationStatus.Contains("已禁用"), "内部通知补读不覆盖修改成功结果");
                window.StateFilter.SelectedIndex = 2;
                window.List.SelectedIndex = 0; fake.WriteGate.Reset();
                task = window.ChangeSelectedAsync(); Pump(delegate { return AppDialogs.Busy(window.Dialog); }); ClickConfirmation(window, true);
                Pump(delegate { return fake.Writes == 2; });
                Check(window.Busy && !task.IsCompleted, "真正确认后慢写入在后台进行");
                fake.WriteGate.Set(); Pump(delegate { return task.IsCompleted && window.Ready; });
                Check(fake.Current.State == StartupManager.State.Enabled && fake.Writes == 2, "真实确认可反向启用并核对结果");
            }
            finally { fake.WriteGate.Set(); window.Dialog.Close(); }
        }
        static void TestRefreshBinding()
        {
            Window host = new Window();
            int refreshes = 0;
            bool blocked = true;
            TaskCompletionSource<bool> held = new TaskCompletionSource<bool>();
            StartupRefreshBinding binding = new StartupRefreshBinding(host, async delegate { refreshes++; await held.Task; }, delegate { return blocked; });
            binding.Request(); binding.Request(); StartupStateHub.Publish();
            bool reached = false; Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate { reached = true; })); Pump(delegate { return reached; });
            Check(refreshes == 0, "忙碌时内部通知与焦点刷新只排队不重入");
            blocked = false; binding.Resume(); Pump(delegate { return refreshes == 1; });
            Check(refreshes == 1, "忙碌解除后合并一次补读");
            binding.Request(); binding.Request(); held.SetResult(true); Pump(delegate { return refreshes == 2; });
            Check(refreshes == 2, "刷新中通知保留一次补读，不丢外部状态");
            host.Close(); StartupStateHub.Publish();
            bool drained = false; Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate { drained = true; })); Pump(delegate { return drained; });
            Check(refreshes == 2, "关闭窗口解除订阅，不接受迟到通知");
        }
        sealed class DuplicateFake : StartupDuplicates.IPlatform, StartupManager.IPlatform
        {
            internal readonly StartupManager.Inventory Items = new StartupManager.Inventory();
            internal readonly ManualResetEvent Gate = new ManualResetEvent(false);
            internal int Deleted, BackedUp;
            public StartupManager.Inventory Scan() { StartupManager.Inventory inventory = new StartupManager.Inventory(); inventory.Entries.AddRange(Items.Entries); return inventory; }
            public StartupManager.Entry Read(string id) { return System.Linq.Enumerable.FirstOrDefault(Items.Entries, e => e.ManagedPlan != null && e.ManagedPlan.Id == id); }
            public StartupManager.Entry Read(StartupManager.Entry expected) { return System.Linq.Enumerable.FirstOrDefault(Items.Entries, e => e.Id == expected.Id); }
            public void Create(ManagedStartup.Plan plan) { throw new NotSupportedException(); }
            public void Update(StartupManager.Entry entry, ManagedStartup.Plan plan) { throw new NotSupportedException(); }
            public void SetEnabled(StartupManager.Entry entry, bool enabled) { throw new NotSupportedException(); }
            public void Remove(StartupManager.Entry entry) { Deleted++; Items.Entries.RemoveAll(e => e.Id == entry.Id); }
            public void Backup(StartupManager.Entry entry, string directory)
            { Interlocked.Increment(ref BackedUp); if (!Gate.WaitOne(3000)) throw new TimeoutException(); JsonIO.WriteAtomicStrict(System.IO.Path.Combine(directory, entry.ManagedPlan.Id + ".xml"), ManagedStartup.TaskXml(entry.ManagedPlan)); }
        }
        static void TestDisabledVisibility()
        {
            DuplicateFake fake = new DuplicateFake();
            fake.Items.Entries.Add(new StartupManager.Entry { Id = "enabled", Name = "启用应用", Kind = StartupManager.Kind.Run, State = StartupManager.State.Enabled, CanChange = true });
            fake.Items.Entries.Add(new StartupManager.Entry { Id = "disabled", Name = "禁用应用", Kind = StartupManager.Kind.Run, State = StartupManager.State.Disabled, CanChange = true });
            fake.Items.Entries.Add(new StartupManager.Entry { Id = "unknown", Name = "未知应用", Kind = StartupManager.Kind.Run, State = StartupManager.State.Unknown });
            fake.Items.Entries.Add(new StartupManager.Entry { Id = "task-disabled", Name = "禁用任务", Kind = StartupManager.Kind.Task, State = StartupManager.State.Disabled });
            fake.Items.Entries.Add(new StartupManager.Entry { Id = "service", Name = "只读服务", Kind = StartupManager.Kind.Service, State = StartupManager.State.Enabled });
            StartupManagerWindow window = new StartupManagerWindow(null, fake, null, null);
            try
            {
                Task refresh = window.RefreshAsync(); Pump(delegate { return refresh.IsCompleted; });
                Check(window.StateFilter.SelectedIndex == 4 && window.List.Items.Count == 2 && fake.Items.Entries.Count == 5,
                    "首次默认隐藏已禁用，保留未知和完整扫描清单，不改系统定义");
                Check(window.OperationStatus.Contains("切换“已禁用”"), "默认范围明示禁用项查看与重新启用入口");
                window.List.SelectedItem = fake.Items.Entries[0]; window.StateFilter.SelectedIndex = 0;
                Check(window.List.Items.Count == 3 && window.List.SelectedItem == fake.Items.Entries[0], "全部状态可找回禁用项且保留仍可见的选择");
                window.StateFilter.SelectedIndex = 2;
                Check(window.List.Items.Count == 1 && ((StartupManager.Entry)window.List.Items[0]).Id == "disabled", "已禁用筛选单独找到被收起项目");
                window.SourceFilter.SelectedIndex = 1; window.StateFilter.SelectedIndex = 4;
                Check(window.List.Items.Count == 0, "计划任务页同样默认不显示已禁用");
                window.StateFilter.SelectedIndex = 2; Check(window.List.Items.Count == 1, "禁用任务仍能主动查看");
                window.SourceFilter.SelectedIndex = 2; window.StateFilter.SelectedIndex = 4;
                Check(window.List.Items.Count == 1 && ((StartupManager.Entry)window.List.Items[0]).Id == "service", "启用高级只读项目不因不可修改被隐藏");
                refresh = window.RefreshAsync(); Pump(delegate { return refresh.IsCompleted; });
                Check(window.StateFilter.SelectedIndex == 4 && window.SourceFilter.SelectedIndex == 2 && window.List.Items.Count == 1,
                    "刷新保留当前来源与状态范围，不带回禁用项");
                window.StateFilter.SelectedIndex = 0; refresh = window.RefreshAsync(); Pump(delegate { return refresh.IsCompleted; });
                Check(window.StateFilter.SelectedIndex == 0, "用户主动选择全部状态后刷新不强制切回默认");
            }
            finally { window.Dialog.Close(); }
        }
        static void TestDuplicatesUi()
        {
            string temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "clover-startup-duplicates-ui-" + Guid.NewGuid().ToString("N")); System.IO.Directory.CreateDirectory(temp);
            try
            {
                string exe = System.IO.Path.Combine(temp, "arbitrary.exe"), runner = System.IO.Path.Combine(temp, "CloverStart.exe");
                System.IO.File.WriteAllBytes(exe, new byte[] { 77, 90, 0 }); System.IO.File.WriteAllBytes(runner, new byte[] { 77, 90, 0 });
                DuplicateFake fake = new DuplicateFake();
                for (int i = 0; i < 2; i++)
                {
                    ManagedStartup.Plan p = new ManagedStartup.Plan { Name = "任意应用", Executable = exe, Runner = runner, UserSid = ManagedStartup.CurrentSid(), WorkingDirectory = temp, Window = (ManagedStartup.Display)i };
                    StartupManager.Entry e = new StartupManager.Entry { Id = "task|" + ManagedStartup.Prefix + p.Id, Location = ManagedStartup.Prefix + p.Id, Kind = StartupManager.Kind.Task,
                        State = StartupManager.State.Enabled, StateToken = "Enabled", UserSid = p.UserSid };
                    WindowsStartupPlatform.FillTask(e, ManagedStartup.TaskXml(p), p.UserSid); fake.Items.Entries.Add(e);
                }
                fake.Items.Entries.Add(new StartupManager.Entry { Id = "unrelated", Name = "不重复", Kind = StartupManager.Kind.Run, Executable = System.IO.Path.Combine(temp, "unrelated.exe") });
                int changes = 0; StartupManagerWindow window = new StartupManagerWindow(null, fake, delegate { changes++; }, null, fake, delegate { return temp; });
                Task refresh = window.RefreshAsync(); Pump(delegate { return refresh.IsCompleted; });
                window.Dialog.Show(); Pump(delegate { return !window.Busy; });
                window.DuplicateOnly.IsChecked = true;
                Check(window.List.Items.Count == 2, "只看重复入口按目标筛选，不把无关应用混入");
                window.List.SelectedItem = fake.Items.Entries[1];
                Task dedup = window.DeduplicateSelectedAsync(false); bool dispatched = false;
                Dispatcher.CurrentDispatcher.BeginInvoke(new Action(delegate { dispatched = true; })); Pump(delegate { return dispatched && fake.BackedUp > 0; });
                Check(dispatched && window.Busy && !dedup.IsCompleted && fake.Deleted == 0, "去重备份在后台执行，UI响应且备份前不删除");
                Check(window.DeduplicateSelectedAsync(false).IsCompleted && fake.BackedUp == 1, "重复去重点击互斥，不重跑批次");
                fake.Gate.Set(); Pump(delegate { return dedup.IsCompleted; });
                Check(fake.Deleted == 1 && changes == 1 && fake.Items.Entries[0].ManagedPlan.Window == ManagedStartup.Display.Minimized, "通用去重保留选中方式，通知刷新，只删除另一个自有任务");
                Check(window.List.Items.Count == 0 && window.DuplicateOnly.IsChecked == true && window.OperationStatus.Contains("备份"), "去重后保留筛选与备份结果，不用藏行冒充去重");
                Pump(delegate { return window.Ready; }); refresh = window.RefreshAsync(); Pump(delegate { return refresh.IsCompleted; });
                Check(window.OperationStatus.Contains("任务XML备份"), "通知或主动刷新后仍显示去重备份位置，便于恢复");
                window.Dialog.Close();
            }
            finally { DeleteTemporary(temp, "clover-startup-duplicates-ui-"); }
        }
        static void TestSettingsSync()
        {
            string temporary = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "clover-startup-settings-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(temporary);
            try
            {
                int reads = 0, writes = 0;
                Autostart.State real = new Autostart.State { TaskExists = true, TaskEnabled = true, ConfigurationIssue = "测试配置异常" };
                Settings settings = Settings.Load(temporary);
                SettingsWindow window = new SettingsWindow(null, settings, null, temporary, SettingsWindow.Section.General,
                    delegate { Interlocked.Increment(ref reads); return real; }, delegate(bool on) { writes++; real = new Autostart.State { TaskExists = true, TaskEnabled = on }; StartupStateHub.Publish(); return Task.FromResult(new Autostart.Result { Success = true, Changed = true }); });
                Task read = window.RefreshStartupAsync(); Pump(delegate { return read.IsCompleted; });
                Check(window.TestAutostart.IsChecked == true && writes == 0, "设置读取系统开启状态不触发写入");
                Check(window.TestStartupStatus.Contains("配置需核对") && window.TestStartupStatus.Contains("测试配置异常"), "系统开启但配置异常独立明示");
                real = new Autostart.State { TaskExists = true, TaskEnabled = false };
                StartupStateHub.Publish(); Pump(delegate { return window.TestAutostart.IsChecked == false; });
                Check(window.TestAutostart.IsChecked == false && writes == 0, "内部管理通知刷新设置关闭状态，不反向启用");
                real = new Autostart.State { TaskExists = true, TaskEnabled = true };
                window.TestDialog.Show(); Pump(delegate { return window.TestAutostart.IsChecked == true && window.TestAutostart.IsEnabled; });
                Check(window.TestAutostart.IsChecked == true && writes == 0, "窗口激活读取外部系统改动，不需手动刷新");
                real = new Autostart.State { TaskExists = true, TaskEnabled = false };
                StartupStateHub.Publish(); Pump(delegate { return window.TestAutostart.IsChecked == false && window.TestAutostart.IsEnabled; });
                window.TestAutostart.IsChecked = true; Pump(delegate { return writes == 1 && window.TestAutostart.IsEnabled; });
                Check(writes == 1 && real.Enabled, "用户开启只有一次明确状态修改，不在刷新时重复");
                real = new Autostart.State { Error = "模拟拒绝读取" };
                StartupStateHub.Publish(); Pump(delegate { return window.TestStartupStatus.Contains("模拟拒绝读取"); });
                Check(!window.TestAutostart.IsEnabled && window.TestStartupStatus.Contains("状态未知") && writes == 1, "读取失败禁用操作，不把未知当关闭");
                window.TestDialog.Close(); int before = reads; StartupStateHub.Publish();
                bool drained = false; Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate { drained = true; })); Pump(delegate { return drained; });
                Check(reads == before, "设置关闭后通知不会读取系统或访问控件");
            }
            finally { DeleteTemporary(temporary, "clover-startup-settings-"); }
        }
        static void TestTraySync()
        {
            string temporary = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "clover-startup-tray-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(temporary);
            TriggerWindow window = null;
            try
            {
                int reads = 0, writes = 0;
                Autostart.State real = new Autostart.State { TaskExists = true, TaskEnabled = true, ConfigurationIssue = "模拟策略异常" };
                TaskCompletionSource<Autostart.Result> held = new TaskCompletionSource<Autostart.Result>();
                window = new TriggerWindow(temporary, Settings.Load(temporary), delegate { Interlocked.Increment(ref reads); return real; },
                    delegate(bool enabled) { writes++; return held.Task; });
                window.Show(); window.Activate(); window.UpdateLayout();
                typeof(TriggerWindow).GetMethod("ShowMenu", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(window, null);
                System.Windows.Controls.ContextMenu menu = window.lastMenu;
                System.Windows.Controls.MenuItem toggle = null;
                foreach (object item in menu.Items)
                {
                    System.Windows.Controls.MenuItem candidate = item as System.Windows.Controls.MenuItem;
                    if (candidate != null && Convert.ToString(candidate.Header) == "开机自启") toggle = candidate;
                }
                Pump(delegate { return toggle != null && toggle.IsEnabled; });
                Check(menu.IsOpen && toggle != null && toggle.IsChecked && Convert.ToString(toggle.ToolTip).Contains("配置需核对") && writes == 0,
                    "托盘读取真实启用状态，配置异常不误显示关闭或写入（菜单=" + menu.IsOpen + "，读取=" + reads + "）");
                Task write = window.SetAutostartPublicAsync(false);
                Task duplicate = window.SetAutostartPublicAsync(true);
                Check(!write.IsCompleted && duplicate.IsCompleted && writes == 1, "托盘后台修改拒绝重复请求");
                real = new Autostart.State { TaskExists = true, TaskEnabled = false };
                Task notify = Task.Run(delegate { StartupStateHub.Publish(); });
                Pump(delegate { return notify.IsCompleted; });
                held.SetResult(new Autostart.Result { Success = true, Changed = true });
                Pump(delegate { return write.IsCompleted && toggle.IsEnabled && !toggle.IsChecked; });
                Check(write.IsCompleted && toggle.IsEnabled && !toggle.IsChecked && writes == 1,
                    "非菜单入口修改结束也补读托盘，跨线程通知不反向写入");
                real = new Autostart.State { Error = "模拟未知启动状态" }; StartupStateHub.Publish();
                Pump(delegate { return Convert.ToString(toggle.ToolTip).Contains("模拟未知启动状态"); });
                Check(!toggle.IsEnabled && writes == 1, "托盘未知状态禁止修改，不把读取失败当关闭");
                menu.IsOpen = false;
                // 弹出菜单关闭后的焦点事件先排空；再核对后续通知不会重新读取。
                bool closedDrained = false; Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate { closedDrained = true; })); Pump(delegate { return closedDrained; });
                int readsBeforeClose = reads; StartupStateHub.Publish();
                bool drained = false; Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate { drained = true; })); Pump(delegate { return drained; });
                Check(reads == readsBeforeClose, "托盘菜单关闭解除启动通知订阅");
            }
            finally { if (window != null) window.Close(); DeleteTemporary(temporary, "clover-startup-tray-"); }
        }
        static void DeleteTemporary(string directory, string prefix)
        {
            string resolved = System.IO.Path.GetFullPath(directory);
            string tempRoot = System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()).TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
            if (!resolved.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)
                || !System.IO.Path.GetFileName(resolved).StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidOperationException("拒绝清理非隔离测试目录。");
            System.IO.Directory.Delete(resolved, true);
        }
        sealed class SetupFake : ManagedStartup.IPlatform
        {
            internal int Creates;
            internal bool Unconfirmed;
            internal ManagedStartup.Plan Plan;
            internal StartupManager.Entry Entry;
            internal ManualResetEvent Gate = new ManualResetEvent(false);
            public StartupManager.Inventory Scan() { Gate.WaitOne(3000); return new StartupManager.Inventory(); }
            public StartupManager.Entry Read(string id) { return Entry; }
            public void Create(ManagedStartup.Plan p)
            {
                Creates++; Plan = p.Copy(); Entry = new StartupManager.Entry { Kind = StartupManager.Kind.Task, Location = ManagedStartup.Prefix + p.Id,
                    Id = "task|" + ManagedStartup.Prefix + p.Id, State = StartupManager.State.Enabled, StateToken = "Enabled", UserSid = p.UserSid };
                WindowsStartupPlatform.FillTask(Entry, ManagedStartup.TaskXml(p), p.UserSid);
                if (Unconfirmed) Entry.State = StartupManager.State.Disabled;
            }
            public void Update(StartupManager.Entry e, ManagedStartup.Plan p) { Create(p); }
            public void Remove(StartupManager.Entry e) { Entry = null; }
        }
        static void TestSetupWindow(string[] args)
        {
            string temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "clover-startup-setup-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(temp);
            try
            {
                string target = System.IO.Path.Combine(temp, "sample.exe"), runner = System.IO.Path.Combine(temp, "CloverStart.exe");
                System.IO.File.WriteAllBytes(target, new byte[] { 77, 90, 0 }); System.IO.File.WriteAllBytes(runner, new byte[] { 77, 90, 0 });
                SetupFake fake = new SetupFake(); int changes = 0;
                StartupSetupWindow setup = new StartupSetupWindow(null, fake, delegate { changes++; }, null, null, delegate { return runner; });
                setup.Target.Text = "  \"" + target + "\"  "; setup.Delay.Text = "60";
                setup.Boot.IsChecked = true; Check(!setup.Display.IsEnabled && setup.Display.SelectedIndex == 0, "登录前运行禁用桌面显示选项，不伪造窗口行为");
                setup.Boot.IsChecked = false; setup.Display.SelectedIndex = 2;
                Check(setup.Reference.IsEnabled && setup.Silent.IsEnabled, "静默模式显示官方参数来源与支持确认");
                setup.Dialog.Show(); setup.Dialog.UpdateLayout();
                setup.Arguments.Text = "--background"; setup.Silent.IsChecked = true; setup.Reference.Text = "https://example.org/docs";
                if (args.Length == 1)
                {
                    Ui.ApplyTheme(Ui.ThemeMode.Dark); setup.Dialog.UpdateLayout();
                    System.Windows.Media.Imaging.RenderTargetBitmap bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)setup.Dialog.ActualWidth, (int)setup.Dialog.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    bitmap.Render(setup.Dialog); System.Windows.Media.Imaging.PngBitmapEncoder png = new System.Windows.Media.Imaging.PngBitmapEncoder(); png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    using (System.IO.FileStream output = new System.IO.FileStream(System.IO.Path.Combine(args[0], "setup-dark.png"), System.IO.FileMode.Create)) png.Save(output);
                    Ui.ApplyTheme(Ui.ThemeMode.Light);
                }
                Check(!Ui.Fg.IsFrozen && !Ui.SearchBg.IsFrozen, "添加自启表单显示后不冻结共享主题刷子");
                Task save = setup.SaveAsync(); bool dispatched = false; Dispatcher.CurrentDispatcher.BeginInvoke(new Action(delegate { dispatched = true; })); Pump(delegate { return dispatched; });
                Check(dispatched && !save.IsCompleted, "添加扫描登记在后台，慢来源不阻塞UI");
                Task duplicate = setup.SaveAsync(); Check(duplicate.IsCompleted && fake.Creates == 0, "重复添加请求被互斥");
                fake.Gate.Set(); Pump(delegate { return save.IsCompleted; });
                Check(save.IsCompleted && fake.Creates == 1 && changes == 1 && fake.Plan.DelaySeconds == 60 && fake.Plan.Window == ManagedStartup.Display.ApplicationSilent,
                    "界面登记模拟自启，参数延迟与方式正确并通知刷新");
                Check(fake.Plan.Executable == target && fake.Plan.Name == "sample" && setup.Target.Text == target, "粘贴引号路径规范化，空名称取文件名，不改变静默参数");
                fake = new SetupFake { Unconfirmed = true }; fake.Gate.Set();
                setup = new StartupSetupWindow(null, fake, delegate { changes++; }, null, null, delegate { return runner; }); setup.Target.Text = target; setup.Dialog.Show();
                save = setup.SaveAsync(); Pump(delegate { return save.IsCompleted; });
                Check(fake.Creates == 1 && setup.Status.Text.Contains(ManagedStartup.Prefix + fake.Plan.Id), "未确认明确显示本次任务位置");
                string pendingId = fake.Plan.Id; setup.Name.Text = "不应写入"; setup.Delay.Text = "120";
                save = setup.SaveAsync(); Pump(delegate { return save.IsCompleted; });
                Check(fake.Creates == 1 && fake.Plan.Id == pendingId && fake.Plan.DelaySeconds == 0 && setup.Dialog.IsVisible, "未确认再次点击只读核对同ID，不创建新任务或保存改动");
                fake.Entry.State = StartupManager.State.Enabled;
                save = setup.SaveAsync(); Pump(delegate { return save.IsCompleted; });
                Check(fake.Creates == 1 && !setup.Dialog.IsVisible && changes == 2, "本次任务核对通过后关闭并通知管理列表");
                setup = new StartupSetupWindow(null, fake, null, null, null, delegate { return runner; }); setup.Target.Text = "\"" + target + "\" --background"; setup.Dialog.Show();
                save = setup.SaveAsync(); Pump(delegate { return save.IsCompleted; });
                Check(fake.Creates == 1 && setup.TargetError.Visibility == Visibility.Visible && setup.Target.IsKeyboardFocusWithin, "路径混入参数就地提示并聚焦，不登记或截断猜测");
                setup.Target.Clear(); setup.Dialog.Close();
            }
            finally { DeleteTemporary(temp, "clover-startup-setup-"); }
        }
        static void Preview(StartupManagerWindow window, string directory, string name, double width, double height, Ui.ThemeMode theme)
        {
            Ui.ApplyTheme(theme); window.Dialog.Width = width; window.Dialog.Height = height; window.Dialog.UpdateLayout();
            bool dispatched = false; Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate { dispatched = true; })); Pump(delegate { return dispatched && !window.Busy; }); window.Dialog.UpdateLayout();
            System.Windows.Media.Imaging.RenderTargetBitmap bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)width, (int)height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(window.Dialog);
            System.Windows.Media.Imaging.PngBitmapEncoder encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using (System.IO.FileStream file = new System.IO.FileStream(System.IO.Path.Combine(directory, name + ".png"), System.IO.FileMode.Create)) encoder.Save(file);
        }
    }
}
