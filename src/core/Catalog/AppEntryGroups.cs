using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Clover
{
    sealed class AppEntryVariant
    {
        public string Label = "";
        public string Name = "";
        public string Path = "";
        public string Target = "";
        public string SourceHint = "";
        public bool IsDefault;
    }

    /// <summary>
    /// 识别同一软件的多个启动入口（例如「Gemini」+「Gemini（Karing 代理）」或桌面代理快捷方式），
    /// 在面板中合并为单个主磁贴、不重复显示，并记录用户选择的默认启动入口。
    /// </summary>
    static class AppEntryGroups
    {
        static readonly Regex VariantNameRegex = new Regex(
            @"^(.+?)\s*[\(（]([^()（）]{1,40})[\)）]\s*$",
            RegexOptions.Compiled);

        static readonly HashSet<string> StandaloneSuffixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "64-bit", "32-bit", "64bit", "32bit", "x64", "x86", "arm64", "amd64", "win64", "win32"
        };

        sealed class SavedChoice
        {
            public string DefaultPath = "";
            public bool Acknowledged;
            public List<string> VariantPaths = new List<string>();
        }

        internal static bool TrySplitVariantName(string name, out string baseName, out string variantLabel)
        {
            baseName = "";
            variantLabel = "";
            if (string.IsNullOrWhiteSpace(name)) return false;
            Match m = VariantNameRegex.Match(name.Trim());
            if (!m.Success) return false;
            string b = m.Groups[1].Value.Trim();
            string v = m.Groups[2].Value.Trim();
            if (b.Length == 0 || v.Length == 0) return false;
            if (StandaloneSuffixes.Contains(v)) return false;
            baseName = b;
            variantLabel = v;
            return true;
        }

        internal static void Apply(List<AppItem> apps, string baseDir, bool scanDesktop = true)
        {
            if (apps == null || apps.Count == 0) return;

            foreach (AppItem a in apps)
            {
                if (a == null) continue;
                a.EntryVariants.Clear();
                a.DefaultEntryPath = "";
                a.DefaultEntryLabel = "";
                a.NeedsEntryChoice = false;
                a.GroupedIntoParent = false;
            }

            // 建立主应用索引（非隐藏、非商店、非自定义入口、且自身不带括号变体后缀）
            Dictionary<string, AppItem> primaries = new Dictionary<string, AppItem>(StringComparer.OrdinalIgnoreCase);
            foreach (AppItem a in apps)
            {
                if (!IsGroupable(a)) continue;
                string bn, vl;
                if (TrySplitVariantName(a.Name, out bn, out vl)) continue;
                string key = CanonicalKey(a.Name);
                if (key.Length == 0 || primaries.ContainsKey(key)) continue;
                primaries[key] = a;
            }

            Dictionary<AppItem, List<AppEntryVariant>> groups = new Dictionary<AppItem, List<AppEntryVariant>>();

            // Pass 1：归并目录中同主名的括号变体（如 Gemini（Karing 代理）、Antigravity (Karing Proxy)）
            foreach (AppItem b in apps)
            {
                if (!IsGroupable(b)) continue;
                string bn, label;
                if (!TrySplitVariantName(b.Name, out bn, out label)) continue;
                AppItem primary;
                if (!primaries.TryGetValue(CanonicalKey(bn), out primary) || ReferenceEquals(primary, b)) continue;

                List<AppEntryVariant> list = EnsureGroup(groups, primary);
                AddVariant(list, new AppEntryVariant
                {
                    Label = label,
                    Name = b.Name ?? "",
                    Path = b.Path ?? "",
                    Target = ResolveTargetSafe(b.Path),
                    SourceHint = SourceLabel(b)
                });
                b.GroupedIntoParent = true;
                b.Hidden = true;
                AddAliasName(primary, b.Name);
            }

            // Pass 2：归并桌面上的括号变体快捷方式（如 桌面\Antigravity（Karing 代理）.lnk）
            if (scanDesktop)
            {
                try
                {
                    string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    if (!string.IsNullOrEmpty(desktop) && Directory.Exists(desktop))
                    {
                        foreach (string lnk in Directory.EnumerateFiles(desktop, "*.lnk"))
                            TryAddShortcutVariant(groups, primaries, lnk, "桌面");
                    }
                }
                catch { }
            }

            Dictionary<string, SavedChoice> saved = LoadChoices(baseDir);

            // Pass 3：已移入收纳目录但仍在 entry-defaults.json 里登记过的变体 .lnk 保持可发现，避免断链
            foreach (SavedChoice sc in saved.Values)
            {
                if (sc == null || sc.VariantPaths == null) continue;
                foreach (string vp in sc.VariantPaths)
                {
                    if (string.IsNullOrWhiteSpace(vp)
                        || !vp.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                        || !File.Exists(vp))
                        continue;
                    TryAddShortcutVariant(groups, primaries, vp, "已收纳");
                }
            }

            if (groups.Count == 0) return;

            foreach (KeyValuePair<AppItem, List<AppEntryVariant>> kv in groups)
            {
                AppItem primary = kv.Key;
                List<AppEntryVariant> list = kv.Value;
                if (list.Count < 2) continue;

                primary.EntryVariants.AddRange(list);
                string primaryKey = AppPaths.Normalize(primary.Path);
                SavedChoice choice;
                saved.TryGetValue(primaryKey, out choice);

                AppEntryVariant selected = null;
                if (choice != null && !string.IsNullOrEmpty(choice.DefaultPath))
                {
                    string normDefault = AppPaths.Normalize(choice.DefaultPath);
                    selected = list.FirstOrDefault(v =>
                        string.Equals(AppPaths.Normalize(v.Path), normDefault, StringComparison.OrdinalIgnoreCase)
                        && (File.Exists(v.Path) || AppPaths.IsShellPath(v.Path)));
                }
                if (selected == null) selected = list[0];
                selected.IsDefault = true;
                primary.DefaultEntryPath = selected.Path;
                primary.DefaultEntryLabel = selected.Label;

                // 若用户尚未确认过当前这组入口，则标记需要提醒
                bool sameSet = choice != null && choice.Acknowledged && SameVariantSet(choice.VariantPaths, list);
                primary.NeedsEntryChoice = !sameSet;
            }
        }

        internal static bool SaveChoice(string baseDir, AppItem primary, string defaultPath)
        {
            if (string.IsNullOrEmpty(baseDir) || primary == null || primary.EntryVariants == null || primary.EntryVariants.Count < 2)
                return false;

            string normDefault = AppPaths.Normalize(defaultPath);
            AppEntryVariant chosen = primary.EntryVariants.FirstOrDefault(v =>
                string.Equals(AppPaths.Normalize(v.Path), normDefault, StringComparison.OrdinalIgnoreCase));
            if (chosen == null) chosen = primary.EntryVariants[0];

            Dictionary<string, SavedChoice> saved = LoadChoices(baseDir);
            string key = AppPaths.Normalize(primary.Path);
            saved[key] = new SavedChoice
            {
                DefaultPath = chosen.Path,
                Acknowledged = true,
                VariantPaths = primary.EntryVariants.Select(v => AppPaths.Normalize(v.Path)).ToList()
            };
            if (!WriteChoices(baseDir, saved)) return false;

            foreach (AppEntryVariant v in primary.EntryVariants) v.IsDefault = ReferenceEquals(v, chosen);
            primary.DefaultEntryPath = chosen.Path;
            primary.DefaultEntryLabel = chosen.Label;
            primary.NeedsEntryChoice = false;
            return true;
        }

        internal static bool AcknowledgeAll(string baseDir, IEnumerable<AppItem> primaries)
        {
            if (string.IsNullOrEmpty(baseDir) || primaries == null) return false;
            Dictionary<string, SavedChoice> saved = LoadChoices(baseDir);
            bool any = false;
            foreach (AppItem primary in primaries)
            {
                if (primary == null || primary.EntryVariants == null || primary.EntryVariants.Count < 2) continue;
                string key = AppPaths.Normalize(primary.Path);
                string def = string.IsNullOrEmpty(primary.DefaultEntryPath) ? primary.Path : primary.DefaultEntryPath;
                saved[key] = new SavedChoice
                {
                    DefaultPath = def,
                    Acknowledged = true,
                    VariantPaths = primary.EntryVariants.Select(v => AppPaths.Normalize(v.Path)).ToList()
                };
                primary.NeedsEntryChoice = false;
                any = true;
            }
            return !any || WriteChoices(baseDir, saved);
        }

        /// <summary>当外部变体 .lnk 从桌面移入收纳或托管目录后，同步更新 entry-defaults.json 中的路径引用。</summary>
        internal static bool RelinkPath(string baseDir, string oldPath, string newPath)
        {
            if (string.IsNullOrEmpty(baseDir) || string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath))
                return false;
            string normOld = AppPaths.Normalize(oldPath);
            string normNew = AppPaths.Normalize(newPath);
            if (normOld.Length == 0 || normNew.Length == 0
                || string.Equals(normOld, normNew, StringComparison.OrdinalIgnoreCase))
                return false;

            Dictionary<string, SavedChoice> saved = LoadChoices(baseDir);
            if (saved.Count == 0) return false;

            bool changed = false;
            List<string> keys = new List<string>(saved.Keys);
            foreach (string key in keys)
            {
                SavedChoice sc = saved[key];
                if (sc == null) continue;
                if (string.Equals(AppPaths.Normalize(sc.DefaultPath), normOld, StringComparison.OrdinalIgnoreCase))
                {
                    sc.DefaultPath = newPath;
                    changed = true;
                }
                if (sc.VariantPaths != null)
                {
                    for (int i = 0; i < sc.VariantPaths.Count; i++)
                    {
                        if (string.Equals(AppPaths.Normalize(sc.VariantPaths[i]), normOld, StringComparison.OrdinalIgnoreCase))
                        {
                            sc.VariantPaths[i] = normNew;
                            changed = true;
                        }
                    }
                }
                if (string.Equals(key, normOld, StringComparison.OrdinalIgnoreCase))
                {
                    saved.Remove(key);
                    saved[normNew] = sc;
                    changed = true;
                }
            }
            return changed && WriteChoices(baseDir, saved);
        }

        static void TryAddShortcutVariant(
            Dictionary<AppItem, List<AppEntryVariant>> groups,
            Dictionary<string, AppItem> primaries,
            string lnk,
            string sourceHint)
        {
            string fileName = Path.GetFileNameWithoutExtension(lnk);
            string bn, label;
            if (!TrySplitVariantName(fileName, out bn, out label)) return;
            AppItem primary;
            if (!primaries.TryGetValue(CanonicalKey(bn), out primary)) return;
            string target = ResolveTargetSafe(lnk);
            if (string.IsNullOrEmpty(target) || !File.Exists(target)) return;

            List<AppEntryVariant> list = EnsureGroup(groups, primary);
            AddVariant(list, new AppEntryVariant
            {
                Label = label + " · " + sourceHint,
                Name = fileName,
                Path = lnk,
                Target = target,
                SourceHint = sourceHint
            });
            AddAliasName(primary, fileName);
        }

        static bool IsGroupable(AppItem a)
        {
            if (a == null || a.Hidden || a.ExcludedEntry || string.Equals(a.Source, "Store", StringComparison.OrdinalIgnoreCase) || LaunchEntries.IsCustom(a)) return false;
            if (string.IsNullOrWhiteSpace(a.Name) || string.IsNullOrWhiteSpace(a.Path)) return false;
            if (AppPaths.IsShellPath(a.Path)) return false;
            return true;
        }

        static string CanonicalKey(string name)
        {
            return NameMatch.Canonical(name ?? "");
        }

        static List<AppEntryVariant> EnsureGroup(Dictionary<AppItem, List<AppEntryVariant>> groups, AppItem primary)
        {
            List<AppEntryVariant> list;
            if (!groups.TryGetValue(primary, out list))
            {
                list = new List<AppEntryVariant>();
                list.Add(new AppEntryVariant
                {
                    Label = "原版",
                    Name = primary.Name ?? "",
                    Path = primary.Path ?? "",
                    Target = ResolveTargetSafe(primary.Path),
                    SourceHint = SourceLabel(primary)
                });
                groups[primary] = list;
            }
            return list;
        }

        static void AddVariant(List<AppEntryVariant> list, AppEntryVariant variant)
        {
            string normPath = AppPaths.Normalize(variant.Path);
            string normTarget = AppPaths.Normalize(variant.Target);
            foreach (AppEntryVariant existing in list)
            {
                if (string.Equals(AppPaths.Normalize(existing.Path), normPath, StringComparison.OrdinalIgnoreCase)) return;
                if (normTarget.Length > 0 && string.Equals(AppPaths.Normalize(existing.Target), normTarget, StringComparison.OrdinalIgnoreCase)) return;
            }
            list.Add(variant);
        }

        static void AddAliasName(AppItem primary, string name)
        {
            if (primary == null || string.IsNullOrWhiteSpace(name)) return;
            if (primary.AliasNames == null) primary.AliasNames = new List<string>();
            if (!primary.AliasNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
                primary.AliasNames.Add(name);
        }

        static string ResolveTargetSafe(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            try
            {
                if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                    return ShortcutResolver.Resolve(path) ?? "";
                return path;
            }
            catch { return ""; }
        }

        static string SourceLabel(AppItem a)
        {
            if (a == null) return "";
            if (string.Equals(a.Source, "Portable", StringComparison.OrdinalIgnoreCase)) return "便携目录";
            if (string.Equals(a.Source, "Registry", StringComparison.OrdinalIgnoreCase)) return "安装目录";
            return "开始菜单";
        }

        static bool SameVariantSet(List<string> saved, List<AppEntryVariant> current)
        {
            if (saved == null || saved.Count != current.Count) return false;
            HashSet<string> set = new HashSet<string>(saved, StringComparer.OrdinalIgnoreCase);
            foreach (AppEntryVariant v in current)
                if (!set.Contains(AppPaths.Normalize(v.Path))) return false;
            return true;
        }

        static string ConfigPath(string baseDir)
        {
            return Path.Combine(baseDir ?? "", "config", "entry-defaults.json");
        }

        static Dictionary<string, SavedChoice> LoadChoices(string baseDir)
        {
            Dictionary<string, SavedChoice> map = new Dictionary<string, SavedChoice>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(baseDir)) return map;
            try
            {
                string path = ConfigPath(baseDir);
                if (!File.Exists(path)) return map;
                string text = JsonIO.Read(path);
                if (string.IsNullOrWhiteSpace(text)) return map;
                JavaScriptSerializer ser = new JavaScriptSerializer();
                Dictionary<string, object> root = ser.Deserialize<Dictionary<string, object>>(text);
                object choicesObj;
                if (root == null || !root.TryGetValue("choices", out choicesObj)) return map;
                Dictionary<string, object> choices = choicesObj as Dictionary<string, object>;
                if (choices == null) return map;
                foreach (KeyValuePair<string, object> kv in choices)
                {
                    Dictionary<string, object> item = kv.Value as Dictionary<string, object>;
                    if (item == null) continue;
                    SavedChoice sc = new SavedChoice();
                    object v;
                    if (item.TryGetValue("defaultPath", out v) && v != null) sc.DefaultPath = Convert.ToString(v);
                    if (item.TryGetValue("acknowledged", out v) && v is bool) sc.Acknowledged = (bool)v;
                    if (item.TryGetValue("variantPaths", out v) && v != null)
                        sc.VariantPaths.AddRange(JsonIO.AsStringArray(v));
                    map[kv.Key] = sc;
                }
            }
            catch { }
            return map;
        }

        static bool WriteChoices(string baseDir, Dictionary<string, SavedChoice> map)
        {
            try
            {
                Dictionary<string, object> choices = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, SavedChoice> kv in map)
                {
                    choices[kv.Key] = new Dictionary<string, object>
                    {
                        { "defaultPath", kv.Value.DefaultPath ?? "" },
                        { "acknowledged", kv.Value.Acknowledged },
                        { "variantPaths", kv.Value.VariantPaths.ToArray() }
                    };
                }
                Dictionary<string, object> root = new Dictionary<string, object>
                {
                    { "version", 1 },
                    { "choices", choices }
                };
                string json = new JavaScriptSerializer().Serialize(root);
                return JsonIO.WriteAtomicStrict(ConfigPath(baseDir), json).Success;
            }
            catch { return false; }
        }
    }
}
