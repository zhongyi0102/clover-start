using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Clover
{
    static partial class ProfileBackup
    {
        internal sealed class PathCheck
        {
            internal string OldPath, NewPath, Reason;
            internal bool Directory;
            public string Display { get { return OldPath + (NewPath == OldPath ? "" : " → " + NewPath) + (string.IsNullOrEmpty(Reason) ? " · 已定位" : " · " + Reason); } }
        }

        static readonly string[] SettingPathLists = { "pinnedCommon", "commonDismissed", "activeAppRoles", "auxiliaryAppRoles", "computerAppRoles", "lowValueMarked", "lowValueUnmarked" };

        internal static List<PathCheck> CheckPaths(Plan plan, IDictionary<string, string> replacements)
        {
            replacements = replacements ?? new Dictionary<string, string>();
            var checks = new Dictionary<string, PathCheck>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in plan.Files.Where(pair => pair.Key != DeskLayout))
            {
                CheckCanceled();
                var data = Parse(entry.Value);
                WalkPaths(entry.Key, data, (old, directory) =>
                {
                    if (!IsMachinePath(old)) return old;
                    string full = Map(old, replacements) ?? old;
                    if (!checks.ContainsKey(old))
                        checks.Add(old, new PathCheck { OldPath = old, NewPath = full, Directory = directory, Reason = PathIssue(full, directory) });
                    return full;
                });
                if (entry.Key != "launch-entries.json") continue;
                var source = Parse(entry.Value);
                foreach (var old in Rows(source, "entries"))
                {
                    string target = Text(old, "Executable");
                    PathCheck check;
                    if (!checks.TryGetValue(target, out check) || check.Reason != null) continue;
                    try
                    {
                        if (!SameContent(Text(old, "Fingerprint"), LaunchEntries.Fingerprint(check.NewPath)))
                            check.Reason = "程序内容有变化，请在新电脑上编辑启动入口并重新核对";
                    }
                    catch (Exception ex) { check.Reason = "无法核对自定义入口：" + ex.GetBaseException().Message; }
                }
            }
            return checks.Values.Where(check => check.Reason != null || Map(check.OldPath, replacements) != null)
                .OrderByDescending(check => check.Reason != null).ThenBy(check => check.OldPath, StringComparer.OrdinalIgnoreCase).ToList();
        }

        static bool IsMachinePath(string path)
        { return !string.IsNullOrWhiteSpace(path) && (path.StartsWith("\\\\", StringComparison.Ordinal) || SoftwareInventory.LocalPath(path).Length > 0); }

        internal static string ValidateReplacement(string old, string selected, bool directory)
        {
            if (!IsMachinePath(old)) throw new IOException("原路径不能重新定位。");
            string full = SoftwareInventory.LocalPath(selected);
            string issue = PathIssue(full, directory);
            if (issue != null) throw new IOException(issue);
            if (!directory && !SoftwareInventory.Equal(Path.GetExtension(old), Path.GetExtension(full)))
                throw new IOException("请选择同类型文件（" + Path.GetExtension(old) + "）。");
            return full;
        }

        static string PathIssue(string path, bool directory)
        {
            if (string.IsNullOrEmpty(path)) return "位置无效";
            if (path.StartsWith("\\\\", StringComparison.Ordinal)) return "网络位置需手动核对";
            try
            {
                var attr = File.GetAttributes(path);
                if (((attr & FileAttributes.Directory) != 0) != directory) return directory ? "原文件夹未找到" : "原文件未找到";
                if (DeskStorage.SourceIssue(attr) != null || FileOps.CheckPathSafety(path) != FileOps.PathSafety.Safe) return "位置暂不可用或需手动核对";
                return null;
            }
            catch (FileNotFoundException) { return "原位置未找到"; }
            catch (DirectoryNotFoundException) { return "原位置未找到"; }
            catch (Exception) { return "原位置暂不可读"; }
        }

        static string Map(string path, IDictionary<string, string> replacements)
        {
            string value;
            return replacements.TryGetValue(path, out value) ? value : null;
        }

        static bool SameContent(string old, string current)
        {
            int a = old.LastIndexOf(':'), b = current.LastIndexOf(':');
            return a >= 0 && b >= 0 && string.Equals(old.Substring(a + 1), current.Substring(b + 1), StringComparison.Ordinal);
        }

        static void PrepareSettings(Plan plan, Transaction job, IDictionary<string, string> replacements)
        {
            var mapped = new Dictionary<string, string>(replacements, StringComparer.OrdinalIgnoreCase);
            var unresolved = new List<string>();
            foreach (var pair in plan.Files.Where(item => item.Key != DeskLayout))
            {
                CheckCanceled();
                var config = Parse(pair.Value);
                if (pair.Key == "settings.json") config = config.Where(item => PanelFields.Contains(item.Key)).ToDictionary(item => item.Key, item => item.Value);
                WalkPaths(pair.Key, config, (old, directory) =>
                {
                    if (!IsMachinePath(old)) return old;
                    string replacement = Map(old, mapped);
                    if (replacement != null) return ValidateReplacement(old, replacement, directory);
                    string issue = PathIssue(old, directory);
                    if (issue != null) unresolved.Add(old + " · " + issue);
                    return old;
                });
                if (pair.Key == "launch-entries.json")
                {
                    var oldEntries = Rows(Parse(pair.Value), "entries").ToArray();
                    var newEntries = Rows(config, "entries").ToArray();
                    for (int i = 0; i < newEntries.Length; i++)
                    {
                        var entry = newEntries[i];
                        string target = Text(entry, "Executable"), old = Text(oldEntries[i], "Executable");
                        if (!SoftwareInventory.Equal(target, old) && SoftwareInventory.Equal(Text(oldEntries[i], "Directory"), Path.GetDirectoryName(old))
                            && Map(Text(oldEntries[i], "Directory"), mapped) == null)
                            entry["Directory"] = Path.GetDirectoryName(target);
                        if (PathIssue(target, false) != null) continue;
                        try
                        {
                            string fingerprint = LaunchEntries.Fingerprint(target);
                            if (SameContent(Text(entry, "Fingerprint"), fingerprint))
                            { entry["Fingerprint"] = fingerprint; entry["Revision"] = Guid.NewGuid().ToString("N"); }
                            else unresolved.Add(target + " · 自定义入口需要重新核对程序内容");
                        }
                        catch (Exception ex) { unresolved.Add(target + " · 无法核对自定义入口：" + ex.GetBaseException().Message); }
                    }
                }
                job.Next.Add(pair.Key, Serializer().Serialize(config));
            }
            job.Unresolved = unresolved.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        static string Text(Dictionary<string, object> data, string key)
        {
            object value;
            return data.TryGetValue(key, out value) ? value as string ?? "" : "";
        }

        static IEnumerable<Dictionary<string, object>> Rows(Dictionary<string, object> data, string key)
        {
            object raw;
            if (!data.TryGetValue(key, out raw)) return Enumerable.Empty<Dictionary<string, object>>();
            if (!(raw is IList)) throw new IOException("备份内容中的列表无效：" + key);
            return JsonIO.AsArray(raw).Select(item => item as Dictionary<string, object> ?? InvalidRow(key));
        }

        static Dictionary<string, object> InvalidRow(string key) { throw new IOException("备份内容中的条目无效：" + key); }

        static void WalkPaths(string file, Dictionary<string, object> data, Func<string, bool, string> change)
        {
            switch (file)
            {
                case "settings.json":
                    foreach (string key in SettingPathLists) MapList(data, key, change);
                    break;
                case "order.json":
                    foreach (string key in data.Keys.ToArray()) MapList(data, key, change);
                    break;
                case "app-classification.json": MapKeys(data, "roles", change); break;
                case "category-overrides.json": MapKeys(data, "overrides", change); break;
                case "panel-versions.json": MapList(data, "suppressed", change); break;
                case "hidden-apps.json":
                    MapList(data, "paths", change); MapList(data, "batchExceptions", change); MapKeys(data, "reasons", change);
                    break;
                case "manual-apps.json":
                    foreach (var row in Rows(data, "apps")) MapValue(row, "path", change);
                    break;
                case "pinned-files.json":
                    foreach (var row in Rows(data, "items"))
                    {
                        bool dir = row.ContainsKey("isFolder") && row["isFolder"] is bool && (bool)row["isFolder"];
                        string before = Text(row, "path");
                        MapValue(row, "path", change, dir);
                        string after = Text(row, "path");
                        if (!string.Equals(before, after, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(after))
                        {
                            string nextName = Path.GetFileName(after.TrimEnd('\\'));
                            if (!string.IsNullOrEmpty(nextName)) row["name"] = nextName;
                        }
                    }
                    break;
                case "software-portable.json":
                    foreach (var row in Rows(data, "items")) MapValue(row, "Path", change);
                    break;
                case "software-user-locations.json":
                    foreach (var row in Rows(data, "Items"))
                    {
                        MapValue(row, "Path", change, true);
                        string id = Text(row, "Instance");
                        if (id.StartsWith("file:", StringComparison.Ordinal)) row["Instance"] = "file:" + change(id.Substring(5), false);
                    }
                    break;
                case "launch-entries.json":
                    foreach (var row in Rows(data, "entries"))
                    { MapValue(row, "Executable", change); MapValue(row, "Owner", change); MapValue(row, "Directory", change, true); }
                    break;
            }
        }

        static void MapValue(Dictionary<string, object> data, string key, Func<string, bool, string> change, bool directory = false)
        { if (data.ContainsKey(key)) data[key] = change(Text(data, key), directory); }

        static void MapList(Dictionary<string, object> data, string key, Func<string, bool, string> change)
        {
            object raw;
            if (data.TryGetValue(key, out raw) && raw is IList)
                data[key] = JsonIO.AsStringArray(raw).Select(path => change(path, false)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        static void MapKeys(Dictionary<string, object> data, string key, Func<string, bool, string> change)
        {
            object raw;
            if (!data.TryGetValue(key, out raw)) return;
            var source = raw as Dictionary<string, object>;
            if (source == null) throw new IOException("备份内容中的映射无效：" + key);
            var output = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in source)
            {
                string path = change(pair.Key, false);
                if (output.ContainsKey(path)) throw new IOException("两个旧入口映射到同一个位置，请重新定位：" + path);
                output.Add(path, pair.Value);
            }
            data[key] = output;
        }
        static void CheckCanceled()
        { if (FileOperationLifetime.CancellationRequested) throw new OperationCanceledException("备份或恢复已停止。"); }
    }
}
