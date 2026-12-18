using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;

namespace Clover
{
    static class SoftwareDiscovery
    {
        internal static SoftwareInventory.Snapshot Scan(string baseDir, IList<AppItem> tiles)
        {
            var result = new SoftwareInventory.Snapshot();
            var hidden = HiddenApps.Load(baseDir);
            var hiddenTiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (AppItem tile in tiles.Where(t => t != null && (t.Hidden || t.PanelSuppressed)))
            {
                hiddenTiles.Add(tile.Path);
                foreach (string alias in tile.AliasPaths) hiddenTiles.Add(alias);
            }
            Func<string, bool> isHidden = path => hiddenTiles.Contains(path) || hidden.IsHidden(path);

            var registrations = Read(result, "Windows 安装登记", () => RegistryScanner.ReadInstallations(result.Warn));
            var packages = Read(result, "Windows 包登记", () => ReadPackages(result.Warn));
            var shell = Read(result, "Windows 应用列表", delegate
            {
                var stats = new StoreAppScanner.Stats();
                var entries = StoreAppScanner.Scan(stats);
                if (stats.Unavailable) result.Warn("Windows 应用列表");
                else if (stats.Unreadable > 0) result.Warn("Windows 应用列表（部分入口）");
                return entries;
            });
            var portable = Read(result, "便携登记", () => SoftwarePortable.Read(baseDir, result.Warn), false);
            var discovered = Read(result, "开始菜单", () => ReadStartMenu(result.Warn, isHidden));
            discovered.AddRange(Read(result, "桌面快捷方式", () => ReadDesktop(result.Warn, isHidden), false));
            discovered.AddRange(Read(result, "便携目录", () => PortableScanner.Discover(baseDir, result.Warn)
                .Where(item => !isHidden(item.Path)).Select(item => Describe(item.Name, item.Path, "便携识别", false, fileEvidence: true)).ToList(), false));
            discovered.AddRange(Read(result, "既有应用发现记录", () => ReadDiscovered(baseDir, "apps.json", true, isHidden, result.Warn), false));
            discovered.AddRange(Read(result, "手工添加的面板入口", () => ReadDiscovered(baseDir, "manual-apps.json", false, isHidden, result.Warn), false));
            foreach (StoreAppScanner.Entry entry in shell.Where(e => e.IsRealStore))
                discovered.Add(Describe(entry.DisplayName, entry.LaunchPath, "Windows 应用列表", isHidden(entry.LaunchPath)));
            // The catalog already reconciled these sources with the retained entry. Keep the
            // explanation in the dossier without presenting the alias as another launch action.
            var mergedPaths = new HashSet<string>(tiles.Where(t => t != null)
                .SelectMany(t => t.MergedSources).Select(s => AppPaths.Normalize(s.Path)), StringComparer.OrdinalIgnoreCase);
            discovered.RemoveAll(e => mergedPaths.Contains(AppPaths.Normalize(e.Path)));
            var observed = new Dictionary<string, SoftwareInventory.Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (SoftwareInventory.Entry entry in discovered) if (!observed.ContainsKey(entry.Path)) observed.Add(entry.Path, entry);
            foreach (AppItem tile in tiles)
            {
                if (tile == null || string.IsNullOrWhiteSpace(tile.Path) || !tile.Launchable) continue;
                string source = LaunchEntries.IsCustom(tile) ? "归位自定义入口"
                    : tile.Source == AppPaths.SourceRegistry ? "安装登记推断的面板入口"
                    : tile.Source == AppPaths.SourcePortable ? "便携识别" : AppPaths.IsShellPath(tile.Path) ? "Windows 应用列表" : "面板已有入口";
                SoftwareInventory.Entry known;
                var entry = !LaunchEntries.IsCustom(tile) && observed.TryGetValue(tile.Path, out known) ? known.Copy()
                    : Describe(tile.Name, tile.Path, source, isHidden(tile.Path), tile, fileEvidence: !LaunchEntries.IsCustom(tile));
                entry.Name = tile.Name;
                entry.Hidden |= isHidden(tile.Path);
                entry.FromTile = true;
                entry.MergedSources = tile.MergedSources;
                entry.AssociatedTarget = SoftwareInventory.LocalPath(tile.InstallationTarget);
                if (tile.MergedSources.Any(s => s.Reason.StartsWith(AppDedup.SettingsEntry, StringComparison.Ordinal)))
                    entry.Purpose = "打开输入法设置";
                if (entry.Target.Length == 0 && string.IsNullOrEmpty(entry.Aumid) && !string.IsNullOrEmpty(tile.Aumid))
                { entry.Aumid = tile.Aumid; entry.Purpose = "Windows 应用入口"; entry.CanOpen = !entry.Hidden; }
                if (!entry.Custom && entry.CanOpen && !string.IsNullOrEmpty(entry.Target)) entry.FileEvidence = true;
                discovered.Add(entry);
            }
            SoftwareInventory.Build(result, registrations, packages, shell, portable, discovered, isHidden);
            SoftwareUserLocations.Apply(baseDir, result);
            return result;
        }

        static List<T> Read<T>(SoftwareInventory.Snapshot result, string source, Func<List<T>> work, bool countEmpty = true)
        {
            int warnings = result.Warnings.Count;
            try
            {
                List<T> items = work();
                if (items.Count != 0 || countEmpty && result.Warnings.Count == warnings) result.CompleteSources++;
                return items;
            }
            catch (Exception ex)
            {
                result.Warn(source);
                Log.Hook(ex, "扫描软件管理 · " + source);
                return new List<T>();
            }
        }

        internal static List<SoftwareInventory.Package> ReadPackages(Action<string> warning)
        {
            const string runtime = ", ContentType=WindowsRuntime";
            Type managerType = Type.GetType("Windows.Management.Deployment.PackageManager, Windows.Management.Deployment" + runtime, true);
            Type packageType = Type.GetType("Windows.ApplicationModel.Package, Windows.ApplicationModel" + runtime, true);
            object manager = Activator.CreateInstance(managerType);
            var packages = (IEnumerable)managerType.GetMethod("FindPackagesForUser", new[] { typeof(string) }).Invoke(manager, new object[] { "" });
            var result = new List<SoftwareInventory.Package>();
            try
            {
                foreach (object package in packages)
                {
                    try
                    {
                        if (TrueProperty(packageType, package, "IsResourcePackage")) continue;
                        PropertyInfo idProperty = packageType.GetProperty("Id");
                        Type idType = idProperty.PropertyType;
                        object id = idProperty.GetValue(package, null);
                        object version = idType.GetProperty("Version").GetValue(id, null);
                        string name = TextProperty(idType, id, "Name");
                        var record = new SoftwareInventory.Package
                        {
                            FullName = TextProperty(idType, id, "FullName"), Family = TextProperty(idType, id, "FamilyName"),
                            Name = name, Framework = TrueProperty(packageType, package, "IsFramework"),
                            Version = PackageVersion(version), Publisher = OptionalText(packageType, package, "PublisherDisplayName"),
                        };
                        string display = OptionalText(packageType, package, "DisplayName");
                        if (!string.IsNullOrWhiteSpace(display) && !display.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) record.Name = display;
                        PropertyInfo location = packageType.GetProperty("InstalledLocation");
                        try { record.Directory = SoftwareInventory.LocalPath(TextProperty(location.PropertyType, location.GetValue(package, null), "Path")); }
                        catch (Exception ex)
                        {
                            record.DirectoryRestricted = true;
                            warning("Windows 包登记（部分程序位置读取受限）");
                            Exception inner = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                            if (inner is FileNotFoundException || inner is DirectoryNotFoundException)
                                Log.Diagnostic("读取包安装位置（系统虚拟包无实体目录）: " + record.Family);
                            else
                                Log.Hook(ex, "读取包安装位置");
                        }
                        if (!record.Framework) ReadPackageDependencies(packageType, package, idProperty, record);
                        result.Add(record);
                    }
                    catch (Exception ex) { warning("Windows 包登记（部分记录）"); Log.Hook(ex, "读取包身份"); }
                }
            }
            catch (Exception ex) { warning("Windows 包登记（枚举未完成）"); Log.Hook(ex, "枚举包身份"); }
            return result;
        }

        static void ReadPackageDependencies(Type packageType, object package, PropertyInfo idProperty, SoftwareInventory.Package record)
        {
            try
            {
                var property = packageType.GetProperty("Dependencies");
                if (property == null) { record.DependenciesRestricted = true; return; }
                foreach (object dependency in (IEnumerable)property.GetValue(package, null))
                {
                    if (record.Dependencies.Count == 128) { record.DependenciesRestricted = true; break; }
                    string name = TextProperty(idProperty.PropertyType, idProperty.GetValue(dependency, null), "FullName");
                    if (!string.IsNullOrEmpty(name)) record.Dependencies.Add(name);
                }
            }
            catch (Exception ex)
            {
                record.DependenciesRestricted = true;
                Log.Hook(ex, "读取包依赖");
            }
        }

        static string PackageVersion(object value)
        {
            if (value == null) return "";
            Type type = value.GetType();
            return string.Join(".", new[] { "Major", "Minor", "Build", "Revision" }.Select(part =>
            {
                FieldInfo field = type.GetField(part);
                return Convert.ToString(field != null ? field.GetValue(value) : type.GetProperty(part).GetValue(value, null));
            }));
        }

        static bool TrueProperty(Type type, object target, string key)
        {
            PropertyInfo property = type.GetProperty(key);
            return property != null && Equals(property.GetValue(target, null), true);
        }

        static string TextProperty(Type type, object target, string key)
        { return Convert.ToString(type.GetProperty(key).GetValue(target, null)) ?? ""; }

        static string OptionalText(Type type, object target, string key)
        {
            try { return TextProperty(type, target, key); }
            catch (TargetInvocationException) { return ""; }
        }

        static List<SoftwareInventory.Entry> ReadStartMenu(Action<string> warning, Func<string, bool> hidden)
        {
            var result = new List<SoftwareInventory.Entry>();
            var pending = new Queue<string>();
            foreach (var folder in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
            {
                string path = Environment.GetFolderPath(folder);
                if (path.Length > 0) pending.Enqueue(path);
            }
            int visited = 0;
            while (pending.Count != 0)
            {
                if (++visited > 4000 || result.Count >= 6000) { warning("开始菜单（达到读取上限）"); break; }
                string directory = pending.Dequeue();
                if (AppPaths.InStartupFolder(directory)) continue;
                try
                {
                    foreach (string child in Directory.EnumerateDirectories(directory))
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) pending.Enqueue(child);
                    foreach (string link in Directory.EnumerateFiles(directory, "*.lnk"))
                    {
                        if (result.Count >= 6000) { warning("开始菜单（达到读取上限）"); break; }
                        string name = Path.GetFileNameWithoutExtension(link);
                        if (PortableScanner.IsUninstallEntry(name, null)) continue;
                        var entry = Describe(name, link, "开始菜单", hidden(link), fileEvidence: true);
                        if (entry.Target.Length == 0 && string.IsNullOrEmpty(entry.Aumid)) continue;
                        result.Add(entry);
                    }
                }
                catch (DirectoryNotFoundException) { }
                catch (Exception ex) { warning("开始菜单（部分目录读取受限）"); Log.Hook(ex, "读取开始菜单程序入口"); }
            }
            return result;
        }

        static List<SoftwareInventory.Entry> ReadDesktop(Action<string> warning, Func<string, bool> hidden)
        {
            var result = new List<SoftwareInventory.Entry>();
            foreach (var location in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory })
            {
                string directory = SoftwareInventory.LocalPath(Environment.GetFolderPath(location));
                if (directory.Length == 0) continue;
                try
                {
                    int visited = 0;
                    foreach (string link in Directory.EnumerateFiles(directory, "*.lnk"))
                    {
                        if (++visited > 1024) { warning("桌面快捷方式（达到读取上限）"); break; }
                        string name = Path.GetFileNameWithoutExtension(link);
                        if (PortableScanner.IsUninstallEntry(name, null)) continue;
                        var entry = Describe(name, link, location == Environment.SpecialFolder.CommonDesktopDirectory ? "公共桌面" : "当前用户桌面", hidden(link));
                        // A desktop link can confirm an association, but doesn't establish a new install by itself.
                        if (entry.Target.Length != 0 || !string.IsNullOrEmpty(entry.Aumid)) result.Add(entry);
                    }
                }
                catch (DirectoryNotFoundException) { }
                catch (Exception ex) { warning("桌面快捷方式（部分读取受限）"); Log.Hook(ex, "读取桌面快捷方式"); }
            }
            return result;
        }

        static List<SoftwareInventory.Entry> ReadDiscovered(string baseDir, string name, bool nativeCache,
            Func<string, bool> hidden, Action<string> warning)
        {
            string path = Path.Combine(baseDir, "config", name);
            JsonIO.ReadResult read = JsonIO.ReadDetailed(path);
            var result = new List<SoftwareInventory.Entry>();
            if (!read.Success)
            {
                if (read.PrimaryError != "文件不存在" || read.BackupError != "文件不存在") warning(name);
                return result;
            }
            if (read.UsedBackup) warning(name + "（来自备份）");
            var data = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(read.Text);
            object apps;
            if (data == null || !data.TryGetValue("apps", out apps) || !(apps is IList)) { warning(name); return result; }
            foreach (object item in JsonIO.AsArray(apps))
            {
                var row = item as Dictionary<string, object>;
                if (row == null) { warning(name); continue; }
                string found = Value(row, "path"), title = Value(row, "name");
                if (string.IsNullOrWhiteSpace(found) || string.IsNullOrWhiteSpace(title) || hidden(found)) continue;
                if (nativeCache && AppPaths.InStartupFolder(found)) continue;
                bool portable = nativeCache && (Value(row, "folder") == PortableScanner.FolderMarker || Value(row, "source") == AppPaths.SourcePortable);
                if (nativeCache && !portable && !found.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(Describe(title, found, portable ? "便携识别" : nativeCache ? "已发现的快捷方式" : "手工添加的面板入口", false, fileEvidence: true));
            }
            return result;
        }

        static string Value(Dictionary<string, object> data, string key)
        { object value; return data.TryGetValue(key, out value) ? Convert.ToString(value) ?? "" : ""; }

        internal static SoftwareInventory.Entry Describe(string name, string path, string source, bool hidden, AppItem tile = null, bool fileEvidence = false)
        {
            var entry = new SoftwareInventory.Entry { Name = name, Path = path, Source = source, Hidden = hidden, FileEvidence = fileEvidence,
                Target = "", Arguments = "", Directory = "", Owner = "", Purpose = "原有启动入口", Status = SoftwareInventory.Confidence.Pending };
            if (AppPaths.IsShellPath(path))
            {
                entry.Aumid = AppPaths.ExtractAumid(path);
                entry.Purpose = "Windows 应用入口";
                // Build only attaches AUMIDs that match the live package/AppsFolder evidence.
                entry.CanOpen = !hidden;
                return entry;
            }

            entry.Custom = LaunchEntries.IsCustom(tile);
            if (entry.Custom)
            {
                entry.Target = SoftwareInventory.LocalPath(tile.LaunchExecutable);
                entry.Arguments = tile.LaunchArguments ?? "";
                entry.Directory = tile.LaunchDirectory ?? "";
                entry.Purpose = tile.EntryPurpose;
                entry.Owner = SoftwareInventory.LocalPath(tile.EntryOwner);
                entry.Revision = tile.EntryRevision;
            }
            else if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                ShortcutResolver.Link link = ShortcutResolver.Read(path);
                if (link == null) return entry;
                entry.RunAs = link.RunAs;
                entry.WindowStyle = link.WindowStyle;
                entry.Arguments = link.Arguments;
                entry.Directory = link.WorkingDirectory;
                if (AppPaths.IsShellPath(link.Target))
                {
                    entry.Aumid = AppPaths.ExtractAumid(link.Target);
                    entry.CanOpen = !hidden;
                    entry.Purpose = "Windows 应用入口";
                    return entry;
                }
                entry.Target = SoftwareInventory.LocalPath(link.Target);
                if (System.Text.RegularExpressions.Regex.IsMatch(name + " " + Path.GetFileName(entry.Target), @"汉化|(?:^|[\s._-])hans(?:$|[\s._-])", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    entry.Purpose = "汉化入口（名称线索）";
            }
            else entry.Target = SoftwareInventory.LocalPath(path);

            if (!entry.Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !entry.Custom && PortableScanner.IsUninstallEntry(name, entry.Target))
            { entry.Target = ""; return entry; }
            entry.Status = SoftwareInventory.Probe(entry.Target, false);
            entry.CanOpen = !hidden && entry.Status == SoftwareInventory.Confidence.Confirmed;
            return entry;
        }
    }
}
