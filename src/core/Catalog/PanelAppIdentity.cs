using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace Clover
{
    // Presentation and explicit panel-only choices, never Windows defaults or
    // deletion of an installation. Inspired by Flow's source priority and
    // Playnite's separation of named actions from the owning application.
    static class PanelAppIdentity
    {
        static string FilePath(string root) { return Path.Combine(root, "config", "panel-versions.json"); }
        static Dictionary<string, object> Read(string root)
        {
            string path = FilePath(root); var read = JsonIO.ReadDetailed(path);
            if (!read.Success)
            {
                if (File.Exists(path) || Directory.Exists(path)) throw new IOException("面板版本选择配置不可读取，未覆盖。");
                return new Dictionary<string, object>();
            }
            if (read.UsedBackup) throw new IOException("面板版本选择需核对备份，未覆盖。");
            var data = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(read.Text);
            object version;
            if (data == null || !data.TryGetValue("version", out version) || Convert.ToString(version) != "1") throw new IOException("面板版本选择格式不支持。");
            object raw;
            if (data.TryGetValue("suppressed", out raw) && !(raw is object[] || raw is System.Collections.ArrayList)) throw new IOException("面板版本选择列表损坏。");
            return data;
        }
        static List<string> Suppressed(Dictionary<string, object> data)
        {
            object raw;
            return data.TryGetValue("suppressed", out raw) ? JsonIO.AsArray(raw).Select(o => AppPaths.Normalize(Convert.ToString(o))).ToList() : new List<string>();
        }
        internal static List<AppItem> Alternatives(List<AppItem> apps, AppItem selected)
        {
            if (apps == null || selected == null || LaunchEntries.IsCustom(selected)) return new List<AppItem>();
            return apps.Where(a => a != null && !LaunchEntries.IsCustom(a) && NameMatch.Canonical(a.Name) == NameMatch.Canonical(selected.Name)
                && !string.IsNullOrEmpty(LaunchEntries.Target(a)) && !AppPaths.IsShellPath(a.Path)).ToList();
        }
        internal static List<AppItem> RelatedSources(List<AppItem> apps, AppItem selected)
        {
            if (selected == null) return new List<AppItem>();
            string group = LaunchEntries.Group(selected);
            string action = LaunchEntries.IsCustom(selected) ? null : ShortcutResolver.ResolveDedupKey(selected.Path);
            // Resolve a custom action back to its owner, never to the tool it runs.
            var sources = (apps ?? new List<AppItem>()).Where(a => a != null && !LaunchEntries.IsCustom(a)
                && !string.IsNullOrEmpty(group) && (LaunchEntries.IsCustom(selected) ? LaunchEntries.IsOwner(a, group) : LaunchEntries.Group(a) == group)
                && (LaunchEntries.IsCustom(selected) || a.Path == selected.Path
                    || !string.IsNullOrEmpty(action) && ShortcutResolver.ResolveDedupKey(a.Path) == action)).ToList();
            if (!LaunchEntries.IsCustom(selected) && !sources.Contains(selected)) sources.Insert(0, selected);
            var paths = new HashSet<string>(sources.Select(a => AppPaths.Normalize(a.Path)));
            foreach (var source in sources) foreach (string alias in source.AliasPaths) paths.Add(AppPaths.Normalize(alias));
            // A proven merged source may use an official wrapper rather than the core EXE.
            foreach (var app in apps ?? new List<AppItem>())
                if (app != null && !LaunchEntries.IsCustom(app) && !sources.Contains(app)
                    && paths.Contains(AppPaths.Normalize(app.Path))) sources.Add(app);
            return sources;
        }
        internal static void Decorate(List<AppItem> apps, string root)
        {
            if (apps == null) return;
            List<string> suppressed;
            try { suppressed = Suppressed(Read(root)); }
            catch (Exception ex) { suppressed = new List<string>(); Log.Warn(ex.Message); }
            foreach (AppItem app in apps)
            {
                app.DisplayQualifier = ""; app.HasCompanionCandidate = false;
                app.PanelSuppressed = suppressed.Contains(AppPaths.Normalize(app.Path)) || app.AliasPaths.Any(alias => suppressed.Contains(AppPaths.Normalize(alias)));
                app.Hidden |= app.PanelSuppressed;
                if (LaunchEntries.IsCustom(app)) continue;
                app.Version = AppDedup.KnownVersion(app.Version);
                if (app.Version.Length == 0)
                {
                    try
                    {
                        var version = FileVersionInfo.GetVersionInfo(LaunchEntries.ApplicationTarget(app));
                        app.Version = AppDedup.KnownVersion(version.FileVersion);
                        if (app.Version.Length == 0) app.Version = AppDedup.KnownVersion(version.ProductVersion);
                    }
                    catch { }
                }
            }
            foreach (AppItem app in apps)
            {
                if (LaunchEntries.IsCustom(app)) continue;
                var alternatives = Alternatives(apps, app);
                if (alternatives.Contains(app) && alternatives.Select(LaunchEntries.Group).Distinct().Count() > 1)
                {
                    string version = app.Version;
                    string target = LaunchEntries.ApplicationTarget(app);
                    app.DisplayQualifier = version.Length == 0 ? Path.GetFileName(Path.GetDirectoryName(target)) : version;
                    if (version.Length == 0 || alternatives.Any(other => LaunchEntries.Group(other) != LaunchEntries.Group(app) && other.Version == version))
                        app.DisplayQualifier += " · " + target;
                }
                try { app.HasCompanionCandidate = LaunchEntries.Discover(app).Any(c => c.SuggestOnTile); }
                catch (Exception ex) { Log.Warn("配套入口发现未完成：" + ex.Message); }
            }
        }
        internal static void KeepOnly(string root, List<AppItem> alternatives, AppItem selected)
        {
            if (alternatives == null || selected == null || !alternatives.Contains(selected) || alternatives.Count < 2) throw new IOException("请重新核对版本列表。");
            string path = FilePath(root);
            lock (JsonIO.GateFor(path))
            {
                var data = Read(root); var suppressed = Suppressed(data);
                foreach (AppItem app in alternatives)
                {
                    suppressed.Remove(AppPaths.Normalize(app.Path));
                    foreach (string alias in app.AliasPaths) suppressed.Remove(AppPaths.Normalize(alias));
                    if (app != selected)
                    {
                        suppressed.Add(AppPaths.Normalize(app.Path));
                        suppressed.AddRange(app.AliasPaths.Select(AppPaths.Normalize));
                    }
                }
                data["version"] = 1; data["suppressed"] = suppressed.Distinct().OrderBy(p => p, StringComparer.Ordinal).ToArray();
                var result = JsonIO.WriteAtomicStrict(path, new JavaScriptSerializer().Serialize(data));
                if (!result.Success) throw new IOException("面板版本选择未保存：" + result.ErrorMessage);
            }
        }
        internal static void ShowAll(string root, List<AppItem> alternatives)
        {
            string path = FilePath(root);
            lock (JsonIO.GateFor(path))
            {
                var data = Read(root); var suppressed = Suppressed(data);
                foreach (AppItem app in alternatives)
                { suppressed.Remove(AppPaths.Normalize(app.Path)); foreach (string alias in app.AliasPaths) suppressed.Remove(AppPaths.Normalize(alias)); }
                data["version"] = 1; data["suppressed"] = suppressed.ToArray();
                var result = JsonIO.WriteAtomicStrict(path, new JavaScriptSerializer().Serialize(data));
                if (!result.Success) throw new IOException("恢复版本显示未保存：" + result.ErrorMessage);
            }
            foreach (AppItem app in alternatives) app.PanelSuppressed = false;
        }
    }
}
