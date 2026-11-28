using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Clover
{
    // Production common-page pinning, recent usage, ordering and control reuse.
    static class CommonPinTest
    {
        static int passed, failed;
        static void Check(bool ok, string name)
        {
            if (ok) passed++; else failed++;
            Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name);
        }
        static void Wait(PanelWindow panel)
        {
            for (int i = 0; i < 100 && !panel.TestDeferredRenderComplete(); i++)
            {
                Dispatcher.CurrentDispatcher.Invoke(new Action(delegate { }), DispatcherPriority.ApplicationIdle);
                System.Threading.Thread.Sleep(20);
            }
            panel.UpdateLayout();
        }
        static bool Text(DependencyObject node, string value)
        {
            TextBlock t = node as TextBlock;
            if (t != null && t.Text.Contains(value)) return true;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (Text(VisualTreeHelper.GetChild(node, i), value)) return true;
            return false;
        }
        static Button ResetButton(DependencyObject node)
        {
            Button b = node as Button;
            if (b != null && AutomationProperties.GetName(b) == "恢复自动排序") return b;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            {
                Button found = ResetButton(VisualTreeHelper.GetChild(node, i));
                if (found != null) return found;
            }
            return null;
        }
        static Border Tile(PanelWindow panel, string path)
        {
            int i = panel.TestRenderedIndexOfPath(path);
            return i < 0 ? null : panel.TestRenderedTileSnapshot()[i];
        }
        static int SelectedIndex(PanelWindow panel)
        {
            return (int)typeof(PanelWindow).GetField("selectedIndex",
                BindingFlags.Instance | BindingFlags.NonPublic).GetValue(panel);
        }
        static void MouseDown(UIElement element)
        {
            element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent
            });
            element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent
            });
        }
        [STAThread]
        static int Main()
        {
            string root = Path.Combine(Path.GetTempPath(), "CloverCommonRules-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "config"));
            Application app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            PanelWindow panel = null;
            try
            {
                long now = DateTime.UtcNow.Ticks;
                AppItem fixture = new AppItem { Name = "Code", Path = "code.exe", Usage = 3, LastUsed = now };
                Check(PanelWindow.IsCommonByUsage(fixture, 0, now), "刚启动的用户应用进入常用");
                fixture.LastUsed = now - UsageStore.RecentWindowTicks + 1;
                Check(PanelWindow.IsCommonByUsage(fixture, 0, now), "72 小时边界前仍显示");
                fixture.LastUsed--;
                Check(!PanelWindow.IsCommonByUsage(fixture, 0, now), "恰好连续 72 小时未用就移除");
                fixture.LastUsed = now + 1;
                Check(!PanelWindow.IsCommonByUsage(fixture, 0, now), "异常未来时间不进入常用");
                fixture.LastUsed = now; fixture.LowValue = true;
                Check(!PanelWindow.IsCommonByUsage(fixture, 0, now), "旧低价值布尔标记也不进入常用");
                fixture.LowValue = false; fixture.Role = AppRole.LowValue;
                Check(!PanelWindow.IsCommonByUsage(fixture, 0, now), "低价值即使使用频繁也不进入");
                fixture.Role = AppRole.Computer;
                Check(!PanelWindow.IsCommonByUsage(fixture, 0, now), "电脑用的只保留搜索");
                fixture.Role = AppRole.User; fixture.Hidden = true;
                Check(!PanelWindow.IsCommonByUsage(fixture, 0, now), "手动隐藏不能从常用重新出现");
                fixture.Hidden = false; fixture.ExcludedEntry = true;
                Check(!PanelWindow.IsCommonByUsage(fixture, 0, now), "非应用排除入口不进入");
                fixture.ExcludedEntry = false;
                Check(!PanelWindow.IsCommonByUsage(fixture, now, now), "手动移除快照生效");
                Check(PanelWindow.IsCommonByUsage(fixture, now - 1, now), "再次启动后可重新进入");
                fixture.LastUsed = 0;
                Check(!PanelWindow.IsCommonByUsage(fixture, 0, now), "缺少最后启动时间不冒充近期应用");
                Check(!PanelWindow.IsCommonByUsage(null, 0, now), "空入口安全过滤");
                Check(PanelWindow.CommonMenuFor(false, 3) == PanelWindow.CommonMenuAction.None,
                    "其它页不显示暂时移除动作");
                Check(PanelWindow.CommonMenuFor(true, 3, true) == PanelWindow.CommonMenuAction.None,
                    "固定项不提供容易误解的暂时移除动作");
                Check(PanelWindow.CommonMenuFor(true, 3) == PanelWindow.CommonMenuAction.DismissRecent,
                    "普通近期项保留暂时移除动作");
                Check(CommonUsagePolicy.CanPin(fixture), "没有启动记录也能人工固定");
                List<string> pins = new List<string>();
                Check(CommonUsagePolicy.SetPinned(pins, "shell:AppsFolder\\Demo.App!App", true), "商店入口可按完整身份固定");
                Check(!CommonUsagePolicy.SetPinned(pins, "SHELL:APPSFOLDER\\DEMO.APP!APP", true) && pins.Count == 1,
                    "固定按完整路径忽略大小写去重");
                Check(CommonUsagePolicy.SetPinned(pins, "shell:AppsFolder\\Other.App!App", true) && pins.Count == 2,
                    "不同入口不按名字合并");
                Check(CommonUsagePolicy.SetPinned(pins, "SHELL:APPSFOLDER\\DEMO.APP!APP", false) && pins.Count == 1,
                    "取消固定只移除目标身份");

                List<object> entries = new List<object>();
                string[] paths = new string[7];
                for (int i = 0; i < paths.Length; i++)
                {
                    paths[i] = Path.Combine(root, "app" + i + ".exe");
                    File.WriteAllText(paths[i], "fixture");
                    entries.Add(new Dictionary<string, object> { { "name", "用户应用 " + i }, { "path", paths[i] }, { "category", "其他" } });
                }
                File.WriteAllText(Path.Combine(root, "config", "apps.json"), new JavaScriptSerializer().Serialize(
                    new Dictionary<string, object> { { "apps", entries } }));
                Settings settings = Settings.Load(root);
                // Pinning tests do not analyze wallpaper. Keep the existing manual-theme
                // assertions deterministic instead of allowing delayed automatic samples.
                settings.AutoAppearance = false; settings.Theme = "light";
                settings.PinnedCommon.Add(paths[2]);
                settings.PinnedCommon.Add(paths[3]);
                settings.PinnedCommon.Add(paths[4]);
                settings.LowValueMarked.Add(paths[2]);
                settings.ComputerAppRoles.Add(paths[5]);
                settings.Save();
                HiddenApps.Load(root).Hide(paths[6]);
                UsageStore usage = UsageStore.Load(root);
                usage.Record(paths[0], now - 2 * TimeSpan.TicksPerDay);
                usage.Record(paths[0], now - TimeSpan.TicksPerDay);
                usage.Record(paths[0], now);
                for (int i = 0; i < 12; i++) usage.Record(paths[1], now);
                usage.Record(paths[2], now);
                usage.Record(paths[3], now - 4 * TimeSpan.TicksPerDay);
                usage.Record(paths[5], now); usage.Record(paths[6], now);
                Check(usage.GetRecentDays(paths[0], now) == 3 && usage.GetRecentDays(paths[1], now) == 1,
                    "近期持续使用与一次集中启动可区分");
                Check(usage.GetRecentCount(paths[0], now) == 3 && usage.GetRecentCount(paths[1], now) == 12,
                    "最近三天启动次数单独统计");
                Check(usage.GetRecentCount(paths[3], now) == 0 && usage.GetCount(paths[3]) == 1,
                    "过期记录不计近期，但累计历史保留");
                UsageStore reloaded = UsageStore.Load(root);
                Check(reloaded.GetRecentCount(paths[0], now) == 3 && reloaded.GetRecentDays(paths[0], now) == 3,
                    "近期频率与持续天数保存后往返");
                string legacyRoot = Path.Combine(root, "legacy");
                Directory.CreateDirectory(Path.Combine(legacyRoot, "config"));
                File.WriteAllText(Path.Combine(legacyRoot, "config", "usage.json"), new JavaScriptSerializer().Serialize(
                    new Dictionary<string, object> { { "apps", new Dictionary<string, object> {
                        { "legacy.exe", new Dictionary<string, object> { { "count", 999 }, { "last", now } } } } } }));
                UsageStore legacy = UsageStore.Load(legacyRoot);
                Check(legacy.GetCount("legacy.exe") == 999 && legacy.GetRecentCount("legacy.exe", now) == 1,
                    "旧累计次数不伪造近期频率，保留最后一次启动");

                panel = new PanelWindow(root, null, Settings.Load(root));
                panel.Width = panel.MinWidth; panel.Show(); panel.TestSwitchCategory("常用"); Wait(panel);
                Check(panel.TestRenderedTileSnapshot().Count == 4 && panel.TestFirstRenderedPath() == paths[3],
                    "旧有效固定恢复显示，过期和未启动项优先且近期项不重复");
                Check(Tile(panel, paths[2]) == null && !panel.TestPinCommon(paths[2], true),
                    "固定不能绕过低价值过滤或改分类");
                Check(!panel.TestPinCommon(paths[5], true) && !panel.TestPinCommon(paths[6], true),
                    "电脑类和隐藏应用不能固定");
                Check(AutomationProperties.GetName(Tile(panel, paths[3])).Contains("已固定到常用")
                    && Text(panel, "固定 2 项优先"), "固定项图钉有可读状态及窄窗说明");
                SavePreview(panel, "common-pin-light.png");
                Ui.ApplyTheme(Ui.ThemeMode.Dark); panel.UpdateLayout(); SavePreview(panel, "common-pin-dark.png");
                Ui.ApplyTheme(Ui.ThemeMode.Light);
                panel.TestPinCommon(paths[3], false); panel.TestPinCommon(paths[4], false);
                Check(Tile(panel, paths[3]) == null && Tile(panel, paths[4]) == null,
                    "取消过期或未启动项固定后自然退出常用");
                Check(panel.TestClassificationOf(paths[2]) == AppRole.LowValue, "旧固定不覆盖低价值分类");
                Check(panel.TestRenderedTileSnapshot().Count == 2 && panel.TestFirstRenderedPath() == paths[0],
                    "统一常用仅有近期用户应用，持续使用优先于单日高频");
                Check(!Text(panel, "手动固定") && !Text(panel, "最近常用") && Text(panel, "自动排序"),
                    "没有固定与最近分组，明确显示自动排序");
                Border selectedCommon = Tile(panel, paths[0]);
                MouseDown(selectedCommon);
                Check(SelectedIndex(panel) >= 0, "常用页单击应用保持选中");
                MouseDown((UIElement)typeof(PanelWindow).GetField("tilePanel",
                    BindingFlags.Instance | BindingFlags.NonPublic).GetValue(panel));
                Check(SelectedIndex(panel) == -1 && selectedCommon.BorderBrush == Brushes.Transparent,
                    "常用页点击内容空白处取消当前选择");
                Check(!(bool)typeof(PanelWindow).GetMethod("LaunchSelected",
                    BindingFlags.Instance | BindingFlags.NonPublic).Invoke(panel, null),
                    "常用取消选中后Enter不会默认启动首项");
                Button reset = ResetButton(panel);
                Check(reset != null && !reset.IsEnabled && reset.ActualWidth > 0,
                    "窄窗口恢复按钮可见，自动状态不可重复恢复");
                Border kept = Tile(panel, paths[0]);
                panel.TestCommitDrag(0, 2);
                Check(panel.TestFirstRenderedPath() == paths[1] && Text(panel, "手动排序"),
                    "统一列表拖动立即切换手动排序");
                Check(ReferenceEquals(kept, Tile(panel, paths[0])) && panel.TestTileMapConsistent(),
                    "拖动不刷新磁贴图标和映射");
                Check(ResetButton(panel).IsEnabled, "手动状态可以恢复自动排序");
                panel.TestExpireCommon(paths[0]);
                Check(Tile(panel, paths[0]) == null && Tile(panel, paths[1]) != null && Text(panel, "手动排序"),
                    "没有新启动也检测过期，手动排序不豁免三天规则");
                Check(UsageStore.Load(root).GetCount(paths[0]) == 3, "过期检查不改写真实启动历史");
                panel.TestRecordAppUsage(paths[0]); panel.TestSwitchCategory("常用"); Wait(panel);
                panel.Close(); panel = new PanelWindow(root, null, Settings.Load(root));
                panel.Show(); panel.TestSwitchCategory("常用"); Wait(panel);
                Check(panel.TestFirstRenderedPath() == paths[1] && Text(panel, "手动排序"),
                    "手动模式与顺序重启后保持");
                kept = Tile(panel, paths[0]);
                ResetButton(panel).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(panel.TestFirstRenderedPath() == paths[0] && Text(panel, "自动排序"),
                    "恢复按钮走生产动作重新使用近期排序");
                Check(ReferenceEquals(kept, Tile(panel, paths[0])) && panel.TestTileMapConsistent(),
                    "恢复自动排序复用现有磁贴");
                Check(UsageStore.Load(root).GetCount(paths[1]) == 12, "恢复不删除真实启动历史");
                panel.TestDismissCommon(paths[0]);
                Check(Tile(panel, paths[0]) == null && UsageStore.Load(root).GetCount(paths[0]) == 4,
                    "从常用移除仅影响本页，历史仍保留");
                panel.TestRecordAppUsage(paths[0]); panel.TestSwitchCategory("常用"); Wait(panel);
                Check(Tile(panel, paths[0]) != null, "再次从四叶草启动后自然重入常用");
                panel.TestSwitchCategory(""); Wait(panel);
                panel.TestOrder(new List<string> { paths[4], paths[1], paths[0], paths[3] });
                panel.TestSwitchCategory("常用"); Wait(panel);
                panel.TestCommitDrag(0, 2); panel.TestRestoreCommonAutoSort();
                panel.TestSwitchCategory(""); Wait(panel);
                Check(panel.TestFirstRenderedPath() == paths[4], "常用恢复不改变全部页个人顺序");
                Border selectedAll = Tile(panel, paths[4]);
                MouseDown(selectedAll);
                Check(SelectedIndex(panel) >= 0, "全部页单击应用保持选中");
                MouseDown((UIElement)typeof(PanelWindow).GetField("tilePanel",
                    BindingFlags.Instance | BindingFlags.NonPublic).GetValue(panel));
                Check(SelectedIndex(panel) == -1 && selectedAll.BorderBrush == Brushes.Transparent,
                    "全部页点击内容空白处取消当前选择");
                Check(!(bool)typeof(PanelWindow).GetMethod("LaunchSelected",
                    BindingFlags.Instance | BindingFlags.NonPublic).Invoke(panel, null),
                    "全部取消选中后Enter不会默认启动首项");
                Check(Tile(panel, paths[3]) != null && Tile(panel, paths[4]) != null,
                    "过期与未启动应用仍留在全部，不隐藏软件");
                panel.TestSwitchCategory("常用"); Wait(panel);
                for (int i = 0; i < 6; i++) panel.TestRecordAppUsage(paths[2]);
                panel.TestSwitchCategory("常用"); Wait(panel);
                Check(Tile(panel, paths[2]) == null, "低价值即使再次启动也不会回常用");
                panel.Close(); panel = new PanelWindow(root, null, Settings.Load(root));
                panel.Show(); panel.TestSwitchCategory("常用"); Wait(panel);
                Check(Text(panel, "自动排序") && panel.TestFirstRenderedPath() == paths[0],
                    "恢复自动状态重启后保持");
                TestPinInteractions(ref panel, root, paths);
                TestSearchLifetime(panel);
                TestIndependentPins(panel, root, paths[0]);
                Ui.ApplyTheme(Ui.ThemeMode.Light);
                Check(Ui.TileHover.Color.A < 255 && Ui.TilePressed.Color.A > Ui.TileHover.Color.A,
                    "浅色磁贴交互仍保持半透明");
                Ui.ApplyTheme(Ui.ThemeMode.Dark);
                Check(Ui.TileHover.Color.A < 255 && Ui.TilePressed.Color.A > Ui.TileHover.Color.A,
                    "深色磁贴交互仍保持半透明");
                Ui.ApplyTheme(Ui.ThemeMode.Light);
            }
            catch (Exception ex) { Check(false, "异常：" + ex); }
            finally
            {
                if (panel != null) panel.Close();
                app.Shutdown();
                try { Directory.Delete(root, true); } catch { }
            }
            Console.WriteLine("通过 " + passed + " / 失败 " + failed);
            return failed == 0 ? 0 : 1;
        }
        static void SavePreview(PanelWindow panel, string name)
        {
            typeof(PanelWindow).GetField("suppressDeactivate", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(panel, DateTime.Now.AddMinutes(1));
            panel.Show(); panel.Activate();
            for (int i = 0; i < 3; i++)
                Dispatcher.CurrentDispatcher.Invoke(new Action(delegate { }), DispatcherPriority.ApplicationIdle);
            Ui.SetAutomaticPalette(null);
            Ui.ApplyTheme(name.Contains("dark") ? Ui.ThemeMode.Dark : Ui.ThemeMode.Light);
            panel.ApplyTheme();
            FrameworkElement content = (FrameworkElement)panel.Content;
            content.UpdateLayout();
            RenderTargetBitmap bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth),
                (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(content);
            PngBitmapEncoder encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (FileStream stream = File.Create(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name))) encoder.Save(stream);
        }
        static void TestIndependentPins(PanelWindow panel, string root, string ownerPath)
        {
            string exe = Path.Combine(root, "companion-hans.exe"); File.WriteAllBytes(exe, new byte[] { 1, 2 });
            var definition = LaunchEntries.Save(root, new LaunchEntries.Entry { Owner = ownerPath, Name = "独立测试软件", Purpose = "汉化启动", Executable = exe, Directory = root }, null);
            CatalogPreloader.Invalidate(); panel.RefreshCatalogQuiet(); panel.TestSwitchCategory(""); Wait(panel);
            string identity = LaunchEntries.Identity(definition.Id);
            Check(Tile(panel, identity) != null && Text(Tile(panel, identity), "汉化启动"), "独立入口磁贴明确呈现用途标识");
            Check(panel.TestPinCommon(identity, true), "独立入口可直接固定到常用");
            panel.TestSwitchCategory("常用"); Wait(panel);
            Border original = Tile(panel, identity);
            Check(original != null && UsageStore.Load(root).GetCount(identity) == 0, "独立固定无须启动历史且不运行应用");
            definition.Purpose = "工作配置"; LaunchEntries.Save(root, definition, definition.Revision);
            CatalogPreloader.Invalidate(); panel.RefreshCatalogQuiet(); Wait(panel);
            Check(ReferenceEquals(original, Tile(panel, identity)) && Text(original, "工作配置"), "编辑用途原位更新磁贴，固定身份不变");
            var catalog = (Catalog)typeof(PanelWindow).GetField("catalog", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(panel);
            var app = catalog.Apps.Find(a => a.Path == ownerPath); string alias = ownerPath + ".alias"; app.AliasPaths.Add(alias);
            var settings = (Settings)typeof(PanelWindow).GetField("settings", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(panel);
            settings.PinnedCommon.RemoveAll(p => p == ownerPath); settings.PinnedCommon.Add(alias); settings.SaveChecked("pinnedCommon");
            Check(panel.TestPinCommon(ownerPath, false) && !Settings.Load(root).PinnedCommon.Contains(alias), "合并别名固定可明确取消并持久保存");
        }
        static void TestPinInteractions(ref PanelWindow panel, string root, string[] paths)
        {
            Border recent = Tile(panel, paths[0]); MouseDown(recent);
            MenuItem menu = panel.TestCommonPinMenu(paths[1]);
            Check((string)menu.Header == "固定到常用" && menu.IsEnabled, "近期项使用原生固定菜单");
            int usageBefore = UsageStore.Load(root).GetCount(paths[1]);
            menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(panel.TestFirstRenderedPath() == paths[1] && ReferenceEquals(recent, Tile(panel, paths[0]))
                && SelectedIndex(panel) == panel.TestRenderedIndexOfPath(paths[0]),
                "真实菜单固定优先，复用磁贴且保留原选中");
            Check(UsageStore.Load(root).GetCount(paths[1]) == usageBefore, "固定不伪造启动记录");
            panel.TestPinCommon(paths[1].ToUpperInvariant(), true);
            Check(Settings.Load(root).PinnedCommon.FindAll(p => string.Equals(p, paths[1], StringComparison.OrdinalIgnoreCase)).Count == 1,
                "重复固定不产生多份持久记录");
            panel.TestCommitDrag(panel.TestRenderedIndexOfPath(paths[0]), 0);
            Check(panel.TestFirstRenderedPath() == paths[1], "普通项不能拖到固定项前面");
            panel.TestCommitDrag(0, panel.TestRenderedTileSnapshot().Count);
            Check(panel.TestFirstRenderedPath() == paths[1], "固定项不能拖入自动项区域");
            panel.TestSwitchCategory(""); Wait(panel);
            Border target = Tile(panel, paths[4]);
            typeof(PanelWindow).GetMethod("ShowTileMenu", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(panel, new object[] { typeof(PanelWindow).GetMethod("FindAppByPath", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(panel, new object[] { paths[4] }), target, true });
            ContextMenu context = (ContextMenu)typeof(PanelWindow).GetField("activeTileMenu", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(panel);
            MenuItem actualPin = null;
            foreach (object item in context.Items)
            {
                MenuItem action = item as MenuItem;
                if (action != null && (string)action.Header == "固定到常用") actualPin = action;
            }
            Check(context.IsOpen && context.Placement == System.Windows.Controls.Primitives.PlacementMode.Bottom
                && actualPin != null && actualPin.IsEnabled, "实际键盘菜单显示可用固定入口");
            context.IsOpen = false;
            actualPin.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            panel.TestSwitchCategory("常用"); Wait(panel);
            Check(Tile(panel, paths[4]) != null, "键盘菜单共用生产固定动作");
            panel.TestCommitDrag(1, 0);
            Check(panel.TestFirstRenderedPath() == paths[4], "固定项内部可手动排序");
            panel.TestRestoreCommonAutoSort();
            Check(panel.TestFirstRenderedPath() == paths[1] && Tile(panel, paths[4]) != null,
                "恢复自动排序保留固定并恢复固定先后");
            panel.TestDismissCommon(paths[1]);
            Check(Tile(panel, paths[1]) != null, "暂时移除不会暗中解除固定");
            panel.TestExpireCommon(paths[1]);
            Check(Tile(panel, paths[1]) != null, "固定项不受72小时过期影响");
            panel.TestClassification(paths[1], AppRole.Computer);
            Check(Tile(panel, paths[1]) == null, "固定后改电脑类仍立即隐藏");
            panel.TestClassification(paths[1], AppRole.User);
            Check(Tile(panel, paths[1]) != null, "恢复用户类时保留人工固定意图");

            string settingsFile = Path.Combine(root, "config", "settings.json");
            string backup = settingsFile + ".pin-test-original";
            File.Move(settingsFile, backup); Directory.CreateDirectory(settingsFile);
            try
            {
                Check(!panel.TestPinCommon(paths[3], true) && Tile(panel, paths[3]) == null,
                    "保存失败回滚内存与显示，不冒充固定成功");
            }
            finally { Directory.Delete(settingsFile); File.Move(backup, settingsFile); }
            Check(!Settings.Load(root).PinnedCommon.Contains(paths[3]), "保存失败保留原配置");
            panel.Close(); panel = new PanelWindow(root, null, Settings.Load(root));
            panel.Width = panel.MinWidth; panel.Show(); panel.TestSwitchCategory("常用"); Wait(panel);
            Check(panel.TestFirstRenderedPath() == paths[1] && Tile(panel, paths[4]) != null, "固定名单重启后保持");
            Check(panel.TestTileMapConsistent(), "固定与重启后磁贴映射一致");
            menu = panel.TestCommonPinMenu(paths[1]);
            Check((string)menu.Header == "取消固定到常用", "已固定项菜单明确取消固定");
            menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(Tile(panel, paths[1]) != null && !AutomationProperties.GetName(Tile(panel, paths[1])).Contains("已固定"),
                "取消近期项固定仍留常用并清除状态标识");
            panel.TestPinCommon(paths[4], false);
            panel.TestSwitchCategory(""); Wait(panel);
            menu = panel.TestCommonPinMenu(paths[3]);
            menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            panel.TestSwitchCategory("常用"); Wait(panel);
            Check(Tile(panel, paths[3]) != null && panel.TestFirstRenderedPath() == paths[3], "全部页可固定不近期应用到常用");
            panel.TestPinCommon(paths[3], false);
        }
        static void TestSearchLifetime(PanelWindow panel)
        {
            using (System.Threading.ManualResetEvent entered = new System.Threading.ManualResetEvent(false))
            using (System.Threading.ManualResetEvent release = new System.Threading.ManualResetEvent(false))
            {
                SearchResultList results = (SearchResultList)typeof(PanelWindow).GetField("searchResults", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(panel);
                try
                {
                    SystemSearch.SetIndexBuilderForTest(delegate
                    {
                        entered.Set(); release.WaitOne(3000);
                        return new List<SearchResult> { new SearchResult { Name = "测试后台查询", Path = "test.exe", Source = "测试" } };
                    });
                    panel.TestSetSearchText("测试后台查询");
                    DateTime until = DateTime.UtcNow.AddSeconds(2);
                    while (!entered.WaitOne(0) && DateTime.UtcNow < until)
                    { Dispatcher.CurrentDispatcher.Invoke(new Action(delegate { }), DispatcherPriority.ApplicationIdle); System.Threading.Thread.Sleep(10); }
                    Check(entered.WaitOne(0) && results.PendingQueriesForTest > 0, "实际面板搜索进入等待共享索引");
                    panel.TestSwitchCategory("文件");
                    Check(System.Threading.SpinWait.SpinUntil(delegate { return results.PendingQueriesForTest == 0; }, 1000), "切页取消正在等待的查询");
                    release.Set();
                    Check(System.Threading.SpinWait.SpinUntil(delegate { return SystemSearch.IndexedCount == 1; }, 1000), "切页不取消共用索引建设");
                    panel.TestSwitchCategory("全部"); panel.TestSetSearchText("测试后台查询"); panel.HidePanel();
                    System.Threading.Thread.Sleep(150); Dispatcher.CurrentDispatcher.Invoke(new Action(delegate { }), DispatcherPriority.ApplicationIdle);
                    Check(results.ShownCount == 0 && results.PendingQueriesForTest == 0, "收起期间防抖不启动新的后台查询");
                    panel.RefreshCatalogQuiet();
                    Check(results.PendingQueriesForTest == 0, "后台扫描刷新隐藏面板不重启搜索");
                    // Do not start deferred automatic appearance work in this search-only
                    // fixture; the suite's final theme assertions use the existing brushes.
                }
                finally { release.Set(); SystemSearch.SetIndexBuilderForTest(null); }
            }
        }
    }
}
