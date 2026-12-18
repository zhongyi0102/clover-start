using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Web.Script.Serialization;

namespace Clover
{
    // Panel-only entry definitions. Never creates a shortcut, task or Run value.
    static class LaunchEntries
    {
        internal sealed class Entry
        {
            public string Id = Guid.NewGuid().ToString("N"), Owner = "", OwnerName = "", Name = "", Purpose = "自定义启动";
            public string Executable = "", Arguments = "", Directory = "", Fingerprint = "", Revision = "", Evidence = "用户确认";
            public override string ToString() { return Name + " · " + Purpose; }
        }
        internal sealed class Candidate
        {
            public string Executable, Evidence;
            public bool SuggestOnTile;
            public override string ToString() { return Path.GetFileName(Executable) + " · 待核对"; }
        }
        internal sealed class PreparedLaunch : IDisposable
        {
            internal ProcessStartInfo Info;
            internal FileStream Held;
            public void Dispose() { if (Held != null) { Held.Dispose(); Held = null; } }
        }
        [StructLayout(LayoutKind.Sequential)] struct FileIdentity
        {
            public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileIdentity identity);
        static JavaScriptSerializer Serializer() { return new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 }; }
        static string FilePath(string baseDir) { return Path.Combine(baseDir, "config", "launch-entries.json"); }
        internal static string Identity(string id) { return "clover-entry:" + id; }
        internal static bool IsCustom(AppItem app) { return app != null && !string.IsNullOrEmpty(app.LaunchExecutable); }
        internal static string Target(AppItem app)
        {
            if (IsCustom(app)) return app.LaunchExecutable;
            if (app == null || string.IsNullOrWhiteSpace(app.Path) || AppPaths.IsShellPath(app.Path)) return "";
            return app.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ShortcutResolver.Resolve(app.Path) ?? "" : app.Path;
        }
        internal static string ApplicationTarget(AppItem app)
        { return string.IsNullOrEmpty(app.InstallationTarget) ? Target(app) : app.InstallationTarget; }
        internal static string Group(AppItem app) { string key = AppPaths.Normalize(IsCustom(app) ? app.EntryOwner : ApplicationTarget(app)); return key.Length > 0 ? key : AppPaths.Normalize(app.Path); }
        internal static bool IsOwner(AppItem app, string owner)
        {
            string path = AppPaths.Normalize(owner);
            return app != null && path.Length > 0 && (Group(app) == path
                || !IsCustom(app) && !string.IsNullOrEmpty(app.InstallationTarget) && AppPaths.Normalize(Target(app)) == path);
        }
        internal static string Label(AppItem app) { return app.Name + (IsCustom(app) ? " · " + app.EntryPurpose : string.IsNullOrEmpty(app.DisplayQualifier) ? "" : " · " + app.DisplayQualifier); }
        internal static string Icon(AppItem app) { return IsCustom(app) ? app.EntryIcon : app.Path; }
        internal static bool IsLaunchableRegistration(RegistryScanner.Entry entry)
        {
            if (entry == null || !entry.Launchable || string.IsNullOrWhiteSpace(entry.DisplayName) || string.IsNullOrWhiteSpace(entry.LaunchPath)) return false;
            string target = AppPaths.Normalize(entry.LaunchPath);
            return target.Length > 0 && !AppPaths.IsShellPath(target) && Path.IsPathRooted(target)
                && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(target);
        }
        internal static List<RegistryScanner.Entry> ConflictedRegistrations(List<AppItem> apps, List<RegistryScanner.Entry> registrations, string baseDir,
            Dictionary<RegistryScanner.Entry, string> reasons = null, HashSet<string> registeredTargets = null)
        {
            List<RegistryScanner.Entry> conflicts = new List<RegistryScanner.Entry>();
            if (apps == null || registrations == null) return conflicts;
            if (registeredTargets == null) registeredTargets = AppDedup.RegistrationTargets(registrations);
            string rolePath = Path.Combine(baseDir, "config", "app-classification.json");
            var read = JsonIO.ReadDetailed(rolePath);
            Dictionary<string, object> mapping = null;
            bool rolesUncertain = false;
            try
            {
                if (!read.Success)
                {
                    if (File.Exists(rolePath) || File.Exists(rolePath + ".bak") || System.IO.Directory.Exists(rolePath))
                        throw new IOException("分类配置不可读取");
                }
                else
                {
                    if (read.UsedBackup) throw new IOException("分类配置正在使用备份");
                    Dictionary<string, object> roleData = Serializer().Deserialize<Dictionary<string, object>>(read.Text);
                    object raw;
                    if (roleData == null) throw new IOException("分类数据为空");
                    if (roleData.TryGetValue("roles", out raw))
                    {
                        mapping = raw as Dictionary<string, object>;
                        if (mapping == null) throw new IOException("分类映射格式不支持");
                    }
                }
            }
            catch (Exception ex) { rolesUncertain = true; Log.Warn("分类配置待核对，仅暂缓有效同目标登记的合并：" + ex.Message); }
            var hidden = HiddenApps.Load(baseDir); var overrides = CategoryOverrides.Load(baseDir); var settings = Settings.Load(baseDir);
            var shortcuts = apps.Where(app => app != null && app.Launchable && !IsCustom(app)
                && app.Source == AppPaths.SourceStartMenu && (app.Path ?? "").EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                .Select(app => new { App = app, Target = Target(app) }).Where(s => File.Exists(s.Target)).ToArray();
            foreach (var registration in registrations.ToArray())
            {
                if (!IsLaunchableRegistration(registration)) continue;
                foreach (var shortcut in shortcuts)
                {
                    var app = shortcut.App;
                    if (AppDedup.RegistrationReason(app, registration, registeredTargets, shortcut.Target) == null) continue;
                    object left = null, right = null;
                    if (mapping != null) { mapping.TryGetValue(HiddenApps.Normalize(app.Path), out left); mapping.TryGetValue(HiddenApps.Normalize(registration.LaunchPath), out right); }
                    List<string> differences = new List<string>();
                    if (hidden.IsHidden(app.Path) != hidden.IsHidden(registration.LaunchPath)) differences.Add("隐藏设置不同");
                    if (left != null && right != null && !Equals(left, right)) differences.Add("角色设置不同");
                    if (overrides.Get(app.Path) != null && overrides.Get(registration.LaunchPath) != null && overrides.Get(app.Path) != overrides.Get(registration.LaunchPath)) differences.Add("分类设置不同");
                    if (ExplicitRole(settings, app.Path) != null && ExplicitRole(settings, registration.LaunchPath) != null
                        && ExplicitRole(settings, app.Path) != ExplicitRole(settings, registration.LaunchPath) && !differences.Contains("角色设置不同")) differences.Add("角色设置不同");
                    if (rolesUncertain) differences.Add("分类配置需核对");
                    if (differences.Count > 0)
                    {
                        conflicts.Add(registration); registrations.Remove(registration);
                        if (reasons != null) reasons[registration] = string.Join("、", differences);
                        break;
                    }
                }
            }
            return conflicts;
        }
        static string ExplicitRole(Settings settings, string path)
        {
            Func<List<string>, bool> has = list => list != null && list.Exists(p => AppPaths.Normalize(p) == AppPaths.Normalize(path));
            if (has(settings.ActiveAppRoles) || has(settings.LowValueUnmarked)) return "User";
            if (has(settings.AuxiliaryAppRoles) || has(settings.LowValueMarked)) return "LowValue";
            if (has(settings.ComputerAppRoles)) return "Computer";
            return null;
        }
        static Dictionary<string, object> Read(string baseDir)
        {
            string path = FilePath(baseDir); JsonIO.ReadResult read = JsonIO.ReadDetailed(path);
            if (!read.Success) { if (File.Exists(path) || System.IO.Directory.Exists(path)) throw new IOException("入口配置不可读取，原配置未修改。"); return new Dictionary<string, object>(); }
            if (read.UsedBackup && File.Exists(path)) throw new IOException("入口配置需核对备份，原配置未修改。");
            Dictionary<string, object> data = Serializer().Deserialize<Dictionary<string, object>>(read.Text);
            if (data == null) throw new IOException("入口配置为空。");
            object version;
            if (data.TryGetValue("version", out version) && Convert.ToString(version) != "1") throw new IOException("入口配置版本不支持，原配置未修改。");
            object items;
            if (data.TryGetValue("entries", out items) && (items is string || items is System.Collections.IDictionary || !(items is System.Collections.IEnumerable))) throw new IOException("入口列表格式不支持。");
            return data;
        }
        static List<Dictionary<string, object>> Items(Dictionary<string, object> data)
        {
            object raw; List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            if (!data.TryGetValue("entries", out raw)) return list;
            foreach (object item in JsonIO.AsArray(raw))
            { Dictionary<string, object> entry = item as Dictionary<string, object>; if (entry == null) throw new IOException("入口记录损坏。"); list.Add(entry); }
            return list;
        }
        static Entry Decode(Dictionary<string, object> data)
        {
            Entry entry = Serializer().Deserialize<Entry>(Serializer().Serialize(data));
            if (!data.ContainsKey("Id") || !data.ContainsKey("Revision") || entry == null || !Regex.IsMatch(entry.Id ?? "", "^[0-9a-f]{32}$") || !Regex.IsMatch(entry.Revision ?? "", "^[0-9a-f]{32}$")
                || string.IsNullOrWhiteSpace(entry.Name) || entry.Name.Length > 150 || string.IsNullOrWhiteSpace(entry.Purpose) || entry.Purpose.Length > 40 || string.IsNullOrEmpty(entry.Fingerprint)
                || entry.Arguments == null || entry.Arguments.Length > 4096 || entry.Arguments.IndexOf('\0') >= 0 || !LocalExe(entry.Executable) || !LocalExe(entry.Owner)
                || !Path.IsPathRooted(entry.Directory ?? "") || entry.Directory.StartsWith("\\\\")) throw new IOException("入口记录损坏或格式不支持，原配置未修改。");
            return entry;
        }
        internal static List<Entry> Load(string baseDir)
        {
            lock (JsonIO.GateFor(FilePath(baseDir)))
            {
                var entries = Items(Read(baseDir)).Select(Decode).ToList();
                if (entries.Select(e => e.Id).Distinct().Count() != entries.Count) throw new IOException("入口身份重复，需核对原配置。");
                return entries;
            }
        }
        static string Revision(Dictionary<string, object> data) { object value; return data.TryGetValue("Revision", out value) ? Convert.ToString(value) : ""; }
        static bool LocalExe(string file) { return !string.IsNullOrEmpty(file) && Path.IsPathRooted(file) && !file.StartsWith("\\\\") && file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase); }
        static FileStream Hold(string file)
        {
            if (!LocalExe(file)) throw new IOException("目标必须为现有本地 EXE，参数请单独填写。");
            for (string current = Path.GetFullPath(file); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("重解析／云占位目标需另行核对。");
            var held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (held.Length > 512L * 1024 * 1024) { held.Dispose(); throw new IOException("目标超过512MB核对大小限制。"); }
            return held;
        }
        static string Fingerprint(FileStream held)
        {
            FileIdentity identity;
            if (!GetFileInformationByHandle(held.SafeFileHandle, out identity)) throw new IOException("无法核对文件身份。");
            held.Position = 0;
            using (SHA256 hash = SHA256.Create()) return identity.Volume + ":" + identity.IndexHigh + ":" + identity.IndexLow + ":"
                + identity.Created.dwHighDateTime + ":" + identity.Created.dwLowDateTime + ":" + identity.Written.dwHighDateTime + ":"
                + identity.Written.dwLowDateTime + ":" + held.Length + ":" + Convert.ToBase64String(hash.ComputeHash(held));
        }
        internal static string Fingerprint(string file)
        {
            using (FileStream held = Hold(file)) return Fingerprint(held);
        }
        internal static Entry Save(string baseDir, Entry entry, string expectedRevision)
        {
            entry.Executable = Path.GetFullPath((entry.Executable ?? "").Trim().Trim('"'));
            entry.Owner = Path.GetFullPath(entry.Owner);
            if (!LocalExe(entry.Owner)) throw new IOException("原应用身份必须为本地EXE路径。");
            if (string.IsNullOrWhiteSpace(entry.Name) || entry.Name.Length > 150 || string.IsNullOrWhiteSpace(entry.Purpose) || entry.Purpose.Length > 40
                || entry.Arguments == null || entry.Arguments.Length > 4096 || entry.Arguments.IndexOf('\0') >= 0) throw new IOException("名称、用途或参数无效。");
            if (!Regex.IsMatch(entry.Id ?? "", "^[0-9a-f]{32}$")) throw new IOException("入口身份无效。");
            if (string.IsNullOrWhiteSpace(entry.Directory)) entry.Directory = Path.GetDirectoryName(entry.Executable);
            entry.Directory = Path.GetFullPath(entry.Directory.Trim().Trim('"'));
            if (!System.IO.Directory.Exists(entry.Directory) || entry.Directory.StartsWith("\\\\")) throw new IOException("起始位置必须为现有本地目录。");
            using (FileStream held = Hold(entry.Executable))
            {
            entry.Fingerprint = Fingerprint(held);
            lock (JsonIO.GateFor(FilePath(baseDir)))
            {
                Dictionary<string, object> data = Read(baseDir); List<Dictionary<string, object>> list = Items(data);
                Dictionary<string, object> before = list.Find(item => Decode(item).Id == entry.Id);
                if (expectedRevision == null ? before != null : before == null || Revision(before) != expectedRevision) throw new IOException("入口已被外部修改，请刷新核对。");
                Entry duplicate = list.Select(Decode).FirstOrDefault(other => other.Id != entry.Id && AppPaths.Normalize(other.Executable) == AppPaths.Normalize(entry.Executable)
                    && other.Arguments == entry.Arguments && AppPaths.Normalize(other.Directory) == AppPaths.Normalize(entry.Directory));
                if (duplicate != null) throw new DuplicateEntryException(duplicate);
                entry.Revision = Guid.NewGuid().ToString("N");
                Dictionary<string, object> updated = Serializer().Deserialize<Dictionary<string, object>>(Serializer().Serialize(entry));
                if (before == null) list.Add(updated); else { foreach (var pair in updated) before[pair.Key] = pair.Value; }
                data["entries"] = list; data["version"] = 1;
                JsonIO.WriteResult written = JsonIO.WriteAtomicStrict(FilePath(baseDir), Serializer().Serialize(data));
                if (!written.Success) throw new IOException("入口保存失败：" + written.ErrorMessage);
                return entry;
            }
            }
        }
        internal sealed class DuplicateEntryException : IOException
        {
            internal readonly Entry Existing;
            internal DuplicateEntryException(Entry existing) : base("该入口已存在，未重复添加。已转到已有入口；未保存本次名称或用途。") { Existing = existing; }
        }
        internal static void Remove(string baseDir, Entry expected)
        { Remove(baseDir, expected.Id, expected.Revision); }

        internal static void Remove(string baseDir, string id, string revision)
        {
            lock (JsonIO.GateFor(FilePath(baseDir)))
            {
                var data = Read(baseDir); var list = Items(data); var before = list.Find(item => Decode(item).Id == id);
                if (before == null || Revision(before) != revision) throw new IOException("入口已改变，请刷新核对。");
                list.Remove(before); data["entries"] = list;
                var written = JsonIO.WriteAtomicStrict(FilePath(baseDir), Serializer().Serialize(data));
                if (!written.Success) throw new IOException("移除未保存：" + written.ErrorMessage);
            }
        }
        internal static void Apply(Catalog catalog, string baseDir)
        {
            try
            {
                foreach (Entry entry in Load(baseDir))
                {
                    if (!Regex.IsMatch(entry.Id ?? "", "^[0-9a-f]{32}$")) continue;
                    AppItem owner = catalog.Apps.Find(a => !IsCustom(a) && IsOwner(a, entry.Owner));
                    string ownerPath = owner != null && Group(owner) != AppPaths.Normalize(entry.Owner)
                        ? ApplicationTarget(owner) : entry.Owner;
                    catalog.Apps.Add(new AppItem { Path = Identity(entry.Id), Name = entry.Name, Category = owner == null ? "其他" : owner.Category,
                        Source = "PanelEntry", LaunchExecutable = entry.Executable, LaunchArguments = entry.Arguments, LaunchDirectory = entry.Directory,
                        EntryPurpose = entry.Purpose, EntryOwner = ownerPath, EntryIcon = owner == null ? entry.Executable : owner.Path,
                        EntryFingerprint = entry.Fingerprint, EntryRevision = entry.Revision });
                }
            }
            catch (Exception ex) { Log.Warn("独立启动入口未加载：" + ex.Message); }
        }
        internal static List<Candidate> Discover(AppItem owner)
        {
            List<Candidate> result = new List<Candidate>();
            string target = ApplicationTarget(owner);
            if (string.IsNullOrEmpty(target) || AppPaths.IsShellPath(target)) return result;
            string directory = Path.GetDirectoryName(target);
            if (string.IsNullOrEmpty(directory) || directory.StartsWith("\\\\") || !System.IO.Directory.Exists(directory)) return result;
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return result;
            foreach (string file in System.IO.Directory.EnumerateFiles(directory, "*.exe").Take(128).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                if (AppPaths.Normalize(file) == AppPaths.Normalize(target)) continue;
                string name = Path.GetFileNameWithoutExtension(file);
                if (Regex.IsMatch(name, "(?:hans|汉化|launcher|启动器)", RegexOptions.IgnoreCase) && !Regex.IsMatch(name, "uninstall|setup|update|patch", RegexOptions.IgnoreCase))
                {
                    // A generic launcher is often an internal helper, especially in IDEs.
                    // Only a bounded language-purpose token earns a proactive prompt.
                    bool languageHint = Regex.IsMatch(name, "(?:^|[-_. ])hans(?:$|[-_. ])|汉化", RegexOptions.IgnoreCase);
                    result.Add(new Candidate { Executable = file, SuggestOnTile = languageHint,
                        Evidence = languageHint ? "文件名含汉化／hans线索，尚未确认用途、版本兼容或来源安全。请按工具说明核对参数；保存不会运行。"
                            : "仅同目录及启动器名称线索，可能是内部辅助程序，不代表可独立启动。请先核对工具说明；不会自动添加或运行。" });
                }
            }
            return result;
        }
        internal static ProcessStartInfo StartInfo(AppItem app)
        {
            using (var prepared = Prepare(app)) return prepared.Info;
        }
        internal static PreparedLaunch Prepare(AppItem app)
        {
            if (!IsCustom(app)) return new PreparedLaunch { Info = new ProcessStartInfo(app.Path) { UseShellExecute = true } };
            // Snapshot the requested entry, then hold its verified identity through dispatch.
            string executable = app.LaunchExecutable, arguments = app.LaunchArguments, directory = app.LaunchDirectory, fingerprint = app.EntryFingerprint;
            FileStream held = Hold(executable);
            try
            {
                if (Fingerprint(held) != fingerprint) throw new IOException("此入口文件已更新／替换，请在启动入口中重新核对保存；未切换到原始入口。");
                if (!System.IO.Directory.Exists(directory)) throw new IOException("起始位置不存在，未启动其他入口。");
                return new PreparedLaunch { Held = held, Info = new ProcessStartInfo(executable, arguments) { WorkingDirectory = directory, UseShellExecute = true } };
            }
            catch { held.Dispose(); throw; }
        }
    }
}
