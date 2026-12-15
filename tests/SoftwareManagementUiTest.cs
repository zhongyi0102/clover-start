using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Web.Script.Serialization;

namespace Clover
{
    static class SoftwareManagementUiTest
    {
        static int passed, failed;

        static void Check(bool value, string name)
        {
            if (value) passed++; else failed++;
            Console.WriteLine((value ? "PASS  " : "FAIL  ") + name);
        }

        static void Pump() { Dispatcher.CurrentDispatcher.Invoke(new Action(delegate { }), DispatcherPriority.ApplicationIdle); }
        static bool Until(Func<bool> predicate)
        {
            DateTime limit = DateTime.UtcNow.AddSeconds(7);
            while (!predicate() && DateTime.UtcNow < limit) { Pump(); Thread.Sleep(5); }
            Pump(); return predicate();
        }

        static T Field<T>(object instance, string name) where T : class
        { return (T)instance.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(instance); }

        static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
        {
            if (root == null) yield break;
            T asType = root as T;
            if (asType != null) yield return asType;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                foreach (T match in Visuals<T>(VisualTreeHelper.GetChild(root, i))) yield return match;
        }

        static bool Says(DependencyObject root, string text)
        {
            return Visuals<TextBlock>(root).Any(t => t.IsVisible && t.Text.Contains(text))
                || Visuals<TextBox>(root).Any(t => t.IsVisible && t.IsReadOnly && t.Text.Contains(text));
        }

        static TextBox DetailValue(DependencyObject root, string text)
        { return Visuals<TextBox>(root).FirstOrDefault(t => t.IsVisible && t.IsReadOnly && t.Text == text); }

        static bool CopiesSelection(TextBox value, string expected)
        {
            string copied = null;
            DataObjectCopyingEventHandler capture = delegate(object sender, DataObjectCopyingEventArgs e)
            {
                copied = e.DataObject.GetData(DataFormats.UnicodeText) as string;
                e.CancelCommand(); // Leave the user's clipboard alone.
            };
            DataObject.AddCopyingHandler(value, capture);
            try
            {
                if (!ApplicationCommands.Copy.CanExecute(null, value)) return false;
                ApplicationCommands.Copy.Execute(null, value);
                return copied == expected;
            }
            finally { DataObject.RemoveCopyingHandler(value, capture); }
        }

        static Button FindButton(DependencyObject root, string name)
        { return Visuals<Button>(root).FirstOrDefault(b => b.IsVisible && AutomationProperties.GetName(b) == name); }

        static Expander Disclosure(DependencyObject root, string name)
        { return Visuals<Expander>(root).Single(e => e.IsVisible && AutomationProperties.GetName(e) == name); }

        static void Click(DependencyObject root, string name)
        {
            Button button = FindButton(root, name);
            if (button == null || !button.IsEnabled) throw new InvalidOperationException("按钮不可操作：" + name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
        }

        static bool Press(PanelWindow panel, UIElement element, Key key, bool preview = false)
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel), 0, key)
                { RoutedEvent = preview ? Keyboard.PreviewKeyDownEvent : Keyboard.KeyDownEvent };
            element.RaiseEvent(args); Pump(); return args.Handled;
        }

        static SoftwareManagementView.SoftwareRow Row(SoftwareManagementView view, string name, string version)
        {
            return view.List.Items.Cast<SoftwareManagementView.SoftwareRow>().Single(r => r.Item.Name == name && r.Item.Version == version);
        }

        static ListBoxItem ItemContainer(ListBox list, object item)
        { return list.ItemContainerGenerator.ContainerFromItem(item) as ListBoxItem; }

        static bool RowInViewport(ListBox list, object item)
        {
            var container = ItemContainer(list, item);
            var viewport = Visuals<ScrollContentPresenter>(list).FirstOrDefault();
            if (container == null || viewport == null || !container.IsVisible) return false;
            double top = container.TranslatePoint(new Point(0, 0), viewport).Y;
            return top >= -2 && top + container.ActualHeight <= viewport.ActualHeight + 2;
        }

        static bool ClickSelectedRow(ListBox list)
        {
            var container = ItemContainer(list, list.SelectedItem);
            if (container == null) return false;
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent };
            container.RaiseEvent(args); Pump(); return true;
        }

        sealed class Startups : StartupManager.IPlatform
        {
            readonly object gate = new object();
            readonly List<StartupManager.Entry> records = new List<StartupManager.Entry>();
            internal int Changes;

            internal void Add(string path, string name, StartupManager.State state, bool owned = false, string taskPath = null)
            {
                records.Add(new StartupManager.Entry { Id = name, Name = name, Kind = taskPath == null ? StartupManager.Kind.Run : StartupManager.Kind.Task,
                    Location = taskPath ?? "测试 Run", Fingerprint = "定义:" + name,
                    Executable = path, Command = "\"" + path + "\"", State = state, StateToken = state.ToString(), CanChange = true,
                    ManagedPlan = owned ? new ManagedStartup.Plan() : null });
            }

            public StartupManager.Inventory Scan()
            {
                lock (gate)
                {
                    var result = new StartupManager.Inventory();
                    result.Entries.AddRange(records.Select(e => e.Copy()));
                    return result;
                }
            }

            public StartupManager.Entry Read(StartupManager.Entry locator)
            { lock (gate) return records.Single(e => e.Id == locator.Id).Copy(); }

            public void SetEnabled(StartupManager.Entry current, bool enabled)
            {
                lock (gate)
                {
                    var entry = records.Single(e => e.Id == current.Id);
                    entry.State = enabled ? StartupManager.State.Enabled : StartupManager.State.Disabled;
                    entry.StateToken = entry.State.ToString();
                    Changes++;
                }
            }

            internal StartupManager.State State(string name) { lock (gate) return records.Single(e => e.Name == name).State; }
        }

        sealed class Fixture
        {
            internal readonly string Root, First, Second, Portable, Cache, Data, Config, Logs, KnownData;
            internal readonly string Unlisted, HiddenInstall, Supplemental;
            internal readonly string Shortcut, HiddenShortcut;
            internal readonly List<AppItem> Apps = new List<AppItem>();
            internal volatile int Mode;
            internal readonly ManualResetEventSlim Entered = new ManualResetEventSlim();
            internal readonly ManualResetEventSlim Release = new ManualResetEventSlim();
            internal ApartmentState Apartment;

            internal Fixture(string root)
            {
                Root = root;
                First = CopyExe(Path.Combine(root, "工具v1"), "first.exe");
                Second = CopyExe(Path.Combine(root, "工具v2"), "second.exe");
                Portable = CopyExe(Path.Combine(root, "Program Files"), "ContextMenuManager.NET.4.0.exe");
                Unlisted = CopyExe(Path.Combine(root, "独立登记"), "separate.exe");
                HiddenInstall = CopyExe(Path.Combine(root, "隐藏登记"), "hidden.exe");
                Shortcut = Path.Combine(root, "开始菜单", new string('a', 115), "原入口.lnk");
                HiddenShortcut = Path.Combine(root, "隐藏入口.lnk");
                Supplemental = Path.Combine(root, "其他数据盘", "用户指定缓存");
                Directory.CreateDirectory(Supplemental);
                File.WriteAllText(Path.Combine(Supplemental, "keep.txt"), "文件保留");
                KnownData = Path.Combine(root, "额外的应用资料");
                Apps.AddRange(new[] { new AppItem { Path = First, Name = "同名工具旧入口" }, new AppItem { Path = Second, Name = "同名工具新入口" } });
                for (int i = 0; i < 32; i++)
                    Apps.Add(new AppItem { Path = CopyExe(Path.Combine(root, "Plugins", i.ToString("D2")), "tool" + i.ToString("D2") + ".exe"), Name = "工具插件 " + i.ToString("D2") });
                Logs = Path.Combine(Path.GetDirectoryName(First), "logs");
                string nested = Path.Combine(Logs, "本次运行");
                Directory.CreateDirectory(nested);
                File.WriteAllText(Path.Combine(nested, "fixture.log"), "test");
                Data = Path.Combine(root, "ProfileData"); Cache = Path.Combine(Data, "Cache");
                Config = Path.Combine(Data, "user.json");
                Directory.CreateDirectory(Cache);
                File.WriteAllBytes(Path.Combine(Cache, "cache-item"), new byte[128]);
                File.WriteAllBytes(Config, new byte[24]);
            }

            internal static string CopyExe(string folder, string name)
            {
                Directory.CreateDirectory(folder);
                string target = Path.Combine(folder, name);
                File.Copy(typeof(SoftwareManagementUiTest).Assembly.Location, target);
                return target;
            }

            RegistryScanner.Installation Record(string key, string name, string version, string target = null)
            {
                return new RegistryScanner.Installation { Key = key, View = "64 位", Scope = "当前用户",
                    Metadata = new RegistryScanner.Entry { DisplayName = name, Version = version, Publisher = "测试发布者", DisplayIcon = target,
                        InstallLocation = target == null ? "" : Path.GetDirectoryName(target) } };
            }

            internal SoftwareInventory.Snapshot Scan(AppItem[] tiles)
            {
                int mode = Mode;
                if (mode == 0)
                {
                    Apartment = Thread.CurrentThread.GetApartmentState(); Entered.Set();
                    if (!Release.Wait(6000)) throw new TimeoutException("测试未及时释放扫描");
                }
                if (mode == 3) throw new IOException("模拟扫描失败");
                var snapshot = new SoftwareInventory.Snapshot { CompleteSources = 1 };
                if (mode == 4) return snapshot;
                var records = Apps.Skip(2).Select(a => Record(a.Path, a.Name, "1.0", a.Path)).ToList();
                var shared = Record("shared-runtime", "工具共享组件", "1.0"); shared.Component = true;
                records.Add(shared);
                records.Add(Record("separate", "独立安装", "3.0", Unlisted));
                records.Add(Record("hidden", "隐藏安装", "1.0", HiddenInstall));
                records.Add(Record("editor-new", "同名工具", "2.0", Second));
                if (mode != 2) records.Add(Record("editor-old", "同名工具", "1.0", First));
                else snapshot.Warn("模拟有一个来源读取受限");
                var entries = tiles.Select(t =>
                {
                    var entry = SoftwareDiscovery.Describe(t.Name, t.Path, "面板已有入口", t.Hidden || t.PanelSuppressed, t);
                    entry.FromTile = true;
                    return entry;
                }).ToList();
                entries.Add(new SoftwareInventory.Entry { Name = "旧版快捷方式", Path = Shortcut, Target = First,
                    Arguments = "--profile classic", CanOpen = true, Status = SoftwareInventory.Confidence.Confirmed, Source = "测试" });
                // Deliberately leave the hidden link in the snapshot to exercise the live visibility check.
                entries.Add(new SoftwareInventory.Entry { Name = "隐藏快捷方式", Path = HiddenShortcut, Target = First,
                    CanOpen = true, Status = SoftwareInventory.Confidence.Confirmed, Source = "测试" });
                var hidden = HiddenApps.Load(Root);
                SoftwareInventory.Build(snapshot, records, new SoftwareInventory.Package[0], new StoreAppScanner.Entry[0],
                    SoftwarePortable.Read(Root, snapshot.Warn), entries, hidden.IsHidden);
                SoftwareInventory.Instance old;
                if (snapshot.Tiles.TryGetValue(First, out old))
                {
                    SoftwareInventory.AddLocation(old, SoftwareInventory.Purpose.Data, Data, true, "用户数据", "测试规则");
                    SoftwareInventory.AddLocation(old, SoftwareInventory.Purpose.Configuration, Config, false, "用户设置", "测试规则");
                    if (Directory.Exists(Cache))
                        SoftwareInventory.AddLocation(old, SoftwareInventory.Purpose.Cache, Cache, true, "测试缓存", "测试规则");
                    SoftwareInventory.AddLocation(old, SoftwareInventory.Purpose.Data, KnownData, true, "配置指定的数据目录", "测试设置",
                        knownRule: true, noFilePreview: true, retainUnavailable: true);
                }
                SoftwareUserLocations.Apply(Root, snapshot);
                return snapshot;
            }
        }

        static void CheckNavigation(PanelWindow panel)
        {
            var labels = Field<List<Button>>(panel, "navItems").Select(AutomationProperties.GetName);
            Check(labels.SequenceEqual(new[] { "常用标签", "全部标签", "软件管理标签", "桌面收纳标签" })
                && panel.TestCurrentCategory() == PanelWindow.SoftwareCategory && panel.TestSoftwareView == null,
                "隐藏过文件库的配置升级后按原顺序保留四页，旧当前页映射到软件管理且构造不扫描");
        }

        static bool ChooseRemoval(DependencyObject root, string name, bool confirm)
        {
            bool chosen = false;
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
            {
                var dialog = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsVisible && w.Title == "移除面板入口");
                if (dialog == null) return;
                try
                {
                    var button = FindButton(dialog, confirm ? "移除入口" : "取消");
                    if (button != null)
                    {
                        chosen = AppWindows.Kind(dialog) == AppWindowKind.Confirmation && Says(dialog, "软件数据")
                            && FindButton(dialog, "取消").IsDefault;
                        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }));
            Click(root, "移除入口：" + name);
            return chosen;
        }

        [STAThread]
        static int Main()
        {
            UiDependencies.Ensure();
            string root = Path.Combine(Path.GetTempPath(), "CloverSoftwareUI-" + Guid.NewGuid().ToString("N"));
            Application app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            PanelWindow panel = null;
            Fixture fixture = null;
            try
            {
                fixture = new Fixture(root);
                string config = Path.Combine(root, "config"); Directory.CreateDirectory(config);
                var initialHidden = HiddenApps.Load(root);
                initialHidden.Hide(fixture.HiddenInstall);
                initialHidden.Hide(fixture.HiddenShortcut);
                File.WriteAllText(Path.Combine(config, "settings.json"), "{\"showFilesTab\":false,\"autoAppearance\":false}");
                File.WriteAllText(Path.Combine(config, "last-category.json"), "{\"category\":\"文件\"}");
                var apps = new { apps = fixture.Apps.Select(a => new { path = a.Path, name = a.Name }).ToArray() };
                File.WriteAllText(Path.Combine(config, "apps.json"), new JavaScriptSerializer().Serialize(apps));
                var startups = new Startups();
                startups.Add(fixture.First, "原有启动", StartupManager.State.Enabled);
                startups.Add(fixture.First, "未知自启", StartupManager.State.Unknown);
                startups.Add(fixture.First, "手动禁用", StartupManager.State.Disabled, true);
                startups.Add(fixture.First, "开机更新", StartupManager.State.Unknown, taskPath: @"\Vendor\Boot");
                startups.Add(fixture.Second, "另一版本的自启", StartupManager.State.Enabled);
                panel = new PanelWindow(root, null, Settings.Load(root));
                panel.SoftwareScannerForTest = fixture.Scan;
                panel.SoftwareStartupPlatformForTest = startups;
                panel.SoftwareSystemReaderForTest = (inventory, row, type) =>
                {
                    var group = new SoftwareSystemLinks.Group();
                    if (!row.Targets.Contains(fixture.First)) return group;
                    if (type == "tasks")
                    {
                        group.Add(new SoftwareSystemLinks.Link { Name = "开机更新", Locator = @"\Vendor\Boot", Detail = "已启用 · 开机" });
                        group.Add(new SoftwareSystemLinks.Link { Name = "定时检查", Locator = @"\Vendor\Check", Detail = "已启用 · 按日程" });
                    }
                    else group.Add(new SoftwareSystemLinks.Link { Name = "应用服务", Locator = "VendorService", Detail = "按需启动 · 运行状态未读取" });
                    return group;
                };
                CheckNavigation(panel);
                panel.Width = 640; panel.Height = 500; panel.Show(); panel.Activate();
                Check(Until(() => fixture.Entered.IsSet), "首次进入软件管理才调用扫描");
                var view = panel.TestSoftwareView;
                panel.TestSetSearchText("工具"); Pump();
                Check(view.Scanning && fixture.Apartment == ApartmentState.STA && view.Query == "工具" && Says(view.Root, "正在读取详情")
                    && view.List.Items.Count == fixture.Apps.Count, "应用先来自面板目录，详情在后台 STA 读取且搜索可用");
                fixture.Mode = 1; fixture.Release.Set();
                bool scanFinished = Until(() => !view.Scanning);
                panel.TestSetSearchText(""); Pump();
                Check(scanFinished && view.List.Items.Cast<SoftwareManagementView.SoftwareRow>().Count() == fixture.Apps.Count
                    && view.List.Items.Cast<SoftwareManagementView.SoftwareRow>().Select(r => r.App.Path).SequenceEqual(panel.SoftwarePanelApps().Select(a => a.Path))
                    && !Says(view.Root, "工具共享组件") && !panel.TestSearchResultVisible(), "应用列表与全部顺序同源，安装登记不会混进列表");
                panel.TestSetSearchText("工具"); Pump();
                panel.UpdateLayout();
                var side = Field<Border>(view, "detailPane");
                Ui.ApplyTheme(Ui.ThemeMode.Light);
                var light = Ui.Fg.Color;
                Ui.ApplyTheme(Ui.ThemeMode.Dark);
                Check(view.Root.IsVisible && !Ui.Fg.IsFrozen && Ui.Fg.Color != light && Ui.Bg.Color.A < 255
                    && ((Grid)view.Root.Children[0]).Background == null && ((SolidColorBrush)side.Background).Color.A < 255
                    && Visuals<TextBlock>(view.List).Any(t => ReferenceEquals(t.Foreground, Ui.Fg)), "列表继承壁纸，详情用半透明主题色，深浅主题均可切换");
                Ui.ApplyTheme(Ui.ThemeMode.Light);

                var search = Field<TextBox>(panel, "searchBox");
                var typeFilter = Field<ComboBox>(view, "typeFilter");
                panel.TestSwitchCategory(""); Pump();
                Click(panel, "软件管理标签");
                Check(search.IsKeyboardFocusWithin && view.Query == "工具", "点软件管理即聚焦搜索，保留原来的搜索词");
                panel.TestSetSearchText("同名工具"); Pump();
                var first = view.List.Items.Count == 0 ? null : view.List.Items[0] as SoftwareManagementView.SoftwareRow;
                Check(view.List.Items.Count == 2 && Press(panel, search, Key.Down, preview: true) && view.List.IsKeyboardFocusWithin
                    && view.List.SelectedItem == first, "搜索框按下方向键可选中并浏览结果");
                panel.FocusSoftwareSearch(true);
                Check(view.List.Items.Count == 2 && Press(panel, search, Key.Enter, preview: true)
                    && view.ShowingCompactDetail && first != null && view.Current == first.Item, "搜索有多条结果时回车打开首条详情");
                panel.TestSetSearchText("独立安装"); Pump();
                var hit = view.List.Items.OfType<SoftwareManagementView.SoftwareRow>().SingleOrDefault();
                Check(view.List.IsVisible && !view.OtherInstallations && hit != null && hit.OtherInstallation
                    && hit.Metadata.Contains("其他已安装") && Press(panel, search, Key.Enter, preview: true)
                    && view.Current != null && view.Current.Name == "独立安装", "在窄窗详情里重新搜索可直接找到未加入全部的软件");
                panel.TestSetSearchText("隐藏安装"); Pump();
                Check(view.List.Items.Count == 0, "跨范围搜索不会带回隐藏软件");
                panel.TestSetSearchText("共享组件"); Pump();
                Check(view.List.Items.Count == 0, "跨范围搜索不会混入共享组件");
                panel.TestSetSearchText("工具"); Pump();
                var chosen = Row(view, "同名工具", "1.0");
                var alternate = Row(view, "同名工具", "2.0");
                panel.Width = 1450; panel.UpdateLayout(); Pump();
                var scroller = Visuals<ScrollViewer>(view.List).First();
                var distant = view.List.Items[view.List.Items.Count - 1];
                view.List.SelectedItem = distant; panel.UpdateLayout(); Pump();
                var selectedContainer = ItemContainer(view.List, distant);
                var marker = selectedContainer == null ? null : selectedContainer.Template.FindName("SoftwareRowSelection", selectedContainer) as Border;
                Check(view.Current == ((SoftwareManagementView.SoftwareRow)distant).Item && RowInViewport(view.List, distant) && marker != null && marker.IsVisible,
                    "宽窗选中远处软件后定位到对应行，选中有独立标记");
                scroller.ScrollToTop(); panel.UpdateLayout(); Pump();
                Check(scroller.VerticalOffset < 2 && view.List.SelectedItem == distant && !RowInViewport(view.List, distant),
                    "手动滚动清单不会被当前详情拉回");
                view.List.SelectedItem = chosen; panel.UpdateLayout(); Pump();
                Check(side.IsVisible && view.List.IsVisible && view.List.ActualWidth < 350 && side.ActualWidth > 650 && side.ActualWidth <= 880
                    && search.IsEnabled && search.Text == "工具" && Says(side, "同名工具旧入口") && Says(side, "测试发布者")
                    && Says(side, "安装路径") && Says(side, Path.GetDirectoryName(fixture.First))
                    && FindButton(side, "打开目录").IsEnabled && FindButton(side, "复制路径").IsEnabled
                    && !new[] { "卸载", "清理缓存/残留", "移到回收站" }.Any(label => FindButton(view.Root, label) != null),
                    "宽窗首屏显示应用身份、安装路径及查看操作，无卸载或清理入口");
                Check(Until(() => Says(side, "128 B") && Says(side, "24 B") && Says(side, "4 B")) && Says(side, "已识别占用") && !Says(side, "总占用")
                    && Says(side, fixture.Cache) && Says(side, fixture.Data) && Says(side, fixture.Config) && Says(side, fixture.Logs)
                    && !new[] { "主程序", "注册表", "共享组件", "安装包", "安装与运行记录", "未发现", "未记录", "改动建议" }.Any(t => Says(side, t)),
                    "详情显示已找到的位置和大小，空项及技术栏目不占位");
                Check(new[] { Path.GetDirectoryName(fixture.First), fixture.Cache, fixture.Data, fixture.Config, fixture.Logs, fixture.First }
                    .All(p => DetailValue(side, p) != null), "安装、数据、配置、缓存、日志和启动目标均提供只读可选文本");
                var otherEntries = Disclosure(side, "其他入口");
                Check(Says(side, "启动入口") && Says(side, "启动目标") && Says(side, fixture.First)
                    && !otherEntries.IsExpanded && !Says(side, fixture.Shortcut) && AutomationProperties.GetHelpText(otherEntries) == "1 项",
                    "当前 EXE 入口直接显示目标，多余入口折叠且不计入隐藏入口");
                otherEntries.IsExpanded = true; Pump();
                var shortcutPath = DetailValue(otherEntries, fixture.Shortcut);
                Check(Says(otherEntries, "旧版快捷方式") && Says(otherEntries, "快捷方式路径") && Says(otherEntries, "启动目标")
                    && Says(otherEntries, fixture.First) && !Says(side, fixture.HiddenShortcut)
                    && shortcutPath != null && shortcutPath.TextWrapping == TextWrapping.Wrap && shortcutPath.Focusable
                    && shortcutPath.ContextMenu.Items.OfType<MenuItem>().Any(i => (string)i.Header == "复制路径")
                    && shortcutPath.ContextMenu.Items.OfType<MenuItem>().Any(i => i.Command == ApplicationCommands.Copy && i.CommandTarget == shortcutPath)
                    && DetailValue(otherEntries, "--profile classic") != null,
                    "展开后可区分、复制快捷方式路径和实际目标，隐藏入口不显示");
                if (shortcutPath != null) shortcutPath.Select(fixture.Shortcut.Length - "原入口.lnk".Length, "原入口.lnk".Length);
                Check(shortcutPath != null && CopiesSelection(shortcutPath, "原入口.lnk"), "复制命令只复制选中的路径片段");
                Check(Says(side, fixture.KnownData) && Says(side, "配置指定的数据目录") && Says(side, "位置当前找不到")
                    && Says(side, "未计入") && Says(side, "部分位置未计入"), "已登记的缺失位置保留路径、用途和未计入原因");
                var files = Disclosure(side, "查看文件");
                files.ApplyTemplate();
                var header = files.Template.FindName("HeaderSite", files) as ToggleButton;
                Check(header != null && AutomationProperties.GetName(header) == "查看文件", "用户数据可用键盘和辅助技术查看文件");
                var toggle = header == null ? null : new ToggleButtonAutomationPeer(header).GetPattern(PatternInterface.Toggle) as IToggleProvider;
                if (toggle != null) toggle.Toggle(); Pump();
                Check(files.IsExpanded && Until(() => FindButton(files, "查看目录：Cache") != null) && !Says(files, "cache-item"), "按需读取一层目录，仍可下钻");
                Click(files, "查看目录：Cache");
                Check(Until(() => FindButton(files, "复制路径：cache-item") != null) && FindButton(files, "返回上级") != null
                    && DetailValue(files, fixture.Cache) != null,
                    "下钻能看到具体文件、复制文件路径和返回上级");
                Click(files, "返回上级");
                Check(Until(() => FindButton(files, "查看目录：Cache") != null) && !Says(files, "cache-item"), "返回上级恢复该目录列表");
                view.List.SelectedItem = alternate; Pump();
                Check(view.Current == alternate.Item && Says(side, Path.GetDirectoryName(fixture.Second))
                    && Says(side, fixture.Second) && !Says(side, fixture.Shortcut) && !Says(side, "其他入口")
                    && !Says(side, Path.GetDirectoryName(fixture.First)) && !Says(side, "日志") && !Says(side, "用户数据"),
                    "切到另一版本时只展示该版本的位置和实际栏目");
                Check(Until(() => Says(side, "仅程序")), "只识别到程序时说明统计范围");
                panel.Height = 700; panel.UpdateLayout(); Pump();
                var detailViewport = Field<ScrollViewer>(view, "detailScroll");
                Check(side.ActualHeight > 0 && side.ActualHeight < detailViewport.ViewportHeight,
                    "内容少时详情不被空白撑满（详情 " + side.ActualHeight + "，可用 " + detailViewport.ViewportHeight + "）");
                panel.Height = 500; panel.UpdateLayout(); Pump();
                panel.TestSetSearchText("工具 2.0"); Pump();
                Check(view.Query == "工具 2.0" && view.List.Items.Count == 1 && view.Current == alternate.Item && RowInViewport(view.List, alternate),
                    "打开详情时仍可搜索，匹配的选中项保持可见");
                typeFilter.SelectedIndex = 2; Pump();
                Check(view.List.Items.Count == 0 && !view.ShowingDetail && Says(view.Root, "没有匹配的应用"),
                    "安装类型与查询一起过滤，详情过滤掉后不会继续展示旧结果");
                Click(view.Root, "查看全部类型");
                Check(typeFilter.SelectedIndex == 0 && search.Text == "工具 2.0" && view.List.Items.Count == 1,
                    "零结果可以一键取消类型限制并保留关键词");
                Check(search.IsKeyboardFocusWithin, "取消类型限制后焦点回到搜索框");
                typeFilter.SelectedIndex = 1;
                panel.TestSetSearchText("工具"); Pump();
                view.List.SelectedItem = chosen; panel.UpdateLayout(); Pump();
                files = Disclosure(side, "查看文件"); files.IsExpanded = true; Pump();
                otherEntries = Disclosure(side, "其他入口"); otherEntries.IsExpanded = true; Pump();
                typeFilter.IsDropDownOpen = true; Pump();
                Check(Press(panel, typeFilter, Key.Escape) && !typeFilter.IsDropDownOpen && view.Current == chosen.Item,
                    "Esc 先关类型下拉，保留选中软件详情");

                panel.Width = 1059; panel.UpdateLayout(); Pump();
                Check(side.IsVisible && view.List.IsVisible && side.ActualWidth > 540 && search.IsEnabled && typeFilter.SelectedIndex == 1
                    && view.Current == chosen.Item && Disclosure(side, "查看文件") == files && files.IsExpanded,
                    "还原到截图宽度仍为双栏，保留当前软件、展开和筛选");
                panel.Width = 640; panel.UpdateLayout(); Pump();
                Check(side.IsVisible && !view.List.IsVisible && view.Current == chosen.Item && files.IsExpanded
                    && otherEntries.IsExpanded && Says(otherEntries, fixture.Shortcut), "窄窗显示同一份完整详情和已展开的入口路径");
                var compactPath = DetailValue(otherEntries, fixture.Shortcut);
                if (compactPath != null) ApplicationCommands.SelectAll.Execute(null, compactPath);
                Check(compactPath != null && compactPath.LineCount > 1 && CopiesSelection(compactPath, fixture.Shortcut),
                    "窄窗长路径换行，全选复制时仍为原始单行路径");
                panel.Width = 1450; panel.UpdateLayout(); Pump();
                Check(view.List.IsVisible && side.IsVisible && view.Current == chosen.Item && files.IsExpanded && RowInViewport(view.List, chosen),
                    "恢复双栏后选中项可见，仍使用同一详情内容");
                panel.Width = 640; panel.UpdateLayout(); Pump();
                Click(side, "返回清单");
                Check(view.List.IsVisible && !side.IsVisible && view.List.SelectedItem == chosen,
                    "最窄窗口可用返回按钮回到同一个选中项");
                view.List.ScrollIntoView(distant); panel.UpdateLayout(); Pump();
                view.List.SelectedItem = distant; panel.UpdateLayout(); Pump();
                Check(!view.ShowingDetail && view.List.IsVisible && RowInViewport(view.List, distant),
                    "窄窗选择软件后留在清单，选中行可见");
                Check(ClickSelectedRow(view.List) && view.Current == ((SoftwareManagementView.SoftwareRow)distant).Item && !view.List.IsVisible,
                    "单击窄窗清单行进入所选软件的详情");
                view.Back(); Pump();
                view.List.SelectedItem = chosen; panel.UpdateLayout(); Pump();
                double offset = scroller.VerticalOffset;
                Check(Press(panel, view.List, Key.Enter) && view.Current == chosen.Item && search.IsEnabled && !view.List.IsVisible,
                    "键盘 Enter 进入所选实例完整详情，搜索可用");
                panel.UpdateLayout(); Pump();
                Check(Says(view.Root, "1.0 · 测试发布者") && Says(view.Root, Path.GetDirectoryName(fixture.First))
                    && !Says(view.Root, Path.GetDirectoryName(fixture.Second)), "详情标题和路径只显示当前版本");
                Check(Until(() => Says(side, "自启 4 项 · 计划任务 1 项 · 服务 1 项")), "后台行为合成一行，开机计划任务按完整路径去重");
                var startup = Disclosure(view.Root, "后台行为");
                startup.IsExpanded = true;
                Check(Until(() => Says(view.Root, "未知自启 · 状态未知")) && Says(view.Root, "原有启动 · 已启用") && !Says(view.Root, "手动禁用")
                    && !Says(view.Root, "另一版本的自启"), "自启只显示当前实例，未知保留而已禁用默认隐藏");
                var filter = Visuals<CheckBox>(view.Root).Single(c => AutomationProperties.GetName(c) == "显示已禁用的自启项");
                filter.IsChecked = true; Pump();
                Check(Says(view.Root, "手动禁用 · 已禁用 · 归位创建"), "主动显示已禁用项后可区分归位创建的入口");
                Check(!Visuals<Button>(startup).Any(b => b.IsVisible) && startups.Changes == 0,
                    "软件详情只读查看后台行为，没有启用、禁用或撤销入口");
                var observed = startups.Scan().Entries.Single(e => e.Name == "原有启动");
                startups.SetEnabled(observed, false);
                StartupStateHub.Publish();
                Check(Until(() => Says(view.Root, "原有启动 · 已禁用")) && startups.State("另一版本的自启") == StartupManager.State.Enabled,
                    "其他入口修改自启后，详情只读刷新本软件状态");
                startups.SetEnabled(observed, true);
                StartupStateHub.Publish();
                Check(Until(() => Says(view.Root, "原有启动 · 已启用")) && startups.Changes == 2,
                    "再次刷新可看到最新状态，没有额外写入");
                Visuals<CheckBox>(view.Root).Single(c => AutomationProperties.GetName(c) == "显示已禁用的自启项").IsChecked = false;
                Directory.CreateDirectory(fixture.KnownData);
                File.WriteAllBytes(Path.Combine(fixture.KnownData, "reconnected"), new byte[313]);
                Check(Press(panel, side, Key.F5) && Until(() => !view.Scanning && Says(side, "313 B"))
                    && !Says(side, "位置当前找不到") && !Says(side, "部分位置未计入") && view.Current.Version == "1.0",
                    "位置再次可用后可刷新统计，移除旧的原因说明并保留当前详情");

                chosen = Row(view, "同名工具", "1.0");
                Check(Press(panel, Field<Button>(view, "back"), Key.Escape) && panel.TestSearchText() == "工具" && view.List.SelectedItem == chosen
                    && Math.Abs(scroller.VerticalOffset - offset) < 4, "Esc 返回清单恢复筛选、选择和滚动");
                Check(Press(panel, view.List, Key.F5) && Until(() => !view.Scanning)
                    && ((SoftwareManagementView.SoftwareRow)view.List.SelectedItem).Item.Id == chosen.Item.Id
                    && Math.Abs(scroller.VerticalOffset - offset) < 4 && view.Query == "工具" && typeFilter.SelectedIndex == 1,
                    "F5 刷新保持清单筛选、选择和滚动");
                panel.TestSetSearchText("工具 2.0"); Pump();
                alternate = Row(view, "同名工具", "2.0");
                view.List.SelectedItem = alternate; view.Back(); Pump();
                panel.TestSwitchCategory(""); Pump();
                panel.TestSetSearchText("同名工具旧入口");
                var searchResults = Field<SearchResultList>(panel, "searchResults");
                var searchHost = Field<StackPanel>(panel, "searchResultPanel");
                Border match = null;
                Until(() => panel.TestSearchCompleted() && (match = searchHost.Children.OfType<Border>().FirstOrDefault(r =>
                {
                    var result = r.Tag as SearchResult;
                    return result != null && SoftwareInventory.Equal(result.Path, fixture.First);
                })) != null);
                if (match != null) Press(panel, match, Key.Apps);
                var menu = Field<ContextMenu>(searchResults, "activeMenu");
                var detailsMenu = menu == null ? null : menu.Items.OfType<MenuItem>().FirstOrDefault(item => (string)item.Header == "软件详情…");
                Check(detailsMenu != null, "全局搜索结果的菜单提供软件详情入口");
                if (detailsMenu != null) detailsMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                else panel.OpenSoftwareForTile(Field<Catalog>(panel, "catalog").Apps.Single(a => SoftwareInventory.Equal(a.Path, fixture.First)));
                Check(Until(() => view.ShowingDetail && view.Current.Version == "1.0") && view.Current.Id == chosen.Item.Id
                    && view.Query == "工具 2.0" && search.Text == "工具 2.0" && typeFilter.SelectedIndex == 1 && view.List.Items.Count == 2
                    && ((SoftwareManagementView.SoftwareRow)view.List.SelectedItem).OutsideResults && Says(view.Root, "清单外的详情"),
                    "从应用搜索直达被筛掉的安装实例，区分临时条目并保留搜索和筛选");
                fixture.Mode = 2;
                Press(panel, Field<Button>(view, "back"), Key.F5);
                Check(Until(() => !view.Scanning && view.Current != null && view.Current.Stale) && view.Current.Entries.Count == 0
                    && !Says(view.Root, "原有启动 · 已启用") && !Says(side, "启动入口") && FindButton(view.Root, "打开目录") == null
                    && Says(side, "上次发现，当前未核实") && FindButton(side, "复制路径") != null,
                    "部分刷新丢失当前来源时保留待核实详情，撤下原有操作");
                view.Back(); Pump();
                Check(view.List.Items.Count == 1 && ((SoftwareManagementView.SoftwareRow)view.List.SelectedItem).Item.Version == "2.0"
                    && view.Query == "工具 2.0", "关闭直达详情后恢复原结果选择，移除临时条目");
                panel.TestSetSearchText("工具"); Pump();
                Check(Says(view.Root, "部分详情受限"), "部分详情受限有提示");
                fixture.Mode = 3; view.RequestScan();
                Check(Until(() => !view.Scanning) && Says(view.Root, "详情读取失败") && view.List.Items.Count == fixture.Apps.Count,
                    "详情扫描失败时应用列表仍可用");
                typeFilter.SelectedIndex = 0;
                fixture.Mode = 4; view.RequestScan();
                Check(Until(() => !view.Scanning) && !Says(view.Root, "详情读取失败") && view.List.Items.Count == fixture.Apps.Count,
                    "没有安装记录的应用仍与全部联动");

                fixture.Mode = 1; view.RequestScan(); Until(() => !view.Scanning);
                byte[] original = File.ReadAllBytes(fixture.Portable);
                view.RegisterPortable(fixture.Portable);
                Check(Until(() => !view.Busy && !view.Scanning && view.ShowingDetail && view.Current.PortablePath == fixture.Portable)
                    && Says(view.Root, "已从原位置登记") && !File.Exists(Path.Combine(config, "manual-apps.json"))
                    && File.ReadAllBytes(fixture.Portable).SequenceEqual(original) && startups.Changes == 2,
                    "登记保存原路径并打开该软件，文件、面板入口和自启不随之改动");
                view.Back(); view.RegisterPortable(fixture.Portable);
                Check(Until(() => !view.Busy && !view.Scanning && view.ShowingDetail) && Says(view.Root, "已登记过")
                    && view.Snapshot.Items.Count(i => i.PortablePath == fixture.Portable) == 1, "重复登记回到唯一的软件详情");
                Check(FindButton(view.Root, "添加面板入口") != null && FindButton(view.Root, "固定到常用") == null, "登记之后添加面板入口与固定分别提供");
                Click(view.Root, "添加面板入口");
                Check(Until(() => !view.Busy && !view.Scanning && panel.SoftwarePanelApps().Any(a => a.Path == fixture.Portable))
                    && File.Exists(Path.Combine(config, "manual-apps.json")) && Settings.Load(root).PinnedCommon.Count == 0,
                    "主动添加才进入全部，且不会自动固定");
                panel.TestSetSearchText(""); typeFilter.SelectedIndex = 2;
                view.RequestScan(); Until(() => !view.Scanning);
                Check(view.List.Items.Count == 1 && ((SoftwareManagementView.SoftwareRow)view.List.Items[0]).Item.PortablePath == fixture.Portable,
                    "便携筛选显示登记的原位程序");
                view.Back(); typeFilter.SelectedIndex = 0;
                var hidden = HiddenApps.Load(root);
                hidden.Hide(fixture.First);
                panel.RefreshCatalogQuiet();
                Check(Until(() => !view.Scanning) && view.List.Items.Cast<SoftwareManagementView.SoftwareRow>().All(r => r.App.Path != fixture.First)
                    && panel.SoftwarePanelApps().All(a => a.Path != fixture.First), "隐藏应用从全部和软件管理同步消失");

                panel.Width = 1450; panel.UpdateLayout(); Pump();
                typeFilter.SelectedIndex = 1;
                panel.TestSetSearchText("工具 2.0"); Pump();
                alternate = Row(view, "同名工具", "2.0");
                view.List.SelectedItem = alternate; Pump();
                Click(view.Root, "查其他已安装软件");
                Check(view.OtherInstallations && search.Text == "" && view.List.Items.Cast<SoftwareManagementView.SoftwareRow>().Select(r => r.Item.Name).SequenceEqual(new[] { "独立安装" }),
                    "其他已安装软件单列，只显示未联动的安装，隐藏项和共享组件不出现");
                var standalone = Row(view, "独立安装", "3.0");
                view.List.SelectedItem = standalone; Pump();
                Check(!Says(side, "启动入口"), "没有已知入口的安装不显示空栏目");
                Click(side, "补充数据位置…");
                Check(Says(side, "补充位置只用于查看和统计") && Press(panel, side, Key.Escape) && view.Current == standalone.Item,
                    "位置补充在当前详情中操作，Esc 关闭表单后仍在原软件");
                SoftwareUserLocations.Change(root, standalone.Item, SoftwareInventory.Purpose.Cache, fixture.Supplemental, false);
                view.RequestScan();
                Check(Until(() => !view.Scanning && Says(side, "用户补充") && Says(side, fixture.Supplemental))
                    && File.Exists(Path.Combine(fixture.Supplemental, "keep.txt")), "补充的缓存位置出现在详情，原文件保留");
                SoftwareUserLocations.Change(root, view.Current, SoftwareInventory.Purpose.Cache, fixture.Supplemental, true);
                view.RequestScan();
                Check(Until(() => !view.Scanning && !Says(side, fixture.Supplemental)) && File.Exists(Path.Combine(fixture.Supplemental, "keep.txt")),
                    "移除补充位置后，文件原样保留");
                panel.Width = 640; panel.UpdateLayout(); Pump();
                Check(view.OtherInstallations && view.ShowingCompactDetail && view.Current.Name == "独立安装", "缩窄后仍保持其他软件范围和选中的详情");
                view.Back(); Pump();
                Check(view.OtherInstallations && view.List.IsVisible && ((SoftwareManagementView.SoftwareRow)view.List.SelectedItem).Item.Name == "独立安装", "先返回其他安装清单，保留当前选择");
                Check(Press(panel, view.List, Key.Escape) && !view.OtherInstallations && view.Query == "工具 2.0" && typeFilter.SelectedIndex == 1
                    && ((SoftwareManagementView.SoftwareRow)view.List.SelectedItem).Item.Id == alternate.Item.Id, "退出其他安装范围恢复『全部』的搜索、筛选和选中项");

                const string customName = "同名工具汉化入口";
                string customFile = Fixture.CopyExe(Path.Combine(root, "独立汉化"), "hans.exe");
                byte[] originalCustom = File.ReadAllBytes(customFile);
                var custom = LaunchEntries.Save(root, new LaunchEntries.Entry { Name = customName, Owner = fixture.Second,
                    Executable = customFile, Purpose = "汉化启动", Arguments = "--lang zh" }, null);
                var registryCache = new { apps = new[] { new { name = "工具安装记录", launchPath = fixture.Second, version = "2.0", launchable = true } } };
                File.WriteAllText(RegistryScanner.PathOf(root), new JavaScriptSerializer().Serialize(registryCache));
                panel.RefreshCatalogQuiet();
                panel.TestSetSearchText(""); typeFilter.SelectedIndex = 0; panel.Width = 1100; panel.UpdateLayout();
                Check(Until(() => !view.Scanning) && view.ShowTile(fixture.Second), "自定义入口登记后从原应用详情查看");
                Pump();
                var details = Disclosure(side, "其他入口"); details.IsExpanded = true;
                var sources = Disclosure(side, "合并说明"); sources.IsExpanded = true; Pump();
                Check(Says(details, customName) && Says(details, "汉化启动") && Says(details, "启动参数") && Says(details, "--lang zh")
                    && Says(sources, "工具安装记录") && Says(sources, AppDedup.SameExecutable)
                    && FindButton(details, "移除入口：" + customName).IsEnabled,
                    "软件详情分别展示归并说明与真实用途，并为自定义入口提供可访问的操作");
                Check(ChooseRemoval(side, customName, false) && LaunchEntries.Load(root).Single().Id == custom.Id,
                    "移除默认聚焦取消，取消后入口原样保留");
                Check(ChooseRemoval(side, customName, true) && Until(() => !view.Busy && !view.Scanning && LaunchEntries.Load(root).Count == 0)
                    && view.ShowingDetail && Says(side, fixture.Second) && !Says(side, customName)
                    && panel.SoftwarePanelApps().All(a => a.Path != LaunchEntries.Identity(custom.Id))
                    && File.ReadAllBytes(customFile).SequenceEqual(originalCustom) && File.Exists(fixture.Second) && startups.Changes == 2,
                    "确认后原详情仍可查看，磁贴与其他入口同步移除，程序文件和自启不变");
            }
            catch (Exception ex) { Check(false, ex.ToString()); }
            finally
            {
                if (fixture != null) fixture.Release.Set();
                if (panel != null) { Until(() => panel.TestSoftwareView == null || !panel.TestSoftwareView.Busy); panel.Close(); }
                app.Shutdown();
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
            Console.WriteLine("通过 " + passed + " / 失败 " + failed);
            return failed == 0 ? 0 : 1;
        }
    }
}
