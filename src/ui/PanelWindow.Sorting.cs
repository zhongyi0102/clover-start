using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Clover
{
    /// <summary>「常用」与「全部」页的多维排序、保留天数切换、首字母快跳条与分类分组。</summary>
    partial class PanelWindow
    {
        const string TileSectionCommonRecentTag = "common-recent-section";
        const string TileSectionAlphaBarTag = "all-alpha-jump-bar";
        Border stickyAlphaBarHost;
        int pendingCommonPinCount;
        readonly Dictionary<string, long> installTimeCache = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        string EffectiveCommonSortMode()
        {
            return Settings.SanitizeCommonSort(settings == null ? "smart" : settings.CommonSortMode);
        }

        int EffectiveCommonRetentionDays()
        {
            return Settings.SanitizeRetentionDays(settings == null ? 3 : settings.CommonRetentionDays);
        }

        string EffectiveAllSortMode()
        {
            return Settings.SanitizeAllSort(settings == null ? "name" : settings.AllSortMode);
        }

        bool AllManualSort()
        {
            List<string> order;
            return customOrders.TryGetValue("", out order) && order != null && order.Count > 0;
        }

        void RestoreAllAutoSort()
        {
            if (current != "" || !AllManualSort()) return;
            CancelTileDrag();
            customOrders.Remove("");
            SaveCustomOrders();
            RenderApps();
            ShowToast("已恢复「全部」自动排序");
        }

        static string CommonSortLabel(string mode)
        {
            if (mode == "recent") return "最近打开";
            if (mode == "frequent") return "历史高频";
            return "智能综合";
        }

        static string RetentionLabel(int days)
        {
            return days <= 0 ? "不限" : days + " 天";
        }

        static string AllSortLabel(string mode)
        {
            if (mode == "frequent") return "使用频率";
            if (mode == "installed") return "最近安装";
            if (mode == "category") return "按分类分组";
            return "名称 A–Z";
        }

        int CompareCommonRecent(AppItem a, AppItem b, long nowTicks)
        {
            string mode = EffectiveCommonSortMode();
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
            int smart = usage == null ? 0 : RecentDays(b, nowTicks).CompareTo(RecentDays(a, nowTicks));
            if (smart == 0 && usage != null) smart = RecentCount(b, nowTicks).CompareTo(RecentCount(a, nowTicks));
            if (smart == 0) smart = b.LastUsed.CompareTo(a.LastUsed);
            return smart != 0 ? smart : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        }

        int CompareAllApps(AppItem x, AppItem y)
        {
            // 低价值始终沉底
            if (x.LowValue != y.LowValue) return x.LowValue ? 1 : -1;

            string mode = EffectiveAllSortMode();
            if (!x.LowValue && mode == "frequent")
            {
                int u = y.Usage.CompareTo(x.Usage);
                if (u != 0) return u;
                int l = y.LastUsed.CompareTo(x.LastUsed);
                if (l != 0) return l;
            }
            else if (!x.LowValue && mode == "installed")
            {
                int t = InstallTimeTicks(y).CompareTo(InstallTimeTicks(x));
                if (t != 0) return t;
            }
            else if (!x.LowValue && mode == "category")
            {
                int catCmp = AllCategoryRank(x).CompareTo(AllCategoryRank(y));
                if (catCmp != 0) return catCmp;
            }
            else
            {
                int sourceOrder = HasStoreLabel(x).CompareTo(HasStoreLabel(y));
                if (sourceOrder != 0) return sourceOrder;
            }

            int c = string.Compare(
                Pinyin.SortKey(x.Name), Pinyin.SortKey(y.Name), StringComparison.Ordinal);
            if (c != 0) return c;
            return string.Compare(x.Path, y.Path, StringComparison.OrdinalIgnoreCase);
        }

        long InstallTimeTicks(AppItem a)
        {
            if (a == null || string.IsNullOrEmpty(a.Path)) return 0;
            long cached;
            if (installTimeCache.TryGetValue(a.Path, out cached)) return cached;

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
            installTimeCache[a.Path] = ticks;
            return ticks;
        }

        static string AllCategoryLabel(AppItem a)
        {
            if (a == null) return "其他";
            if (HasStoreLabel(a)) return "微软商店";
            return string.IsNullOrWhiteSpace(a.Category) ? "其他" : a.Category;
        }

        static int AllCategoryRank(AppItem a)
        {
            string label = AllCategoryLabel(a);
            if (label == "微软商店") return 98;
            for (int i = 0; i < Catalog.DefaultOrder.Length; i++)
                if (string.Equals(Catalog.DefaultOrder[i], label, StringComparison.Ordinal)) return i;
            return label == "其他" ? 99 : 50;
        }

        void AttachCommonSortControls(Grid row)
        {
            StackPanel bar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            string curSort = EffectiveCommonSortMode();
            Button sortBtn = null;
            sortBtn = MakeDeskToolButton("排序：" + CommonSortLabel(curSort) + " ▾", "切换「最近常用」的排序方式", delegate
            {
                ContextMenu cm = new ContextMenu();
                string[][] opts = new string[][]
                {
                    new[] { "smart", "智能综合（活跃天数与次数）" },
                    new[] { "recent", "最近打开（刚用过的排最前）" },
                    new[] { "frequent", "历史高频（总启动次数优先）" }
                };
                foreach (string[] opt in opts)
                {
                    string key = opt[0];
                    MenuItem mi = new MenuItem { Header = opt[1], IsCheckable = true, IsChecked = curSort == key };
                    mi.Click += delegate
                    {
                        if (settings == null) return;
                        settings.CommonSortMode = key;
                        settings.Save();
                        RenderApps();
                    };
                    cm.Items.Add(mi);
                }
                cm.PlacementTarget = sortBtn;
                cm.IsOpen = true;
            });
            sortBtn.Margin = new Thickness(0, 0, 4, 0);
            bar.Children.Add(sortBtn);

            int curDays = EffectiveCommonRetentionDays();
            Button daysBtn = null;
            daysBtn = MakeDeskToolButton("保留：" + RetentionLabel(curDays) + " ▾", "设置未固定应用的常用保留时间", delegate
            {
                ContextMenu cm = new ContextMenu();
                int[] choices = new int[] { 3, 7, 30, 0 };
                foreach (int d in choices)
                {
                    int val = d;
                    MenuItem mi = new MenuItem
                    {
                        Header = val == 0 ? "不限时间（保留全部使用过的应用）" : val + " 天未用退出常用",
                        IsCheckable = true,
                        IsChecked = curDays == val
                    };
                    mi.Click += delegate
                    {
                        if (settings == null) return;
                        settings.CommonRetentionDays = val;
                        settings.Save();
                        RenderApps();
                        ShowToast(val == 0 ? "常用保留时间已设为：不限" : "常用保留时间已设为：" + val + " 天");
                    };
                    cm.Items.Add(mi);
                }
                cm.PlacementTarget = daysBtn;
                cm.IsOpen = true;
            });
            daysBtn.Margin = new Thickness(0, 0, 4, 0);
            bar.Children.Add(daysBtn);

            Button reset = MakeDeskToolButton("恢复自动排序", "固定项仍在前面；只恢复常用排序，不取消固定或删除启动记录，也不影响全部页", RestoreCommonAutoSort);
            reset.IsEnabled = CommonManualSort();
            reset.Opacity = reset.IsEnabled ? 1 : 0.55;
            bar.Children.Add(reset);

            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(bar, 2);
            row.Children.Add(bar);
        }

        void AttachAllSortControls(Grid row)
        {
            StackPanel bar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            string curMode = EffectiveAllSortMode();
            Button sortBtn = null;
            sortBtn = MakeDeskToolButton("排序：" + AllSortLabel(curMode) + " ▾", "切换「全部」页的应用排序方式", delegate
            {
                ContextMenu cm = new ContextMenu();
                string[][] opts = new string[][]
                {
                    new[] { "name", "名称 A–Z（逐字拼音）" },
                    new[] { "frequent", "使用频率（常用优先）" },
                    new[] { "installed", "最近安装（新软件在前）" },
                    new[] { "category", "按分类分组（办公 / 开发 / 影音…）" }
                };
                foreach (string[] opt in opts)
                {
                    string key = opt[0];
                    MenuItem mi = new MenuItem { Header = opt[1], IsCheckable = true, IsChecked = curMode == key };
                    mi.Click += delegate
                    {
                        if (settings == null) return;
                        settings.AllSortMode = key;
                        settings.Save();
                        if (AllManualSort())
                        {
                            customOrders.Remove("");
                            SaveCustomOrders();
                        }
                        RenderApps();
                    };
                    cm.Items.Add(mi);
                }
                cm.PlacementTarget = sortBtn;
                cm.IsOpen = true;
            });
            bar.Children.Add(sortBtn);

            if (AllManualSort())
            {
                Button reset = MakeDeskToolButton("恢复自动排序", "清除「全部」页手动拖拽顺序，按当前排序方式排列", RestoreAllAutoSort);
                reset.Margin = new Thickness(4, 0, 0, 0);
                bar.Children.Add(reset);
            }

            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(bar, 2);
            row.Children.Add(bar);
        }

        static char InitialLetterOf(AppItem a)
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

        Border MakeAlphaJumpBar(List<AppItem> activeApps, int activeCount)
        {
            WrapPanel letters = new WrapPanel { Orientation = Orientation.Horizontal };
            List<char> present = new List<char>();
            HashSet<char> seen = new HashSet<char>();
            for (int i = 0; i < activeCount && i < activeApps.Count; i++)
            {
                char ch = InitialLetterOf(activeApps[i]);
                if (seen.Add(ch)) present.Add(ch);
            }
            present.Sort(delegate(char a, char b)
            {
                if (a == '#') return 1;
                if (b == '#') return -1;
                return a.CompareTo(b);
            });

            foreach (char ch in present)
            {
                char target = ch;
                Button btn = new Button
                {
                    Content = Ui.T(target.ToString(), 11, Ui.Sub, FontWeights.Medium),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(6, 2, 6, 2),
                    Margin = new Thickness(0, 0, 2, 2),
                    MinWidth = 22,
                    Cursor = Cursors.Hand,
                    ToolTip = "跳转到 " + target + " 开头的应用",
                    Template = UiButtons.Template(Ui.R.Sm)
                };
                AutomationProperties.SetName(btn, "跳转到字母 " + target);
                btn.MouseEnter += delegate { btn.Background = Ui.Hover; };
                btn.MouseLeave += delegate { btn.Background = Brushes.Transparent; };
                btn.Click += delegate { JumpToInitialLetter(target); };
                letters.Children.Add(btn);
            }

            return new Border
            {
                Tag = TileSectionAlphaBarTag,
                Background = Ui.GlassStrip,
                BorderBrush = Ui.Edge,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(Ui.R.Md),
                Padding = new Thickness(6, 3, 6, 1),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Child = letters
            };
        }

        void UpdateStickyAlphaBar(List<AppItem> activeApps, int activeCount, bool show)
        {
            if (stickyAlphaBarHost == null) return;
            if (!show || activeApps == null || activeCount < 16)
            {
                stickyAlphaBarHost.Child = null;
                stickyAlphaBarHost.Visibility = Visibility.Collapsed;
                return;
            }
            stickyAlphaBarHost.Child = MakeAlphaJumpBar(activeApps, activeCount);
            stickyAlphaBarHost.Visibility = Visibility.Visible;
        }

        void HideStickyAlphaBar()
        {
            if (stickyAlphaBarHost == null) return;
            stickyAlphaBarHost.Child = null;
            stickyAlphaBarHost.Visibility = Visibility.Collapsed;
        }

        void JumpToInitialLetter(char target)
        {
            if (renderedApps == null || renderedTiles == null) return;
            for (int i = 0; i < renderedApps.Count && i < renderedTiles.Count; i++)
            {
                if (renderedApps[i].LowValue) break;
                if (InitialLetterOf(renderedApps[i]) == target)
                {
                    SelectTile(i, true);
                    return;
                }
            }
        }

        Border MakeCategorySubHeader(string categoryName)
        {
            StackPanel sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new Border
            {
                Width = 4,
                Height = 12,
                CornerRadius = new CornerRadius(2),
                Background = Ui.Accent,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            sp.Children.Add(Ui.T(categoryName, 11.5, Ui.Fg, FontWeights.SemiBold));
            Border b = new Border
            {
                Tag = "all-cat-sub:" + categoryName,
                Background = Brushes.Transparent,
                BorderBrush = Ui.Line,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Margin = new Thickness(2, renderedApps.Count == 0 ? 2 : Ui.S.Sm, 2, 4),
                Padding = new Thickness(2, 2, 2, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Child = sp
            };
            return b;
        }
    }
}
