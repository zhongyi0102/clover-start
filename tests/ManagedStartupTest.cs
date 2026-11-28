using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Clover
{
    static class ManagedStartupTest
    {
        static int failed;
        static void Check(bool ok, string name) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name); if (!ok) failed++; }
        sealed class Fake : ManagedStartup.IPlatform, StartupManager.IPlatform
        {
            internal StartupManager.Inventory Items = new StartupManager.Inventory();
            internal int Creates, Deletes, Writes;
            internal bool Denied, Unconfirmed, Normalized, DenyReadAfterCreate;
            internal StartupManager.Entry Own;
            public StartupManager.Inventory Scan() { return Items; }
            public StartupManager.Entry Read(string id) { if (DenyReadAfterCreate && Creates > 0) throw new UnauthorizedAccessException(); return Own == null ? null : Own.Copy(); }
            public void Create(ManagedStartup.Plan p)
            {
                if (Denied) throw new UnauthorizedAccessException(); Creates++;
                Own = Entry(p, Normalized ? WindowsNormalized(p) : ManagedStartup.TaskXml(p));
                if (Unconfirmed) Own.State = StartupManager.State.Disabled;
            }
            public void Remove(StartupManager.Entry e) { Deletes++; Own = null; }
            public void Update(StartupManager.Entry e, ManagedStartup.Plan p) { Own = Entry(p, ManagedStartup.TaskXml(p)); Own.State = e.State; Own.StateToken = e.StateToken; }
            public StartupManager.Entry Read(StartupManager.Entry e) { return Items.Entries.FirstOrDefault(i => i.Id == e.Id); }
            public void SetEnabled(StartupManager.Entry e, bool enabled)
            { Writes++; e.State = enabled ? StartupManager.State.Enabled : StartupManager.State.Disabled; e.StateToken = e.State.ToString(); }
        }
        static StartupManager.Entry Entry(ManagedStartup.Plan p, string xml)
        {
            StartupManager.Entry e = new StartupManager.Entry { Id = "task|" + ManagedStartup.Prefix + p.Id, Location = ManagedStartup.Prefix + p.Id,
                Kind = StartupManager.Kind.Task, State = StartupManager.State.Enabled, StateToken = "Enabled", UserSid = p.UserSid };
            WindowsStartupPlatform.FillTask(e, xml, p.UserSid); return e;
        }
        static bool Reject(Action action) { try { action(); return false; } catch { return true; } }
        // Observed RegisterTask XML: URI becomes the task path, defaults are omitted and logon UserId is DOMAIN\user.
        static string WindowsNormalized(ManagedStartup.Plan p)
        {
            System.Xml.XmlDocument doc = WindowsStartupPlatform.TaskDocument(ManagedStartup.TaskXml(p));
            Func<string, System.Xml.XmlNode> node = delegate(string name) { return doc.SelectSingleNode("//*[local-name()='" + name + "']"); };
            foreach (string name in new[] { "RunLevel", "AllowStartOnDemand", "StartWhenAvailable" }) { System.Xml.XmlNode item = node(name); item.ParentNode.RemoveChild(item); }
            System.Xml.XmlNode enabled = doc.SelectSingleNode("//*[local-name()='Triggers']/*/*[local-name()='Enabled']"); enabled.ParentNode.RemoveChild(enabled);
            if (p.DelaySeconds == 0) { System.Xml.XmlNode delay = node("Delay"); delay.ParentNode.RemoveChild(delay); }
            node("URI").InnerText = ManagedStartup.Prefix + p.Id;
            if (!p.Boot) using (System.Security.Principal.WindowsIdentity identity = System.Security.Principal.WindowsIdentity.GetCurrent())
                doc.SelectSingleNode("//*[local-name()='LogonTrigger']/*[local-name()='UserId']").InnerText = identity.Name;
            return doc.OuterXml;
        }
        static void Main()
        {
            string temp = Path.Combine(Path.GetTempPath(), "clover-managed-startup-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(temp);
            try
            {
                string exe = Path.Combine(temp, "sample.exe"), runner = Path.Combine(temp, "CloverStart.exe");
                File.WriteAllBytes(exe, new byte[] { 77, 90, 0, 0 }); File.WriteAllBytes(runner, new byte[] { 77, 90, 0, 0 });
                ManagedStartup.Plan p = new ManagedStartup.Plan { Name = "示例 & 自启", Executable = exe, Runner = runner, WorkingDirectory = temp,
                    UserSid = ManagedStartup.CurrentSid(), FileHash = ManagedStartup.FileHash(exe), DelaySeconds = 60, RestartCount = 3, DirectProcessConfirmed = true };
                string xml = ManagedStartup.TaskXml(p); StartupManager.Entry e = Entry(p, xml);
                Check(e.ManagedPlan != null && e.ManagedPlan.DelaySeconds == 60 && e.Name == p.Name, "自有任务XML往返，特殊字符与登录延迟保留");
                Check(xml.Contains("<RestartOnFailure>") && xml.Contains("<Interval>PT1M</Interval>"), "失败恢复使用原生任务重试，最少一分钟");
                Check(xml.Contains("InteractiveToken") && !xml.Contains("HighestAvailable"), "默认交互当前账户最低权限，不提权执行目标");
                Check(e.Executable == exe && e.Ownership == "归位创建" && e.Command.StartsWith(exe), "管理列表显示实际应用而非归位运行器");
                Check(StartupManager.Filter(new StartupManager.Inventory { }, 0, "", 0, 0).Count() == 0, "空清单安全过滤");
                StartupManager.Inventory inv = new StartupManager.Inventory(); inv.Entries.Add(e);
                Check(StartupManager.Filter(inv, 0, "", 0, 0).Count() == 1, "归位自有任务也在启动应用页面可见");
                Check(Entry(p, xml.Replace("--startup-run " + p.Id, "--reset-all")).ManagedPlan == null, "运行器参数被改写不再视为自有入口");
                Check(Entry(p, xml.Replace("<Delay>PT60S</Delay>", "<Delay>PT0S</Delay>")).ManagedPlan == null, "实际延迟与元数据冲突停止自有操作");
                Check(Entry(p, xml.Replace("<Delay>PT60S</Delay>", "<Delay>PT1M</Delay>")).ManagedPlan != null, "Windows规范化时间格式仍识别同一延迟");
                Check(Entry(p, xml.Replace("<Count>3</Count>", "<Count>10</Count>")).ManagedPlan == null, "恢复策略被外部改写需要核对");
                Check(Entry(p, xml.Replace("LeastPrivilege", "HighestAvailable")).ManagedPlan == null, "提升权限任务不接管为可信自有入口");
                ManagedStartup.Plan normalizedPlan = p.Copy(); normalizedPlan.DelaySeconds = normalizedPlan.RestartCount = 0;
                string normalized = WindowsNormalized(normalizedPlan);
                Check(Entry(normalizedPlan, normalized).ManagedPlan != null, "实机回读格式：路径URI、用户名、默认字段省略仍识别自有入口");
                Check(Entry(p, WindowsNormalized(p)).ManagedPlan != null, "实机规范化兼容非零延迟及原生恢复，不改变策略");
                Check(Entry(normalizedPlan, normalized.Replace("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", "<ExecutionTimeLimit>PT0M</ExecutionTimeLimit>")).ManagedPlan != null, "无限执行时间按时长语义核对");
                Check(Entry(normalizedPlan, normalized.Replace("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", "")).ManagedPlan == null, "省略执行时限实际默认72小时，不冒充无限运行");
                Check(Entry(normalizedPlan, normalized.Replace("<URI>" + ManagedStartup.Prefix + p.Id + "</URI>", "<URI>Other</URI>")).ManagedPlan == null, "非本次路径URI拒绝接管");
                Check(Entry(normalizedPlan, normalized.Replace("</Settings>", "<StartWhenAvailable>true</StartWhenAvailable></Settings>")).ManagedPlan == null, "补跑策略实际改变不能视为默认省略");
                Check(Entry(normalizedPlan, normalized.Replace("</LogonTrigger>", "<Enabled>false</Enabled></LogonTrigger>")).ManagedPlan == null, "显式禁用触发器仍拒绝接管");
                using (System.Security.Principal.WindowsIdentity identity = System.Security.Principal.WindowsIdentity.GetCurrent())
                    Check(Entry(normalizedPlan, normalized.Replace(identity.Name, "OTHER\\account")).ManagedPlan == null, "其他登录账户名不冒充当前SID");
                Check(Entry(normalizedPlan, normalized.Replace("<WorkingDirectory>" + temp + "</WorkingDirectory>", "<WorkingDirectory>C:\\Other</WorkingDirectory>")).ManagedPlan == null, "运行器工作目录变化拒绝接管");
                Check(ManagedStartup.ExecutablePath("  \"" + exe + "\"  ") == exe, "粘贴带一对外层引号的完整EXE路径正确解析");
                Check(Reject(delegate { ManagedStartup.ExecutablePath("\"" + exe + "\" --background"); }) && Reject(delegate { ManagedStartup.ExecutablePath("sample.exe"); }), "路径栏不猜命令参数或相对路径");
                Check(ManagedStartup.Parse("\\Other", WindowsStartupPlatform.TaskDocument(xml)) == null, "其他来源即使同元数据也不能移除");
                Fake fake = new Fake(); StartupManager.Result added = ManagedStartup.Add(fake, p);
                Check(added.Success && fake.Creates == 1 && added.Current.ManagedPlan != null, "登记核对后回读确认成功");
                Fake normalizedFake = new Fake { Normalized = true };
                Check(ManagedStartup.Add(normalizedFake, normalizedPlan).Success && normalizedFake.Creates == 1, "登记回读Windows实机规范化格式确认成功");
                Check(ManagedStartup.Reconcile(normalizedFake, normalizedPlan, StartupManager.State.Enabled).Success && normalizedFake.Creates == 1, "只读核对精确任务ID与策略，不再次创建");
                ManagedStartup.Plan edited = p.Copy(); edited.DelaySeconds = 90;
                Check(ManagedStartup.Update(fake, fake.Own.Copy(), edited).Success && fake.Own.ManagedPlan.DelaySeconds == 90, "自有入口核对后可编辑延迟，不新增任务");
                Check(!ManagedStartup.Add(fake, p).Success && fake.Creates == 1, "同任务身份不覆盖或重复登记");
                StartupManager.Entry saved = fake.Own.Copy(); fake.Own.Fingerprint = "replaced";
                Check(!ManagedStartup.Remove(fake, saved).Success && fake.Deletes == 0, "外部定义变化不删除同名任务");
                saved = fake.Own.Copy(); Check(ManagedStartup.Remove(fake, saved).Success && fake.Deletes == 1, "确认自有身份才能移除并回读不存在");
                fake = new Fake(); fake.Items.Warnings.Add("来源不完整");
                Check(!ManagedStartup.Add(fake, p).Success && fake.Creates == 0, "不完整扫描无法排除重复，登记前停止");
                fake = new Fake(); fake.Items.Entries.Add(new StartupManager.Entry { Executable = exe, State = StartupManager.State.Disabled });
                Check(!ManagedStartup.Add(fake, p).Success && fake.Creates == 0, "已有禁用入口也要求先核对，不重复添加");
                fake = new Fake { Denied = true }; StartupManager.Result denied = ManagedStartup.Add(fake, p);
                Check(denied.AccessDenied && !denied.Unconfirmed && fake.Creates == 0, "权限不足明确返回，不自动提权");
                fake = new Fake { Unconfirmed = true }; Check(ManagedStartup.Add(fake, p).Unconfirmed, "回读未确认不冒充成功且保留核对位置");
                Check(!ManagedStartup.Reconcile(fake, p, StartupManager.State.Enabled).Success && fake.Creates == 1, "只读核对保留状态冲突，不重新登记");
                fake = new Fake { DenyReadAfterCreate = true }; StartupManager.Result unreadable = ManagedStartup.Add(fake, p);
                Check(unreadable.Unconfirmed && unreadable.AccessDenied && fake.Creates == 1, "登记成功后回读权限不足仍未确认，不能再走授权登记");
                fake = new Fake(); fake.Items.Entries.Add(new StartupManager.Entry { Location = ManagedStartup.Prefix + new string('a', 32), Executable = runner });
                Check(!ManagedStartup.Add(fake, p).Success && fake.Creates == 0, "已有未识别归位任务阻止换ID重复添加");
                ManagedStartup.Plan q = p.Copy(); q.UserSid = "S-1-5-other";
                Check(Reject(delegate { ManagedStartup.Validate(q); }), "拒绝跨账户登记");
                q = p.Copy(); q.Window = ManagedStartup.Display.ApplicationSilent;
                Check(Reject(delegate { ManagedStartup.Validate(q); }), "没有官方参数与支持确认不可声明静默");
                q.Arguments = "--background"; q.SilentConfirmed = true; q.SilentReference = "https://example.org/app/docs";
                Check(!Reject(delegate { ManagedStartup.Validate(q); }), "用户核对官方HTTPS参数后允许应用静默方式");
                q.SilentReference = "file:///secret"; Check(Reject(delegate { ManagedStartup.Validate(q); }), "静默来源拒绝本地文件协议");
                q = p.Copy(); q.Boot = true;
                Check(Reject(delegate { ManagedStartup.Validate(q); }), "登录前运行需明确无人值守支持确认");
                q.UnattendedConfirmed = true; string boot = ManagedStartup.TaskXml(q);
                Check(boot.Contains("BootTrigger") && boot.Contains("S4U") && !boot.Contains("SYSTEM"), "登录前运行使用当前账户S4U不存密码不默认SYSTEM");
                string service = ManagedStartup.ServiceXml(q, new[] { "Eventlog", "W32Time" });
                Check(service.Contains("<depend>Eventlog</depend>") && service.Contains("LocalService") && service.Contains("<startmode>Manual</startmode>"), "WinSW配置导出真实服务依赖，默认低权限手动启动而不安装");
                Check(service.Contains("action=\"none\""), "WinSW有限恢复末次停止，不重复最后一次重启");
                Check(Reject(delegate { ManagedStartup.ServiceXml(q, new[] { "../bad" }); }), "服务配置依赖拒绝路径或注入");
                q.Window = ManagedStartup.Display.Minimized; Check(Reject(delegate { ManagedStartup.Validate(q); }), "非交互后台不提供最小化桌面承诺");
                q = p.Copy(); q.KeepRunning = true; q.DirectProcessConfirmed = false;
                Check(Reject(delegate { ManagedStartup.Validate(q); }), "保持运行需确认实际进程身份");
                q.DirectProcessConfirmed = true;
                Check(!ManagedStartup.TaskXml(q).Contains("RestartOnFailure"), "有限守护不叠加原生重试导致次数放大");
                Check(ManagedStartup.MayRetry(q, 3) && !ManagedStartup.MayRetry(q, 4), "守护耗尽次数自动停止，不无限拉起");
                Check(ManagedStartup.RetrySeconds(q, 1) == 60 && ManagedStartup.RetrySeconds(q, 3) == 180, "连续退出逐步延长间隔");
                File.WriteAllBytes(exe, new byte[] { 77, 90, 1, 1 }); fake = new Fake();
                Check(!ManagedStartup.Add(fake, p).Success && fake.Creates == 0, "目标同名替换指纹变化登记前停止");
                fake = new Fake();
                for (int i = 0; i < 3; i++) fake.Items.Entries.Add(new StartupManager.Entry { Id = "batch" + i, Kind = StartupManager.Kind.Run, Fingerprint = "f" + i,
                    State = StartupManager.State.Enabled, StateToken = "Enabled", CanChange = i != 2 });
                StartupManager.Batch batch = StartupManager.ChangeMany(fake, fake.Items.Entries, false);
                Check(batch.Receipts.Count == 2 && batch.Skipped == 1 && fake.Writes == 2, "批量逐项核对，只读跳过，仅确认修改可撤销");
                Check(batch.Receipts.Select(r => StartupManager.Undo(fake, r)).All(r => r.Success), "批量回执可以逐项安全撤销");
                int canceled = 0; fake.Writes = 0; StartupManager.ChangeMany(fake, fake.Items.Entries, false, delegate { return ++canceled > 1; });
                Check(fake.Writes == 1, "批量停止仅影响后续项目");
                Check(ManagedStartup.Run("../../bad") == 2, "运行器仅接收受限任务身份，不接受任意路径");
            }
            catch (Exception ex) { Check(false, "未预期异常：" + ex); }
            finally
            {
                string resolved = Path.GetFullPath(temp), root = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\') + "\\";
                if (resolved.StartsWith(root, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(resolved).StartsWith("clover-managed-startup-")) Directory.Delete(resolved, true);
            }
            Environment.ExitCode = failed == 0 ? 0 : 1;
        }
    }
}
