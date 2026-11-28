using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Web.Script.Serialization;
using System.Xml;

namespace Clover
{
    /// <summary>归位自有任务：原生登录/开机触发、有限恢复、独立无界面运行器。</summary>
    static class ManagedStartup
    {
        internal const string Prefix = "\\CloverStart.App.";
        const string Marker = "CloverStart.ManagedStartup.v1";
        internal enum Display { Normal, Minimized, ApplicationSilent }
        internal sealed class Plan
        {
            public string Id = Guid.NewGuid().ToString("N"), Name = "", Executable = "", Arguments = "", WorkingDirectory = "";
            public string UserSid = "", Runner = "", FileHash = "", SilentReference = "";
            public Display Window;
            public bool Boot, UnattendedConfirmed, SilentConfirmed, KeepRunning, DirectProcessConfirmed;
            public int DelaySeconds, RestartCount, RestartMinutes = 1;
            public Plan Copy() { return (Plan)MemberwiseClone(); }
        }
        internal interface IPlatform
        {
            StartupManager.Inventory Scan();
            StartupManager.Entry Read(string id);
            void Create(Plan plan);
            void Update(StartupManager.Entry expected, Plan plan);
            void Remove(StartupManager.Entry expected);
        }
        internal sealed class WindowsPlatform : IPlatform, StartupDuplicates.IPlatform
        {
            public StartupManager.Inventory Scan() { return new WindowsStartupPlatform().Scan(); }
            public StartupManager.Entry Read(string id)
            {
                object service = null, root = null, task = null;
                try
                {
                    service = Connect(); root = Call(service, "GetFolder", "\\");
                    try { task = Call(root, "GetTask", Prefix + id); }
                    catch (Exception ex) { if (ex.GetBaseException().HResult == unchecked((int)0x80070002)) return null; throw; }
                    StartupManager.Entry entry = new StartupManager.Entry { Kind = StartupManager.Kind.Task, Location = Prefix + id,
                        Id = "task|" + Prefix + id, State = Convert.ToBoolean(Get(task, "Enabled")) ? StartupManager.State.Enabled : StartupManager.State.Disabled,
                        UserSid = CurrentSid() };
                    entry.StateToken = entry.State.ToString();
                    WindowsStartupPlatform.FillTask(entry, Convert.ToString(Get(task, "Xml")), CurrentSid());
                    if (entry.ManagedPlan == null) entry.Name = Convert.ToString(Get(task, "Name")); return entry;
                }
                finally { Release(task); Release(root); Release(service); }
            }
            public void Create(Plan plan)
            {
                object service = null, root = null, registered = null;
                try
                {
                    service = Connect(); root = Call(service, "GetFolder", "\\");
                    // TASK_CREATE only: never replace an existing or competing definition.
                    registered = Call(root, "RegisterTask", Prefix.TrimStart('\\') + plan.Id, TaskXml(plan), 2, plan.UserSid, null, plan.Boot ? 2 : 3, null);
                }
                finally { Release(registered); Release(root); Release(service); }
            }
            public void Backup(StartupManager.Entry expected, string directory)
            {
                object service = null, root = null, task = null;
                try
                {
                    StartupManager.Entry actual = Read(expected.ManagedPlan.Id);
                    if (!StartupManager.SameSnapshot(expected, actual) || actual.ManagedPlan == null) throw new IOException("备份前任务已改变。");
                    service = Connect(); root = Call(service, "GetFolder", "\\"); task = Call(root, "GetTask", expected.Location);
                    string xml = Convert.ToString(Get(task, "Xml"));
                    StartupManager.Entry xmlEntry = new StartupManager.Entry { Kind = StartupManager.Kind.Task, Id = expected.Id, Location = expected.Location,
                        UserSid = CurrentSid(), State = Convert.ToBoolean(Get(task, "Enabled")) ? StartupManager.State.Enabled : StartupManager.State.Disabled };
                    xmlEntry.StateToken = xmlEntry.State.ToString(); WindowsStartupPlatform.FillTask(xmlEntry, xml, CurrentSid());
                    if (!StartupManager.SameSnapshot(expected, xmlEntry) || xmlEntry.ManagedPlan == null) throw new IOException("备份回读身份不符。");
                    XmlDocument export = WindowsStartupPlatform.TaskDocument(xml);
                    XmlDeclaration declaration = export.FirstChild as XmlDeclaration;
                    // COM returns an UTF-16 declaration; WriteAtomicStrict writes UTF-8 bytes.
                    if (declaration != null) declaration.Encoding = "utf-8";
                    string exportedXml = export.OuterXml;
                    string path = Path.Combine(directory, expected.ManagedPlan.Id + ".xml");
                    if (File.Exists(path)) throw new IOException("备份文件已存在，不覆盖。");
                    JsonIO.WriteResult written = JsonIO.WriteAtomicStrict(path, exportedXml);
                    if (!written.Success || File.ReadAllText(path) != exportedXml) throw new IOException("任务备份未确认：" + written.ErrorMessage);
                    XmlDocument verifiedExport = new XmlDocument { XmlResolver = null }; verifiedExport.Load(path);
                    Plan exportedPlan = Parse(expected.Location, verifiedExport);
                    if (exportedPlan == null || Serialize(exportedPlan) != Serialize(expected.ManagedPlan)) throw new IOException("备份XML重读策略不符，停止删除。");
                }
                finally { Release(task); Release(root); Release(service); }
            }
            public void Update(StartupManager.Entry expected, Plan plan)
            {
                object service = null, root = null, registered = null;
                try
                {
                    service = Connect(); root = Call(service, "GetFolder", "\\");
                    StartupManager.Entry current = Read(plan.Id);
                    if (!StartupManager.SameSnapshot(expected, current) || current.ManagedPlan == null) throw new IOException("入口已被外部修改，停止保存。");
                    string xml = TaskXml(plan);
                    if (expected.State == StartupManager.State.Disabled) xml = xml.Replace("<StartWhenAvailable>false</StartWhenAvailable><Enabled>true</Enabled>", "<StartWhenAvailable>false</StartWhenAvailable><Enabled>false</Enabled>");
                    registered = Call(root, "RegisterTask", expected.Location, xml, 4, plan.UserSid, null, plan.Boot ? 2 : 3, null);
                }
                finally { Release(registered); Release(root); Release(service); }
            }
            public void Remove(StartupManager.Entry expected)
            {
                object service = null, root = null, task = null;
                try
                {
                    service = Connect(); root = Call(service, "GetFolder", "\\"); task = Call(root, "GetTask", expected.Location);
                    StartupManager.Entry now = Read(expected.ManagedPlan.Id);
                    if (!StartupManager.SameSnapshot(expected, now) || now.ManagedPlan == null) throw new IOException("任务已改变，停止移除；请刷新核对。");
                    // The runner notices deletion on its next read; never end arbitrary target processes.
                    Call(root, "DeleteTask", expected.Location, 0);
                }
                finally { Release(task); Release(root); Release(service); }
            }
        }
        internal static string CurrentSid() { using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) return identity.User.Value; }
        internal static string ExecutablePath(string input)
        {
            string path = (input ?? "").Trim();
            if (path.Length >= 2 && path[0] == '"' && path[path.Length - 1] == '"') path = path.Substring(1, path.Length - 2);
            if (path.Contains("\"") || !Path.IsPathRooted(path) || path.StartsWith("\\\\", StringComparison.Ordinal)
                || !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
                throw new IOException("请填写完整本地 EXE 路径；可带一对外层引号，启动参数请填在参数栏。");
            return Path.GetFullPath(path);
        }
        internal static string FileHash(string path)
        { using (FileStream stream = HoldExecutable(path)) using (SHA256 hash = SHA256.Create()) return Convert.ToBase64String(hash.ComputeHash(stream)); }
        static FileStream HoldExecutable(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || path.StartsWith("\\\\", StringComparison.Ordinal)
                || !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择本地 EXE；网络、Shell、脚本及打包应用请使用其原有入口。");
            string full = Path.GetFullPath(path);
            for (string item = full; !string.IsNullOrEmpty(item); item = Path.GetDirectoryName(item))
                if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0) throw new IOException("链接／云占位或重解析路径不能登记为自有启动目标。");
            FileStream held = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
            try { if (held.ReadByte() != 'M' || held.ReadByte() != 'Z') throw new IOException("目标不是可执行程序。"); held.Position = 0; return held; }
            catch { held.Dispose(); throw; }
        }
        internal static void Validate(Plan p)
        {
            if (p == null || !System.Text.RegularExpressions.Regex.IsMatch(p.Id ?? "", "^[0-9a-f]{32}$")) throw new IOException("自启项目身份无效。");
            if (p.UserSid != CurrentSid()) throw new IOException("仅允许当前账户，拒绝跨账户设置。");
            if (string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 150 || p.Arguments == null || p.Arguments.Length > 4096 || p.Arguments.Contains("\0")) throw new IOException("名称或参数无效。");
            if (!Enum.IsDefined(typeof(Display), p.Window) || p.DelaySeconds < 0 || p.DelaySeconds > 86400 || p.RestartCount < 0 || p.RestartCount > 10 || p.RestartMinutes < 1 || p.RestartMinutes > 1440) throw new IOException("延迟／恢复设置超出范围。");
            if (p.Boot && (!p.UnattendedConfirmed || p.Window != Display.Normal)) throw new IOException("登录前运行仅限确认支持无人值守的程序，不提供桌面窗口模式。");
            Uri reference;
            if (p.Window == Display.ApplicationSilent && (!p.SilentConfirmed || string.IsNullOrWhiteSpace(p.Arguments)
                || !Uri.TryCreate(p.SilentReference, UriKind.Absolute, out reference) || reference.Scheme != "https")) throw new IOException("静默需要应用官方参数、HTTPS 说明来源及支持确认，不能强制隐藏。");
            if (p.RestartCount > 0 && !p.DirectProcessConfirmed || p.KeepRunning && p.RestartCount == 0) throw new IOException("恢复／保持运行需确认目标不是启动器，且配置有限重试次数。");
            if (!Directory.Exists(p.WorkingDirectory) || p.WorkingDirectory.StartsWith("\\\\", StringComparison.Ordinal) || !Path.IsPathRooted(p.WorkingDirectory)) throw new IOException("工作目录必须为现有本地目录。");
            if (p.FileHash == null || p.FileHash.Length > 100 || p.Runner == null || p.Runner.Length > 1024 || p.Executable == null || p.Executable.Length > 1024) throw new IOException("目标身份无效。");
            if (!File.Exists(p.Runner) || !string.Equals(Path.GetFileName(p.Runner), "CloverStart.exe", StringComparison.OrdinalIgnoreCase)) throw new IOException("归位运行器路径无效。");
        }
        internal static StartupManager.Result Add(IPlatform platform, Plan input)
        {
            StartupManager.Result result = new StartupManager.Result(); bool attempted = false, created = false;
            try
            {
                Plan p = input.Copy(); Validate(p);
                lock (StartupStateHub.Gate)
                using (StartupDuplicates.EnterTarget(p.Executable, p.UserSid))
                using (FileStream held = HoldExecutable(p.Executable))
                {
                    using (SHA256 hash = SHA256.Create())
                        if (Convert.ToBase64String(hash.ComputeHash(held)) != p.FileHash) throw new IOException("程序已更新或被替换，请重新选择并核对。");
                    StartupManager.Inventory scan = platform.Scan();
                    if (scan.Warnings.Count > 0) throw new IOException("部分来源未完整读取，无法排除重复；请先核对原有启动项。");
                    if (scan.Entries.Any(e => e.Location != null && e.Location.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && e.ManagedPlan == null))
                        throw new IOException("已有归位应用任务尚未核对，无法排除重复；请先在任务计划程序核对，不重复添加。");
                    if (scan.Entries.Any(e => StartupDuplicates.SameTarget(e.Executable, p.Executable)))
                        throw new IOException("此程序已有启动入口（含已禁用入口），请先管理已有项目；不重复添加。");
                    if (platform.Read(p.Id) != null) throw new IOException("自有任务身份已占用。");
                    attempted = true; platform.Create(p); created = true;
                    StartupManager.Entry after = platform.Read(p.Id); result.Current = after;
                    if (after == null || after.ManagedPlan == null || Serialize(after.ManagedPlan) != Serialize(p) || after.State != StartupManager.State.Enabled)
                        throw new IOException("登记结果未确认，请刷新或打开任务计划程序核对，不重复登记。");
                    result.Success = result.Changed = true; result.Message = "已添加归位自启；下次触发时启动，不立即打开应用。";
                }
            }
            catch (Exception ex) { result.AccessDenied = StartupManager.IsDenied(ex); result.Unconfirmed = attempted && (!result.AccessDenied || created); result.Message = ex.GetBaseException().Message;
                if (result.Unconfirmed) result.Message += "\n本次任务：" + Prefix + input.Id + "；只读核对，不再次登记。"; }
            if (result.Changed || result.Unconfirmed) StartupStateHub.Publish(); return result;
        }
        internal static StartupManager.Result Remove(IPlatform platform, StartupManager.Entry expected)
        {
            StartupManager.Result result = new StartupManager.Result(); bool attempted = false;
            try
            {
                if (expected == null || expected.ManagedPlan == null) throw new IOException("只允许移除可核对的归位自有入口。");
                lock (StartupStateHub.Gate)
                {
                    StartupManager.Entry current = platform.Read(expected.ManagedPlan.Id);
                    if (!StartupManager.SameSnapshot(expected, current) || current.ManagedPlan == null) throw new IOException("入口已改变，停止移除。");
                    attempted = true; platform.Remove(current);
                    if (platform.Read(expected.ManagedPlan.Id) != null) throw new IOException("移除结果未确认。");
                    result.Success = result.Changed = true; result.Message = "已移除归位自有入口；不结束目标程序。";
                }
            }
            catch (Exception ex) { result.AccessDenied = StartupManager.IsDenied(ex); result.Unconfirmed = attempted && !result.AccessDenied; result.Message = ex.GetBaseException().Message; }
            if (result.Changed || result.Unconfirmed) StartupStateHub.Publish(); return result;
        }
        internal static StartupManager.Result Update(IPlatform platform, StartupManager.Entry expected, Plan input)
        {
            StartupManager.Result result = new StartupManager.Result(); bool attempted = false;
            try
            {
                Plan p = input.Copy(); Validate(p);
                if (expected == null || expected.ManagedPlan == null || expected.Location != Prefix + p.Id
                    || expected.ManagedPlan.UserSid != p.UserSid || expected.ManagedPlan.Runner != p.Runner) throw new IOException("只能编辑同一归位自有入口。");
                lock (StartupStateHub.Gate)
                using (StartupDuplicates.EnterTarget(p.Executable, p.UserSid))
                using (FileStream held = HoldExecutable(p.Executable))
                {
                    using (SHA256 hash = SHA256.Create()) if (Convert.ToBase64String(hash.ComputeHash(held)) != p.FileHash) throw new IOException("目标已改变，请重新核对。");
                    StartupManager.Entry current = platform.Read(p.Id);
                    if (!StartupManager.SameSnapshot(expected, current) || current.ManagedPlan == null) throw new IOException("入口已改变，停止保存。");
                    StartupManager.Inventory scan = platform.Scan();
                    if (scan.Warnings.Count > 0 || scan.Entries.Any(e => e.Id != current.Id && StartupDuplicates.SameTarget(e.Executable, p.Executable)))
                        throw new IOException("来源不完整或目标有其他入口，请先核对重复。");
                    attempted = true; platform.Update(current, p);
                    StartupManager.Entry after = platform.Read(p.Id); result.Current = after;
                    if (after == null || after.ManagedPlan == null || Serialize(after.ManagedPlan) != Serialize(p) || after.State != expected.State) throw new IOException("编辑结果未确认，请刷新核对。");
                    result.Success = result.Changed = true; result.Message = "已更新归位自启策略，保留原启用状态；不立即运行。";
                }
            }
            catch (Exception ex) { result.AccessDenied = StartupManager.IsDenied(ex); result.Unconfirmed = attempted && !result.AccessDenied; result.Message = ex.GetBaseException().Message; }
            if (result.Changed || result.Unconfirmed) StartupStateHub.Publish(); return result;
        }
        internal static string Serialize(Plan p) { return new JavaScriptSerializer().Serialize(p); }
        internal static StartupManager.Result Reconcile(IPlatform platform, Plan p, StartupManager.State state)
        {
            StartupManager.Result result = new StartupManager.Result { Unconfirmed = true };
            try
            {
                Validate(p);
                lock (StartupStateHub.Gate)
                {
                    result.Current = platform.Read(p.Id);
                    if (result.Current != null && result.Current.ManagedPlan != null && Serialize(result.Current.ManagedPlan) == Serialize(p) && result.Current.State == state)
                    { result.Success = true; result.Unconfirmed = false; result.Message = "已核对本次任务与启用状态；未再次登记，不立即运行应用。"; }
                    else result.Message = result.Current == null ? "本次任务未读到，仍不重复登记；请打开任务计划程序核对。" : "本次任务已存在，但策略或启用状态未匹配；请刷新管理列表核对，不重复登记。";
                }
            }
            catch (Exception ex) { result.AccessDenied = StartupManager.IsDenied(ex); result.Message = "只读核对未完成：" + ex.GetBaseException().Message; }
            result.Message += "\n本次任务：" + Prefix + p.Id;
            return result;
        }
        static string Escape(string value) { return System.Security.SecurityElement.Escape(value ?? ""); }
        internal static string TaskXml(Plan p)
        {
            Validate(p);
            string trigger = p.Boot ? "BootTrigger" : "LogonTrigger";
            return "<Task version=\"1.3\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><RegistrationInfo><URI>" + Prefix + p.Id + "</URI><Description>" + Escape(Serialize(p))
                + "</Description></RegistrationInfo><Triggers><" + trigger + "><Enabled>true</Enabled>"
                + (p.Boot ? "" : "<UserId>" + Escape(p.UserSid) + "</UserId>") + "<Delay>PT" + p.DelaySeconds + "S</Delay></" + trigger + "></Triggers><Principals><Principal id=\"Author\"><UserId>" + Escape(p.UserSid)
                + "</UserId><LogonType>" + (p.Boot ? "S4U" : "InteractiveToken") + "</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals><Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>"
                + "<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><AllowStartOnDemand>true</AllowStartOnDemand>"
                + "<StartWhenAvailable>false</StartWhenAvailable><Enabled>true</Enabled><ExecutionTimeLimit>PT0S</ExecutionTimeLimit>"
                + (!p.KeepRunning && p.RestartCount > 0 ? "<RestartOnFailure><Interval>PT" + p.RestartMinutes + "M</Interval><Count>" + p.RestartCount + "</Count></RestartOnFailure>" : "")
                + "</Settings><Actions Context=\"Author\"><Exec><Command>" + Escape(p.Runner) + "</Command><Arguments>--startup-run " + p.Id
                + "</Arguments><WorkingDirectory>" + Escape(Path.GetDirectoryName(p.Runner)) + "</WorkingDirectory></Exec></Actions></Task>";
        }
        internal static Plan Parse(string location, XmlDocument doc)
        {
            if (location == null || !location.StartsWith(Prefix, StringComparison.Ordinal) || doc == null || doc.DocumentElement == null
                || doc.DocumentElement.LocalName != "Task" || doc.DocumentElement.NamespaceURI != "http://schemas.microsoft.com/windows/2004/02/mit/task") return null;
            Func<string, string> text = delegate(string path) { XmlNode n = doc.SelectSingleNode(path); return n == null ? "" : n.InnerText; };
            const string r = "/*[local-name()='Task']";
            string uri = text(r + "/*[local-name()='RegistrationInfo']/*[local-name()='URI']");
            // RegisterTask rewrites URI to the registered path, omits defaults and resolves logon SID to DOMAIN\user.
            // Accept only those semantic equivalents; URI alone never establishes ownership.
            if (uri != Marker && uri != location) return null;
            try
            {
                string metadata = text(r + "/*[local-name()='RegistrationInfo']/*[local-name()='Description']");
                if (metadata.Length > 16384) return null;
                Plan p = new JavaScriptSerializer().Deserialize<Plan>(metadata); Validate(p);
                if (location != Prefix + p.Id || doc.SelectNodes(r + "/*[local-name()='Actions']/*").Count != 1
                    || text(r + "/*[local-name()='Actions']/*[local-name()='Exec']/*[local-name()='Command']") != p.Runner
                    || text(r + "/*[local-name()='Actions']/*[local-name()='Exec']/*[local-name()='Arguments']") != "--startup-run " + p.Id
                    || text(r + "/*[local-name()='Actions']/*[local-name()='Exec']/*[local-name()='WorkingDirectory']") != Path.GetDirectoryName(p.Runner)
                    || doc.SelectNodes(r + "/*[local-name()='Principals']/*").Count != 1
                    || !AccountMatches(text(r + "/*[local-name()='Principals']/*[local-name()='Principal']/*[local-name()='UserId']"), p.UserSid)
                    || DefaultText(text(r + "/*[local-name()='Principals']/*[local-name()='Principal']/*[local-name()='RunLevel']"), "LeastPrivilege") != "LeastPrivilege"
                    || text(r + "/*[local-name()='Principals']/*[local-name()='Principal']/*[local-name()='LogonType']") != (p.Boot ? "S4U" : "InteractiveToken")) return null;
                XmlNodeList triggers = doc.SelectNodes(r + "/*[local-name()='Triggers']/*");
                if (triggers.Count != 1 || triggers[0].LocalName != (p.Boot ? "BootTrigger" : "LogonTrigger")) return null;
                if (!p.Boot && !AccountMatches(text(r + "/*[local-name()='Triggers']/*/*[local-name()='UserId']"), p.UserSid)) return null;
                if (XmlConvert.ToTimeSpan(DefaultText(text(r + "/*[local-name()='Triggers']/*/*[local-name()='Delay']"), "PT0S")) != TimeSpan.FromSeconds(p.DelaySeconds)
                    || !XmlConvert.ToBoolean(DefaultText(text(r + "/*[local-name()='Triggers']/*/*[local-name()='Enabled']"), "true"))) return null;
                string retryCount = text(r + "/*[local-name()='Settings']/*[local-name()='RestartOnFailure']/*[local-name()='Count']");
                string retryInterval = text(r + "/*[local-name()='Settings']/*[local-name()='RestartOnFailure']/*[local-name()='Interval']");
                if (!p.KeepRunning && p.RestartCount > 0 ? retryCount != p.RestartCount.ToString(CultureInfo.InvariantCulture) || XmlConvert.ToTimeSpan(retryInterval) != TimeSpan.FromMinutes(p.RestartMinutes) : retryCount.Length != 0) return null;
                Func<string, string> setting = delegate(string name) { return text(r + "/*[local-name()='Settings']/*[local-name()='" + name + "']"); };
                if (DefaultText(setting("MultipleInstancesPolicy"), "IgnoreNew") != "IgnoreNew"
                    || XmlConvert.ToTimeSpan(DefaultText(setting("ExecutionTimeLimit"), "PT72H")) != TimeSpan.Zero
                    || XmlConvert.ToBoolean(DefaultText(setting("StartWhenAvailable"), "false"))
                    || !XmlConvert.ToBoolean(DefaultText(setting("AllowStartOnDemand"), "true"))
                    || XmlConvert.ToBoolean(DefaultText(setting("DisallowStartIfOnBatteries"), "true"))
                    || XmlConvert.ToBoolean(DefaultText(setting("StopIfGoingOnBatteries"), "true"))
                    || XmlConvert.ToBoolean(DefaultText(setting("RunOnlyIfIdle"), "false"))
                    || XmlConvert.ToBoolean(DefaultText(setting("RunOnlyIfNetworkAvailable"), "false"))) return null;
                return p;
            }
            catch { return null; }
        }
        static string DefaultText(string value, string fallback) { return value.Length == 0 ? fallback : value; }
        static bool AccountMatches(string account, string sid)
        {
            if (string.Equals(account, sid, StringComparison.OrdinalIgnoreCase)) return true;
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                return identity.User.Value == sid && string.Equals(account, identity.Name, StringComparison.OrdinalIgnoreCase);
        }
        internal static string Mode(Plan p)
        { return p.Boot ? "登录前后台（S4U：无网络凭据）" : p.Window == Display.Normal ? "正常（应用默认）" : p.Window == Display.Minimized ? "请求最小化（应用可能忽略）" : "应用静默参数（用户确认）"; }
        internal static bool MayRetry(Plan p, int exits) { return p.KeepRunning && p.DirectProcessConfirmed && exits <= p.RestartCount; }
        internal static int RetrySeconds(Plan p, int exits) { return Math.Min(86400, p.RestartMinutes * 60 * Math.Max(1, exits)); }
        internal static string ServiceXml(Plan p, IEnumerable<string> dependencies)
        {
            Validate(p);
            if (!p.UnattendedConfirmed) throw new IOException("服务配置仅适用于确认支持无人值守的后台程序。");
            string[] deps = dependencies.Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (deps.Length > 20 || deps.Any(s => !System.Text.RegularExpressions.Regex.IsMatch(s, "^[A-Za-z0-9_.-]{1,128}$") || s == "CloverStartApp" + p.Id)) throw new IOException("依赖需填写实际服务名，最多20项，不允许自依赖。");
            // An export only, deliberately Manual. Installation/account changes are performed by the user with WinSW.
            return "<!-- WinSW 2.x configuration. Review account/password and filesystem ACLs before installation. -->\n<service><id>CloverStartApp" + p.Id
                + "</id><name>" + Escape(p.Name) + "</name><description>归位导出的后台服务配置（未安装）</description><executable>" + Escape(p.Executable)
                + "</executable><arguments>" + Escape(p.Arguments) + "</arguments><workingdirectory>" + Escape(p.WorkingDirectory)
                + "</workingdirectory><startmode>Manual</startmode><serviceaccount><domain>NT AUTHORITY</domain><user>LocalService</user><password></password></serviceaccount>"
                + string.Join("", deps.Select(d => "<depend>" + Escape(d) + "</depend>"))
                + (p.RestartCount > 0 ? string.Concat(Enumerable.Range(1, p.RestartCount).Select(n => "<onfailure action=\"restart\" delay=\"" + RetrySeconds(p, n) + " sec\"/>")) + "<onfailure action=\"none\"/>" : "<onfailure action=\"none\"/>")
                + "<log mode=\"roll\"/></service>";
        }
        // Runner consults Windows before every launch/retry. Disabled/deleted entries stop supervision, never kill the target.
        internal static int Run(string id)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(id ?? "", "^[0-9a-f]{32}$")) return 2;
            try
            {
                WindowsPlatform platform = new WindowsPlatform(); StartupManager.Entry entry = platform.Read(id);
                if (entry == null || entry.ManagedPlan == null || entry.State != StartupManager.State.Enabled) return 0;
                Plan p = entry.ManagedPlan;
                using (Process self = Process.GetCurrentProcess())
                    if (!string.Equals(self.MainModule.FileName, p.Runner, StringComparison.OrdinalIgnoreCase)) return 2;
                // A privileged runner must never execute user-controlled targets.
                if (new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) return 2;
                int failures = 0; bool ending = false;
                Microsoft.Win32.SessionEndingEventHandler onEnding = delegate { ending = true; };
                Microsoft.Win32.SystemEvents.SessionEnding += onEnding;
                try
                {
                while (true)
                {
                    if (ending) return 0;
                    StartupManager.Entry now = platform.Read(id);
                    if (!StartupManager.SameSnapshot(entry, now) || now.ManagedPlan == null) return 0;
                    Process child;
                    using (FileStream held = HoldExecutable(p.Executable))
                    {
                        using (SHA256 hash = SHA256.Create()) if (Convert.ToBase64String(hash.ComputeHash(held)) != p.FileHash) return 3;
                        child = Process.Start(new ProcessStartInfo(p.Executable, p.Arguments) { WorkingDirectory = p.WorkingDirectory,
                            UseShellExecute = false, WindowStyle = p.Window == Display.Minimized ? ProcessWindowStyle.Minimized : ProcessWindowStyle.Normal });
                    }
                    if (child == null) return 3;
                    using (child)
                    {
                        while (!child.WaitForExit(2000))
                        {
                            now = platform.Read(id);
                            if (ending || !StartupManager.SameSnapshot(entry, now) || now.ManagedPlan == null) return 0;
                        }
                        if (!p.KeepRunning) return child.ExitCode;
                    }
                    if (!MayRetry(p, ++failures)) return 0;
                    int seconds = RetrySeconds(p, failures);
                    for (int elapsed = 0; elapsed < seconds; elapsed += 2)
                    {
                        now = platform.Read(id);
                        if (ending || !StartupManager.SameSnapshot(entry, now) || now.ManagedPlan == null) return 0;
                        Thread.Sleep(2000);
                    }
                }
                }
                finally { Microsoft.Win32.SystemEvents.SessionEnding -= onEnding; }
            }
            catch { return 3; }
        }
        static object Connect() { object s = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)); try { Call(s, "Connect"); return s; } catch { Release(s); throw; } }
        static object Call(object target, string member, params object[] args) { return target.GetType().InvokeMember(member, BindingFlags.InvokeMethod, null, target, args); }
        static object Get(object target, string member) { return target.GetType().InvokeMember(member, BindingFlags.GetProperty, null, target, null); }
        static void Release(object value) { if (value != null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value); }
    }
}
