using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace Clover
{
    /// <summary>
    /// 长期使用的文件 / 文件夹分类收藏（只保存路径引用，不移动或删除磁盘原文件）。
    ///
    /// 定位：桌面保留给临时文件，长期高频使用的文件夹/文档按分类固定在面板中。
    /// 持久化到 config\pinned-files.json，写入走 JsonIO.WriteAtomic。
    /// </summary>
    public class PinnedFilesStore
    {
        public const string AllCategory = "全部";
        public const string StoredCategory = "已收纳";
        public const int MaxCategoryLength = 12;
        public const int MaxCategories = 12;

        public static readonly string[] DefaultCategories = new string[] { "工作", "资料", "工具" };

        public class Item
        {
            public string Path = "";
            public string Name = "";
            public string Category = "";
            public bool IsFolder;
            public bool Pinned;
            public long AddedAt;
        }

        readonly string filePath;
        public readonly List<string> Categories = new List<string>();
        public readonly List<Item> Items = new List<Item>();
        public string ViewMode = "grid";
        public string LastCategory = AllCategory;

        public PinnedFilesStore(string baseDir)
        {
            filePath = Path.Combine(baseDir ?? "", "config", "pinned-files.json");
            ResetDefaults();
        }

        void ResetDefaults()
        {
            Categories.Clear();
            foreach (string c in DefaultCategories) Categories.Add(c);
            Items.Clear();
            ViewMode = "grid";
            LastCategory = AllCategory;
        }

        public static string SanitizeCategory(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim();
            if (s.Length > MaxCategoryLength) s = s.Substring(0, MaxCategoryLength);
            return s;
        }

        public static bool IsReservedCategory(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            return string.Equals(name, AllCategory, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, StoredCategory, StringComparison.OrdinalIgnoreCase);
        }

        public void Load()
        {
            ResetDefaults();
            try
            {
                string json = JsonIO.Read(filePath);
                if (string.IsNullOrEmpty(json)) return;

                JavaScriptSerializer ser = new JavaScriptSerializer();
                Dictionary<string, object> root = ser.DeserializeObject(json) as Dictionary<string, object>;
                if (root == null) return;

                object vmObj;
                if (root.TryGetValue("viewMode", out vmObj) && vmObj is string)
                {
                    string vm = (string)vmObj;
                    if (vm == "grid" || vm == "list") ViewMode = vm;
                }

                object lcObj;
                if (root.TryGetValue("lastCategory", out lcObj) && lcObj is string)
                {
                    string lc = ((string)lcObj).Trim();
                    if (!string.IsNullOrEmpty(lc)) LastCategory = lc;
                }

                object catsObj;
                if (root.TryGetValue("categories", out catsObj) && catsObj is object[])
                {
                    Categories.Clear();
                    foreach (object o in (object[])catsObj)
                    {
                        string c = SanitizeCategory(o as string);
                        if (string.IsNullOrEmpty(c) || IsReservedCategory(c)) continue;
                        if (!ContainsCategory(c)) Categories.Add(c);
                    }
                    if (Categories.Count == 0)
                        foreach (string c in DefaultCategories) Categories.Add(c);
                }

                object itemsObj;
                if (root.TryGetValue("items", out itemsObj) && itemsObj is object[])
                {
                    HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (object o in (object[])itemsObj)
                    {
                        Dictionary<string, object> d = o as Dictionary<string, object>;
                        if (d == null) continue;
                        string p = GetString(d, "path");
                        if (string.IsNullOrWhiteSpace(p)) continue;
                        string norm = NormalizeKey(p);
                        if (!seen.Add(norm)) continue;

                        Item it = new Item();
                        it.Path = p.Trim();
                        string name = GetString(d, "name");
                        it.Name = string.IsNullOrEmpty(name) ? DisplayNameOf(it.Path) : name;
                        string cat = SanitizeCategory(GetString(d, "category"));
                        if (string.IsNullOrEmpty(cat) || !ContainsCategory(cat))
                            cat = Categories.Count > 0 ? Categories[0] : "";
                        it.Category = cat;
                        it.IsFolder = GetBool(d, "isFolder");
                        it.Pinned = GetBool(d, "pinned");
                        it.AddedAt = GetLong(d, "addedAt");
                        Items.Add(it);
                    }
                }

                if (LastCategory != AllCategory && LastCategory != StoredCategory && !ContainsCategory(LastCategory))
                    LastCategory = AllCategory;
            }
            catch { }
        }

        public void Save()
        {
            try
            {
                List<Dictionary<string, object>> itemList = new List<Dictionary<string, object>>();
                foreach (Item it in Items)
                {
                    Dictionary<string, object> d = new Dictionary<string, object>();
                    d["path"] = it.Path;
                    d["name"] = it.Name;
                    d["category"] = it.Category;
                    d["isFolder"] = it.IsFolder;
                    d["pinned"] = it.Pinned;
                    d["addedAt"] = it.AddedAt;
                    itemList.Add(d);
                }

                Dictionary<string, object> root = new Dictionary<string, object>();
                root["version"] = 1;
                root["viewMode"] = ViewMode;
                root["lastCategory"] = LastCategory;
                root["categories"] = Categories.ToArray();
                root["items"] = itemList.ToArray();

                JavaScriptSerializer ser = new JavaScriptSerializer();
                JsonIO.WriteAtomic(filePath, ser.Serialize(root));
            }
            catch { }
        }

        public bool ContainsCategory(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (string c in Categories)
                if (string.Equals(c, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public string AddCategory(string rawName)
        {
            string name = SanitizeCategory(rawName);
            if (string.IsNullOrEmpty(name)) return "分类名不能为空。";
            if (IsReservedCategory(name)) return "「" + name + "」是内置名称，请换一个名字。";
            if (ContainsCategory(name)) return "分类「" + name + "」已存在。";
            if (Categories.Count >= MaxCategories) return "最多支持 " + MaxCategories + " 个自定义分类。";
            Categories.Add(name);
            Save();
            return null;
        }

        public string RenameCategory(string oldName, string rawNewName)
        {
            if (string.IsNullOrEmpty(oldName) || !ContainsCategory(oldName)) return "找不到要重命名的分类。";
            string next = SanitizeCategory(rawNewName);
            if (string.IsNullOrEmpty(next)) return "分类名不能为空。";
            if (IsReservedCategory(next)) return "「" + next + "」是内置名称，请换一个名字。";
            if (!string.Equals(oldName, next, StringComparison.OrdinalIgnoreCase) && ContainsCategory(next))
                return "分类「" + next + "」已存在。";

            for (int i = 0; i < Categories.Count; i++)
            {
                if (string.Equals(Categories[i], oldName, StringComparison.OrdinalIgnoreCase))
                {
                    Categories[i] = next;
                    break;
                }
            }
            foreach (Item it in Items)
            {
                if (string.Equals(it.Category, oldName, StringComparison.OrdinalIgnoreCase))
                    it.Category = next;
            }
            if (string.Equals(LastCategory, oldName, StringComparison.OrdinalIgnoreCase))
                LastCategory = next;
            Save();
            return null;
        }

        /// <summary>删除分类：不会删除任何磁盘文件，该分类下的条目自动移入第一个剩余分类。</summary>
        public string RemoveCategory(string name)
        {
            if (string.IsNullOrEmpty(name) || !ContainsCategory(name)) return "找不到该分类。";
            if (Categories.Count <= 1) return "至少需要保留一个分类。";

            int idx = -1;
            for (int i = 0; i < Categories.Count; i++)
            {
                if (string.Equals(Categories[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
            if (idx < 0) return "找不到该分类。";
            Categories.RemoveAt(idx);

            string fallback = Categories[0];
            foreach (Item it in Items)
            {
                if (string.Equals(it.Category, name, StringComparison.OrdinalIgnoreCase))
                    it.Category = fallback;
            }
            if (string.Equals(LastCategory, name, StringComparison.OrdinalIgnoreCase))
                LastCategory = AllCategory;
            Save();
            return null;
        }

        /// <summary>
        /// 固定一个文件或文件夹到指定分类（只存路径引用，不移动原文件）。
        /// 已存在时更新分类并返回 false；新加入返回 true。
        /// </summary>
        public bool AddItem(string path, string category)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string clean = path.Trim().TrimEnd('\\');
            if (clean.Length == 2 && clean[1] == ':') clean += "\\";
            string targetCat = ResolveTargetCategory(category);
            string norm = NormalizeKey(clean);

            foreach (Item existing in Items)
            {
                if (string.Equals(NormalizeKey(existing.Path), norm, StringComparison.OrdinalIgnoreCase))
                {
                    existing.Category = targetCat;
                    Save();
                    return false;
                }
            }

            Item it = new Item();
            it.Path = clean;
            it.Name = DisplayNameOf(clean);
            it.Category = targetCat;
            it.IsFolder = Directory.Exists(clean);
            it.AddedAt = DateTime.UtcNow.Ticks;
            Items.Add(it);
            Save();
            return true;
        }

        public bool MoveItem(string path, string newCategory)
        {
            if (string.IsNullOrWhiteSpace(path) || !ContainsCategory(newCategory)) return false;
            string norm = NormalizeKey(path);
            foreach (Item it in Items)
            {
                if (string.Equals(NormalizeKey(it.Path), norm, StringComparison.OrdinalIgnoreCase))
                {
                    it.Category = newCategory;
                    Save();
                    return true;
                }
            }
            return false;
        }

        /// <summary>重新定位失效条目的磁盘路径（保留原分类，若目标已存在则合并去重）。</summary>
        public bool RelinkItem(string oldPath, string newPath)
        {
            if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath)) return false;
            string cleanNew = newPath.Trim().TrimEnd('\\');
            if (cleanNew.Length == 2 && cleanNew[1] == ':') cleanNew += "\\";
            string oldNorm = NormalizeKey(oldPath);
            string newNorm = NormalizeKey(cleanNew);

            Item target = null;
            int duplicateIndex = -1;
            for (int i = 0; i < Items.Count; i++)
            {
                string norm = NormalizeKey(Items[i].Path);
                if (string.Equals(norm, oldNorm, StringComparison.OrdinalIgnoreCase)) target = Items[i];
                else if (string.Equals(norm, newNorm, StringComparison.OrdinalIgnoreCase)) duplicateIndex = i;
            }
            if (target == null) return false;

            if (duplicateIndex >= 0)
            {
                Items[duplicateIndex].Category = target.Category;
                Items.Remove(target);
            }
            else
            {
                target.Path = cleanNew;
                target.Name = DisplayNameOf(cleanNew);
                target.IsFolder = Directory.Exists(cleanNew);
            }
            Save();
            return true;
        }

        /// <summary>根目录迁移后，批量把落在旧目录下的固定引用切换到新目录前缀。</summary>
        public int RelinkPrefix(string oldRoot, string newRoot)
        {
            if (string.IsNullOrWhiteSpace(oldRoot) || string.IsNullOrWhiteSpace(newRoot)) return 0;
            string oldTrim = oldRoot.Trim().TrimEnd('\\');
            string newTrim = newRoot.Trim().TrimEnd('\\');
            if (string.Equals(oldTrim, newTrim, StringComparison.OrdinalIgnoreCase)) return 0;
            string oldPrefix = oldTrim + "\\";

            int updated = 0;
            List<KeyValuePair<string, string>> replacements = new List<KeyValuePair<string, string>>();
            foreach (Item it in Items)
            {
                string p = (it.Path ?? "").Trim().TrimEnd('\\');
                if (string.Equals(p, oldTrim, StringComparison.OrdinalIgnoreCase))
                    replacements.Add(new KeyValuePair<string, string>(it.Path, newTrim));
                else if (p.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                    replacements.Add(new KeyValuePair<string, string>(it.Path, newTrim + p.Substring(oldTrim.Length)));
            }
            foreach (KeyValuePair<string, string> pair in replacements)
                if (RelinkItem(pair.Key, pair.Value)) updated++;
            return updated;
        }

        /// <summary>清理指定分类（或全部）中磁盘已不存在的失效引用，绝不删除磁盘文件。</summary>
        public int RemoveMissingIn(string category)
        {
            bool all = string.IsNullOrEmpty(category) || category == AllCategory;
            int removed = 0;
            for (int i = Items.Count - 1; i >= 0; i--)
            {
                Item it = Items[i];
                if (!all && !string.Equals(it.Category, category, StringComparison.OrdinalIgnoreCase))
                    continue;
                bool exists = false;
                try { exists = File.Exists(it.Path) || Directory.Exists(it.Path); } catch { }
                if (!exists)
                {
                    Items.RemoveAt(i);
                    removed++;
                }
            }
            if (removed > 0) Save();
            return removed;
        }

        public bool SetPinned(string path, bool pinned)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string norm = NormalizeKey(path);
            foreach (Item it in Items)
            {
                if (string.Equals(NormalizeKey(it.Path), norm, StringComparison.OrdinalIgnoreCase))
                {
                    if (it.Pinned == pinned) return true;
                    it.Pinned = pinned;
                    Save();
                    return true;
                }
            }
            return false;
        }

        /// <summary>修改面板上的显示别名（绝不修改磁盘原文件/文件夹名）；传空串恢复原名。</summary>
        public bool RenameDisplay(string path, string newDisplayName)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string norm = NormalizeKey(path);
            foreach (Item it in Items)
            {
                if (string.Equals(NormalizeKey(it.Path), norm, StringComparison.OrdinalIgnoreCase))
                {
                    string clean = (newDisplayName ?? "").Trim();
                    it.Name = string.IsNullOrEmpty(clean) ? DisplayNameOf(it.Path) : clean;
                    Save();
                    return true;
                }
            }
            return false;
        }

        /// <summary>从面板移除引用（绝对不删除磁盘原文件）。</summary>
        public bool RemoveItem(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string norm = NormalizeKey(path);
            for (int i = 0; i < Items.Count; i++)
            {
                if (string.Equals(NormalizeKey(Items[i].Path), norm, StringComparison.OrdinalIgnoreCase))
                {
                    Items.RemoveAt(i);
                    Save();
                    return true;
                }
            }
            return false;
        }

        public int CountIn(string category)
        {
            if (string.IsNullOrEmpty(category) || category == AllCategory) return Items.Count;
            int n = 0;
            foreach (Item it in Items)
                if (string.Equals(it.Category, category, StringComparison.OrdinalIgnoreCase)) n++;
            return n;
        }

        /// <summary>按分类与搜索关键字筛选条目：文件夹排在前面，组内按名称排序。</summary>
        public List<Item> Query(string category, string search)
        {
            bool all = string.IsNullOrEmpty(category) || category == AllCategory;
            string q = (search ?? "").Trim();
            List<Item> result = new List<Item>();

            foreach (Item it in Items)
            {
                if (!all && !string.Equals(it.Category, category, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrEmpty(q))
                {
                    bool hit = Pinyin.Matches(it.Name, q)
                        || it.Path.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                        || Pinyin.Matches(it.Category, q);
                    if (!hit) continue;
                }
                result.Add(it);
            }

            result.Sort(delegate(Item a, Item b)
            {
                if (a.Pinned != b.Pinned) return a.Pinned ? -1 : 1;
                if (a.IsFolder != b.IsFolder) return a.IsFolder ? -1 : 1;
                return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            });
            return result;
        }

        string ResolveTargetCategory(string category)
        {
            if (!string.IsNullOrEmpty(category) && ContainsCategory(category)) return category;
            return Categories.Count > 0 ? Categories[0] : DefaultCategories[0];
        }

        static string NormalizeKey(string path)
        {
            return (path ?? "").Trim().TrimEnd('\\').ToLowerInvariant();
        }

        static string DisplayNameOf(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string trimmed = path.TrimEnd('\\');
            if (trimmed.Length == 2 && trimmed[1] == ':') return trimmed;
            string name = Path.GetFileName(trimmed);
            return string.IsNullOrEmpty(name) ? trimmed : name;
        }

        static string GetString(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) && v is string ? (string)v : "";
        }

        static bool GetBool(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) && v is bool && (bool)v;
        }

        static long GetLong(Dictionary<string, object> d, string key)
        {
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return 0;
            try { return Convert.ToInt64(v); } catch { return 0; }
        }
    }
}
