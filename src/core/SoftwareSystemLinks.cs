using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using Microsoft.Win32;

namespace Clover
{
    static class SoftwareSystemLinks
    {
        internal sealed class Link
        {
            internal string Name, Locator, Detail, Evidence;
        }

        internal sealed class Group
        {
            internal readonly List<Link> Items = new List<Link>();
            internal bool Incomplete;
            internal void Add(Link item) { if (Items.Count < 64) Items.Add(item); else Incomplete = true; }
        }

        internal sealed class Background
        {
            internal StartupManager.Entry[] Startup;
            internal Link[] Tasks, Services;
            internal bool Incomplete;
        }

        internal static Background CombineBackground(IEnumerable<StartupManager.Entry> startup, Group tasks, Group services, bool incomplete)
        {
            var entries = startup.Where(e => e.Kind != StartupManager.Kind.Service && e.Kind != StartupManager.Kind.Driver)
                .GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToArray();
            var startupTasks = new HashSet<string>(entries.Where(e => e.Kind == StartupManager.Kind.Task).Select(e => e.Location), StringComparer.OrdinalIgnoreCase);
            return new Background { Startup = entries, Incomplete = incomplete || tasks.Incomplete || services.Incomplete,
                Tasks = tasks.Items.Where(link => !startupTasks.Contains(link.Locator)).GroupBy(link => link.Locator, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First()).ToArray(), Services = services.Items.GroupBy(link => link.Locator, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First()).ToArray() };
        }

        internal static Group Read(SoftwareInventory.Snapshot snapshot, SoftwareInventory.Instance row, string source)
        {
            var group = new Group();
            bool hasTargets = row.Targets.Count != 0 || !string.IsNullOrEmpty(row.OwnerDirectory) || row.Entries.Any(e => e.Custom && e.CanOpen);
            if (row.Stale || row.IsComponent || !hasTargets) return group;
            if (source == "registry") ReadGroup(group, "注册表", () => ReadRegistry(group, snapshot, row));
            else if (source == "tasks") ReadGroup(group, "计划任务", () => WindowsStartupPlatform.ReadTaskDefinitions((path, enabled, xml) =>
            {
                var link = MatchTask(snapshot, row, path, enabled, xml);
                if (link != null) group.Add(link);
            }, _ => group.Incomplete = true));
            else if (source == "services") ReadGroup(group, "服务", () => ReadServices(group, snapshot, row));
            return group;
        }

        static void ReadGroup(Group group, string name, Action read)
        {
            try { read(); }
            catch (Exception ex) { group.Incomplete = true; Log.Hook(ex, "读取软件关联 · " + name); }
            group.Items.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
        }

        internal static Link MatchTask(SoftwareInventory.Snapshot snapshot, SoftwareInventory.Instance row, string path, bool enabled, string xml)
        {
            XmlDocument doc = WindowsStartupPlatform.TaskDocument(xml);
            var actions = doc.SelectNodes("/*[local-name()='Task']/*[local-name()='Actions']/*");
            var matches = new List<string>();
            foreach (XmlNode action in actions)
            {
                if (action.LocalName != "Exec") continue;
                string target = Text(action, "Command"), args = Text(action, "Arguments");
                if (SoftwareInventory.OwnsExecutable(snapshot.Items, row, target, args))
                    matches.Add(target + (args.Length == 0 ? "" : " " + args));
            }
            if (matches.Count == 0) return null;
            var triggers = doc.SelectNodes("/*[local-name()='Task']/*[local-name()='Triggers']/*");
            var names = new Dictionary<string, string> { { "LogonTrigger", "登录" }, { "BootTrigger", "开机" },
                { "TimeTrigger", "指定时间" }, { "CalendarTrigger", "按日程" }, { "EventTrigger", "系统事件" },
                { "IdleTrigger", "空闲" }, { "RegistrationTrigger", "登记时" }, { "SessionStateChangeTrigger", "会话状态变化" } };
            var conditions = triggers.Cast<XmlNode>().Select(t => names.ContainsKey(t.LocalName) ? names[t.LocalName] : "其他条件").Distinct().ToArray();
            return new Link { Name = Path.GetFileName(path), Locator = path, Evidence = "任务中的可执行目标唯一匹配此安装实例",
                Detail = (enabled ? "已启用" : "已禁用") + " · " + (conditions.Length > 0 ? string.Join("、", conditions) : "未登记自动触发")
                    + (actions.Count > matches.Count ? " · 还有其他动作" : "") + "\n" + string.Join("\n", matches) };
        }

        static string Text(XmlNode node, string name)
        {
            XmlNode value = node.SelectSingleNode("*[local-name()='" + name + "']");
            return value == null ? "" : value.InnerText;
        }

        static void ReadServices(Group group, SoftwareInventory.Snapshot snapshot, SoftwareInventory.Instance row)
        {
            const string location = @"SYSTEM\CurrentControlSet\Services";
            using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32))
            using (var services = root.OpenSubKey(location, false))
            {
                if (services == null) { group.Incomplete = true; return; }
                foreach (string name in services.GetSubKeyNames())
                {
                    try
                    {
                        using (RegistryKey service = services.OpenSubKey(name, false))
                        {
                            if (service == null) { group.Incomplete = true; continue; }
                            int type = Convert.ToInt32(service.GetValue("Type", 0));
                            if ((type & 0x30) == 0) continue; // Driver and system host associations aren't inferred.
                            string command = service.GetValue("ImagePath", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                            if (!MatchesCommand(snapshot, row, command)) continue;
                            int start = Convert.ToInt32(service.GetValue("Start", -1));
                            string display = service.GetValue("DisplayName", name) as string ?? name;
                            if (display.StartsWith("@", StringComparison.Ordinal)) display = name;
                            bool delayed = start == 2 && Equals(service.GetValue("DelayedAutoStart", 0), 1);
                            group.Add(new Link { Name = display, Locator = "HKEY_LOCAL_MACHINE\\" + location + "\\" + name,
                                Evidence = "服务 ImagePath 的程序目标唯一匹配此安装实例",
                                Detail = (start == 2 ? delayed ? "延迟自动启动" : "自动启动" : start == 3 ? "按需启动" : start == 4 ? "已禁用" : "启动类型未核实")
                                    + " · 运行状态未读取\n" + command });
                        }
                    }
                    catch (UnauthorizedAccessException) { group.Incomplete = true; }
                    catch (System.Security.SecurityException) { group.Incomplete = true; }
                    catch (IOException) { group.Incomplete = true; }
                }
            }
        }

        static bool MatchesCommand(SoftwareInventory.Snapshot snapshot, SoftwareInventory.Instance row, string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return false;
            var entry = new StartupManager.Entry { Command = command };
            WindowsStartupPlatform.ParseCommand(entry);
            return SoftwareInventory.OwnsStartup(snapshot, row, entry);
        }

        static void ReadRegistry(Group group, SoftwareInventory.Snapshot snapshot, SoftwareInventory.Instance row)
        {
            var names = row.Targets.Concat(row.Locations.Where(p => p.Purpose == SoftwareInventory.Purpose.Program && p.EntryTarget
                && p.Status == SoftwareInventory.Confidence.Confirmed).Select(p => p.Path)).Select(Path.GetFileName)
                .Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (names.Length > 64) group.Incomplete = true;
            var views = Environment.Is64BitOperatingSystem ? new[] { RegistryView.Registry64, RegistryView.Registry32 } : new[] { RegistryView.Registry32 };
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (var view in views)
            {
                try
                {
                    using (var root = RegistryKey.OpenBaseKey(hive, view))
                    foreach (string name in names.Take(64))
                    {
                        ReadRegistryLink(group, root, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + name, view,
                            value => SoftwareInventory.OwnsExecutable(snapshot.Items, row, value, ""), "程序路径登记",
                            "App Paths 指向此实例的程序文件");
                        ReadRegistryLink(group, root, @"SOFTWARE\Classes\Applications\" + name + @"\shell\open\command", view,
                            value => MatchesCommand(snapshot, row, value), "注册的打开方式",
                            "登记的打开命令指向此实例；当前默认应用未核实");
                    }
                }
                catch (UnauthorizedAccessException) { group.Incomplete = true; }
                catch (System.Security.SecurityException) { group.Incomplete = true; }
                catch (IOException) { group.Incomplete = true; }
            }
        }

        static void ReadRegistryLink(Group group, RegistryKey root, string path, RegistryView view, Func<string, bool> matches,
            string name, string evidence)
        {
            try
            {
                using (var key = root.OpenSubKey(path, false))
                {
                    if (key == null) return;
                    string value = key.GetValue("", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                    if (string.IsNullOrEmpty(value) || !matches(value)) return;
                    var previous = group.Items.Find(item => item.Locator == key.Name && item.Evidence == evidence && item.Detail.EndsWith("\n" + value, StringComparison.Ordinal));
                    string bits = view == RegistryView.Registry64 ? "64 位视图" : "32 位视图";
                    if (previous != null) { previous.Detail = "64 位／32 位视图\n" + value; return; }
                    group.Add(new Link { Name = name, Locator = key.Name, Detail = bits + "\n" + value, Evidence = evidence });
                }
            }
            catch (UnauthorizedAccessException) { group.Incomplete = true; }
            catch (System.Security.SecurityException) { group.Incomplete = true; }
            catch (IOException) { group.Incomplete = true; }
        }
    }
}
