using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Web.Script.Serialization;

namespace Clover
{
    /// <summary>数据层：目录/配置的加载与保存、刷新、对外接口（供 TriggerWindow 与 AppWatcher 调用）。</summary>
    partial class PanelWindow
    {
        /// <summary>
        /// 读取上次浏览的分类（重启后恢复）。
        ///
        /// 用途：你频繁用 dev-run.ps1 重启程序看效果，每次都要重新点分类很烦。
        /// 位置由 layout.json 保存，分类由这里保存，两者合起来就是"重启后回到原样"。
        ///
        /// 只存分类名，不存搜索词——搜索是临时的，恢复它反而意外。
        /// </summary>
        void LoadLastCategory()
        {
            try
            {
                if (!File.Exists(lastCatPath)) return;
                string json = JsonIO.Read(lastCatPath);
                if (string.IsNullOrEmpty(json)) return;

                JavaScriptSerializer ser = new JavaScriptSerializer();
                Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(json);
                if (d == null) return;

                object v;
                if (!d.TryGetValue("category", out v) || v == null) return;
                string cat = Convert.ToString(v);
                if (cat == SoftwareCategory || cat == "文件") { current = SoftwareCategory; return; }
                if (string.IsNullOrEmpty(cat)) return;

                // 「全部」永远有效
                if (cat == "") { current = ""; return; }

                // 「常用」即使暂时为空也接受：界面会显示"从面板启动几次就会出现"的提示，
                // 那是有意义的空状态，不是错误。
                if (cat == "常用") { current = "常用"; return; }

                // 「隐藏的项目」只在**确实还有隐藏项**时才有效。
                // 否则会出现：取消隐藏全部 → 重启 → 停在一个已消失的分类上，面板一片空白。
                if (cat == HiddenCategory)
                {
                    if (catalog.HiddenItems().Count > 0) { current = cat; return; }
                    Ui.Log("上次分类「隐藏的项目」已无内容，回退到「全部」");
                    return;
                }

                // 历史名称（「虚拟桌面」「桌面」）→ 映射到当前内置名。
                //
                // 标签改名后，last-category.json 里可能还记着旧名；
                // 不映射就会误判成「已不存在」并回退到「全部」。
                foreach (string legacyName in LegacyDesktopNames)
                {
                    if (string.Equals(cat, legacyName, StringComparison.OrdinalIgnoreCase))
                    {
                        current = VirtualDesktopCategory;
                        Ui.Log("上次分类「" + cat + "」已改名为「"
                            + VirtualDesktopCategory + "」，沿用新名");
                        return;
                    }
                }

                // 默认内置「桌面文件」永远有效。
                if (cat == VirtualDesktopCategory) { current = VirtualDesktopCategory; return; }

                // 自定义标签（虚拟桌面）：只要还在 nav-tabs.json 里就有效。
                //
                // 不能走下面「必须还在 catalog.Order 里」那条：自定义标签不是
                // 应用分类，它对应的是磁盘文件夹，与 catalog 无关。
                if (customTabs != null && customTabs.FindIndex(cat) >= 0)
                {
                    current = cat;
                    return;
                }

                // 普通分类：必须还在 Order 里，**且还有可见项**。
                // 只查 Order 不够——单个隐藏会把某分类掏空，那样也该回退。
                bool existsInOrder = false;
                foreach (string c in catalog.Order)
                {
                    if (string.Equals(c, cat, StringComparison.Ordinal)) { existsInOrder = true; break; }
                }
                if (existsInOrder && catalog.ByCategory(cat).Count > 0)
                {
                    current = cat;
                    return;
                }

                // 分类已不存在或已被掏空 → 保持默认（全部）
                Ui.Log("上次分类「" + cat + "」已不存在或没有可见项，回退到「全部」");
            }
            catch (Exception ex)
            {
                Ui.Log("读取上次分类失败（忽略，用默认）: " + ex.Message);
            }
        }

        /// <summary>记住当前分类，供下次启动恢复。</summary>
        void SaveLastCategory()
        {
            try
            {
                if (string.IsNullOrEmpty(lastCatPath)) return;
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["category"] = current;
                d["updated"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                JavaScriptSerializer ser = new JavaScriptSerializer();
                JsonIO.WriteAtomic(lastCatPath, ser.Serialize(d));
            }
            catch { }
        }

        void LoadCustomOrders()
        {
            try
            {
                if (!File.Exists(orderPath)) return;
                JavaScriptSerializer ser = new JavaScriptSerializer();
                string orderJson = JsonIO.Read(orderPath);
                if (string.IsNullOrEmpty(orderJson)) return;
                Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(orderJson);
                if (d == null) return;

                // ---- 分类系统下线：只接受「常用」和「全部(__all__)」两个键 ----
                //
                // 老 order.json 里可能还有「办公」「开发」这类分类键。它们已经没有
                // 对应的界面标签，继续读进来只会白占内存、并在下次存盘时被写回去。
                //
                // **安全顺序**（用户明确要求）：
                //   ① 先解析成功（走到这里说明 JSON 是好的）
                //   ② 只保留两个已知键，其余**跳过不读**
                //   ③ 若发现旧键 → 先备份原文件（order.json.bak-cleanup）
                //   ④ 备份成功后才写回清理后的版本
                //   ⑤ 任何一步失败 → 保留原文件不动，只记日志
                //
                // 注意：跳过旧键**不等于删除数据** —— 在备份成功之前，
                // 原文件（含「办公」的 13 条排序）始终留在磁盘上。
                List<string> droppedKeys = new List<string>();
                foreach (KeyValuePair<string, object> kv in d)
                {
                    // 已知键：__all__（= 全部）和 常用
                    bool known = kv.Key == AllKey || kv.Key == "常用";
                    if (!known)
                    {
                        droppedKeys.Add(kv.Key);
                        continue;
                    }

                    List<string> list = new List<string>();
                    object[] arr = kv.Value as object[];
                    if (arr != null)
                    {
                        foreach (object o in arr) list.Add(Convert.ToString(o));
                    }
                    else if (kv.Value is System.Collections.IEnumerable)
                    {
                        foreach (object o in (System.Collections.IEnumerable)kv.Value) list.Add(Convert.ToString(o));
                    }
                    customOrders[RestoreCatKey(kv.Key)] = list;
                }

                // ---- 发现旧键 → 备份后清理 ----
                if (droppedKeys.Count > 0)
                {
                    string backupPath = orderPath + ".bak-cleanup";
                    bool backedUp = false;
                    try
                    {
                        File.Copy(orderPath, backupPath, true);
                        backedUp = File.Exists(backupPath)
                            && new FileInfo(backupPath).Length > 0;
                    }
                    catch (Exception bex)
                    {
                        Ui.LogError(bex, "order.json 备份");
                    }

                    if (!backedUp)
                    {
                        // 备份失败 → 不写回，保留原文件（下次启动再试）
                        Ui.Log("order.json 有 " + droppedKeys.Count
                            + " 个废弃分类键，但备份失败，已保留原文件不清理");
                    }
                    else
                    {
                        // 只写两个已知键
                        SaveCustomOrders();
                        Ui.Log("order.json 已清理 " + droppedKeys.Count
                            + " 个废弃分类键（" + string.Join(", ", droppedKeys.ToArray())
                            + "），原文件备份到 order.json.bak-cleanup");
                    }
                }
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "读 order.json");
            }
        }

        /// <summary>
        /// 「全部」分类在 order.json 里的键名。
        /// 用可读的名字而不是空串——空串是合法的 JSON 键，但会让
        /// PowerShell 的 ConvertFrom-Json、jq 之外的工具报错，手工排查时很别扭。
        /// </summary>
        const string AllKey = "__all__";

        public const string SoftwareCategory = NavTabs.SoftwareKey;

        /// <summary>
        /// 默认内置虚拟桌面的内部名。启动即存在，不需要用户手动创建；
        /// 也不允许改名或删除。
        /// </summary>
        public const string VirtualDesktopCategory = "桌面文件";

        /// <summary>该内置标签的历史名称，用于自动迁移旧数据。</summary>
        public static readonly string[] LegacyDesktopNames =
            new string[] { "虚拟桌面", "桌面" };

        /// <summary>存盘时把内部标识转成文件里的键名。</summary>
        public static string FileCatKey(string internalKey)
        {
            return string.IsNullOrEmpty(internalKey) ? AllKey : internalKey;
        }

        /// <summary>读取时把文件里的键名转回内部标识（兼容老的 "" 写法）。</summary>
        public static string RestoreCatKey(string fileKey)
        {
            return fileKey == AllKey ? "" : fileKey;
        }

        void SaveCustomOrders()
        {
            try
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                foreach (KeyValuePair<string, List<string>> kv in customOrders)
                    d[FileCatKey(kv.Key)] = kv.Value;
                JavaScriptSerializer ser = new JavaScriptSerializer();
                JsonIO.WriteAtomic(orderPath, ser.Serialize(d));
            }
            catch { }
        }

        void ApplyCustomOrder(List<AppItem> list, string category = null)
        {
            List<string> order;
            if (!customOrders.TryGetValue(category ?? current, out order) || order == null || order.Count == 0) return;
            Dictionary<string, int> idx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < order.Count; i++)
            {
                if (!idx.ContainsKey(order[i])) idx[order[i]] = i;
            }
            List<AppItem> sorted = new List<AppItem>(list);
            foreach (AppItem app in sorted) if (!idx.ContainsKey(app.Path))
                foreach (string alias in app.AliasPaths) if (idx.ContainsKey(alias)) { idx[app.Path] = idx[alias]; break; }
            List<AppItem> ordered = new List<AppItem>();
            foreach (AppItem a in System.Linq.Enumerable.OrderBy(sorted, x => idx.ContainsKey(x.Path) ? idx[x.Path] : int.MaxValue)) ordered.Add(a);
            list.Clear();
            list.AddRange(ordered);
        }
    }
}
