using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Clover
{
    /// <summary>
    /// 「常用」与「全部」页的纯逻辑排序与分组协调器（零 WPF 依赖，可独立单测）。
    /// 从 PanelWindow.Sorting.cs 抽离，负责比较策略、安装时间解析、分类权重与首字母计算。
    /// </summary>
    static class PanelAppSorter
    {
        public static string CommonSortLabel(string mode)
        {
            if (mode == "recent") return "最近打开";
            if (mode == "frequent") return "历史高频";
            return "智能综合";
        }

        public static string RetentionLabel(int days)
        {
            return days <= 0 ? "不限" : days + " 天";
        }

        public static string AllSortLabel(string mode)
        {
            if (mode == "frequent") return "使用频率";
            if (mode == "installed") return "最近安装";
            if (mode == "category") return "按分类分组";
            return "名称 A–Z";
        }

        public static int CompareCommonRecent(
            AppItem a,
            AppItem b,
            string mode,
            Func<AppItem, int> recentDays,
            Func<AppItem, int> recentCount)
        {
            if (mode == "recent")
            {
                int c = b.LastUsed.CompareTo(a.LastUsed);
                if (c != 0) return c;
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            }
            if (mode == "frequent")
            {
                int c = b.Usage.CompareTo(a.Usage);
                if (c == 0) c = b.LastUsed.CompareTo(a.LastUsed);
                return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            }
            int smart = recentDays == null ? 0 : recentDays(b).CompareTo(recentDays(a));
            if (smart == 0 && recentCount != null) smart = recentCount(b).CompareTo(recentCount(a));
            if (smart == 0) smart = b.LastUsed.CompareTo(a.LastUsed);
            return smart != 0 ? smart : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        }

        public static int CompareAllApps(
            AppItem x,
            AppItem y,
            string mode,
            Func<AppItem, bool> hasStoreLabel,
            Dictionary<string, long> installTimeCache)
        {
            // 低价值始终沉底
            if (x.LowValue != y.LowValue) return x.LowValue ? 1 : -1;

            if (!x.LowValue && mode == "frequent")
            {
                int u = y.Usage.CompareTo(x.Usage);
                if (u != 0) return u;
                int l = y.LastUsed.CompareTo(x.LastUsed);
                if (l != 0) return l;
            }
            else if (!x.LowValue && mode == "installed")
            {
                int t = InstallTimeTicks(y, installTimeCache).CompareTo(InstallTimeTicks(x, installTimeCache));
                if (t != 0) return t;
            }
            else if (!x.LowValue && mode == "category")
            {
                int catCmp = AllCategoryRank(x, hasStoreLabel).CompareTo(AllCategoryRank(y, hasStoreLabel));
                if (catCmp != 0) return catCmp;
            }
            else if (hasStoreLabel != null)
            {
                int sourceOrder = hasStoreLabel(x).CompareTo(hasStoreLabel(y));
                if (sourceOrder != 0) return sourceOrder;
            }

            int c = string.Compare(
                Pinyin.SortKey(x.Name), Pinyin.SortKey(y.Name), StringComparison.Ordinal);
            if (c != 0) return c;
            return string.Compare(x.Path, y.Path, StringComparison.OrdinalIgnoreCase);
        }

        public static long InstallTimeTicks(AppItem a, Dictionary<string, long> cache)
        {
            if (a == null || string.IsNullOrEmpty(a.Path)) return 0;
            long cached;
            if (cache != null && cache.TryGetValue(a.Path, out cached)) return cached;

            long ticks = 0;
            if (!string.IsNullOrEmpty(a.InstallDate) && a.InstallDate.Length >= 8)
            {
                DateTime dt;
                if (DateTime.TryParseExact(a.InstallDate.Substring(0, 8), "yyyyMMdd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
                    ticks = dt.Ticks;
            }
            if (ticks == 0 && !AppPaths.IsShellPath(a.Path))
            {
                try
                {
                    if (File.Exists(a.Path)) ticks = File.GetCreationTimeUtc(a.Path).Ticks;
                }
                catch { }
            }
            if (cache != null) cache[a.Path] = ticks;
            return ticks;
        }

        public static string AllCategoryLabel(AppItem a, Func<AppItem, bool> hasStoreLabel)
        {
            if (a == null) return "其他";
            if (hasStoreLabel != null && hasStoreLabel(a)) return "微软商店";
            return string.IsNullOrWhiteSpace(a.Category) ? "其他" : a.Category;
        }

        public static int AllCategoryRank(AppItem a, Func<AppItem, bool> hasStoreLabel)
        {
            string label = AllCategoryLabel(a, hasStoreLabel);
            if (label == "微软商店") return 98;
            for (int i = 0; i < Catalog.DefaultOrder.Length; i++)
                if (string.Equals(Catalog.DefaultOrder[i], label, StringComparison.Ordinal)) return i;
            return label == "其他" ? 99 : 50;
        }

        public static char InitialLetterOf(AppItem a)
        {
            if (a == null || string.IsNullOrWhiteSpace(a.Name)) return '#';
            string key = Pinyin.SortKey(a.Name);
            if (!string.IsNullOrEmpty(key))
            {
                char ch = char.ToUpperInvariant(key[0]);
                if (ch >= 'A' && ch <= 'Z') return ch;
            }
            return '#';
        }
    }
}
