using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Clover
{
    // Installations have their own identity. Launcher entries are associated after the scan.
    static partial class SoftwareInventory
    {
        internal enum Confidence { Confirmed, Pending, Restricted }
        internal enum Purpose { Program, Data, Configuration, Cache, Logs, Shared, Installer }

        internal sealed class Location
        {
            internal Purpose Purpose;
            internal string Path, Use, Evidence, SharedScope;
            internal bool Directory, PresentUnverified, NoFilePreview, EntryTarget, FromKnownRule;
            internal bool FromUser, RetainUnavailable, SharedByOther;
            internal Confidence Status;
            internal string StatusText { get { return Status == Confidence.Confirmed ? "已确认" : Status == Confidence.Restricted ? "读取受限" : "待核实"; } }
            internal bool CanInspect { get { return Status == Confidence.Confirmed || Status == Confidence.Pending && PresentUnverified; } }
            internal Location LastSeen()
            {
                var path = (Location)MemberwiseClone();
                path.Evidence += "（上次读取）";
                path.RetainUnavailable |= SoftwareStorage.Visible(this);
                if (path.Status != Confidence.Restricted) path.Status = Confidence.Pending;
                path.PresentUnverified = false;
                return path;
            }
        }

        internal sealed class Instance
        {
            internal string Id, Name, Version, Publisher, Kind, Scope, Family, PackageName, PortablePath, OwnerDirectory;
            internal RegistryScanner.Installation Registration;
            internal bool Stale;
            internal bool HiddenAssociation;
            internal readonly List<string> Sources = new List<string>();
            internal readonly List<Location> Locations = new List<Location>();
            internal readonly List<RegistryScanner.Installation> Registrations = new List<RegistryScanner.Installation>();
            internal readonly List<string> Dependencies = new List<string>();
            internal bool DependenciesRestricted;
            internal bool IsComponent { get { return Registration != null && Registration.Component || (Kind ?? "").StartsWith("打包框架", StringComparison.Ordinal); } }
            internal readonly HashSet<string> Targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            internal readonly HashSet<string> Aumids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            internal readonly List<Entry> Entries = new List<Entry>();
            internal readonly List<MergedAppSource> MergedSources = new List<MergedAppSource>();
            public string Title { get { return Name; } }
            public string Summary { get { return string.Join(" · ", new[] { Kind, Version, Scope, Stale ? "上次发现，待核实" : "" }.Where(s => !string.IsNullOrEmpty(s))); } }
            public string Position
            {
                get
                {
                    Location path = PrimaryLocation(this);
                    return path == null ? "程序位置未发现" : path.Path + (Stale ? " · 待核实" : path.Status == Confidence.Confirmed ? "" : " · " + path.StatusText);
                }
            }
        }

        internal sealed class Entry
        {
            internal string Name, Path, Target, Arguments, Directory, Purpose, Source, Owner, Aumid;
            internal string AssociatedTarget, Revision;
            internal IList<MergedAppSource> MergedSources;
            internal bool ExternalLauncher;
            internal bool Custom, CanOpen, Hidden, FromTile, FileEvidence;
            internal bool RunAs;
            internal int WindowStyle;
            internal Confidence Status;
            internal Entry Copy() { return (Entry)MemberwiseClone(); }
        }

        internal sealed class Package
        {
            internal string FullName, Family, Name, Version, Publisher, Directory;
            internal bool Framework, DirectoryRestricted, DependenciesRestricted;
            internal readonly List<string> Dependencies = new List<string>();
        }

        internal sealed class Snapshot
        {
            internal readonly List<Instance> Items = new List<Instance>();
            internal readonly List<string> Warnings = new List<string>();
            internal readonly Dictionary<string, Instance> Tiles = new Dictionary<string, Instance>(StringComparer.OrdinalIgnoreCase);
            internal int CompleteSources;

            internal void Warn(string source) { if (!Warnings.Contains(source)) Warnings.Add(source); }

            internal static Instance LastSeen(Instance item)
            {
                if (item.Stale) return item;
                var stale = new Instance { Id = item.Id, Name = item.Name, Version = item.Version, Publisher = item.Publisher,
                    Kind = item.Kind, Scope = item.Scope, PortablePath = item.PortablePath, OwnerDirectory = item.OwnerDirectory,
                    Family = item.Family, PackageName = item.PackageName, Registration = item.Registration, Stale = true,
                    HiddenAssociation = item.HiddenAssociation };
                stale.Targets.UnionWith(item.Targets);
                stale.Aumids.UnionWith(item.Aumids);
                stale.Sources.AddRange(item.Sources);
                stale.Registrations.AddRange(item.Registrations);
                stale.Dependencies.AddRange(item.Dependencies);
                stale.DependenciesRestricted = item.DependenciesRestricted;
                stale.Locations.AddRange(item.Locations.Select(path => path.LastSeen()));
                return stale;
            }

            internal void KeepPrevious(Snapshot previous)
            {
                if (previous == null || Warnings.Count == 0) return;
                var current = new HashSet<string>(Items.Select(item => item.Id), StringComparer.OrdinalIgnoreCase);
                foreach (Instance item in previous.Items)
                    if (!current.Contains(item.Id) && FindEquivalent(item) == null) Items.Add(LastSeen(item));
                foreach (Instance item in Items)
                    item.Entries.RemoveAll(entry => !(entry.FromTile && Equal(item.Id, "tile:" + entry.Path)) && Match(Items, entry) != item);
                foreach (string path in Tiles.Where(tile => !tile.Value.Entries.Any(e => e.FromTile && Equal(e.Path, tile.Key))).Select(tile => tile.Key).ToArray())
                    Tiles.Remove(path);
                MarkSharedLocations(Items);
                Sort(Items);
            }

            internal Instance FindEquivalent(Instance previous)
            {
                if (previous == null) return null;
                Instance same = Items.Find(item => Equal(item.Id, previous.Id));
                if (same != null)
                {
                    if (same.Registration != null && previous.Registration != null &&
                        (!Compatible(same.Version, previous.Version) ||
                            !Compatible(LocalPath(same.Registration.Metadata.InstallLocation), LocalPath(previous.Registration.Metadata.InstallLocation)) ||
                            !Compatible(LocalPath(RegistryScanner.RegisteredIconExecutable(same.Registration.Metadata)), LocalPath(RegistryScanner.RegisteredIconExecutable(previous.Registration.Metadata))))) return null;
                    return same;
                }
                if (previous.Id.StartsWith("family:", StringComparison.Ordinal))
                    return Unique(Items.Where(item => !item.Stale && Equal(item.Family, previous.Family)));
                if (!previous.Id.StartsWith("file:", StringComparison.Ordinal)) return null;
                Instance exact = Unique(Claims(Items, previous.Id.Substring(5)));
                return exact != null && !exact.Stale && exact.Targets.Contains(previous.Id.Substring(5)) ? exact : null;
            }
        }

        internal static void Build(Snapshot snapshot, IEnumerable<RegistryScanner.Installation> registrations,
            IEnumerable<Package> packages, IEnumerable<StoreAppScanner.Entry> shellApps,
            IEnumerable<SoftwarePortable.Registration> portable, IEnumerable<Entry> discovery, Func<string, bool> hidden = null)
        {
            var rows = snapshot.Items;
            foreach (Package package in packages.OrderBy(p => p.FullName, StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(package.FullName) || rows.Any(r => Equal(r.PackageName, package.FullName))) continue;
                var row = new Instance { Id = "package:" + package.FullName, PackageName = package.FullName, Family = package.Family,
                    Name = package.Name, Version = package.Version, Publisher = package.Publisher,
                    Kind = package.Framework ? "打包框架／共享组件" : "打包应用", Scope = "当前用户" };
                if (!package.Framework && !package.DirectoryRestricted && !string.IsNullOrEmpty(package.Directory)
                    && SpecificDirectory(package.Directory) && Probe(package.Directory, true) == Confidence.Confirmed)
                    row.OwnerDirectory = package.Directory;
                row.Sources.Add("Windows 包登记 · " + package.FullName);
                row.Dependencies.AddRange(package.Dependencies.Distinct(StringComparer.OrdinalIgnoreCase));
                row.DependenciesRestricted = package.DependenciesRestricted;
                AddLocation(row, package.Framework ? Purpose.Shared : Purpose.Program, package.Directory, true,
                    package.Framework ? "框架安装目录" : "包安装目录", "Windows 包登记", package.DirectoryRestricted ? Confidence.Restricted : (Confidence?)null,
                    retainUnavailable: !package.Framework && !string.IsNullOrEmpty(package.Directory) && SpecificDirectory(package.Directory));
                if (package.DirectoryRestricted && string.IsNullOrEmpty(package.Directory))
                    row.Sources.Add("包安装目录读取受限");
                rows.Add(row);
            }
            foreach (RegistryScanner.Installation record in registrations.OrderBy(r => r.Scope, StringComparer.Ordinal)
                .ThenBy(r => r.View, StringComparer.Ordinal).ThenBy(r => r.Key, StringComparer.OrdinalIgnoreCase))
                AddRegistration(rows, record);

            var packagedActions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (StoreAppScanner.Entry app in shellApps)
            {
                if (!app.IsRealStore || string.IsNullOrWhiteSpace(app.Aumid)) continue;
                packagedActions.Add(app.Aumid);
                AddPackageEntry(rows, app.Aumid, app.PackageFamilyName, app.DisplayName);
            }

            foreach (SoftwarePortable.Registration record in portable)
            {
                string file = record.Path;
                Instance row = Unique(rows.Where(r => r.Targets.Contains(file)));
                if (row == null) row = AddFileRow(rows, file, record.Name, "便携／手动登记", "当前用户");
                row.PortablePath = file;
                if (string.IsNullOrEmpty(row.Version)) row.Version = record.Version;
                if (string.IsNullOrEmpty(row.Publisher)) row.Publisher = record.Publisher;
                row.Sources.Add("手动登记 · 原位置 EXE");
                AddLocation(row, Purpose.Program, file, false, "登记的程序文件", "手动登记时核对的原位置");
            }

            Entry[] entries = discovery.ToArray();
            SoftwareDetails.LinkSparseRegistrations(rows, entries);
            foreach (Entry entry in entries.Where(e => !e.Custom && e.Status == Confidence.Confirmed && string.IsNullOrEmpty(e.Aumid)))
            {
                string owner = entry.AssociatedTarget ?? "";
                bool fromCatalog = owner.Length > 0;
                entry.AssociatedTarget = null;
                if (!fromCatalog) owner = AppDedup.ProxyIconTarget(entry.Path, entry.Target);
                if (owner.Length == 0 || Equal(owner, entry.Target)) continue;
                Instance installation = Unique(Claims(rows, owner));
                if (installation != null && !installation.IsComponent && installation.Registration != null
                    && installation.Targets.Contains(owner) && !Claims(rows, entry.Target).Any(row => row != installation)
                    && (fromCatalog || AppDedup.ProxyLabelMatches(entry.Name, installation.Name, installation.Version)))
                {
                    entry.AssociatedTarget = owner;
                    entry.ExternalLauncher = !Equal(Path.GetDirectoryName(owner), Path.GetDirectoryName(entry.Target));
                    if (entry.ExternalLauncher && entry.Purpose == "原有启动入口") entry.Purpose = "代理启动";
                }
            }
            foreach (Entry entry in entries.Where(e => e.FileEvidence && !e.Custom && !e.Hidden))
            {
                if (!string.IsNullOrEmpty(entry.Aumid)) continue;
                if (string.IsNullOrEmpty(entry.Target) || entry.Status != Confidence.Confirmed) continue;
                Instance matched = Match(rows, entry);
                if (matched == null && string.IsNullOrEmpty(entry.AssociatedTarget) && !Claims(rows, entry.Target).Any())
                {
                    // Arguments affect how the shortcut starts, not which executable is on disk.
                    // Generic hosts still cannot establish an installation for the app they run.
                    if (SharedHost(entry.Target)) continue;
                    matched = AddFileRow(rows, entry.Target, entry.Name, entry.Source == "便携识别" ? "便携发现 · 待核实" : "程序发现 · 待核实", "范围未核实");
                }
                if (matched != null)
                {
                    if (!matched.Sources.Contains(entry.Source)) matched.Sources.Add(entry.Source);
                    if (!entry.ExternalLauncher)
                        AddLocation(matched, Purpose.Program, entry.Target, false, "入口指向的程序文件", entry.Source + "目标", entryTarget: true);
                }
            }

            foreach (Entry entry in entries)
            {
                Instance row = Match(rows, entry);
                if (row == null && entry.FromTile && !entry.Hidden && (entry.Custom && !string.IsNullOrEmpty(entry.Revision)
                    || !string.IsNullOrEmpty(entry.Aumid) && !packagedActions.Contains(entry.Aumid) && !StoreAppScanner.LooksLikePackageAumid(entry.Aumid)))
                {
                    // A user entry remains manageable if its EXE disappears. A system
                    // shell action can also have no separate installation record.
                    row = new Instance { Id = "tile:" + entry.Path, Name = entry.Name, Kind = entry.Custom ? null : "Windows 应用入口" };
                    rows.Add(row);
                }
                if (row == null) continue;
                if (entry.Hidden) { row.HiddenAssociation = true; continue; }
                if (!string.IsNullOrEmpty(entry.Aumid)) entry.Status = Confidence.Confirmed;
                if (!entry.Custom && !string.IsNullOrEmpty(entry.Target) && !entry.FromTile)
                {
                    if (!row.Sources.Contains(entry.Source)) row.Sources.Add(entry.Source);
                    if (!entry.ExternalLauncher)
                        AddLocation(row, Purpose.Program, entry.Target, false, "入口指向的程序文件", entry.Source + "目标", entryTarget: true);
                }
                if (entry.FromTile) snapshot.Tiles[entry.Path] = row;
                if (entry.MergedSources != null)
                    foreach (var source in entry.MergedSources)
                        if ((hidden == null || !hidden(source.Path)) && !row.MergedSources.Any(s => Equal(s.Path, source.Path))) row.MergedSources.Add(source);
                int old = row.Entries.FindIndex(previous => Equal(previous.Path, entry.Path));
                if (old < 0) row.Entries.Add(entry);
                else if (entry.FromTile) row.Entries[old] = entry;
            }
            foreach (Instance row in rows)
            {
                MergeEquivalentEntries(row, hidden);
                if (hidden != null && (row.Targets.Any(hidden) || row.Aumids.Any(a => hidden(AppPaths.FromAumid(a))))) row.HiddenAssociation = true;
                if (!row.IsComponent) AddPackageData(row);
                if (row.Registration != null && !string.IsNullOrEmpty(row.OwnerDirectory) && !rows.Any(other => other != row &&
                    !string.IsNullOrEmpty(other.OwnerDirectory) && (Equal(other.OwnerDirectory, row.OwnerDirectory)
                    || Inside(row.OwnerDirectory, other.OwnerDirectory) || Inside(other.OwnerDirectory, row.OwnerDirectory))))
                    AddProgramFolders(row);
                string path = row.PortablePath;
                if (string.IsNullOrEmpty(path) || !row.Id.StartsWith("file:", StringComparison.Ordinal) || !row.Targets.Contains(path)
                    || row.Entries.Any(e => e.CanOpen) || (hidden != null && hidden(path))) continue;
                var selected = new Entry { Path = path, Target = path, Name = row.Name, Source = "手动登记",
                    Purpose = "登记的程序文件", CanOpen = true, Status = Confidence.Confirmed,
                    Arguments = "", Directory = "", Owner = "" };
                if (Match(rows, selected) == row) row.Entries.Add(selected);
            }
            SoftwareDetails.AddKnownLocations(rows);
            MarkSharedLocations(rows);
            Sort(rows);
        }

    }
}
