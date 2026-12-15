using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;

namespace Clover
{
    static class SoftwareInventoryTest
    {
        static int passed, failed;

        static void Check(bool value, string name)
        {
            if (value) passed++; else failed++;
            Console.WriteLine((value ? "PASS  " : "FAIL  ") + name);
        }

        static string Exe(string directory, string name)
        {
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, name + ".exe");
            File.Copy(typeof(SoftwareInventoryTest).Assembly.Location, path);
            using (var stream = File.OpenWrite(path)) stream.SetLength(Math.Max(256 * 1024, stream.Length));
            return path;
        }

        static RegistryScanner.Installation Registration(string key, string name, string version, string directory, string icon,
            string view = "64 位", string scope = "所有用户／机器级", bool component = false)
        {
            return new RegistryScanner.Installation { Key = key, Scope = scope, View = view, Component = component,
                Metadata = new RegistryScanner.Entry { DisplayName = name, Version = version, InstallLocation = directory,
                    DisplayIcon = icon, Publisher = "同一发布者" } };
        }

        static SoftwareInventory.Entry Entry(string path, string name = "示例软件", bool tile = false)
        {
            var entry = SoftwareDiscovery.Describe(name, path, tile ? "面板已有入口" : "既有应用发现", false, fileEvidence: !tile);
            entry.FromTile = tile;
            return entry;
        }

        static SoftwareInventory.Snapshot Build(IEnumerable<RegistryScanner.Installation> records,
            IEnumerable<SoftwareInventory.Entry> entries, IEnumerable<SoftwarePortable.Registration> portable = null,
            IEnumerable<SoftwareInventory.Package> packages = null, IEnumerable<StoreAppScanner.Entry> shell = null)
        {
            var snapshot = new SoftwareInventory.Snapshot { CompleteSources = 1 };
            SoftwareInventory.Build(snapshot, records, packages ?? new SoftwareInventory.Package[0], shell ?? new StoreAppScanner.Entry[0],
                portable ?? new SoftwarePortable.Registration[0], entries);
            return snapshot;
        }

        static void Instances(string root)
        {
            string one = Exe(Path.Combine(root, "App-v1"), "demo");
            string two = Exe(Path.Combine(root, "App-v2"), "demo");
            string otherProfile = Exe(Path.Combine(root, "App-v2"), "profile");
            string alternate = Exe(Path.Combine(root, "Alternate"), "demo-hans");
            string oneDir = Path.GetDirectoryName(one), twoDir = Path.GetDirectoryName(two);
            Directory.CreateDirectory(Path.Combine(oneDir, "logs"));
            var first = Registration("demo", "示例软件", "1.0", oneDir, "\"" + one + "\",0");
            var mirror = Registration("demo", "示例软件", "1.0", oneDir, one, "32 位");
            var second = Registration("demo", "示例软件", "2.0", twoDir, two, "32 位");
            var noEntry = Registration("runtime", "运行库", "4.0", "", "", component: true);
            var account = Registration("demo", "示例软件", "2.0", "", "", scope: "当前用户");
            var hidden = Entry(otherProfile); hidden.Hidden = true;
            var localized = SoftwareDiscovery.Describe("汉化版", "clover-entry:local", "归位自定义入口", false,
                new AppItem { LaunchExecutable = alternate, EntryOwner = one, EntryPurpose = "汉化", LaunchArguments = "--local", LaunchDirectory = Path.GetDirectoryName(alternate) });
            localized.FromTile = true;
            var cross = localized.Copy(); cross.Path = "clover-entry:other"; cross.Target = two;
            var snapshot = Build(new[] { first, mirror, second, account, noEntry }, new[] { Entry(one), Entry(one, tile: true), Entry(two), localized, cross, hidden });
            var v1 = snapshot.Items.Single(i => i.Version == "1.0");
            var v2 = snapshot.Items.Single(i => i.Version == "2.0" && i.Scope == first.Scope);
            Check(snapshot.Items.Count == 4 && v1.Sources.Count(s => s.Contains("Windows 安装登记")) == 2,
                "同键、同范围、同目标和安装位置合并；同名不同版本、范围分开");
            Check(snapshot.Tiles[one] == v1 && v1.Entries.Count == 2 && v1.Entries.Any(e => e.Purpose == "汉化" && e.Arguments == "--local" && e.Directory == Path.GetDirectoryName(alternate)),
                "磁贴定位同实例，保留用户确认的备用入口参数及起始位置");
            Check(v2.Entries.Count == 1 && v2.Entries[0].Target == two && !snapshot.Tiles.ContainsKey(cross.Path), "隐藏入口和指向其他安装的自定义项不进入详情");
            Check(snapshot.Items.Single(i => i.Name == "运行库").Entries.Count == 0, "无启动入口的共享运行库仍有清单项");
            Check(v1.Locations.Any(p => p.Purpose == SoftwareInventory.Purpose.Logs && p.Status == SoftwareInventory.Confidence.Pending)
                && !v2.Locations.Any(p => p.Purpose == SoftwareInventory.Purpose.Logs), "日志目录线索标记待核实且不串版本");
            Check(SoftwareInventory.Matches(v1, "shiliruanjian 1.0") && !SoftwareInventory.Matches(v2, "示例 1.0"), "搜索匹配拼音及版本");
            Check(SoftwareInventory.OwnsStartup(snapshot, v1, new StartupManager.Entry { Executable = one })
                && !SoftwareInventory.OwnsStartup(snapshot, v1, new StartupManager.Entry { Executable = two })
                && SoftwareInventory.OwnsStartup(snapshot, v1, new StartupManager.Entry { Executable = alternate, Arguments = "--local" })
                && !SoftwareInventory.OwnsStartup(snapshot, v1, new StartupManager.Entry { Executable = alternate, Arguments = "--other" }),
                "自启按当前实例及已确认的备用入口参数归属");

            var shared = Registration("demo-addon", "示例软件", "1.0", oneDir, one);
            var ambiguous = Build(new[] { first, shared }, new[] { Entry(one, tile: true), Entry(one) });
            Check(ambiguous.Items.Count == 2 && ambiguous.Tiles.Count == 0 && ambiguous.Items.All(i => i.Entries.Count == 0),
                "两个登记标识共享 EXE 和父目录也不擅自合并或启用入口");
            Check(ambiguous.Items.All(i => !SoftwareInventory.OwnsStartup(ambiguous, i, new StartupManager.Entry { Executable = one })),
                "同一共用 EXE 不会获得自启操作权");
            var refreshed = Build(new[] { shared }, new[] { Entry(one, tile: true) });
            refreshed.Warn("一个视图读取受限"); refreshed.KeepPrevious(ambiguous);
            Check(refreshed.Items.Count == 2 && refreshed.Items.Count(i => i.Stale) == 1 && refreshed.Tiles.Count == 0
                && refreshed.Items.Single(i => i.Stale).Locations.All(p => p.Status != SoftwareInventory.Confidence.Confirmed),
                "部分扫描保留上次记录、撤下有归属冲突的操作");
            var changed = Build(new[] { Registration("demo", "示例软件", "3.0", oneDir, one, first.View) }, new SoftwareInventory.Entry[0]);
            var alone = Build(new[] { first }, new SoftwareInventory.Entry[0]);
            Check(changed.FindEquivalent(alone.Items[0]) == null, "刷新时同登记键换版本不会复用原详情身份");

            string sharedHost = Exe(Path.Combine(root, "ScriptApps"), "python");
            var script = Entry(sharedHost); script.Arguments = "managed-script.py";
            Check(Build(new RegistryScanner.Installation[0], new[] { script }).Items.Count == 0, "共享宿主的参数入口不独立推断安装");
            var direct = Entry(one); direct.FromTile = true; direct.Arguments = "--profile demo";
            var unverified = Registration("name-only", "示例软件", "1.0", "", "");
            var directRow = Build(new[] { unverified }, new[] { direct }).Tiles[one];
            Check(directRow.Targets.Contains(one) && directRow.Registration == null,
                "带参数的产品入口仍有文件详情，不会仅凭同名关联其他安装");
        }

        static void SearchNames()
        {
            var editor = new SoftwareInventory.Instance { Name = "Visual Studio Code", Version = "1.99.0" };
            var other = new SoftwareInventory.Instance { Name = "其他编辑器", OwnerDirectory = @"D:\Tools\Visual Studio Code" };
            Check(SoftwareInventory.MatchRank(editor, "visual studio code") < SoftwareInventory.MatchRank(other, "visual studio code"),
                "软件名称命中排在仅路径命中的结果前面");
            Check(SoftwareInventory.Matches(editor, "ＶＳ　Ｃｏｄｅ") && SoftwareInventory.Matches(editor, "vscode 1.99.0")
                && !SoftwareInventory.Matches(editor, "vscode 2.0"), "英文缩写、全角字符和名称加版本均可搜索");
            var chinese = new SoftwareInventory.Instance { Name = "微信输入法" };
            Check(SoftwareInventory.Matches(chinese, "wxsrf") && SoftwareInventory.Matches(chinese, "weixinshurufa"), "软件搜索支持拼音首字母和全拼");
            var app = new AppItem { Name = "新名称", AliasNames = new List<string> { "原显示名" } };
            Check(SoftwareInventory.MatchRank(editor, "原显示名", app) < SearchRanking.NoMatch, "合并前的名称仍能找到软件");
        }

        static void Packages(string root)
        {
            string directory = Path.Combine(root, "Package"); Directory.CreateDirectory(directory);
            const string family = "Demo.App_aabbcc";
            const string aumid = family + "!Open";
            var package = new SoftwareInventory.Package { FullName = "Demo.App_1.0.0.0_x64__aabbcc", Family = family, Name = "打包示例",
                Version = "1.0.0.0", Directory = directory };
            var framework = new SoftwareInventory.Package { FullName = "Framework_2.0.0.0_x64__aabbcc", Family = "Framework_aabbcc",
                Name = "打包框架", Version = "2.0.0.0", Framework = true, DirectoryRestricted = true };
            package.Dependencies.Add(framework.FullName);
            var app = new StoreAppScanner.Entry { Aumid = aumid, PackageFamilyName = family, DisplayName = "打包入口", IsRealStore = true };
            var tile = Entry(AppPaths.ShellAppsPrefix + aumid, tile: true);
            var record = Registration("package-key", "打包示例", "1.0.0.0", "", "", scope: "当前用户"); record.PackageFullName = package.FullName;
            var result = Build(new[] { record }, new[] { tile }, packages: new[] { package, framework }, shell: new[] { app });
            Check(result.Items.Count == 2 && result.Tiles[tile.Path].PackageName == package.FullName && tile.Status == SoftwareInventory.Confidence.Confirmed,
                "同包身份合并安装记录及 AppsFolder 入口；框架保留独立记录");
            Check(result.Items.Single(i => i.PackageName == framework.FullName).Sources.Any(s => s.Contains("读取受限")), "框架安装路径读取受限可辨识");
            Check(result.Tiles[tile.Path].Dependencies.SequenceEqual(new[] { framework.FullName }), "共享依赖来自 Windows 包登记");
            result = Build(new[] { record }, new[] { tile.Copy() }, shell: new[] { app });
            Check(result.Items.Count == 1 && result.Tiles[tile.Path].PackageName == package.FullName,
                "包枚举不可用时仍按安装登记的包身份合并 AppsFolder 入口");
            var newer = new SoftwareInventory.Package { FullName = "Demo.App_2.0.0.0_x64__aabbcc", Family = family, Name = package.Name, Version = "2.0.0.0" };
            result = Build(new[] { record }, new[] { tile.Copy() }, packages: new[] { package, newer }, shell: new[] { app });
            Check(result.Items.Count == 2 && result.Tiles.Count == 0, "同包族并存版本时不猜入口归属");
        }

        static void LaunchSourceDetails(string root)
        {
            string application = Exe(Path.Combine(root, "Install"), "demo");
            string proxy = Exe(Path.Combine(root, "Wrapper"), "demoProxy");
            string shortcut = Path.Combine(root, "Demo.lnk");
            var main = Entry(proxy, "Demo", true);
            main.Path = shortcut; main.AssociatedTarget = application; main.Arguments = "--original";
            main.MergedSources = new[] { new MergedAppSource(application, "Demo", AppPaths.SourceRegistry, AppDedup.ProxyEntry) };
            var equivalent = main.Copy(); equivalent.Path = Path.Combine(root, "Copy.lnk"); equivalent.FromTile = false; equivalent.MergedSources = null;
            var different = equivalent.Copy(); different.Path = Path.Combine(root, "Work.lnk"); different.Arguments = "--work";
            var alternate = SoftwareDiscovery.Describe("汉化入口", "clover-entry:localized", "归位自定义入口", false,
                new AppItem { LaunchExecutable = Path.Combine(root, "missing.exe"), EntryOwner = application, EntryPurpose = "汉化启动", EntryRevision = "fixture" });
            alternate.FromTile = true;
            var record = Registration("install", "Demo", "1.0", Path.GetDirectoryName(application), application);
            var snapshot = Build(new[] { record }, new[] { equivalent, main, different, alternate });
            var row = snapshot.Tiles[shortcut];
            Check(row == snapshot.Tiles[alternate.Path] && row.Entries.Count == 3 && row.Entries.Contains(different)
                && row.Entries.Contains(alternate) && !alternate.CanOpen,
                "详情保留不同参数和找不到目标的自定义入口，等价副本归到来源说明");
            Check(row.MergedSources.Any(s => s.Path == equivalent.Path && s.Reason == AppDedup.SameAction)
                && row.MergedSources.Any(s => s.Path == application && s.Reason == AppDedup.ProxyEntry),
                "详情说明等价快捷方式和安装登记分别为何合并");
            Check(main.Target == proxy && main.Purpose == "代理启动" && row.Locations.All(p => p.Path != proxy),
                "代理路径仍是实际启动目标，不算入软件程序占用");
        }

        static void FilesAndLocations(string root)
        {
            string exe = Exe(Path.Combine(root, "App"), "demo");
            string directory = Path.GetDirectoryName(exe);
            string installer = Path.Combine(root, "cached.msi"); File.WriteAllText(installer, "test");
            var record = Registration("demo", "显示名", "1.0", directory, exe);
            record.Msi = true; record.LocalPackage = installer; record.InstallSource = root; record.PackageFileName = "original.msi";
            Directory.CreateDirectory(Path.Combine(directory, "cache"));
            var snapshot = Build(new[] { record }, new SoftwareInventory.Entry[0]);
            var row = snapshot.Items.Single();
            var clue = row.Locations.Single(p => p.Purpose == SoftwareInventory.Purpose.Cache);
            Check(clue.Status == SoftwareInventory.Confidence.Pending && clue.CanInspect && !clue.FromKnownRule
                && clue.Evidence.Contains("仅由目录名称推测"), "存在的目录名线索可查看，归属仍待核实");
            var icon = row.Locations.Single(p => p.Path == exe);
            Check(!icon.EntryTarget && icon.Use.Contains("图标"), "DisplayIcon 只证明安装登记引用图标");
            Check(row.Locations.Any(p => p.Path == installer && p.Status == SoftwareInventory.Confidence.Confirmed && p.Use == "Windows Installer 缓存")
                && row.Locations.Any(p => p.Path == root && p.NoFilePreview) && row.Locations.Any(p => p.Path.EndsWith("original.msi") && !p.CanInspect),
                "安装器缓存和安装来源分别说明用途，未找到的安装包不可打开");

            var user = new SoftwareDetails.UserPaths { Local = Path.Combine(root, "Local"), Roaming = Path.Combine(root, "Roaming"), Profile = Path.Combine(root, "Profile") };
            string pythonHome = Path.Combine(root, "Python313");
            string pip = Path.Combine(pythonHome, @"Lib\site-packages\pip"); Directory.CreateDirectory(pip);
            File.WriteAllText(Path.Combine(pip, "__main__.py"), "test");
            string pipDirectory = Path.Combine(user.Roaming, "pip"); Directory.CreateDirectory(pipDirectory);
            File.WriteAllText(Path.Combine(pipDirectory, "pip.ini"), "test");
            Directory.CreateDirectory(Path.Combine(user.Local, @"pip\Cache"));
            Directory.CreateDirectory(Path.Combine(user.Roaming, @"Python\Python312\site-packages"));
            Directory.CreateDirectory(Path.Combine(user.Roaming, @"Python\Python313\site-packages"));
            var python = new SoftwareInventory.Instance();
            SoftwareDetails.AddPythonLocations(python, user, Path.Combine(pythonHome, "python.exe"), 3, 13);
            Check(python.Locations.Any(p => p.Path.Contains(@"Python\Python313\site-packages") && p.PresentUnverified)
                && python.Locations.All(p => !p.Path.Contains(@"Python\Python312\site-packages")), "Python 用户包按核对到的主次版本区分");
            Check(python.Locations.Any(p => p.Purpose == SoftwareInventory.Purpose.Configuration && p.SharedScope != null && p.FromKnownRule)
                && python.Locations.Any(p => p.Purpose == SoftwareInventory.Purpose.Cache && p.Status == SoftwareInventory.Confidence.Pending
                    && p.SharedScope != null && p.PresentUnverified), "pip 显示默认配置及缓存的共用范围，实际使用位置仍待核实");
            var withoutPip = new SoftwareInventory.Instance();
            SoftwareDetails.AddPythonLocations(withoutPip, user, Path.Combine(root, "Python312", "python.exe"), 3, 12);
            Check(withoutPip.Locations.All(p => p.Purpose == SoftwareInventory.Purpose.Data), "未找到该解释器的 pip，不关联共享 pip 配置或缓存");
            var stale = SoftwareInventory.Snapshot.LastSeen(python);
            Check(stale.Locations.All(p => !p.CanInspect && p.Evidence.EndsWith("（上次读取）")),
                "上次发现的默认位置保留依据并撤下打开操作");

            string codeFolder = Path.Combine(root, "CodePortable");
            string codeSettings = Path.Combine(codeFolder, @"data\user-data\User"); Directory.CreateDirectory(codeSettings);
            File.WriteAllText(Path.Combine(codeSettings, "settings.json"), "{}");
            string otherSettings = Path.Combine(user.Roaming, @"Code\User"); Directory.CreateDirectory(otherSettings);
            File.WriteAllText(Path.Combine(otherSettings, "settings.json"), "{}");
            var code = new SoftwareInventory.Instance();
            SoftwareDetails.AddCodeLocations(code, user, Path.Combine(codeFolder, "Code.exe"), false);
            var settings = code.Locations.Single(p => p.Purpose == SoftwareInventory.Purpose.Configuration);
            Check(settings.FromKnownRule && settings.Path.StartsWith(codeSettings) && settings.SharedScope == null,
                "VS Code 便携规则优先采用程序自己的数据");
            var codeInstalled = new SoftwareInventory.Instance();
            SoftwareDetails.AddCodeLocations(codeInstalled, user, Path.Combine(root, "CodeInstalled", "Code.exe"), false);
            Check(codeInstalled.Locations.Any(p => p.Path == Path.Combine(otherSettings, "settings.json") && p.PresentUnverified && p.SharedScope != null),
                "VS Code 默认配置区分是否正在使用并提示同渠道共用");

            var terminal = new SoftwareInventory.Instance { Family = "Microsoft.WindowsTerminal_8wekyb3d8bbwe" };
            string state = Path.Combine(user.Local, "Packages", terminal.Family, "LocalState"); Directory.CreateDirectory(state);
            File.WriteAllText(Path.Combine(state, "settings.json"), "{}");
            SoftwareDetails.AddTerminalLocations(terminal, user);
            Check(terminal.Locations.Single().Status == SoftwareInventory.Confidence.Confirmed && terminal.Locations.Single().SharedScope.Contains("同包族版本"),
                "Windows Terminal 配置按包族定位并保留共用范围");

            string preview = Path.Combine(root, "Preview"); Directory.CreateDirectory(preview);
            for (int i = 0; i < SoftwareDetails.PreviewLimit + 1; i++) File.WriteAllText(Path.Combine(preview, "item" + i), "");
            var files = SoftwareDetails.ReadFiles(preview);
            Check(files.Limited && files.Items.Count == SoftwareDetails.PreviewLimit && SoftwareDetails.ReadFiles(Path.Combine(root, "Missing")).Notice != null,
                "目录预览有上限，缺失目录与空目录分开");

            string xml = "<Task><Triggers><CalendarTrigger /></Triggers><Actions><Exec><Command>" + exe + "</Command></Exec><ComHandler /></Actions></Task>";
            var link = SoftwareSystemLinks.MatchTask(snapshot, row, @"\Vendor\Update", true, xml);
            Check(link != null && link.Detail.Contains("按日程") && link.Detail.Contains("还有其他动作")
                && link.Evidence.Contains("唯一匹配"), "普通计划任务可按实例读取并标明触发条件与其他动作");
            var competing = Build(new[] { record, Registration("other", "另一份安装", "1.0", directory, exe) }, new SoftwareInventory.Entry[0]);
            Check(competing.Items.All(i => SoftwareSystemLinks.MatchTask(competing, i, @"\Vendor\Update", true, xml) == null),
                "共享可执行目标的计划任务不归给单个实例");
        }

        static void Discovery(string root)
        {
            string config = Path.Combine(root, "config"); Directory.CreateDirectory(config);
            string shared = Path.Combine(root, "Program Files");
            string exe = Exe(shared, "ContextMenuManager.NET.4.0");
            string unrelated = Exe(shared, "OtherApplication");
            string legacy = Path.Combine(root, "LegacyFiles");
            string legacyExe = Exe(legacy, "ShouldNeverScanThis");
            string legacyConfig = Path.Combine(config, "file-folders.json");
            var serializer = new JavaScriptSerializer();
            File.WriteAllText(legacyConfig, serializer.Serialize(new { items = new[] { new { path = legacy, name = "原来源" } } }));
            File.WriteAllText(legacyConfig + ".bak", "old recovery data\r\n");
            byte[] source = File.ReadAllBytes(legacyConfig), backup = File.ReadAllBytes(legacyConfig + ".bak"), original = File.ReadAllBytes(exe);

            bool duplicate;
            var registered = SoftwarePortable.Register(root, exe, out duplicate);
            Check(!duplicate && registered.Path == exe, "便携 EXE 按原位置登记");
            var previous = SoftwarePortable.Register(root, Path.Combine(shared, ".", Path.GetFileName(exe).ToUpperInvariant()), out duplicate);
            Check(duplicate && previous.Path == exe && SoftwarePortable.Read(root, _ => { }).Count == 1, "同 EXE 规范化后重复登记不新增");
            string invalid = Path.Combine(shared, "invalid.exe"); File.WriteAllText(invalid, "not a program");
            bool rejected = false;
            try { SoftwarePortable.Register(root, invalid, out duplicate); } catch (IOException) { rejected = true; }
            Check(rejected && SoftwarePortable.Read(root, _ => { }).Count == 1, "错误 EXE 不写入便携登记");

            string discoverDir = Path.Combine(root, "ConfiguredPortable"); Directory.CreateDirectory(discoverDir);
            string roots = Path.Combine(config, "portable-roots.json");
            File.WriteAllText(roots, serializer.Serialize(new { roots = new[] { discoverDir } }));
            string apps = Path.Combine(config, "apps.json"); File.WriteAllText(apps, "{\"apps\":[]}\n");
            var first = SoftwareDiscovery.Scan(root, new AppItem[0]);
            string newlyDiscovered = Exe(Path.Combine(discoverDir, "NewApp"), "newapp");
            var latest = SoftwareDiscovery.Scan(root, new AppItem[0]);
            var portable = latest.Items.Single(i => i.PortablePath == exe);
            Check(portable.Kind == "便携／手动登记" && portable.OwnerDirectory == null && portable.Locations.Count == 1 && !portable.Locations[0].Directory,
                "单文件登记只确认该 EXE，父目录不归给它");
            Check(!SoftwareInventory.OwnsStartup(latest, portable, new StartupManager.Entry { Executable = unrelated }), "便携父目录里的其他程序不进入详情自启");
            Check(portable.Entries.Count == 1 && !portable.Entries[0].FromTile && portable.Entries[0].CanOpen && !File.Exists(Path.Combine(config, "manual-apps.json")),
                "可明确选择从原位置启动，登记不创建面板入口");
            Check(!first.Items.Any(i => i.Targets.Contains(newlyDiscovered)) && latest.Items.Any(i => i.Targets.Contains(newlyDiscovered))
                && File.ReadAllText(apps) == "{\"apps\":[]}\n", "刷新读取新增便携程序，不重写启动器缓存");
            Check(!latest.Items.Any(i => i.Targets.Contains(legacyExe)) && File.ReadAllBytes(legacyConfig).SequenceEqual(source)
                && File.ReadAllBytes(legacyConfig + ".bak").SequenceEqual(backup) && File.ReadAllBytes(exe).SequenceEqual(original), "旧来源不扫描，配置和文件逐字节保留");
            Check(latest.Items.Any(i => !string.IsNullOrEmpty(i.PackageName) && VersionValue(i.Version) &&
                i.Locations.Any(p => p.Directory && p.Evidence == "Windows 包登记")), "真实 Windows 包登记读取版本与安装目录");

            var hidden = HiddenApps.Load(root); hidden.Hide(exe);
            var afterHide = SoftwareDiscovery.Scan(root, new[] { new AppItem { Name = "已隐藏", Path = exe, Hidden = true } });
            Check(afterHide.Items.Single(i => i.PortablePath == exe).Entries.Count == 0 && !afterHide.Tiles.ContainsKey(exe), "隐藏面板入口不会通过手动登记重新露出");
            string portableFile = Path.Combine(config, "software-portable.json");
            File.Copy(portableFile, portableFile + ".bak");
            File.WriteAllText(portableFile, "{damaged");
            bool refused = false;
            try { SoftwarePortable.Register(root, unrelated, out duplicate); } catch (IOException) { refused = true; }
            Check(refused && File.ReadAllText(portableFile) == "{damaged", "需核对便携配置时保留主文件，不覆盖备份");
        }

        static void Storage(string root)
        {
            string exe = Exe(Path.Combine(root, "App"), "demo");
            string install = Path.GetDirectoryName(exe);
            string data = Path.Combine(root, "User Data"), cache = Path.Combine(data, "Cache"), logs = Path.Combine(install, "logs");
            string config = Path.Combine(data, "settings.json");
            Directory.CreateDirectory(cache); Directory.CreateDirectory(logs);
            File.WriteAllBytes(config, new byte[6]);
            string cached = Path.Combine(cache, "sample"); File.WriteAllBytes(cached, new byte[200]);
            File.WriteAllBytes(Path.Combine(logs, "sample"), new byte[4]);
            var rec = Registration(Guid.NewGuid().ToString("B"), "测试安装", "1.0", install, exe);
            string uninstaller = Path.Combine(install, "vendor uninstall.exe");
            rec.Metadata.UninstallString = '"' + uninstaller + "\" /interactive";
            var snapshot = Build(new[] { rec }, new SoftwareInventory.Entry[0]);
            var row = snapshot.Items.Single();
            SoftwareInventory.AddLocation(row, SoftwareInventory.Purpose.Data, data, true, "用户资料", "样例");
            SoftwareInventory.AddLocation(row, SoftwareInventory.Purpose.Configuration, config, false, "用户设置", "样例");
            SoftwareInventory.AddLocation(row, SoftwareInventory.Purpose.Cache, cache, true, "缓存", "样例");
            var measure = SoftwareStorage.Measure(snapshot, row, CancellationToken.None);
            Check(measure.Total.Read && !measure.Total.Partial && measure.Total.Bytes == new FileInfo(exe).Length + 210
                && measure.Paths[data].Bytes == 206 && measure.Paths[cache].Bytes == 200 && measure.Paths[logs].Bytes == 4
                && measure.Paths[config].Bytes == 6, "安装、数据与嵌套的缓存／配置／日志未重复计入总占用");
            var shared = new SoftwareInventory.Instance { Id = "other" };
            SoftwareInventory.AddLocation(shared, SoftwareInventory.Purpose.Cache, cache, true, "另一安装的缓存", "样例");
            snapshot.Items.Add(shared);
            measure = SoftwareStorage.Measure(snapshot, row, CancellationToken.None);
            Check(measure.Total.Partial && measure.Total.Bytes == new FileInfo(exe).Length + 10 && measure.Paths[cache].Bytes == 200
                && measure.SharedPaths.SetEquals(new[] { data, cache }) && (measure.Total.Issues & SoftwareStorage.Issue.Shared) != 0,
                "可单独查看共用位置大小，无法独占的内容不计入软件总占用");
            snapshot.Items.Remove(shared);
            measure = SoftwareStorage.Measure(snapshot, row, CancellationToken.None, entryLimit: 0);
            Check(!measure.Total.Read && measure.Paths.Values.All(size => !size.Read && size.Issues == SoftwareStorage.Issue.Limit)
                && measure.ProgramIssues == SoftwareStorage.Issue.Limit, "达到统计上限标明受影响的位置，不把没读取到的文件算成零");

            var suite = new SoftwareInventory.Instance { Id = "example-suite" };
            var app = new SoftwareInventory.Instance { Id = "example-app" };
            SoftwareInventory.AddLocation(suite, SoftwareInventory.Purpose.Program, install, true, "套件父目录", "只有登记位置");
            SoftwareInventory.AddLocation(app, SoftwareInventory.Purpose.Program, exe, false, "应用程序", "快捷方式目标");
            app.Targets.Add(exe);
            var suiteInventory = new SoftwareInventory.Snapshot(); suiteInventory.Items.AddRange(new[] { suite, app });
            Check(SoftwareStorage.Measure(suiteInventory, app, CancellationToken.None).Total.Bytes == new FileInfo(exe).Length,
                "套件只登记父目录时，单独启动的应用仍统计自身程序文件");
            suite.OwnerDirectory = install;
            Check(!SoftwareStorage.Measure(suiteInventory, app, CancellationToken.None).Total.Read,
                "另一个安装已确认占有该目录时，不重复计入其中的程序文件");

            Check(SoftwareInventory.RegisteredUninstallerPath(rec.Metadata.UninstallString) == uninstaller
                && SoftwareInventory.RegisteredUninstallerPath(uninstaller) == uninstaller
                && SoftwareInventory.RegisteredUninstallerPath(uninstaller + " /interactive") == ""
                && SoftwareInventory.RegisteredUninstallerPath(Path.Combine(Environment.SystemDirectory, "cmd.exe") + " /c sample") == "",
                "从登记只读提取完整路径以辅助识别专用目录，忽略含糊命令和通用命令宿主");
            rec.Metadata.InstallLocation = "";
            File.WriteAllText(uninstaller, "仅作为同目录文件证据");
            var inferred = Build(new[] { rec }, new SoftwareInventory.Entry[0]).Items.Single();
            Check(SoftwareStorage.InstallPath(inferred) == install, "安装登记没有安装路径时仍可识别专用的程序目录");

            var browserUser = new SoftwareDetails.UserPaths { Local = Path.Combine(root, "Local") };
            string profile = Path.Combine(browserUser.Local, @"Google\Chrome\User Data\Default");
            Directory.CreateDirectory(Path.Combine(profile, "Cache"));
            File.WriteAllText(Path.Combine(profile, "Preferences"), "{}");
            var browser = new SoftwareInventory.Instance();
            SoftwareDetails.AddBrowserLocations(browser, browserUser, @"Google\Chrome");
            Check(browser.Locations.Any(p => p.Path == Path.Combine(profile, "Preferences") && p.Purpose == SoftwareInventory.Purpose.Configuration)
                && browser.Locations.Any(p => p.Path == Path.Combine(profile, "Cache") && p.Purpose == SoftwareInventory.Purpose.Cache),
                "浏览器配置和缓存分别识别");
        }

        static void DesktopData(string root)
        {
            var user = new SoftwareDetails.UserPaths { Local = Path.Combine(root, "Local"), Roaming = Path.Combine(root, "Roaming"),
                Profile = Path.Combine(root, "Profile") };
            string roaming = Path.Combine(user.Roaming, "Docker");
            string settings = Path.Combine(roaming, "settings-store.json");
            string fallback = Path.Combine(user.Local, @"Docker\wsl\disk\docker_data.vhdx");
            string custom = Path.Combine(root, "CustomWsl"), disk = Path.Combine(custom, @"disk\docker_data.vhdx");
            string wsl = Path.Combine(custom, @"main\ext4.vhdx");
            Directory.CreateDirectory(roaming);
            foreach (string p in new[] { fallback, disk, wsl }) Directory.CreateDirectory(Path.GetDirectoryName(p));
            File.WriteAllBytes(fallback, new byte[100]);
            File.WriteAllBytes(disk, new byte[200]); File.WriteAllBytes(wsl, new byte[20]);
            user.DockerWslDisk = name => name == "docker-desktop" ? wsl : null;
            File.WriteAllText(settings, new JavaScriptSerializer().Serialize(new { CustomWslDistroDir = custom }));
            var row = new SoftwareInventory.Instance { Id = "docker", OwnerDirectory = Path.Combine(root, "Install") };
            Directory.CreateDirectory(row.OwnerDirectory);
            SoftwareInventory.AddLocation(row, SoftwareInventory.Purpose.Program, row.OwnerDirectory, true, "应用目录", "测试");
            SoftwareDetails.AddDockerLocations(row, user);
            var snapshot = new SoftwareInventory.Snapshot { CompleteSources = 1 }; snapshot.Items.Add(row);
            var measure = SoftwareStorage.Measure(snapshot, row, CancellationToken.None);
            Check(row.Locations.Any(p => p.Path == disk && p.Purpose == SoftwareInventory.Purpose.Data && p.Use.Contains("数据卷"))
                && row.Locations.Any(p => p.Path == wsl && p.Purpose == SoftwareInventory.Purpose.Data)
                && row.Locations.All(p => p.Path != fallback) && measure.Total.Read
                && measure.Total.Bytes == 220 + new FileInfo(settings).Length,
                "Docker 计入实际设置的数据盘和独立的 WSL 系统盘，忽略旧默认磁盘");
            string missing = Path.Combine(root, "DisconnectedData");
            File.WriteAllText(settings, new JavaScriptSerializer().Serialize(new { CustomWslDistroDir = missing }));
            var disconnected = new SoftwareInventory.Instance { Id = "docker-missing" };
            SoftwareDetails.AddDockerLocations(disconnected, user);
            measure = SoftwareStorage.Measure(null, disconnected, CancellationToken.None);
            Check(disconnected.Locations.Any(p => p.Path == missing && SoftwareStorage.Visible(p)) && disconnected.Locations.All(p => p.Path != fallback)
                && measure.Paths[missing].Issues == SoftwareStorage.Issue.Missing && !measure.Paths[missing].Read && measure.Total.Partial,
                "Docker 自定义位置找不到时保留设置中的真实路径和原因，不猜磁盘文件或回退到旧默认位置");
            string missingDrive = Enumerable.Range('D', 'Z' - 'D' + 1).Select(letter => (char)letter + @":\")
                .FirstOrDefault(drive => !Directory.GetLogicalDrives().Contains(drive, StringComparer.OrdinalIgnoreCase));
            if (missingDrive != null)
            {
                string offline = Path.Combine(missingDrive, "DockerData");
                File.WriteAllText(settings, new JavaScriptSerializer().Serialize(new { CustomWslDistroDir = offline }));
                disconnected = new SoftwareInventory.Instance { Id = "docker-offline" };
                SoftwareDetails.AddDockerLocations(disconnected, user);
                measure = SoftwareStorage.Measure(null, disconnected, CancellationToken.None);
                Check(disconnected.Locations.Any(p => p.Path == offline && SoftwareStorage.Visible(p)) && !measure.Paths[offline].Read
                    && measure.Paths[offline].Issues == SoftwareStorage.Issue.DriveUnavailable, "未连接的 Docker 数据盘保留原路径并解释未计入原因");
            }
            File.WriteAllText(settings, "{}");
            var defaults = new SoftwareInventory.Instance(); SoftwareDetails.AddDockerLocations(defaults, user);
            Check(defaults.Locations.Any(p => p.Path == fallback) && defaults.Locations.All(p => p.Path != disk), "Docker 支持标准 WSL 磁盘路径");
            File.WriteAllText(settings, "{invalid");
            var invalid = new SoftwareInventory.Instance(); SoftwareDetails.AddDockerLocations(invalid, user);
            Check(invalid.Locations.All(p => p.Path != fallback && p.Path != disk), "Docker 自定义设置读不出来时不会把遗留磁盘误当成当前数据");

            string known = Path.Combine(root, @"Standard\IntelliJIdea2025.3"), actual = Path.Combine(root, @"Moved\IntelliJIdea2025.3");
            Directory.CreateDirectory(Path.GetDirectoryName(known)); Directory.CreateDirectory(actual);
            using (var cmd = Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec"),
                "/d /c mklink /J \"" + known + "\" \"" + actual + "\"") { CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true }))
            {
                cmd.WaitForExit();
                if (cmd.ExitCode != 0) { Console.WriteLine("SKIP  测试卷无法创建目录联接"); return; }
            }
            try
            {
                string evidence = "测试目录";
                Check(SoftwareDetails.KnownFolder(known, ref evidence) == actual && evidence.Contains(known)
                    && FileOps.CheckPathSafety(known) == FileOps.PathSafety.ReparsePoint,
                    "已知目录可只读识别迁移后的实际位置，原联接继续受文件操作保护");
                var linked = new SoftwareInventory.Instance { Id = "linked" };
                string file = Path.Combine(actual, "fixture.txt");
                File.WriteAllText(file, "actual");
                string linkedFile = Path.Combine(known, Path.GetFileName(file));
                SoftwareInventory.AddLocation(linked, SoftwareInventory.Purpose.Data, linkedFile, false, "联接下的文件", "测试");
                measure = SoftwareStorage.Measure(null, linked, CancellationToken.None);
                Check(measure.Paths[linkedFile].Issues == SoftwareStorage.Issue.Link && !measure.Total.Read,
                    "统计不遍历路径中间的联接，并为该文件保留原因");
            }
            finally { Directory.Delete(known); }
        }

        static bool VersionValue(string text) { Version version; return Version.TryParse(text, out version) && version.Revision >= 0; }

        [STAThread]
        static int Main()
        {
            string root = Path.Combine(Path.GetTempPath(), "CloverSoftwareCore-" + Guid.NewGuid().ToString("N"));
            try
            {
                SearchNames(); Instances(Path.Combine(root, "Instances")); Packages(Path.Combine(root, "Packages"));
                FilesAndLocations(Path.Combine(root, "Details")); Discovery(Path.Combine(root, "Discovery"));
                Storage(Path.Combine(root, "Storage"));
                DesktopData(Path.Combine(root, "DesktopData"));
                LaunchSourceDetails(Path.Combine(root, "EntryDetails"));
            }
            catch (Exception ex) { Check(false, ex.ToString()); }
            finally { try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { } }
            Console.WriteLine("通过 " + passed + " / 失败 " + failed);
            return failed == 0 ? 0 : 1;
        }
    }
}
