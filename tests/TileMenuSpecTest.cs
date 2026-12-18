using System;
using System.Collections.Generic;

namespace Clover
{
    static class TileMenuSpecTest
    {
        static int passed, failed;

        static void Check(bool ok, string name)
        {
            if (ok) { passed++; Console.WriteLine("PASS  " + name); }
            else { failed++; Console.WriteLine("FAIL  " + name); }
        }

        static int Main()
        {
            Console.WriteLine("=== TileMenuSpec & PanelViewProjection & PanelAppSorter 测试 ===");

            // 1. 普通桌面应用在「常用」页未固定
            AppItem chrome = new AppItem { Name = "Google Chrome", Path = @"C:\Apps\chrome.exe", Role = AppRole.User, Category = "网络通讯", Usage = 10, LastUsed = 200 };
            TileMenuSpec.Snapshot s1 = TileMenuSpec.Build(chrome, true, false, false, true);
            Check(s1.CanRunAsAdmin && s1.CanOpenLocation && s1.CanCopyPath, "普通应用支持管理员运行、打开位置与复制路径");
            Check(s1.CanPinCommon && s1.PinHeader == "固定到常用", "未固定用户应用显示「固定到常用」");
            Check(s1.ShowDismissRecent, "常用页未固定项显示暂时移除");
            Check(s1.ShowLaunchEntry && s1.ShowStartupSetup && s1.ShowSoftwareDetails, "普通应用开放启动入口、自启设置与软件详情");

            // 2. 已固定项不显示暂时移除
            TileMenuSpec.Snapshot s2 = TileMenuSpec.Build(chrome, true, true, false, true);
            Check(s2.PinHeader == "取消固定到常用" && !s2.ShowDismissRecent, "已固定项文案切换且不显示暂时移除");

            // 3. 商店应用不支持管理员运行与打开位置
            AppItem store = new AppItem { Name = "计算器", Path = @"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", Source = "Store", Role = AppRole.User };
            TileMenuSpec.Snapshot s3 = TileMenuSpec.Build(store, false, false, true, true);
            Check(!s3.CanRunAsAdmin && !s3.CanOpenLocation && !s3.ShowStartupSetup, "商店应用关闭管理员运行、打开位置与自启设置");
            Check(s3.CanPinCommon && s3.ShowSoftwareDetails, "商店应用仍可固定到常用并查看软件详情");

            // 4. 多入口归并元数据
            chrome.EntryVariants.Add(new AppEntryVariant { Label = "原版", Path = chrome.Path });
            chrome.EntryVariants.Add(new AppEntryVariant { Label = "Karing 代理", Path = @"C:\Desktop\Chrome (Karing 代理).lnk" });
            chrome.DefaultEntryLabel = "Karing 代理";
            TileMenuSpec.Snapshot s4 = TileMenuSpec.Build(chrome, false, false, false, true);
            Check(s4.HasEntryVariants && s4.EntryVariantCount == 2 && s4.DefaultEntryLabel == "Karing 代理", "多入口变体数量与默认入口标签正确传递");

            // 5. PanelViewProjection 低价值收集与分段
            AppItem low = new AppItem { Name = "卸载工具", Path = @"C:\Apps\unins.exe", Role = AppRole.LowValue, LowValue = true };
            AppItem comp = new AppItem { Name = "运行库", Path = @"C:\Apps\vc.exe", Role = AppRole.Computer };
            AppItem hid = new AppItem { Name = "已隐藏", Path = @"C:\Apps\hid.exe", Role = AppRole.User, Hidden = true };
            List<AppItem> all = new List<AppItem> { chrome, low, comp, hid };
            Check(PanelViewProjection.CollectLowValueApps(all).Count == 1, "CollectLowValueApps 仅收集可见低价值应用");
            Check(PanelViewProjection.CountVisibleApps(all) == 2, "CountVisibleApps 排除隐藏项与电脑类");

            List<AppItem> normalPart, lowPart;
            PanelViewProjection.SplitLowValueSegment(new List<AppItem> { chrome, low }, true, out normalPart, out lowPart);
            Check(normalPart.Count == 1 && lowPart.Count == 0, "折叠低价值时 lowPart 为空");
            PanelViewProjection.SplitLowValueSegment(new List<AppItem> { chrome, low }, false, out normalPart, out lowPart);
            Check(normalPart.Count == 1 && lowPart.Count == 1, "展开低价值时 normalPart 与 lowPart 正确切分");

            // 6. PanelAppSorter 排序与首字母
            AppItem wx = new AppItem { Name = "微信", Path = @"C:\Apps\WeChat.exe", Usage = 50, LastUsed = 500, Category = "网络通讯" };
            Check(PanelAppSorter.InitialLetterOf(wx) == 'W', "微信首字母提取为 W");
            Check(PanelAppSorter.CompareAllApps(wx, chrome, "frequent", _ => false, null) < 0, "按频率排序时高频应用排前");
            Check(PanelAppSorter.CompareAllApps(chrome, low, "frequent", _ => false, null) < 0, "低价值应用在任何排序下均沉底");

            // 7. TileDragPlanner 分区钳制与重排
            Check(TileDragPlanner.ClampTargetIndex(0, 5, 6, 2, true) == 1, "常用页固定项不能拖入普通区");
            Check(TileDragPlanner.ClampTargetIndex(4, 0, 6, 2, true) == 2, "常用页普通项不能拖到固定区前");
            Check(TileDragPlanner.ClampTargetIndex(4, 0, 6, 2, false) == 0, "全部页允许自由重排到首位");
            List<string> seq = new List<string> { "A", "B", "C" };
            Check(TileDragPlanner.ApplyReorder(seq, 2, 0) && seq[0] == "C" && seq[1] == "A", "ApplyReorder 正确移动元素");

            Console.WriteLine("通过 " + passed + " / 失败 " + failed);
            return failed == 0 ? 0 : 1;
        }
    }
}
