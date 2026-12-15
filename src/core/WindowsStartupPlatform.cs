using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Xml;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Clover
{
    /// <summary>系统启动项适配器。扫描只读；写入仅限已识别的经典启动状态和任务 Enabled。</summary>
    sealed class WindowsStartupPlatform : StartupManager.IPlatform
    {
        const string RunRoot = @"Software\Microsoft\Windows\CurrentVersion";
        const string ApprovedRoot = RunRoot + @"\Explorer\StartupApproved\";
        readonly string userSid;
        readonly string userName;
        readonly string operatingSid;
        readonly bool machineAuthorization;
        internal WindowsStartupPlatform()
            : this(null, false) { }
        // Only the authenticated helper supplies the requesting SID. Cross-account
        // access is restricted to machine registry / public startup, never HKCU/tasks.
        internal WindowsStartupPlatform(string requestingSid, bool allowMachineAuthorization)
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                operatingSid = identity.User.Value; userSid = requestingSid ?? operatingSid; userName = identity.Name;
                machineAuthorization = allowMachineAuthorization
                    && new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        internal static bool CanAccessAccount(StartupManager.Entry entry, string requestingSid, string executingSid, bool administrator)
        {
            return entry != null && !string.IsNullOrEmpty(requestingSid) && entry.UserSid == requestingSid
                && (requestingSid == executingSid || administrator && entry.AllUsers
                    && (entry.Kind == StartupManager.Kind.Run || entry.Kind == StartupManager.Kind.StartupFolder));
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct OsVersion
        {
            public int Size, Major, Minor, Build, Platform;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string ServicePack;
        }
        [DllImport("ntdll.dll", CharSet = CharSet.Unicode)] static extern int RtlGetVersion(ref OsVersion version);
        internal static bool SupportsApproval()
        {
            try { OsVersion v = new OsVersion { Size = Marshal.SizeOf(typeof(OsVersion)) }; return RtlGetVersion(ref v) == 0 && v.Major == 10 && v.Build >= 10240; }
            catch { return false; }
        }
        internal static StartupManager.State DecodeApproval(object value, RegistryValueKind kind, out string token)
        {
            if (value == null) { token = "absent"; return StartupManager.State.Enabled; }
            byte[] bytes = value as byte[];
            token = kind + ":" + (bytes == null ? StartupManager.Hash(Convert.ToString(value)) : Convert.ToBase64String(bytes));
            if (kind != RegistryValueKind.Binary || bytes == null || bytes.Length != 12 || bytes[1] != 0 || bytes[2] != 0 || bytes[3] != 0)
                return StartupManager.State.Unknown;
            return bytes[0] == 2 ? StartupManager.State.Enabled : bytes[0] == 3 ? StartupManager.State.Disabled : StartupManager.State.Unknown;
        }
        internal static byte[] ApprovalBytes(bool enabled)
        {
            byte[] bytes = new byte[12]; bytes[0] = enabled ? (byte)2 : (byte)3;
            if (!enabled) Buffer.BlockCopy(BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()), 0, bytes, 4, 8);
            return bytes;
        }
        RegistryKey OpenHive(bool allUsers, bool wow32)
        {
            return RegistryKey.OpenBaseKey(allUsers ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
                wow32 ? RegistryView.Registry32 : Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32);
        }
        RegistryKey OpenApprovalHive(bool allUsers) { return OpenHive(allUsers, false); }
        static string ApprovalGroup(StartupManager.Entry e)
        {
            return e.Kind == StartupManager.Kind.StartupFolder ? "StartupFolder" : e.AllUsers && e.Wow32 ? "Run32" : "Run";
        }
        void ReadApproval(StartupManager.Entry e)
        {
            using (RegistryKey hive = OpenApprovalHive(e.AllUsers))
            using (RegistryKey key = hive.OpenSubKey(ApprovedRoot + ApprovalGroup(e), false))
            {
                object value = key == null ? null : key.GetValue(e.ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                string token;
                e.State = DecodeApproval(value, value == null ? RegistryValueKind.None : key.GetValueKind(e.ValueName), out token);
                e.StateToken = token;
            }
            e.CanChange = SupportsApproval() && e.State != StartupManager.State.Unknown;
            if (!e.CanChange) e.Limitation = "Windows 启动状态版本或格式未识别，保留只读；请在系统启动设置中核对。";
        }
        public StartupManager.Inventory Scan()
        {
            StartupManager.Inventory inventory = new StartupManager.Inventory();
            foreach (bool all in new[] { false, true })
            {
                // HKCU 的 Run 在支持的 Windows 上是共享视图；机器级分别列两种视图。
                foreach (bool wow in all && Environment.Is64BitOperatingSystem ? new[] { false, true } : new[] { false })
                    foreach (bool once in new[] { false, true })
                        TryScan(inventory, (all ? "机器级" : "当前用户") + (wow ? " 32 位" : "") + (once ? " RunOnce" : " Run"), delegate { ScanRun(inventory, all, wow, once); });
                TryScan(inventory, all ? "公共启动文件夹" : "用户启动文件夹", delegate { ScanFolder(inventory, all); });
            }
            TryScan(inventory, "计划任务", delegate { ScanTasks(inventory); });
            TryScan(inventory, "自动服务与驱动", delegate { ScanServices(inventory); });
            TryScan(inventory, "发布者信息", delegate { FillPublishers(inventory); });
            return inventory;
        }

        void FillPublishers(StartupManager.Inventory inventory)
        {
            // 来源是安装登记，不读取／执行目标程序，不把发布者当作签名验证。
            Dictionary<string, string> publishers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (bool all in new[] { false, true })
                foreach (bool wow in all && Environment.Is64BitOperatingSystem ? new[] { false, true } : new[] { false })
                    using (RegistryKey hive = OpenHive(all, wow))
                    using (RegistryKey root = hive.OpenSubKey(RunRoot + "\\Uninstall", false))
                    {
                        if (root == null) continue;
                        foreach (string name in root.GetSubKeyNames())
                        {
                            try
                            {
                                using (RegistryKey key = root.OpenSubKey(name, false))
                                {
                                    if (key == null) continue;
                                    string publisher = key.GetValue("Publisher") as string;
                                    string icon = key.GetValue("DisplayIcon") as string;
                                    if (string.IsNullOrWhiteSpace(publisher) || string.IsNullOrWhiteSpace(icon)) continue;
                                    int comma = icon.LastIndexOf(',');
                                    int index;
                                    if (comma >= 0 && int.TryParse(icon.Substring(comma + 1), out index)) icon = icon.Substring(0, comma);
                                    string executable = SafeExecutable(icon);
                                    if (executable.Length == 0) continue;
                                    string previous;
                                    if (publishers.TryGetValue(executable, out previous) && previous != publisher) publishers[executable] = "";
                                    else publishers[executable] = publisher;
                                }
                            }
                            catch { inventory.Warnings.Add("部分安装登记发布者不可读；发布者不是签名验证。"); }
                        }
                    }
            foreach (StartupManager.Entry entry in inventory.Entries)
            {
                string publisher;
                if (publishers.TryGetValue(entry.Executable, out publisher)) entry.Publisher = publisher;
            }
        }
        static void TryScan(StartupManager.Inventory inventory, string source, Action work)
        {
            try { work(); } catch (Exception ex) { inventory.Warnings.Add(source + "未完整读取：" + ex.GetBaseException().Message); }
        }
        StartupManager.Entry Locator(StartupManager.Kind kind, bool all, bool wow, string location, string name)
        {
            return new StartupManager.Entry { Kind = kind, AllUsers = all, Wow32 = wow, Location = location,
                ValueName = name, Name = name, UserSid = userSid,
                Id = kind + "|" + (all ? "machine" : userSid) + "|" + wow + "|" + location + "|" + name };
        }
        void ScanRun(StartupManager.Inventory inventory, bool all, bool wow, bool once)
        {
            string path = RunRoot + (once ? "\\RunOnce" : "\\Run");
            using (RegistryKey hive = OpenHive(all, wow))
            using (RegistryKey key = hive.OpenSubKey(path, false))
            {
                if (key == null) return;
                foreach (string name in key.GetValueNames())
                    TryScan(inventory, path + "\\" + name, delegate
                    {
                        StartupManager.Entry e = ReadRun(Locator(once ? StartupManager.Kind.RunOnce : StartupManager.Kind.Run, all, wow, path, name));
                        if (e != null) inventory.Entries.Add(e);
                    });
            }
        }
        StartupManager.Entry ReadRun(StartupManager.Entry locator)
        {
            using (RegistryKey hive = OpenHive(locator.AllUsers, locator.Wow32))
            using (RegistryKey key = hive.OpenSubKey(locator.Location, false))
            {
                object value = key == null ? null : key.GetValue(locator.ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (value == null) return null;
                StartupManager.Entry e = Locator(locator.Kind, locator.AllUsers, locator.Wow32, locator.Location, locator.ValueName);
                RegistryValueKind kind = key.GetValueKind(locator.ValueName);
                e.Command = value as string ?? "（非文本启动命令）";
                e.Fingerprint = StartupManager.Hash(kind + "|" + (value is byte[] ? Convert.ToBase64String((byte[])value) : value is string[] ? string.Join("\0", (string[])value) : Convert.ToString(value)));
                ParseCommand(e);
                e.NeedsConfirmation = e.AllUsers;
                if (e.Kind == StartupManager.Kind.RunOnce)
                {
                    e.State = StartupManager.State.Unknown; e.StateToken = "once";
                    e.Limitation = "一次性启动定义，仅供核对；不能当作长期自启开关。";
                }
                else
                {
                    ReadApproval(e);
                    if (kind != RegistryValueKind.String && kind != RegistryValueKind.ExpandString)
                    { e.CanChange = false; e.Limitation = "启动命令不是支持的文本格式，仅可查看。"; }
                }
                return e;
            }
        }
        static string FolderPath(bool all)
        {
            return Environment.GetFolderPath(all ? Environment.SpecialFolder.CommonStartup : Environment.SpecialFolder.Startup);
        }
        internal StartupManager.Entry ReadOwnLegacy()
        {
            return ReadFolder(Locator(StartupManager.Kind.StartupFolder, false, false, FolderPath(false), Autostart.LegacyShortcutName));
        }
        void ScanFolder(StartupManager.Inventory inventory, bool all)
        {
            string directory = FolderPath(all);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return;
            foreach (string file in Directory.GetFiles(directory))
            {
                if (string.Equals(Path.GetFileName(file), "desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                TryScan(inventory, file, delegate
                {
                    StartupManager.Entry e = ReadFolder(Locator(StartupManager.Kind.StartupFolder, all, false, directory, Path.GetFileName(file)));
                    if (e != null) inventory.Entries.Add(e);
                });
            }
        }
        [StructLayout(LayoutKind.Sequential)]
        struct FileInfoByHandle
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoByHandle info);
        internal static string FileFingerprint(FileStream stream, bool content)
        {
            FileInfoByHandle info;
            if (!GetFileInformationByHandle(stream.SafeFileHandle, out info)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            if ((info.Attributes & (uint)FileAttributes.ReparsePoint) != 0) throw new IOException("链接／云占位启动定义不能安全核对。");
            string identity = info.Volume + "|" + info.IndexHigh + "|" + info.IndexLow + "|" + info.Creation.dwHighDateTime + "|" + info.Creation.dwLowDateTime;
            if (!content) return StartupManager.Hash(identity + "|" + info.SizeHigh + "|" + info.SizeLow + "|" + info.Write.dwHighDateTime + "|" + info.Write.dwLowDateTime);
            if (stream.Length > 1024 * 1024) throw new IOException("启动快捷方式过大，仅可通过系统工具核对。");
            stream.Position = 0;
            using (SHA256 hash = SHA256.Create())
                return StartupManager.Hash(identity + "|" + Convert.ToBase64String(hash.ComputeHash(stream)));
        }
        StartupManager.Entry ReadFolder(StartupManager.Entry locator)
        {
            string file = Path.Combine(locator.Location, locator.ValueName);
            if (!File.Exists(file)) return null;
            StartupManager.Entry e = Locator(StartupManager.Kind.StartupFolder, locator.AllUsers, false, locator.Location, locator.ValueName);
            e.Name = Path.GetFileNameWithoutExtension(file); e.Command = file; e.Executable = file;
            e.NeedsConfirmation = e.AllUsers;
            bool shortcut = string.Equals(Path.GetExtension(file), ".lnk", StringComparison.OrdinalIgnoreCase);
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new IOException("启动文件为链接／云占位项，无法安全核对；请使用系统工具。");
            using (FileStream stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                e.Fingerprint = FileFingerprint(stream, shortcut);
                if (shortcut) ReadShortcut(e, file);
            }
            ReadApproval(e);
            if (shortcut && e.Executable.Length == 0) { e.CanChange = false; e.Limitation = "快捷方式目标不明确或为网络／Shell 入口，仅可查看；请用系统工具核对。"; }
            return e;
        }
        static void ReadShortcut(StartupManager.Entry e, string file)
        {
            object shell = null, shortcut = null;
            try
            {
                shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
                shortcut = Call(shell, "CreateShortcut", file);
                string target = Convert.ToString(Get(shortcut, "TargetPath"));
                e.Arguments = Convert.ToString(Get(shortcut, "Arguments"));
                e.Command = target + (string.IsNullOrEmpty(e.Arguments) ? "" : " " + e.Arguments);
                e.Executable = SafeExecutable(target);
            }
            catch (Exception ex) { e.Limitation = "快捷方式目标未读取：" + ex.GetBaseException().Message; }
            finally { Release(shortcut); Release(shell); }
        }
        static string SafeExecutable(string path)
        {
            try
            {
                path = Environment.ExpandEnvironmentVariables((path ?? "").Trim().Trim('"'));
                // 不探测网络路径，不搜索 PATH，不运行命令来猜目标。
                return path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/') ? Path.GetFullPath(path) : "";
            }
            catch { return ""; }
        }
        internal static void ParseCommand(StartupManager.Entry e)
        {
            string text = (e.Command ?? "").Trim();
            string executable = "", args = "";
            if (text.StartsWith("\"", StringComparison.Ordinal))
            {
                int end = text.IndexOf('"', 1);
                if (end > 1) { executable = text.Substring(1, end - 1); args = text.Substring(end + 1).Trim(); }
            }
            else
            {
                int end = text.IndexOfAny(new[] { ' ', '\t' });
                executable = end < 0 ? text : text.Substring(0, end);
                args = end < 0 ? "" : text.Substring(end).Trim();
                // 未引用的带空格路径歧义保留原命令，不猜其他可执行文件。
                if (!executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !executable.EndsWith(".com", StringComparison.OrdinalIgnoreCase)) executable = "";
            }
            e.Executable = SafeExecutable(executable); e.Arguments = args;
        }
        static object Get(object target, string name) { return target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, null); }
        static void Set(object target, string name, object value) { target.GetType().InvokeMember(name, BindingFlags.SetProperty, null, target, new[] { value }); }
        static object Call(object target, string name, params object[] args) { return target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, args); }
        static void Release(object item) { if (item != null && Marshal.IsComObject(item)) Marshal.FinalReleaseComObject(item); }
        static object ConnectTasks()
        {
            object service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
            try { Call(service, "Connect"); return service; } catch { Release(service); throw; }
        }
        void ScanTasks(StartupManager.Inventory inventory)
        {
            VisitTasks(task =>
            {
                StartupManager.Entry e = FromTask(task);
                if (e != null) inventory.Entries.Add(e);
            }, inventory.Warnings.Add);
        }

        // Software details also read tasks with non-startup triggers; they don't expose write access.
        internal static void ReadTaskDefinitions(Action<string, bool, string> visit, Action<string> warning)
        {
            VisitTasks(task => visit(Convert.ToString(Get(task, "Path")), Convert.ToBoolean(Get(task, "Enabled")),
                Convert.ToString(Get(task, "Xml"))), warning);
        }

        static void VisitTasks(Action<object> visit, Action<string> warning)
        {
            object service = null, root = null;
            try
            {
                service = ConnectTasks(); root = Call(service, "GetFolder", "\\");
                int budget = 10000; WalkTasks(root, visit, warning, ref budget);
                if (budget <= 0) warning("计划任务扫描达到 10000 项／文件夹上限，结果不完整。");
            }
            finally { Release(root); Release(service); }
        }
        static void WalkTasks(object folder, Action<object> visit, Action<string> warning, ref int budget)
        {
            if (--budget <= 0) return;
            object tasks = null, folders = null;
            try
            {
                tasks = Call(folder, "GetTasks", 1);
                int count = Convert.ToInt32(Get(tasks, "Count"));
                for (int i = 1; i <= count && --budget > 0; i++)
                {
                    object task = null;
                    try
                    {
                        task = tasks.GetType().InvokeMember("Item", BindingFlags.GetProperty, null, tasks, new object[] { i });
                        visit(task);
                    }
                    catch (Exception ex) { warning("部分计划任务未读取：" + ex.GetBaseException().Message); }
                    finally { Release(task); }
                }
                folders = Call(folder, "GetFolders", 0);
                int children = Convert.ToInt32(Get(folders, "Count"));
                for (int i = 1; i <= children && budget > 0; i++)
                {
                    object child = null;
                    try
                    {
                        child = folders.GetType().InvokeMember("Item", BindingFlags.GetProperty, null, folders, new object[] { i });
                        WalkTasks(child, visit, warning, ref budget);
                    }
                    catch (Exception ex) { warning("任务文件夹未完整读取：" + ex.GetBaseException().Message); }
                    finally { Release(child); }
                }
            }
            finally { Release(tasks); Release(folders); }
        }
        internal static XmlDocument TaskDocument(string xml)
        {
            XmlDocument doc = new XmlDocument { XmlResolver = null };
            using (StringReader reader = new StringReader(xml))
            using (XmlReader xr = XmlReader.Create(reader, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 2 * 1024 * 1024 })) doc.Load(xr);
            return doc;
        }
        internal static bool FillTask(StartupManager.Entry e, string xml, string sid, string currentUserName = null)
        {
            XmlDocument doc = TaskDocument(xml);
            XmlNodeList triggers = doc.SelectNodes("/*[local-name()='Task']/*[local-name()='Triggers']/*");
            bool login = false, boot = false, other = false;
            foreach (XmlNode node in triggers)
            { login |= node.LocalName == "LogonTrigger"; boot |= node.LocalName == "BootTrigger"; other |= node.LocalName != "LogonTrigger" && node.LocalName != "BootTrigger"; }
            if (!login && !boot) return false;
            e.Trigger = (login ? "登录时" : "") + (login && boot ? "、" : "") + (boot ? "开机时" : "") + (other ? "（还有其他触发条件）" : "");
            List<string> conditions = new List<string>();
            foreach (XmlNode trigger in triggers)
            {
                XmlNode disabled = trigger.SelectSingleNode("*[local-name()='Enabled']");
                XmlNode delay = trigger.SelectSingleNode("*[local-name()='Delay']");
                XmlNode triggerUser = trigger.SelectSingleNode("*[local-name()='UserId']");
                if (disabled != null && disabled.InnerText == "false") conditions.Add(trigger.LocalName + " 触发器已禁用");
                if (delay != null) conditions.Add("延迟 " + delay.InnerText);
                if (triggerUser != null) conditions.Add("限定登录账户 " + triggerUser.InnerText);
            }
            foreach (string setting in new[] { "DisallowStartIfOnBatteries", "RunOnlyIfNetworkAvailable", "RunOnlyIfIdle" })
            {
                XmlNode node = doc.SelectSingleNode("/*[local-name()='Task']/*[local-name()='Settings']/*[local-name()='" + setting + "']");
                if (node != null && node.InnerText == "true") conditions.Add(setting == "DisallowStartIfOnBatteries" ? "电池供电时不启动" : setting == "RunOnlyIfNetworkAvailable" ? "需网络可用" : "仅空闲时启动");
            }
            if (conditions.Count > 0) e.Trigger += "；" + string.Join("；", conditions);
            XmlNode user = doc.SelectSingleNode("//*[local-name()='Principals']/*[local-name()='Principal']/*[local-name()='UserId']");
            // Task Scheduler XML 既可保存 SID，也可保存 DOMAIN\user；不要把自身账户名误标成全机。
            bool ownUser = user != null && (string.Equals(user.InnerText.Trim(), sid, StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrEmpty(currentUserName) && string.Equals(user.InnerText.Trim(), currentUserName, StringComparison.OrdinalIgnoreCase));
            e.AllUsers = boot || !ownUser;
            XmlNodeList actions = doc.SelectNodes("/*[local-name()='Task']/*[local-name()='Actions']/*");
            List<string> commands = new List<string>();
            foreach (XmlNode action in actions)
            {
                XmlNode command = action.SelectSingleNode("*[local-name()='Command']");
                XmlNode args = action.SelectSingleNode("*[local-name()='Arguments']");
                commands.Add(command == null ? "（" + action.LocalName + " 系统处理程序）" : command.InnerText + (args == null ? "" : " " + args.InnerText));
                if (actions.Count == 1 && command != null) { e.Executable = SafeExecutable(command.InnerText); e.Arguments = args == null ? "" : args.InnerText; }
            }
            e.Command = string.Join("\n", commands);
            e.ManagedPlan = ManagedStartup.Parse(e.Location, doc);
            if (e.ManagedPlan != null)
            {
                try { e.CreatedUtc = File.GetCreationTimeUtc(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "Tasks", e.Location.TrimStart('\\'))); }
                catch { e.CreatedUtc = DateTime.MinValue; }
                e.Name = e.ManagedPlan.Name;
                e.Executable = e.ManagedPlan.Executable;
                e.Arguments = e.ManagedPlan.Arguments;
                e.Command = e.Executable + (e.Arguments.Length == 0 ? "" : " " + e.Arguments);
                e.Trigger += "；" + ManagedStartup.Mode(e.ManagedPlan) + "；延迟 " + e.ManagedPlan.DelaySeconds + " 秒"
                    + (e.ManagedPlan.KeepRunning ? "；有限守护（手动退出也重启，禁用即暂停）" : e.ManagedPlan.RestartCount > 0 ? "；失败重试 " + e.ManagedPlan.RestartCount + " 次" : "");
            }
            e.CanChange = actions.Count > 0;
            e.NeedsConfirmation = e.AllUsers || other || actions.Count != 1 || e.Location.StartsWith("\\Microsoft\\", StringComparison.OrdinalIgnoreCase);
            if (e.NeedsConfirmation) e.Limitation = "禁用会关闭整个任务的所有触发条件，不只开机／登录；系统或共享任务可能影响其他功能。";
            // Enabled 独立构成状态；其余 XML 定义全部纳入身份摘要。
            foreach (XmlNode enabled in doc.SelectNodes("/*[local-name()='Task']/*[local-name()='Settings']/*[local-name()='Enabled']")) enabled.ParentNode.RemoveChild(enabled);
            e.Fingerprint = StartupManager.Hash(doc.OuterXml);
            return true;
        }
        StartupManager.Entry FromTask(object task)
        {
            string path = Convert.ToString(Get(task, "Path"));
            StartupManager.Entry e = Locator(StartupManager.Kind.Task, false, false, path, "");
            e.Name = Convert.ToString(Get(task, "Name"));
            e.State = Convert.ToBoolean(Get(task, "Enabled")) ? StartupManager.State.Enabled : StartupManager.State.Disabled;
            e.StateToken = e.State.ToString();
            if (!FillTask(e, Convert.ToString(Get(task, "Xml")), userSid, userName)) return null;
            if (e.ManagedPlan != null)
            {
                try { e.ExecutionStatus = (Convert.ToInt32(Get(task, "State")) == 4 ? "任务运行器正在运行（不等于应用已就绪）" : "任务运行器未运行")
                    + "；最近任务结果 " + Convert.ToString(Get(task, "LastTaskResult"))
                    + (e.ManagedPlan.KeepRunning ? "；守护策略已配置，禁用入口即暂停" : "；未启用保持运行"); }
                catch { e.ExecutionStatus = "任务运行状态未能读取；启用不等于正在运行"; }
            }
            // Task Id 是完整任务路径，不随 Enabled 或 scope 的解析变化。
            e.Id = "task|" + path; return e;
        }
        StartupManager.Entry ReadTask(StartupManager.Entry locator)
        {
            object service = null, folder = null, task = null;
            try { service = ConnectTasks(); folder = Call(service, "GetFolder", "\\"); task = Call(folder, "GetTask", locator.Location); return FromTask(task); }
            catch (Exception ex) { if (ex.GetBaseException().HResult == unchecked((int)0x80070002)) return null; throw; }
            finally { Release(task); Release(folder); Release(service); }
        }
        void ScanServices(StartupManager.Inventory inventory)
        {
            const string location = @"SYSTEM\CurrentControlSet\Services";
            using (RegistryKey hive = OpenHive(true, false))
            using (RegistryKey services = hive.OpenSubKey(location, false))
            {
                if (services == null) throw new IOException("服务定义不可读。");
                foreach (string name in services.GetSubKeyNames())
                    TryScan(inventory, "服务／驱动 " + name, delegate
                    {
                        using (RegistryKey key = services.OpenSubKey(name, false))
                        {
                            if (key == null) return;
                            int start = Convert.ToInt32(key.GetValue("Start", -1)), type = Convert.ToInt32(key.GetValue("Type", 0));
                            if (start < 0 || start > 2) return;
                            StartupManager.Entry e = Locator((type & 3) != 0 ? StartupManager.Kind.Driver : StartupManager.Kind.Service, true, false, location + "\\" + name, name);
                            e.Name = Convert.ToString(key.GetValue("DisplayName", name));
                            if (e.Name.StartsWith("@", StringComparison.Ordinal)) e.Name = name;
                            e.Command = Convert.ToString(key.GetValue("ImagePath", "")); ParseCommand(e);
                            e.State = StartupManager.State.Enabled; e.StateToken = start.ToString();
                            e.Trigger = start == 0 ? "引导启动" : start == 1 ? "系统启动" : "自动启动（含可能的延迟／触发条件）";
                            e.Limitation = "只展示配置为自动启动的服务／驱动，不表示当前运行状态。请使用 Windows 系统工具管理。";
                            e.Fingerprint = StartupManager.Hash(e.Command + "|" + start + "|" + type);
                            inventory.Entries.Add(e);
                        }
                    });
            }
        }
        void Validate(StartupManager.Entry e)
        {
            if (!CanAccessAccount(e, userSid, operatingSid, machineAuthorization))
                throw new InvalidOperationException("跨账户授权仅支持机器级 Run／公共启动文件夹；私人启动项和计划任务须由原账户管理员核对。");
            if (e.Location == null || e.ValueName == null || e.Fingerprint == null || e.Id == null) throw new InvalidOperationException("启动项定位信息不完整。");
            if (e.Kind == StartupManager.Kind.Run || e.Kind == StartupManager.Kind.RunOnce)
            {
                if (e.Location != RunRoot + (e.Kind == StartupManager.Kind.Run ? "\\Run" : "\\RunOnce") || !e.AllUsers && e.Wow32) throw new InvalidOperationException("启动项来源不在允许范围。");
            }
            else if (e.Kind == StartupManager.Kind.StartupFolder)
            {
                if (string.IsNullOrEmpty(FolderPath(e.AllUsers)) || !string.Equals(e.Location, FolderPath(e.AllUsers), StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrEmpty(e.ValueName) || Path.GetFileName(e.ValueName) != e.ValueName || e.Wow32) throw new InvalidOperationException("启动文件夹路径不在允许范围。");
            }
            else if (e.Kind == StartupManager.Kind.Task)
            {
                if (!e.Location.StartsWith("\\", StringComparison.Ordinal) || e.Location.Contains("..") || e.Location.Length > 1024 || e.ValueName != "" || e.Wow32)
                    throw new InvalidOperationException("任务路径无效。");
            }
            else throw new InvalidOperationException("此来源只读。");
            if (e.ValueName.Length > 16383) throw new InvalidOperationException("启动项名称过长。");
        }
        public StartupManager.Entry Read(StartupManager.Entry locator)
        {
            Validate(locator);
            if (locator.Kind == StartupManager.Kind.Task) return ReadTask(locator);
            if (locator.Kind == StartupManager.Kind.StartupFolder) return ReadFolder(locator);
            return ReadRun(locator);
        }
        public void SetEnabled(StartupManager.Entry current, bool enabled)
        {
            Validate(current);
            if (current.Kind == StartupManager.Kind.RunOnce) throw new InvalidOperationException("一次性启动项只读。");
            if (current.Kind == StartupManager.Kind.Task)
            {
                object service = null, root = null, task = null;
                try
                {
                    service = ConnectTasks(); root = Call(service, "GetFolder", "\\"); task = Call(root, "GetTask", current.Location);
                    if (!StartupManager.SameSnapshot(current, FromTask(task))) throw new InvalidOperationException("计划任务已改变，请刷新。");
                    Set(task, "Enabled", enabled);
                }
                finally { Release(task); Release(root); Release(service); }
                return;
            }
            // 快捷方式持有句柄到状态写入完成，禁止同名替换和写入；不读取目标程序内容。
            using (FileStream held = current.Kind == StartupManager.Kind.StartupFolder
                ? new FileStream(Path.Combine(current.Location, current.ValueName), FileMode.Open, FileAccess.Read, FileShare.Read) : null)
            {
                StartupManager.Entry latest = Read(current);
                if (!StartupManager.SameSnapshot(current, latest) || !latest.CanChange) throw new InvalidOperationException("启动项或系统状态已改变，请刷新。");
                if (held != null && FileFingerprint(held, current.ValueName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) != current.Fingerprint) throw new InvalidOperationException("启动文件已被替换，请刷新。");
                using (RegistryKey hive = OpenApprovalHive(current.AllUsers))
                using (RegistryKey key = hive.CreateSubKey(ApprovedRoot + ApprovalGroup(current)))
                    key.SetValue(current.ValueName, ApprovalBytes(enabled), RegistryValueKind.Binary);
            }
        }
    }
}
