using System;
using System.Collections.Generic;
using System.IO;
using Clover;

/// <summary>
/// 纯 Core 端到端验收测试（零 WPF 依赖，在 -CoreOnly 与 GitHub Actions CI 中自动执行）。
/// 覆盖 v1.0.8 核心闭环：统一搜索快捷动作、扩展名规则沉淀、只读归位体检、纯 Core 排序/拖拽/菜单投影。
/// </summary>
class CoreAcceptanceTest
{
    static int passed = 0;
    static int failed = 0;

    static void Check(string name, bool ok, string detail = "")
    {
        if (ok) { passed++; Console.WriteLine("  PASS " + name); }
        else { failed++; Console.WriteLine("  FAIL " + name + (string.IsNullOrEmpty(detail) ? "" : " : " + detail)); }
    }

    static string NewTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "CloverCoreAcc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static void TestBuiltInActions()
    {
        List<SearchResult> cn = BuiltInActions.Match("收纳");
        Check("BuiltInActions 中文关键词匹配收纳桌面", cn.Exists(r => BuiltInActions.ActionIdOf(r.Path) == "collect-desktop"));

        List<SearchResult> py = BuiltInActions.Match("tj");
        Check("BuiltInActions 拼音首字母匹配归位体检", py.Exists(r => BuiltInActions.ActionIdOf(r.Path) == "health-check"));

        List<SearchResult> en = BuiltInActions.Match("settings");
        Check("BuiltInActions 英文关键词匹配设置", en.Exists(r => BuiltInActions.ActionIdOf(r.Path) == "settings"));

        List<SearchResult> singleChar = BuiltInActions.Match("s");
        Check("BuiltInActions 单字母 ASCII 不抢占常用应用", singleChar.Count == 0);

        Check("BuiltInActions.IsActionPath 识别 action:// 前缀",
            BuiltInActions.IsActionPath("action://health-check") && !BuiltInActions.IsActionPath(@"C:\test.exe"));
        Check("BuiltInActions.ActionIdOf 提取动作 ID",
            BuiltInActions.ActionIdOf("action://startup-manager") == "startup-manager");
    }

    static void TestDeskRuleQuickBuilder()
    {
        string dir = NewTempDir();
        try
        {
            DeskRuleQuickBuilder.Result r1 = DeskRuleQuickBuilder.AddExtensionRule(dir, @"C:\Desk\report.PDF", "工作");
            Check("快速沉淀新建 .pdf 规则", r1.Saved && r1.Added && r1.Extension == ".pdf");

            DeskRuleQuickBuilder.Result r2 = DeskRuleQuickBuilder.AddExtensionRule(dir, @"C:\Desk\other.pdf", "工作");
            Check("重复扩展名自动去重不新增", r2.Saved && !r2.Added && !r2.Merged);

            DeskRuleQuickBuilder.Result r3 = DeskRuleQuickBuilder.AddExtensionRule(dir, @"C:\Desk\notes.docx", "工作");
            Check("同目标分类自动合并扩展名", r3.Saved && r3.Merged && !r3.Added);

            DesktopOrganizeRules loaded = DesktopOrganizeRules.Load(dir);
            Check("规则落盘后合并为单条规则且包含 .pdf/.docx",
                loaded.Items.Count == 1
                && loaded.Items[0].Extensions.Contains(".pdf")
                && loaded.Items[0].Extensions.Contains(".docx"));

            DeskRuleQuickBuilder.Result r4 = DeskRuleQuickBuilder.AddExtensionRule(dir, @"C:\Desk\README", "工作");
            Check("无扩展名文件拒绝建规则", !r4.Saved);

            DeskRuleQuickBuilder.Result r5 = DeskRuleQuickBuilder.AddExtensionRule(dir, @"C:\Desk\Chrome.lnk", "工作");
            DeskRuleQuickBuilder.Result r6 = DeskRuleQuickBuilder.AddExtensionRule(dir, @"C:\Desk\Site.url", "工作");
            Check("快捷方式 .lnk/.url 拦截不建规则", !r5.Saved && !r6.Saved);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    static void TestHealthCheck()
    {
        string dir = NewTempDir();
        try
        {
            string okFile = Path.Combine(dir, "exists.txt");
            File.WriteAllText(okFile, "ok");
            string missingFile = Path.Combine(dir, "gone.txt");

            PinnedFilesStore store = new PinnedFilesStore(dir);
            store.AddItem(okFile, "工作");
            store.AddItem(missingFile, "工作");
            store.AddItem(@"\\fileserver\share\doc.txt", "工作");

            List<AppItem> apps = new List<AppItem>
            {
                new AppItem { Name = "正常应用", Path = okFile, Category = "工具" },
                new AppItem { Name = "缺失快捷方式", Path = Path.Combine(dir, "missing.lnk"), Category = "工具" },
                new AppItem { Name = "卸载程序", Path = okFile, Category = "工具", LowValue = true }
            };

            HealthCheck.Report report = HealthCheck.Run(dir, apps);
            Check("体检识别失联固定文件", report.MissingPinnedFiles.Count == 1);
            Check("体检跳过 UNC 网络路径不卡顿", report.SkippedUncCount == 1);
            Check("体检识别缺失应用快捷方式", report.BrokenAppShortcuts.Count == 1);
            Check("体检统计低价值应用数量", report.LowValueCount == 1);
            Check("体检汇总 Issues 数量正确", report.TotalIssues == 2);
            Check("体检摘要包含问题提示", report.SummaryText().Contains("失联") && report.SummaryText().Contains("失效"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    static void TestPanelCorePipeline()
    {
        List<AppItem> apps = new List<AppItem>
        {
            new AppItem { Name = "Beta", Path = @"C:\b.exe", Usage = 2, LastUsed = 100 },
            new AppItem { Name = "Alpha", Path = @"C:\a.exe", Usage = 10, LastUsed = 200 },
            new AppItem { Name = "Uninstaller", Path = @"C:\u.exe", LowValue = true }
        };

        List<AppItem> normal, low;
        PanelViewProjection.SplitLowValueSegment(apps, false, out normal, out low);
        Check("面板投影分离正常项与低价值项", normal.Count == 2 && low.Count == 1);
        PanelViewProjection.SplitLowValueSegment(apps, true, out normal, out low);
        Check("面板投影折叠低价值项时 lowPart 为空", normal.Count == 2 && low.Count == 0);

        int cmp = PanelAppSorter.CompareCommonRecent(apps[1], apps[0], "frequent", null, null);
        Check("常用页按历史高频排序", cmp < 0);

        int clamped = TileDragPlanner.ClampTargetIndex(0, 2, 3, 1, true);
        Check("磁贴拖拽固定区边界约束", clamped == 0);

        List<string> order = new List<string> { "A", "B", "C" };
        bool moved = TileDragPlanner.ApplyReorder(order, 0, 2);
        Check("磁贴拖拽重排顺序正确", moved && order[2] == "A");
    }

    static int Main()
    {
        Console.WriteLine("CoreAcceptanceTest: pure-Core end-to-end checks");
        TestBuiltInActions();
        TestDeskRuleQuickBuilder();
        TestHealthCheck();
        TestPanelCorePipeline();
        Console.WriteLine("通过 " + passed + " 项，失败 " + failed + " 项");
        return failed == 0 ? 0 : 1;
    }
}
