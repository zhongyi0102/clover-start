using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Instance = Clover.SoftwareInventory.Instance;
using Location = Clover.SoftwareInventory.Location;
using Purpose = Clover.SoftwareInventory.Purpose;

namespace Clover
{
    static class SoftwareStorage
    {
        const int DepthLimit = 80;

        [Flags]
        internal enum Issue
        {
            None = 0, DriveUnavailable = 1, Restricted = 2, Missing = 4, Link = 8, OnlineOnly = 16, Limit = 32,
            Shared = 64, UnsupportedDrive = 128, Unverified = 256, UnknownProgram = 512, Changed = 1024, ReadError = 2048,
        }

        internal sealed class Size
        {
            internal long Bytes;
            internal bool Read;
            internal Issue Issues;
            internal bool Partial { get { return Issues != Issue.None; } }
            internal void Add(Size other)
            { Bytes += other.Bytes; Read |= other.Read; Issues |= other.Issues; }
        }

        internal sealed class Report
        {
            internal readonly Size Total = new Size();
            internal readonly Dictionary<string, Size> Paths = new Dictionary<string, Size>(StringComparer.OrdinalIgnoreCase);
            internal readonly HashSet<string> SharedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            internal Issue ProgramIssues;
            internal bool IncludesData;
        }

        sealed class Scan
        {
            internal readonly Stopwatch Time = Stopwatch.StartNew();
            internal readonly CancellationToken Token;
            internal int Remaining;
            internal Scan(CancellationToken token, int entryLimit) { Token = token; Remaining = entryLimit; }
            internal bool Exhausted { get { return Remaining <= 0 || Time.ElapsedMilliseconds >= 6500; } }
            internal bool Take(int depth)
            {
                Token.ThrowIfCancellationRequested();
                if (depth >= DepthLimit || Exhausted) return false;
                Remaining--;
                return true;
            }
        }

        internal static bool Contains(string directory, string path)
        {
            return !string.IsNullOrEmpty(directory) && path != null && (SoftwareInventory.Equal(directory, path)
                || path.StartsWith(directory.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        }

        internal static bool Overlaps(Location first, Location second)
        {
            return SoftwareInventory.Equal(first.Path, second.Path) || first.Directory && Contains(first.Path, second.Path)
                || second.Directory && Contains(second.Path, first.Path);
        }

        internal static bool Visible(Location path)
        {
            if (path.Purpose == Purpose.Program || path.Purpose == Purpose.Shared || path.Purpose == Purpose.Installer) return false;
            return path.FromUser || path.CanInspect || path.RetainUnavailable || path.SharedByOther
                || path.Status == SoftwareInventory.Confidence.Restricted;
        }

        internal static Location InstallLocation(Instance row)
        {
            return row.Locations.FirstOrDefault(p => p.Purpose == Purpose.Program && p.Directory && SoftwareInventory.Equal(p.Path, row.OwnerDirectory))
                ?? row.Locations.FirstOrDefault(p => p.Purpose == Purpose.Program && p.Directory && p.Path.Length > 3
                    && !p.CanInspect && (p.RetainUnavailable || p.Status == SoftwareInventory.Confidence.Restricted));
        }

        internal static string InstallPath(Instance row)
        {
            var folder = InstallLocation(row);
            return folder == null ? "" : folder.Path;
        }

        internal static Location ProgramDirectory(Instance row)
        {
            var installed = InstallLocation(row);
            if (installed != null) return installed;
            var exe = row.Locations.FirstOrDefault(p => p.Purpose == Purpose.Program && !p.Directory && p.CanInspect && row.Targets.Contains(p.Path));
            return exe == null ? null : new Location { Path = Path.GetDirectoryName(exe.Path), Directory = true,
                Status = SoftwareInventory.Confidence.Confirmed };
        }

        static bool ClaimedByOther(IEnumerable<Instance> items, Instance row, Location path)
        {
            // A suite can list an unowned parent folder. Don't count the whole suite, but
            // allow an individually matched executable unless another instance actually claims it.
            bool exactProgram = path.Purpose == Purpose.Program && !path.Directory && row.Targets.Contains(path.Path);
            return items.Any(other => !ReferenceEquals(row, other) && !SoftwareInventory.Equal(row.Id, other.Id)
                && ((other.Locations.Any(p => p.Path.Length != 0 && p.Purpose != Purpose.Installer && Overlaps(path, p)
                    && (p.Purpose != Purpose.Program || !p.Directory || p.CanInspect && !exactProgram || SoftwareInventory.Equal(p.Path, other.OwnerDirectory)
                        || SoftwareInventory.Equal(p.Path, path.Path))))
                    || (path.Directory ? other.Targets.Any(target => Contains(path.Path, target)) : other.Targets.Contains(path.Path))));
        }

        internal static Report Measure(SoftwareInventory.Snapshot inventory, Instance row, CancellationToken token, int entryLimit = 300000)
        {
            var report = new Report();
            if (row.Stale) return report;
            var install = InstallLocation(row);
            var paths = row.Locations.Where(p => Visible(p) || p.Purpose == Purpose.Program && (p.Directory
                ? p == install
                : row.Targets.Contains(p.Path))).ToArray();
            var state = new Scan(token, entryLimit);
            var eligible = new List<Location>();
            var unavailable = new Dictionary<string, Size>(StringComparer.OrdinalIgnoreCase);
            foreach (var samePath in paths.GroupBy(p => p.Path, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                var path = samePath.OrderByDescending(p => p.CanInspect).First();
                bool shared = samePath.Any(p => p.SharedByOther) || inventory != null && ClaimedByOther(inventory.Items, row, path);
                if (shared)
                {
                    report.SharedPaths.Add(path.Path);
                    report.Total.Issues |= Issue.Shared;
                }
                if (path.CanInspect && !shared) eligible.Add(path);
                if (path.CanInspect) continue;
                var issue = LocationIssue(path);
                var status = new Size { Issues = issue == Issue.None ? (shared ? Issue.Shared : Issue.Unverified) : issue };
                unavailable.Add(path.Path, status);
                report.Paths.Add(path.Path, status);
                report.Total.Issues |= status.Issues;
            }

            // Measure the union once. Separately measured shared locations are never added to the total.
            var included = new HashSet<string>(eligible.Select(p => p.Path), StringComparer.OrdinalIgnoreCase);
            var countedRoots = Roots(eligible).OrderBy(p => p.Directory ? 1 : 0).ThenBy(p => p.Purpose == Purpose.Program ? 1 : 0).ToArray();
            foreach (var root in countedRoots)
                report.Total.Add(ReadRoot(root, report, included, unavailable, state));
            var sharedPaths = paths.Where(p => p.CanInspect && report.SharedPaths.Contains(p.Path) && !report.Paths.ContainsKey(p.Path)).ToArray();
            var sharedKeys = new HashSet<string>(sharedPaths.Select(p => p.Path), StringComparer.OrdinalIgnoreCase);
            foreach (var root in Roots(sharedPaths)) ReadRoot(root, report, sharedKeys, unavailable, state);

            foreach (var path in paths)
            {
                Size size;
                if (!report.Paths.TryGetValue(path.Path, out size))
                {
                    token.ThrowIfCancellationRequested();
                    var parent = countedRoots.FirstOrDefault(root => root.Directory && Contains(root.Path, path.Path));
                    var issue = state.Exhausted || parent != null && report.Paths[parent.Path].Partial
                        && (report.Paths[parent.Path].Issues & Issue.Limit) != 0 ? Issue.Limit : LocationIssue(path);
                    if (issue == Issue.None) issue = Issue.Changed;
                    report.Paths.Add(path.Path, size = new Size { Issues = issue });
                    if (included.Contains(path.Path)) report.Total.Issues |= issue;
                }
                if (path.Purpose == Purpose.Program) report.ProgramIssues |= size.Issues
                    | (report.SharedPaths.Contains(path.Path) ? Issue.Shared : Issue.None);
                else if (included.Contains(path.Path) && size.Read) report.IncludesData = true;
            }
            if (row.Sources.Contains("包安装目录读取受限")) report.ProgramIssues |= Issue.Restricted;
            else if (install == null && string.IsNullOrEmpty(row.PortablePath)) report.ProgramIssues |= Issue.UnknownProgram;
            report.Total.Issues |= report.ProgramIssues;
            return report;
        }

        static IEnumerable<Location> Roots(IEnumerable<Location> paths)
        {
            var items = paths.GroupBy(p => p.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToArray();
            return items.Where(p => !items.Any(parent => parent != p && parent.Directory && Contains(parent.Path, p.Path)));
        }

        static Size ReadRoot(Location root, Report report, HashSet<string> tracked, Dictionary<string, Size> unavailable, Scan state)
        {
            state.Token.ThrowIfCancellationRequested();
            var issue = state.Exhausted ? Issue.Limit : LocationIssue(root);
            var size = issue != Issue.None ? new Size { Issues = issue }
                : Read(root.Path, root.Directory, 0, state, tracked, report.Paths, unavailable);
            report.Paths[root.Path] = size;
            return size;
        }

        static Size Read(string path, bool? directory, int depth, Scan state, HashSet<string> tracked,
            Dictionary<string, Size> sizes, Dictionary<string, Size> unavailable)
        {
            Size excluded;
            if (unavailable.TryGetValue(path, out excluded)) return excluded;
            var size = new Size();
            if (!state.Take(depth)) size.Issues = Issue.Limit;
            else try
            {
                FileAttributes attr = File.GetAttributes(path);
                bool folder = (attr & FileAttributes.Directory) != 0;
                size.Issues = AttributeIssue(attr);
                if (size.Issues == Issue.None && directory.HasValue && directory.Value != folder) size.Issues = Issue.Changed;
                if (size.Issues == Issue.None)
                {
                    if (!folder) { size.Bytes = new FileInfo(path).Length; size.Read = true; }
                    else
                    {
                        foreach (string child in Directory.EnumerateFileSystemEntries(path))
                        {
                            if (state.Exhausted) { size.Issues |= Issue.Limit; break; }
                            size.Add(Read(child, null, depth + 1, state, tracked, sizes, unavailable));
                        }
                        size.Read |= !size.Partial;
                    }
                }
            }
            catch (Exception ex) { if (!FileReadError(ex)) throw; size.Issues |= ReadIssue(ex); }
            if (tracked.Contains(path)) sizes[path] = size;
            return size;
        }

        static Issue AttributeIssue(FileAttributes attributes)
        {
            if (DeskStorage.IsOnlineOnly(attributes)) return Issue.OnlineOnly;
            return (attributes & FileAttributes.ReparsePoint) != 0 ? Issue.Link : Issue.None;
        }

        // Start at the drive and check ancestors before touching the leaf, so an intermediate
        // link cannot send the size scan to another directory or hydrate a cloud placeholder.
        internal static Issue LocationIssue(Location location)
        {
            try
            {
                string path = location.Path;
                if (string.IsNullOrEmpty(path) || path.Length <= 3 || !SoftwareInventory.Equal(path, SoftwareInventory.LocalPath(path))) return Issue.UnsupportedDrive;
                var drive = new DriveInfo(Path.GetPathRoot(path));
                var type = drive.DriveType;
                if (type == DriveType.Network) return Issue.UnsupportedDrive;
                if (type == DriveType.NoRootDirectory || !drive.IsReady) return Issue.DriveUnavailable;
                if (type != DriveType.Fixed) return Issue.UnsupportedDrive;
                var parents = new Stack<string>();
                for (string part = path; !string.IsNullOrEmpty(part) && part.Length > 3; part = Path.GetDirectoryName(part))
                    parents.Push(part);
                var attributes = FileAttributes.Directory;
                foreach (string part in parents)
                {
                    attributes = File.GetAttributes(part);
                    var issue = AttributeIssue(attributes);
                    if (issue != Issue.None) return issue;
                }
                return ((attributes & FileAttributes.Directory) != 0) == location.Directory ? Issue.None : Issue.Changed;
            }
            catch (Exception ex) { if (!FileReadError(ex)) throw; return ReadIssue(ex); }
        }

        internal static Issue OpenIssue(Location location)
        {
            try
            {
                string path = location.Path;
                if (string.IsNullOrEmpty(path) || !SoftwareInventory.Equal(path, SoftwareInventory.LocalPath(path))) return Issue.UnsupportedDrive;
                return ((File.GetAttributes(path) & FileAttributes.Directory) != 0) == location.Directory ? Issue.None : Issue.Changed;
            }
            catch (Exception ex)
            {
                if (!FileReadError(ex)) throw;
                return ReadIssue(ex);
            }
        }

        static Issue ReadIssue(Exception ex)
        {
            if (ex is UnauthorizedAccessException || ex is System.Security.SecurityException) return Issue.Restricted;
            if (ex is FileNotFoundException || ex is DirectoryNotFoundException) return Issue.Missing;
            if (ex is PathTooLongException) return Issue.Limit;
            return Issue.ReadError;
        }

        internal static bool FileReadError(Exception ex)
        { return ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is ArgumentException || ex is NotSupportedException; }
    }
}
