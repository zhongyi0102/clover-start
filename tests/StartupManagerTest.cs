using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Clover
{
    static class StartupManagerTest
    {
        static int failed;
        static void Check(bool ok, string name) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name); if (!ok) failed++; }
        static StartupManager.Entry Item(string id = "one")
        {
            return new StartupManager.Entry { Id = id, Kind = StartupManager.Kind.Run, Name = "同步软件", Fingerprint = "definition", StateToken = "enabled",
                State = StartupManager.State.Enabled, CanChange = true, Executable = @"C:\Apps\Sync.exe", Location = "Run", ValueName = id, UserSid = "user" };
        }
        sealed class Fake : StartupManager.IPlatform
        {
            public StartupManager.Entry Current = Item();
            public bool Deny, FailVerify, ReadDenyAfterWrite;
            public int Writes;
            public StartupManager.Inventory Scan() { StartupManager.Inventory i = new StartupManager.Inventory(); i.Entries.Add(Current.Copy()); return i; }
            public StartupManager.Entry Read(StartupManager.Entry e) { if (ReadDenyAfterWrite && Writes > 0) throw new UnauthorizedAccessException(); return Current == null ? null : Current.Copy(); }
            public void SetEnabled(StartupManager.Entry e, bool enabled)
            {
                if (Deny) throw new UnauthorizedAccessException();
                Writes++;
                if (!FailVerify) { Current.State = enabled ? StartupManager.State.Enabled : StartupManager.State.Disabled; Current.StateToken = Current.State.ToString(); }
            }
        }
        static void Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--pipe-peer") { Environment.ExitCode = PipePeer(args[1]); return; }
            try
            {
                TestAuthorizationPipe();
                Fake f = new Fake(); StartupManager.Entry original = f.Current.Copy();
                StartupManager.Result r = StartupManager.Change(f, original, false);
                Check(r.Success && r.Changed && f.Writes == 1, "禁用只调用状态写入并回读");
                Check(r.Receipt != null && r.Receipt.BeforeEnabled && r.Receipt.After.State == StartupManager.State.Disabled, "成功后生成本次精确撤销回执");
                Check(original.State == StartupManager.State.Enabled, "原始快照不会随结果改变");
                Check(StartupManager.Undo(f, r.Receipt).Success && f.Current.State == StartupManager.State.Enabled, "撤销恢复原启用状态");
                Check(!StartupManager.Undo(f, r.Receipt).Success && f.Writes == 2, "回执已过期不能重复撤销");
                f = new Fake(); original = f.Current.Copy(); f.Current.Fingerprint = "replacement";
                Check(!StartupManager.Change(f, original, false).Success && f.Writes == 0, "同名替换拒绝修改");
                f = new Fake(); original = f.Current.Copy(); f.Current.StateToken = "external-time";
                Check(!StartupManager.Change(f, original, false).Success && f.Writes == 0, "外部状态时间变化拒绝覆盖");
                f = new Fake(); original = f.Current.Copy(); f.Current = null;
                Check(!StartupManager.Change(f, original, false).Success && f.Writes == 0, "消失的启动定义不重建");
                f = new Fake(); f.Current.CanChange = false;
                Check(!StartupManager.Change(f, f.Current.Copy(), false).Success && f.Writes == 0, "只读项目无写入");
                f = new Fake(); f.Current.State = StartupManager.State.Unknown;
                Check(!StartupManager.Change(f, f.Current.Copy(), false).Success && f.Writes == 0, "未知状态无写入");
                f = new Fake { Deny = true }; r = StartupManager.Change(f, f.Current.Copy(), false);
                Check(r.AccessDenied && !r.Success && r.Receipt == null && f.Writes == 0, "权限不足不伪造成功或回执");
                f = new Fake { FailVerify = true }; r = StartupManager.Change(f, f.Current.Copy(), false);
                Check(r.Unconfirmed && !r.Success && r.Receipt == null, "回读不一致明确未确认");
                f = new Fake { ReadDenyAfterWrite = true }; r = StartupManager.Change(f, f.Current.Copy(), false);
                Check(r.Unconfirmed && !r.AccessDenied, "写后读被拒绝不能再次提供重试授权");
                f = new Fake(); r = StartupManager.Change(f, f.Current.Copy(), true);
                Check(r.Success && !r.Changed && r.Receipt == null && f.Writes == 0, "相同状态无写入");
                f = new Fake(); r = StartupManager.Change(f, f.Current.Copy(), false); f.Current.Fingerprint = "changed";
                Check(!StartupManager.Undo(f, r.Receipt).Success && f.Writes == 1, "撤销拒绝外部修改定义");
                Check(!StartupManager.Undo(f, null).Success, "无回执不猜历史");
                foreach (int length in new[] { 0, 1, 4, 11, 13, 100 })
                {
                    string token; Check(WindowsStartupPlatform.DecodeApproval(new byte[length], RegistryValueKind.Binary, out token) == StartupManager.State.Unknown, "未知状态长度只读 " + length);
                }
                string stateToken;
                Check(WindowsStartupPlatform.DecodeApproval(null, RegistryValueKind.None, out stateToken) == StartupManager.State.Enabled && stateToken == "absent", "没有审批值时为默认启用，枚举不创建键");
                Check(WindowsStartupPlatform.DecodeApproval(WindowsStartupPlatform.ApprovalBytes(true), RegistryValueKind.Binary, out stateToken) == StartupManager.State.Enabled, "识别已知启用字节");
                byte[] disabled = WindowsStartupPlatform.ApprovalBytes(false);
                Check(WindowsStartupPlatform.DecodeApproval(disabled, RegistryValueKind.Binary, out stateToken) == StartupManager.State.Disabled && BitConverter.ToInt64(disabled, 4) > 0, "禁用记录包含 Windows FILETIME");
                byte[] unknown = new byte[12]; unknown[0] = 7;
                Check(WindowsStartupPlatform.DecodeApproval(unknown, RegistryValueKind.Binary, out stateToken) == StartupManager.State.Unknown, "未知首字节不猜开关");
                unknown[0] = 2; unknown[1] = 1;
                Check(WindowsStartupPlatform.DecodeApproval(unknown, RegistryValueKind.Binary, out stateToken) == StartupManager.State.Unknown, "未知保留位不改写");
                Check(WindowsStartupPlatform.DecodeApproval("2", RegistryValueKind.String, out stateToken) == StartupManager.State.Unknown, "错误注册表类型只读");
                string xml = "<Task xmlns='http://schemas.microsoft.com/windows/2004/02/mit/task'><Triggers><LogonTrigger/><CalendarTrigger/></Triggers><Principals><Principal><UserId>user</UserId></Principal></Principals><Settings><Enabled>true</Enabled></Settings><Actions><Exec><Command>C:\\Apps\\Sync.exe</Command><Arguments>--silent</Arguments></Exec></Actions></Task>";
                StartupManager.Entry task = Item(); task.Kind = StartupManager.Kind.Task;
                Check(WindowsStartupPlatform.FillTask(task, xml, "user") && task.NeedsConfirmation && task.Trigger.Contains("其他"), "混合触发任务需确认且不隐藏影响");
                StartupManager.Entry taskDisabled = Item(); taskDisabled.Kind = StartupManager.Kind.Task;
                WindowsStartupPlatform.FillTask(taskDisabled, xml.Replace("true", "false"), "user");
                Check(task.Fingerprint == taskDisabled.Fingerprint, "任务启用属性不改变定义凭证");
                WindowsStartupPlatform.FillTask(taskDisabled, xml.Replace("--silent", "--changed"), "user");
                Check(task.Fingerprint != taskDisabled.Fingerprint, "任务参数变化使凭证失效");
                Check(!WindowsStartupPlatform.FillTask(Item(), xml.Replace("LogonTrigger", "TimeTrigger"), "user"), "非登录开机任务不进入管理范围");
                Check(WindowsStartupPlatform.FillTask(task, xml.Replace("LogonTrigger", "BootTrigger"), "user") && task.AllUsers, "开机任务标机器级");
                StartupManager.Entry namedTask = Item();
                WindowsStartupPlatform.FillTask(namedTask, xml.Replace("<UserId>user</UserId>", "<UserId>DOMAIN\\user</UserId>"), "S-1-5-test", "domain\\USER");
                Check(!namedTask.AllUsers, "计划任务当前账户名与SID两种表示均识别为自身范围");
                WindowsStartupPlatform.FillTask(namedTask, xml.Replace("<UserId>user</UserId>", "<UserId>DOMAIN\\other</UserId>"), "S-1-5-test", "DOMAIN\\user");
                Check(namedTask.AllUsers && namedTask.NeedsConfirmation, "不同账户任务保留机器级核对与确认");
                bool rejected = false;
                try { WindowsStartupPlatform.TaskDocument("<!DOCTYPE Task [<!ENTITY x SYSTEM 'file:///test'>]><Task>&x;</Task>"); } catch { rejected = true; }
                Check(rejected, "任务XML禁止DTD与外部实体");
                StartupManager.Entry command = Item(); command.Command = "\"C:\\Program Files\\Sync.exe\" --silent"; WindowsStartupPlatform.ParseCommand(command);
                Check(command.Executable == @"C:\Program Files\Sync.exe" && command.Arguments == "--silent", "保留引用路径与参数");
                command.Command = @"C:\Program Files\Sync.exe --silent"; WindowsStartupPlatform.ParseCommand(command);
                Check(command.Executable == "", "未引用歧义路径不猜可执行文件");
                command.Command = @"\\server\share\sync.exe"; WindowsStartupPlatform.ParseCommand(command);
                Check(command.Executable == "", "枚举不探测网络命令路径");
                StartupManager.Inventory inventory = new StartupManager.Inventory();
                inventory.Entries.Add(Item()); StartupManager.Entry second = Item("two"); second.AllUsers = true; inventory.Entries.Add(second);
                StartupManager.Entry advanced = Item("service"); advanced.Kind = StartupManager.Kind.Service; advanced.CanChange = false; inventory.Entries.Add(advanced);
                Check(StartupManager.OtherEnabled(inventory, inventory.Entries[0]) == 2, "多来源相同目标保持独立并统计其他入口");
                Check(StartupManager.Filter(inventory, 0, "同步", 1, 2).Count() == 1, "搜索状态范围筛选组合");
                Check(StartupManager.Filter(inventory, 2, "", 3, 0).Single().Kind == StartupManager.Kind.Service, "高级只读单独筛选");
                var disabledEntry = Item("disabled"); disabledEntry.State = StartupManager.State.Disabled; inventory.Entries.Add(disabledEntry);
                var unknownEntry = Item("unknown"); unknownEntry.State = StartupManager.State.Unknown; unknownEntry.CanChange = false; inventory.Entries.Add(unknownEntry);
                Check(StartupManager.Filter(inventory, 0, "", 4, 0).Count() == 3, "隐藏已禁用只排除确定禁用，未知仍可见");
                Check(StartupManager.Filter(inventory, 0, "", 2, 0).Single().Id == disabledEntry.Id, "已禁用筛选仍能定位定义供重新启用");
                Check(StartupManager.Filter(inventory, 2, "", 4, 0).Single().Kind == StartupManager.Kind.Service, "隐藏已禁用仍保留启用高级只读项");
                Check(StartupManager.RunSta(delegate { return Thread.CurrentThread.GetApartmentState(); }).Result == ApartmentState.STA, "核心后台任务使用STA");
                using (MemoryStream stream = new MemoryStream())
                {
                    StartupElevation.WriteMessage(stream, new StartupElevation.Request { Expected = Item(), Enabled = false }); stream.Position = 0;
                    StartupElevation.Request request = StartupElevation.ReadMessage<StartupElevation.Request>(stream);
                    Check(request.Expected.Fingerprint == "definition" && !request.Enabled, "授权IPC往返只传指定快照和状态");
                }
                using (MemoryStream stream = new MemoryStream(BitConverter.GetBytes(1024 * 1024)))
                { rejected = false; try { StartupElevation.ReadMessage<StartupElevation.Request>(stream); } catch { rejected = true; } Check(rejected, "授权IPC拒绝超限消息"); }
                Check(StartupElevation.RunHelper("wrong-pipe") == 2, "辅助入口拒绝非随机指定管道");
                StartupManager.Entry machine = Item(); machine.AllUsers = true;
                Check(WindowsStartupPlatform.CanAccessAccount(machine, "user", "admin", true), "另一管理员允许修改机器级Run，保留请求SID");
                machine.Kind = StartupManager.Kind.StartupFolder;
                Check(WindowsStartupPlatform.CanAccessAccount(machine, "user", "admin", true), "另一管理员允许修改公共启动文件夹");
                machine.Kind = StartupManager.Kind.Task;
                Check(!WindowsStartupPlatform.CanAccessAccount(machine, "user", "admin", true), "跨账户计划任务仍拒绝接管");
                machine.Kind = StartupManager.Kind.Run; machine.AllUsers = false;
                Check(!WindowsStartupPlatform.CanAccessAccount(machine, "user", "admin", true), "跨账户私人Run不落入管理员HKCU");
                machine.AllUsers = true;
                Check(!WindowsStartupPlatform.CanAccessAccount(machine, "user", "admin", false), "非管理员不能借请求SID跨账户修改");
                Check(!WindowsStartupPlatform.CanAccessAccount(machine, "spoofed", "admin", true), "机器级快照伪造账户仍拒绝");
                Check(StartupElevation.RequestMatchesAccount(new StartupElevation.Request { Expected = machine }, "user"), "请求快照与认证管道SID一致");
                Check(!StartupElevation.RequestMatchesAccount(new StartupElevation.Request { Expected = machine }, "other"), "请求SID不能只信任消息字段");
                string selfPath;
                using (System.Diagnostics.Process self = System.Diagnostics.Process.GetCurrentProcess())
                    Check(StartupElevation.ProcessUserSid((uint)self.Id, out selfPath) == ManagedStartup.CurrentSid()
                        && string.Equals(selfPath, self.MainModule.FileName, StringComparison.OrdinalIgnoreCase), "真实只读进程令牌及限定查询路径认证");
                Check(!StartupElevation.RequestMatchesAccount(new StartupElevation.Request { Expected = machine, Plan = new ManagedStartup.Plan { UserSid = "other" } }, "user"), "策略账户也必须匹配认证请求SID");
                Fake authorizedPlatform = new Fake(); authorizedPlatform.Current.AllUsers = true;
                StartupElevation.Request authorizedRequest = new StartupElevation.Request { Expected = authorizedPlatform.Current.Copy(), Enabled = false };
                r = StartupElevation.ChangeAuthorized(authorizedRequest, "user", "admin", true, authorizedPlatform);
                Check(r.Success && authorizedPlatform.Writes == 1 && r.Current.State == StartupManager.State.Disabled
                    && r.Current.UserSid == "user" && r.Receipt.After.UserSid == "user", "跨账户授权生产分发核对写入回读，回执不变管理员身份");
                authorizedRequest.Expected = r.Current.Copy(); authorizedRequest.Enabled = true;
                r = StartupElevation.ChangeAuthorized(authorizedRequest, "user", "admin", true, authorizedPlatform);
                Check(r.Success && r.Current.State == StartupManager.State.Enabled && authorizedPlatform.Writes == 2, "跨账户机器级启用可反向恢复");
                authorizedRequest.Expected.AllUsers = false;
                Check(!StartupElevation.ChangeAuthorized(authorizedRequest, "user", "admin", true, authorizedPlatform).Success
                    && authorizedPlatform.Writes == 2, "私人请求在调用平台前拒绝，管理员HKCU不写入");
                authorizedRequest.Expected.AllUsers = true; authorizedPlatform.Current.Fingerprint = "external-replaced";
                Check(!StartupElevation.ChangeAuthorized(authorizedRequest, "user", "admin", true, authorizedPlatform).Success
                    && authorizedPlatform.Writes == 2, "跨账户授权也不覆盖被外部替换的入口");
                Check(!StartupElevation.ChangeAuthorized(authorizedRequest, "spoofed", "admin", true, authorizedPlatform).Success
                    && authorizedPlatform.Writes == 2, "伪造请求进程身份不进入平台写入");
                using (MemoryStream stream = new MemoryStream())
                {
                    StartupElevation.WriteMessage(stream, new StartupManager.Result { Success = true, Changed = true, Current = Item(), Receipt = new StartupManager.Receipt { After = Item(), BeforeEnabled = true } });
                    stream.Position = 0; StartupManager.Result result = StartupElevation.ReadMessage<StartupManager.Result>(stream);
                    Check(result.Success && result.Current.Name == "同步软件" && result.Receipt.After.Fingerprint == "definition", "授权结果回执与只读显示属性往返");
                }
                WindowsStartupPlatform.FillTask(task, xml.Replace("<LogonTrigger/>", "<LogonTrigger><Enabled>false</Enabled><Delay>PT30S</Delay></LogonTrigger>"), "user");
                Check(task.Trigger.Contains("已禁用") && task.Trigger.Contains("PT30S"), "任务详情显示禁用触发器和原始延迟");
                string temporary = Path.Combine(Path.GetTempPath(), "clover-startup-identity-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(temporary);
                try
                {
                    string file = Path.Combine(temporary, "item.lnk"); File.WriteAllText(file, "isolated fixture");
                    string first;
                    using (FileStream held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        first = WindowsStartupPlatform.FileFingerprint(held, true);
                        bool deniedReplace = false;
                        try { File.Delete(file); } catch (IOException) { deniedReplace = true; }
                        Check(deniedReplace, "持有启动定义期间阻止同名替换");
                        Check(WindowsStartupPlatform.FileFingerprint(held, true) == first, "同句柄重复指纹稳定");
                    }
                    // 保留旧文件，再建立同名同内容替代，避免文件系统重用已释放ID。
                    File.Move(file, Path.Combine(temporary, "old.lnk")); File.WriteAllText(file, "isolated fixture");
                    using (FileStream held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                        Check(WindowsStartupPlatform.FileFingerprint(held, true) != first, "同名同内容新启动文件因身份不同拒绝");
                    using (FileStream held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                        Check(WindowsStartupPlatform.FileFingerprint(held, false).Length > 0, "普通启动文件只读句柄元数据指纹");
                }
                finally { Directory.Delete(temporary, true); }
                if (args.Length == 1 && args[0] == "--read-only-smoke")
                {
                    StartupManager.Inventory real = new WindowsStartupPlatform().Scan();
                    Check(real.Entries.Count > 0, "真实只读枚举可返回系统启动项目");
                    Console.WriteLine("只读来源计数：" + string.Join("，", real.Entries.GroupBy(e => e.Kind).Select(g => g.Key + "=" + g.Count())));
                    Console.WriteLine("已知可修改状态=" + real.Entries.Count(e => e.CanChange) + "；未知状态=" + real.Entries.Count(e => e.State == StartupManager.State.Unknown) + "；读取提示=" + real.Warnings.Count);
                    foreach (string warning in real.Warnings.Take(3)) Console.WriteLine("读取提示：" + warning);
                }
            }
            catch (Exception ex) { Check(false, "未预期异常：" + ex); }
            Environment.ExitCode = failed == 0 ? 0 : 1;
        }
        // Separate ordinary test process, not RunHelper/UAC: same production pipe
        // identity and framing code, but changes only the in-memory fake platform.
        static int PipePeer(string name)
        {
            try
            {
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut))
                {
                    pipe.Connect(5000);
                    string sid = StartupElevation.AuthenticatedServerSid(pipe);
                    Task<StartupElevation.Request> read = Task.Run(delegate { return StartupElevation.ReadMessage<StartupElevation.Request>(pipe); });
                    if (!read.Wait(5000)) return 2;
                    StartupElevation.Request request = read.Result;
                    Fake fake = new Fake(); fake.Current.UserSid = sid; fake.Current.AllUsers = true;
                    StartupManager.Result result = StartupElevation.ChangeAuthorized(request, sid, sid, true, fake);
                    StartupElevation.WriteMessage(pipe, result);
                    return result.Success && fake.Writes == 1 ? 0 : 3;
                }
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 4; }
        }
        static void TestAuthorizationPipe()
        {
            for (int pass = 0; pass < 2; pass++)
            {
                string name = "CloverStart.Startup." + Guid.NewGuid().ToString("N");
                using (NamedPipeServerStream pipe = StartupElevation.CreateAuthorizationPipe(name))
                {
                    Task connect = StartupElevation.BeginConnection(pipe);
                    using (System.Diagnostics.Process self = System.Diagnostics.Process.GetCurrentProcess())
                    using (System.Diagnostics.Process peer = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(self.MainModule.FileName, "--pipe-peer " + name)
                        { UseShellExecute = false, CreateNoWindow = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden }))
                    {
                        if (pass == 1) Check(connect.Wait(5000), "管道在收尾前已连接的时序可完成");
                        StartupElevation.CompleteConnection(pipe, connect, peer.Id, 5000);
                        Check(pipe.IsConnected && connect.Status == TaskStatus.RanToCompletion, "真实跨进程连接收尾不释放有效句柄 " + pass);
                        StartupManager.Entry expected = Item(); expected.UserSid = ManagedStartup.CurrentSid(); expected.AllUsers = true;
                        StartupElevation.WriteMessage(pipe, new StartupElevation.Request { Expected = expected, Enabled = false });
                        Task<StartupManager.Result> read = Task.Run(delegate { return StartupElevation.ReadMessage<StartupManager.Result>(pipe); });
                        bool received = read.Wait(5000);
                        Check(received, "真实管道有界接收结果 " + pass);
                        if (!received) throw new TimeoutException("测试结果接收超时。");
                        StartupManager.Result result = read.GetAwaiter().GetResult();
                        Check(result.Success && result.Changed && result.Current.State == StartupManager.State.Disabled
                            && result.Current.UserSid == expected.UserSid && result.Current.Name == expected.Name
                            && result.Receipt.BeforeEnabled && result.Receipt.After.Fingerprint == expected.Fingerprint,
                            "真实管道认证及指定禁用往返保留状态、中文与回执 " + pass);
                        Check(peer.WaitForExit(5000) && peer.ExitCode == 0, "隔离通信进程正常退出且只写模拟平台 " + pass);
                    }
                }
            }
            string mismatchName = "CloverStart.Startup." + Guid.NewGuid().ToString("N");
            using (NamedPipeServerStream pipe = StartupElevation.CreateAuthorizationPipe(mismatchName))
            using (NamedPipeClientStream client = new NamedPipeClientStream(".", mismatchName, PipeDirection.InOut))
            {
                Task connect = StartupElevation.BeginConnection(pipe); client.Connect(5000);
                bool rejected = false;
                try { StartupElevation.CompleteConnection(pipe, connect, 0, 5000); }
                catch (IOException ex) { rejected = ex.Message.Contains("身份不匹配"); }
                Check(rejected, "真实连接PID不匹配在发送请求前拒绝");
            }
            Task pending;
            using (NamedPipeServerStream pipe = StartupElevation.CreateAuthorizationPipe("CloverStart.Startup." + Guid.NewGuid().ToString("N")))
            {
                pending = StartupElevation.BeginConnection(pipe);
                bool timedOut = false;
                try { StartupElevation.CompleteConnection(pipe, pending, 0, 20); }
                catch (TimeoutException ex) { timedOut = ex.Message.Contains("未发送修改请求"); }
                Check(timedOut && !pending.IsCompleted && !pipe.IsConnected, "真实管道无对端超时明确未发送请求");
            }
            try { pending.Wait(5000); } catch (AggregateException) { }
            Check(pending.IsCompleted, "超时后关闭管道使待连接任务收尾，不无限等待");
            using (NamedPipeServerStream pipe = StartupElevation.CreateAuthorizationPipe("CloverStart.Startup." + Guid.NewGuid().ToString("N")))
                pending = StartupElevation.BeginConnection(pipe);
            try { pending.Wait(5000); } catch (AggregateException) { }
            Check(pending.IsCompleted, "模拟授权取消在未连接时释放管道并收尾");
        }
    }
}
