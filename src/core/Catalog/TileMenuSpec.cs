using System;
using System.Collections.Generic;
using System.IO;

namespace Clover
{
    /// <summary>
    /// 磁贴右键菜单的纯数据规格与可用性判定（零 WPF 依赖，可独立进入 -CoreOnly CI 单测）。
    /// </summary>
    static class TileMenuSpec
    {
        public sealed class Snapshot
        {
            public bool CanRunAsAdmin;
            public bool CanCopyPath;
            public bool CanOpenLocation;
            public bool CanPinCommon;
            public bool IsPinnedCommon;
            public string PinHeader = "";
            public bool ShowDismissRecent;
            public bool HasEntryVariants;
            public int EntryVariantCount;
            public string DefaultEntryLabel = "原版";
            public bool ShowSoftwareDetails;
            public bool ShowLaunchEntry;
            public bool ShowStartupSetup;
            public bool ShowHide;
            public AppRole CurrentRole;
        }

        public static Snapshot Build(
            AppItem app,
            bool inCommonTab,
            bool isPinnedCommon,
            bool isStoreApp,
            bool hasSoftwareView)
        {
            Snapshot s = new Snapshot();
            if (app == null) return s;

            string path = app.Path ?? "";
            bool isShell = AppPaths.IsShellPath(path);
            bool isCustom = LaunchEntries.IsCustom(app);

            s.CanCopyPath = !string.IsNullOrWhiteSpace(path);
            s.CanRunAsAdmin = !isStoreApp && !isShell && !string.IsNullOrWhiteSpace(path);
            s.CanOpenLocation = !isStoreApp && !isShell && !string.IsNullOrWhiteSpace(path);

            s.IsPinnedCommon = isPinnedCommon;
            s.CanPinCommon = !app.Hidden && !app.ExcludedEntry && !app.LowValue && app.Role == AppRole.User;
            s.PinHeader = isPinnedCommon ? "取消固定到常用" : "固定到常用";
            s.ShowDismissRecent = inCommonTab && !isPinnedCommon;

            int vCount = app.EntryVariants == null ? 0 : app.EntryVariants.Count;
            s.HasEntryVariants = vCount >= 2;
            s.EntryVariantCount = vCount;
            s.DefaultEntryLabel = string.IsNullOrEmpty(app.DefaultEntryLabel) ? "原版" : app.DefaultEntryLabel;

            s.ShowSoftwareDetails = hasSoftwareView && !app.Hidden;
            s.ShowLaunchEntry = !isStoreApp && !isShell;
            s.ShowStartupSetup = !isStoreApp && !isShell && !isCustom;
            s.ShowHide = !app.Hidden;
            s.CurrentRole = app.Role;
            return s;
        }
    }

    /// <summary>
    /// 面板应用列表的纯内存投影计算（零 WPF 依赖，可独立单测）：
    /// 负责低价值列表收集、正常段/低价值段切分及可见应用计数。
    /// </summary>
    static class PanelViewProjection
    {
        public static List<AppItem> CollectLowValueApps(IEnumerable<AppItem> apps)
        {
            List<AppItem> list = new List<AppItem>();
            if (apps == null) return list;
            foreach (AppItem a in apps)
            {
                if (a == null || a.Hidden || a.ExcludedEntry || a.Role == AppRole.Computer) continue;
                if (a.LowValue) list.Add(a);
            }
            return list;
        }

        public static void SplitLowValueSegment(
            List<AppItem> ordered,
            bool collapseLow,
            out List<AppItem> normalPart,
            out List<AppItem> lowPart)
        {
            normalPart = new List<AppItem>();
            lowPart = new List<AppItem>();
            if (ordered == null) return;
            foreach (AppItem a in ordered)
            {
                if (a == null || a.Hidden || a.ExcludedEntry || a.Role == AppRole.Computer) continue;
                if (a.LowValue)
                {
                    if (!collapseLow) lowPart.Add(a);
                }
                else
                {
                    normalPart.Add(a);
                }
            }
        }

        public static int CountVisibleApps(IEnumerable<AppItem> apps)
        {
            int count = 0;
            if (apps == null) return 0;
            foreach (AppItem a in apps)
            {
                if (a == null || a.Hidden || a.ExcludedEntry || a.Role == AppRole.Computer) continue;
                count++;
            }
            return count;
        }
    }
}
