using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Clover
{
    static partial class SoftwareInventory
    {
        internal static bool OtherInstallation(Instance row)
        { return !row.IsComponent && !row.HiddenAssociation && (row.Registration != null || !string.IsNullOrEmpty(row.PackageName)); }

        static void AddRegistration(List<Instance> rows, RegistryScanner.Installation record)
        {
            RegistryScanner.Entry data = record.Metadata;
            string directory = LocalPath(data.InstallLocation);
            string executable = LocalPath(RegistryScanner.RegisteredIconExecutable(data));
            bool fromIcon = executable.Length > 0 && !SharedHost(executable) && !RegistryScanner.IsInstallerPath(executable)
                && !PortableScanner.IsUninstallEntry(data.DisplayName, executable);
            bool verifiedTarget = fromIcon && Probe(executable, false) == Confidence.Confirmed;
            string owned = SpecificDirectory(directory) && Probe(directory, true) == Confidence.Confirmed
                && (!verifiedTarget || Inside(executable, directory)) ? directory : "";
            bool inferredDirectory = false;
            if (directory.Length == 0 && verifiedTarget && !record.Msi && !record.Component)
            {
                string parent = Path.GetDirectoryName(executable);
                string uninstaller = RegisteredUninstallerPath(data.UninstallString);
                if (SpecificDirectory(parent) && uninstaller.Length != 0
                    && !Equal(executable, uninstaller) && Equal(parent, Path.GetDirectoryName(uninstaller))
                    && Probe(uninstaller, false) == Confidence.Confirmed)
                { owned = parent; inferredDirectory = true; }
            }
            bool targetFits = verifiedTarget && (!SpecificDirectory(directory) || Inside(executable, directory));
            Guid productCode;
            bool hasMsiCode = record.Msi && Guid.TryParse(record.Key, out productCode);
            string packageFamily = PackageFamily(record.PackageFullName);
            Instance row = packageFamily.Length == 0 ? null : rows.Find(r => Equal(r.PackageName, record.PackageFullName));
            if (row == null)
            {
                // HKCU uninstall records are usually mirrored between views. Machine views may
                // contain parallel installs even when both vendors chose the same key name.
                row = Unique(rows.Where(r => r.Registration != null && Equal(r.Scope, record.Scope)
                    && r.Registration.Component == record.Component && r.Registration.Msi == record.Msi
                    && Compatible(r.Version, data.Version) && Compatible(r.Publisher, data.Publisher)
                    && Compatible(LocalPath(r.Registration.Metadata.InstallLocation), directory)
                    && Compatible(LocalPath(RegistryScanner.RegisteredIconExecutable(r.Registration.Metadata)), executable)
                    && Equal(r.Registration.Key, record.Key)
                    && (hasMsiCode || Equal(r.Name, data.DisplayName)
                        && ((Equal(record.Scope, "当前用户") && SameValues(r.Registration.Metadata, data))
                            || (verifiedTarget && owned.Length > 0 && Equal(owned, r.OwnerDirectory) && r.Targets.Contains(executable))))));
            }
            if (row == null)
            {
                row = new Instance { Id = "registry:" + record.Scope + "|" + record.View + "|" + record.Key,
                    Registration = record, Name = data.DisplayName, Publisher = data.Publisher, Version = data.Version,
                    Kind = record.Component ? "系统／共享组件" : record.Msi ? "MSI 安装" : "Windows 安装登记", Scope = record.Scope };
                if (packageFamily.Length != 0)
                {
                    row.Id = "package:" + record.PackageFullName;
                    row.PackageName = record.PackageFullName;
                    row.Family = packageFamily;
                    row.Kind = record.Component ? "打包框架／共享组件" : "打包应用";
                    if (string.IsNullOrEmpty(row.Version)) row.Version = record.PackageFullName.Split('_')[1];
                }
                rows.Add(row);
            }
            if (string.IsNullOrEmpty(row.Version)) row.Version = data.Version;
            if (string.IsNullOrEmpty(row.Publisher)) row.Publisher = data.Publisher;
            row.Sources.Add("Windows 安装登记（" + record.Scope + "，" + record.View + "） · " + record.Key);
            row.Registrations.Add(record);
            if (!record.Component && string.IsNullOrEmpty(row.OwnerDirectory)) row.OwnerDirectory = owned;
            AddLocation(row, record.Component ? Purpose.Shared : Purpose.Program, directory, true,
                record.Component ? "登记的组件目录" : "登记的安装目录", "Windows 安装登记 InstallLocation",
                directory.Length > 0 && !SpecificDirectory(directory) ? Confidence.Pending : (Confidence?)null,
                noFilePreview: string.IsNullOrEmpty(owned) || record.Component,
                retainUnavailable: !record.Component && SpecificDirectory(directory) && (!verifiedTarget || Inside(executable, directory)));
            if (inferredDirectory) AddLocation(row, Purpose.Program, owned, true, "安装目录", "登记的程序和卸载器位于同一个专用目录");
            if (fromIcon)
            {
                if (targetFits) row.Targets.Add(executable);
                AddLocation(row, record.Component ? Purpose.Shared : Purpose.Program, executable, false,
                    "安装登记引用的图标文件", "Windows 安装登记 DisplayIcon，仅能证明登记引用",
                    verifiedTarget && !targetFits ? Confidence.Pending : (Confidence?)null);
            }
        }

        static bool SameValues(RegistryScanner.Entry a, RegistryScanner.Entry b)
        {
            return Equal(a.Version, b.Version) && Equal(a.Publisher, b.Publisher) && Equal(a.InstallDate, b.InstallDate)
                && Equal(a.DisplayIcon, b.DisplayIcon) && Equal(a.InstallLocation, b.InstallLocation) && Equal(a.UninstallString, b.UninstallString);
        }

        // Some installers omit InstallLocation. A dedicated folder with both registered
        // executables is useful evidence. Only extract the path; never run the command.
        internal static string RegisteredUninstallerPath(string command)
        {
            string text = (command ?? "").Trim();
            if (text.Length == 0 || text.IndexOfAny(new[] { '\0', '\n', '\r' }) >= 0) return "";
            string image;
            if (text[0] == '"')
            {
                int quote = text.IndexOf('"', 1);
                if (quote <= 1 || quote + 1 < text.Length && !char.IsWhiteSpace(text[quote + 1])) return "";
                image = text.Substring(1, quote - 1);
            }
            else
            {
                int end = text.IndexOfAny(new[] { ' ', '\t' });
                if (end < 0) end = text.Length;
                string suffix = text.Substring(end).TrimStart();
                string first = text.Substring(0, end);
                image = first.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    && (suffix.Length == 0 || suffix[0] == '/' || suffix[0] == '-' || suffix[0] == '"') ? first : text;
            }
            string path = LocalPath(image);
            return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && image.IndexOfAny(new[] { '"', '<', '>', '|', '\t' }) < 0
                && !SharedHost(path)
                && !new[] { "cmd", "powershell", "pwsh", "wscript", "cscript", "mshta", "reg", "wmic", "forfiles", "schtasks", "control", "conhost", "bash", "wsl", "python" }
                    .Any(n => Equal(n, Path.GetFileNameWithoutExtension(path)))
                && !SoftwareStorage.Contains(Environment.GetFolderPath(Environment.SpecialFolder.Windows), path) ? path : "";
        }

        static string PackageFamily(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return "";
            string[] parts = fullName.Split('_');
            Version version;
            if (parts.Length != 5 || parts[0].Length == 0 || parts[4].Length == 0 || !Version.TryParse(parts[1], out version)
                || fullName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "";
            return parts[0] + "_" + parts[4];
        }

        static void AddPackageEntry(List<Instance> rows, string aumid, string family, string name)
        {
            if (string.IsNullOrEmpty(family))
            {
                int separator = aumid.IndexOf('!');
                if (separator > 0) family = aumid.Substring(0, separator);
            }
            if (string.IsNullOrEmpty(family)) return;
            List<Instance> candidates = rows.Where(r => Equal(r.Family, family)).ToList();
            if (candidates.Count > 1) return;
            Instance row = candidates.Count == 1 ? candidates[0] : null;
            if (row == null)
            {
                row = new Instance { Id = "family:" + family, Name = name, Family = family,
                    Kind = "打包应用 · 版本待核实", Scope = "当前用户" };
                rows.Add(row);
                row.Sources.Add("Windows 应用列表 · " + family);
            }
            row.Aumids.Add(aumid);
        }

        static void AddPackageData(Instance row)
        {
            if (string.IsNullOrEmpty(row.Family) || row.Family.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || row.Family == "." || row.Family == "..") return;
            string appData = LocalPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            if (appData.Length == 0) return;
            string root = Path.Combine(appData, "Packages", row.Family);
            const string evidence = "Windows 包族的标准目录";
            AddPackageFolder(row, root, "LocalState", Purpose.Data, "本地用户数据", evidence);
            AddPackageFolder(row, root, "RoamingState", Purpose.Data, "漫游用户数据目录", evidence);
            AddPackageFolder(row, root, "Settings", Purpose.Configuration, "包配置目录", evidence);
            AddPackageFolder(row, root, "LocalCache", Purpose.Cache, "本地缓存", evidence);
            AddPackageFolder(row, root, "TempState", Purpose.Cache, "临时数据", evidence);
        }

        static void AddPackageFolder(Instance row, string root, string name, Purpose purpose, string use, string evidence)
        {
            string path = Path.Combine(root, name);
            Confidence status = Probe(path, true);
            if (status != Confidence.Pending) AddLocation(row, purpose, path, true, use, evidence, status,
                sharedScope: "当前账户下的同包族版本可能共用。");
        }

        static void AddProgramFolders(Instance row)
        {
            // A conventional folder name is a clue even inside a registered installation.
            // A generic "data" directory often ships with the app (e.g. Flutter assets).
            // Only a product rule can establish it as user data.
            AddProgramFolder(row, "userdata", Purpose.Data, "可能的用户数据");
            AddProgramFolder(row, "config", Purpose.Configuration, "可能的配置");
            AddProgramFolder(row, "cache", Purpose.Cache, "可能的缓存");
            AddProgramFolder(row, "logs", Purpose.Logs, "可能的日志");
        }

        static void AddProgramFolder(Instance row, string name, Purpose purpose, string use)
        {
            string path = Path.Combine(row.OwnerDirectory, name);
            Confidence status = Probe(path, true);
            if (status != Confidence.Pending)
                AddLocation(row, purpose, path, true, use, "目录存在；用途仅由目录名称推测", status == Confidence.Restricted ? status : Confidence.Pending,
                    presentUnverified: status == Confidence.Confirmed);
        }

        static Instance AddFileRow(List<Instance> rows, string file, string name, string kind, string scope)
        {
            var row = new Instance { Id = "file:" + file, Name = name, Kind = kind, Scope = scope };
            if (Probe(file, false) == Confidence.Confirmed)
            {
                row.Targets.Add(file);
                try
                {
                    var identity = FileVersionInfo.GetVersionInfo(file);
                    row.Version = (identity.ProductVersion ?? "").Trim();
                    row.Publisher = (identity.CompanyName ?? "").Trim();
                }
                catch (Exception ex) { if (!SoftwareStorage.FileReadError(ex)) throw; }
            }
            rows.Add(row);
            return row;
        }

        static void MergeEquivalentEntries(Instance row, Func<string, bool> hidden)
        {
            // Additional desktop and Start Menu copies can be discovered independently
            // of the panel. Keep the current panel action and explain these copies once.
            var actions = row.Entries.Where(e => !e.Custom && e.CanOpen && string.IsNullOrEmpty(e.Aumid)
                && !string.IsNullOrEmpty(e.Target) && !SharedHost(e.Target) && (hidden == null || !hidden(e.Path)))
                .GroupBy(e => ShortcutResolver.ActionKey(e.Target, e.Arguments, e.Directory, e.WindowStyle == 0 ? 1 : e.WindowStyle, e.RunAs));
            foreach (var group in actions.ToArray())
            {
                var ordered = group.OrderByDescending(e => e.FromTile).ThenByDescending(e => e.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                    .ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToArray();
                foreach (var extra in ordered.Skip(1).Where(e => !e.FromTile))
                {
                    row.MergedSources.Add(new MergedAppSource(extra.Path, extra.Name, extra.Source, AppDedup.SameAction));
                    row.Entries.Remove(extra);
                }
            }
        }

        static Instance Match(List<Instance> rows, Entry entry)
        {
            if (!string.IsNullOrEmpty(entry.Aumid)) return Unique(rows.Where(r => r.Aumids.Contains(entry.Aumid)));
            if (string.IsNullOrEmpty(entry.Target) || !entry.Custom && entry.Status != Confidence.Confirmed) return null;
            bool linked = !string.IsNullOrEmpty(entry.AssociatedTarget);
            string target = entry.Custom ? entry.Owner : linked ? entry.AssociatedTarget : entry.Target;
            if (string.IsNullOrEmpty(target) || SharedHost(target) && !string.IsNullOrWhiteSpace(entry.Arguments)) return null;
            Instance match = Unique(Claims(rows, target));
            if (match == null || match.Stale || match.Registration != null && match.Registration.Component
                || SharedHost(target) && !match.Targets.Contains(target)) return null;
            // An explicitly chosen alternate can be outside the owner's directory. A known
            // claim by a different installation still prevents cross-instance association.
            if (linked && (match.Registration == null || !match.Targets.Contains(target))) return null;
            if ((entry.Custom || linked) && Claims(rows, entry.Target).Any(r => r != match)) return null;
            return match;
        }

        static IEnumerable<Instance> Claims(IEnumerable<Instance> rows, string target)
        {
            return rows.Where(r => r.Targets.Contains(target) || Inside(target, r.OwnerDirectory));
        }

        static void MarkSharedLocations(List<Instance> rows)
        {
            foreach (Instance row in rows)
            foreach (Location location in row.Locations.Where(p => (p.Purpose == Purpose.Program || p.Purpose != Purpose.Shared && p.PresentUnverified)
                && p.CanInspect))
            {
                // The documented rule already carries its own scope; this check is for generic clues and program locations.
                if (location.Purpose != Purpose.Program && location.FromKnownRule) continue;
                bool shared = location.Directory ? rows.Any(other => other != row &&
                    (Inside(location.Path, other.OwnerDirectory) || Inside(other.OwnerDirectory ?? "", location.Path) ||
                    other.Locations.Any(p => p.Directory && (p.Purpose == Purpose.Program || p.Purpose == Purpose.Shared) && Equal(p.Path, location.Path))))
                    : Claims(rows, location.Path).Any(other => other != row);
                if (!shared) continue;
                location.Status = Confidence.Pending;
                location.PresentUnverified = false;
                location.SharedByOther = true;
                location.SharedScope = "其他安装实例也引用此位置，不能作为单个软件的位置处理。";
                location.Evidence += " · 归属有重叠";
            }
        }

        internal static bool OwnsStartup(Snapshot snapshot, Instance row, StartupManager.Entry entry)
        {
            if (snapshot == null || row == null || row.Stale || entry == null) return false;
            return OwnsExecutable(snapshot.Items, row, entry.Executable, entry.Arguments);
        }

        internal static bool OwnsExecutable(List<Instance> instances, Instance row, string executable, string arguments)
        {
            string target = LocalPath(executable);
            if (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || SharedHost(target)) return false;
            Instance match = Match(instances, new Entry { Target = target, Arguments = arguments, Status = Confidence.Confirmed });
            if (match == row) return true;
            // A user-confirmed alternate EXE can live outside the installation directory.
            if (match != null || Claims(instances, target).Any()) return false;
            return Unique(instances.Where(r => !r.Stale && r.Entries.Any(known => known.Custom && known.CanOpen
                && Equal(known.Target, target) && string.Equals(known.Arguments ?? "", arguments ?? "", StringComparison.Ordinal)))) == row;
        }

        internal static void AddLocation(Instance row, Purpose purpose, string path, bool directory, string use, string evidence, Confidence? status = null,
            bool knownRule = false, string sharedScope = null, bool presentUnverified = false, bool noFilePreview = false, bool entryTarget = false,
            bool retainUnavailable = false)
        {
            if (string.IsNullOrEmpty(path)) return;
            Confidence confidence = status ?? Probe(path, directory);
            var found = row.Locations.Find(p => p.Purpose == purpose && Equal(p.Path, path));
            if (found != null)
            {
                found.RetainUnavailable |= retainUnavailable;
                if (knownRule || entryTarget && !found.EntryTarget)
                {
                    found.Use = use;
                    if (found.Evidence != evidence) found.Evidence += "；" + evidence;
                    found.Status = confidence;
                    found.FromKnownRule = knownRule;
                    found.SharedScope = sharedScope;
                    found.PresentUnverified = presentUnverified;
                    found.NoFilePreview |= noFilePreview;
                    found.EntryTarget |= entryTarget;
                }
                return;
            }
            row.Locations.Add(new Location { Purpose = purpose, Path = path, Directory = directory, Use = use, Evidence = evidence,
                Status = confidence, FromKnownRule = knownRule, SharedScope = sharedScope, PresentUnverified = presentUnverified,
                NoFilePreview = noFilePreview, EntryTarget = entryTarget, RetainUnavailable = retainUnavailable });
        }

        internal static Location PrimaryLocation(Instance row)
        {
            return row.Locations.FirstOrDefault(p => p.Purpose == Purpose.Program && p.EntryTarget && p.Status == Confidence.Confirmed)
                ?? row.Locations.FirstOrDefault(p => p.Purpose == Purpose.Program && p.Status == Confidence.Confirmed)
                ?? row.Locations.FirstOrDefault(p => p.Purpose == Purpose.Program)
                ?? row.Locations.FirstOrDefault(p => p.Purpose == Purpose.Shared);
        }

        internal static Confidence Probe(string path, bool directory)
        {
            if (string.IsNullOrEmpty(path)) return Confidence.Pending;
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return ((attributes & FileAttributes.Directory) != 0) == directory ? Confidence.Confirmed : Confidence.Pending;
            }
            catch (UnauthorizedAccessException) { return Confidence.Restricted; }
            catch (System.Security.SecurityException) { return Confidence.Restricted; }
            catch (FileNotFoundException) { return Confidence.Pending; }
            catch (DirectoryNotFoundException) { return Confidence.Pending; }
            catch (IOException) { return Confidence.Restricted; }
        }

        internal static string LocalPath(string value)
        {
            string path = Environment.ExpandEnvironmentVariables((value ?? "").Trim().Trim('"').Trim());
            if (path.Length < 3 || !char.IsLetter(path[0]) || path[1] != ':' || (path[2] != '\\' && path[2] != '/')
                || path.IndexOf('"') >= 0 || path.IndexOf(':', 2) >= 0 || path.IndexOfAny(new[] { '*', '?', '\0' }) >= 0) return "";
            try { string full = Path.GetFullPath(path); return full.Length == 3 ? full : full.TrimEnd('\\', '/'); }
            catch (ArgumentException) { return ""; }
            catch (NotSupportedException) { return ""; }
            catch (PathTooLongException) { return ""; }
        }

        internal static bool SpecificDirectory(string path)
        {
            if (path.Length <= 3) return false;
            if (new[] { "Program Files", "Program Files (x86)", "ProgramData", "Windows", "Users", "WindowsApps", "Common Files", "System32",
                "SysWOW64", "Programs", "Software", "Portable", "Apps", "Tools" }.Any(n => Equal(n, Path.GetFileName(path)))) return false;
            return !new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.DesktopDirectory,
                Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.System }.Any(p => Equal(path, Environment.GetFolderPath(p)));
        }

        static bool SharedHost(string target)
        {
            string name = Path.GetFileNameWithoutExtension(target);
            return AppDedup.IsSharedHost(target) || new[] { "explorer", "msiexec", "svchost", "dllhost", "dotnet", "node", "java", "javaw",
                "update", "updater", "openwith", "applicationframehost", "taskhostw", "regsvr32" }.Any(n => Equal(n, name));
        }

        static bool Inside(string path, string directory)
        { return !string.IsNullOrEmpty(directory) && path.StartsWith(directory + "\\", StringComparison.OrdinalIgnoreCase); }

        static bool Compatible(string a, string b) { return string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || Equal(a, b); }
        internal static bool Equal(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        static Instance Unique(IEnumerable<Instance> items)
        {
            using (var it = items.GetEnumerator())
            {
                if (!it.MoveNext()) return null;
                Instance first = it.Current;
                return it.MoveNext() ? null : first;
            }
        }

        static void Sort(List<Instance> rows)
        {
            rows.Sort(delegate(Instance a, Instance b)
            {
                int order = StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name);
                if (order == 0) order = StringComparer.OrdinalIgnoreCase.Compare(a.Version, b.Version);
                return order != 0 ? order : StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id);
            });
        }

        internal static bool Matches(Instance item, string query)
        { return MatchRank(item, query) < SearchRanking.NoMatch; }

        // Software lookup uses the same name matching as app search, with extra fields
        // for distinguishing installations. Matching a directory or publisher alone
        // must not push the app the user named down the list.
        internal static int MatchRank(Instance item, string query, AppItem app = null)
        {
            query = NameMatch.Fold(query).Trim();
            if (query.Length == 0) return 0;
            var names = (app == null ? new[] { item.Name } : new[] { app.Name, item.Name }.Concat(app.AliasNames))
                .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            int best = NameRank(app == null ? item.Name : app.Name, query);
            if (best == 0) return best;
            foreach (string name in names)
            {
                int rank = NameRank(name, query);
                if (rank < SearchRanking.NoMatch) best = Math.Min(best, rank + 1);
            }
            if (best < SearchRanking.NoMatch) return best;

            var fields = new[] { item.Version, item.Publisher, item.Kind, item.Scope, item.OwnerDirectory, item.PortablePath,
                app == null ? null : app.Path, app == null ? null : app.InstallationTarget, app == null ? null : app.LaunchExecutable };
            bool nameMatched = false;
            foreach (string term in query.Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (names.Any(name => NameRank(name, term) < SearchRanking.NoMatch)) { nameMatched = true; continue; }
                if (fields.Any(value => Contains(value, term)) || item.Locations.Any(p => p.Purpose == Purpose.Program && Contains(p.Path, term))) continue;
                return SearchRanking.NoMatch;
            }
            return nameMatched ? 20 : 30;
        }

        static int NameRank(string name, string query)
        {
            int rank = SearchRanking.MatchTier(name, query);
            if (rank < SearchRanking.NoMatch) return rank;

            string term = NameMatch.Canonical(query);
            if (term.Length < 2) return SearchRanking.NoMatch;
            string[] words = NameMatch.Normalize(name).Split(' ');
            string compact = string.Concat(words);
            if (compact == term) return 4;
            if (compact.StartsWith(term, StringComparison.Ordinal)) return 5;
            // Visual Studio Code -> vsc / vs code / vscode, with no product-specific list.
            if (words.Length > 1 && words.All(word => word.Length > 0 && word[0] >= 'a' && word[0] <= 'z'))
            {
                string initials = string.Concat(words.Take(words.Length - 1).Select(word => word.Substring(0, 1)));
                if (term == initials + words[words.Length - 1][0] || term == initials + words[words.Length - 1]) return 6;
            }
            return SearchRanking.NoMatch;
        }

        static bool Contains(string value, string query)
        { return value != null && value.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0; }
    }
}
