using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace Clover
{
    static class PanelIdentityTest
    {
        static int passed, failed;
        static void Check(bool ok, string label) { if (ok) passed++; else failed++; Console.WriteLine((ok ? "PASS  " : "FAIL  ") + label); }
        static AppItem App(string path, string name = "应用") { return new AppItem { Name = name, Path = path, Source = AppPaths.SourceStartMenu }; }
        static void Link(string path, string target, string args = "", string cwd = null, int style = 1, bool admin = false, string icon = null)
        {
            object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")), shortcut = null;
            try
            {
                shortcut = shell.GetType().InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { path });
                foreach (var item in new Dictionary<string, object> { { "TargetPath", target }, { "Arguments", args }, { "WorkingDirectory", cwd ?? Path.GetDirectoryName(target) }, { "WindowStyle", style } })
                    shortcut.GetType().InvokeMember(item.Key, System.Reflection.BindingFlags.SetProperty, null, shortcut, new[] { item.Value });
                if (icon != null) shortcut.GetType().InvokeMember("IconLocation", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { icon + ",0" });
                shortcut.GetType().InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, shortcut, null);
                if (admin) { byte[] bytes = File.ReadAllBytes(path); bytes[21] |= 0x20; File.WriteAllBytes(path, bytes); }
            }
            finally { if (shortcut != null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut); System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
        }

        static void MultipleSources(string root)
        {
            Directory.CreateDirectory(Path.Combine(root, "config"));
            string signed = Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "csc.exe");
            string installation = Path.Combine(root, "Install"); Directory.CreateDirectory(installation);
            string core = Path.Combine(installation, "Demo.exe"), architecture = Path.Combine(installation, "Demo64.exe");
            File.Copy(signed, core); File.Copy(signed, architecture);
            string main = Path.Combine(root, "Demo.lnk"); Link(main, architecture);
            var record = new RegistryScanner.Entry { DisplayName = "Demo v4.8", Version = "4.8", LaunchPath = core, Launchable = true };
            var apps = AppDedup.Merge(new List<AppItem> { App(main, "Demo") }, new List<RegistryScanner.Entry> { record }, null, null);
            Check(apps.Count == 1 && apps[0].Path == main && apps[0].InstallationTarget == core
                && apps[0].MergedSources.Single().Reason == AppDedup.ArchitectureEntry, "同目录、签名和版本一致的不同位数程序归入一个安装并解释原因");
            var otherRecord = new RegistryScanner.Entry { DisplayName = "Demo", Version = "5", LaunchPath = architecture, Launchable = true };
            apps = AppDedup.Merge(new List<AppItem> { App(main, "Demo") }, new List<RegistryScanner.Entry> { record, otherRecord }, null, null);
            Check(apps.Count == 2 && apps.Single(a => a.Path == main).InstallationTarget == architecture,
                "两个目标各有安装登记时不按不同位数规则吞掉安装");

            string settings = Path.Combine(installation, "input_update.exe"), engine = Path.Combine(installation, "input_server.exe");
            File.Copy(signed, settings); File.Copy(signed, engine);
            var identity = System.Diagnostics.FileVersionInfo.GetVersionInfo(settings);
            var input = new RegistryScanner.Entry { DisplayName = identity.ProductName, Version = identity.ProductVersion, LaunchPath = engine, Launchable = true };
            string open = Path.Combine(root, "设置.lnk"), transfer = Path.Combine(root, "传文件.lnk");
            Link(open, settings, "-showsetting"); Link(transfer, settings, "-showfiletransfer");
            apps = AppDedup.Merge(new List<AppItem> { App(open, input.DisplayName), App(transfer, "传文件") }, new List<RegistryScanner.Entry> { input }, null, null);
            Check(apps.Count == 2 && apps.Exists(a => a.Path == transfer) && apps.Single(a => a.Path == open).MergedSources.Single().Reason == AppDedup.SettingsEntry,
                "明确的输入法设置入口吸收引擎登记，其他参数入口单独保留");

            string proxy = Path.Combine(root, "DemoProxy.exe"), proxyLink = Path.Combine(root, "代理快捷方式.lnk"), alias = Path.Combine(root, "a.lnk");
            File.WriteAllBytes(proxy, new byte[] { 1 });
            Link(proxyLink, proxy, icon: core); Link(alias, proxy, icon: core);
            var shortcut = App(proxyLink, "Demo"); shortcut.Version = "0.0.0.0";
            apps = AppDedup.Merge(new List<AppItem> { App(alias, "Demo（Karing 代理）"), shortcut }, new List<RegistryScanner.Entry> { record }, null, null);
            Check(apps.Count == 1 && apps[0].Path == proxyLink && LaunchEntries.Target(apps[0]) == proxy && apps[0].Version == record.Version
                && apps[0].MergedSources.Any(s => s.Reason == AppDedup.ProxyEntry) && apps[0].AliasPaths.Contains(alias),
                "等价代理别名收敛，保留代理动作和真实安装版本");
            var owningAction = apps.Single();
            var legacyOwner = new AppItem { LaunchExecutable = signed, EntryOwner = proxy };
            var installOwner = new AppItem { LaunchExecutable = signed, EntryOwner = core };
            Check(PanelAppIdentity.RelatedSources(apps, legacyOwner).Single() == owningAction
                && PanelAppIdentity.RelatedSources(apps, installOwner).Single() == owningAction,
                "旧代理路径和安装路径都能找到自定义入口的原应用");
            var distinct = App(transfer, "Demo");
            Check(!AppDedup.MatchesRegistration(distinct, record), "相同名称和签名不足以合并其他用途");

            const string shellId = "Clover.Tests.Demo";
            string shellPath = AppPaths.FromAumid(shellId);
            var shell = new StoreAppScanner.Entry { DisplayName = "本地化应用名", Aumid = shellId, LaunchPath = shellPath,
                TargetPath = architecture, HasActionEvidence = true };
            var known = App(main, "Demo"); known.Aumid = shellId;
            apps = AppDedup.Merge(new List<AppItem> { known }, null, new List<StoreAppScanner.Entry> { shell }, null);
            Check(apps.Count == 1 && apps[0].MergedSources.Single().Path == shellPath && apps[0].AliasNames.Contains(shell.DisplayName),
                "Windows 标识和启动动作匹配时中英文名称作为同一入口的别名");
            known = App(main, "Demo"); known.Aumid = shellId;
            apps = AppDedup.Merge(new List<AppItem> { known }, null, new List<StoreAppScanner.Entry> { shell }, null, isHidden: path => path == main);
            Check(apps.Count == 2 && !known.AliasPaths.Contains(shellPath), "已有一个来源被隐藏时，保留另一个来源的可见状态");
            shell.Arguments = "--another-profile";
            known = App(main, "Demo"); known.Aumid = shellId;
            apps = AppDedup.Merge(new List<AppItem> { known }, null, new List<StoreAppScanner.Entry> { shell }, null);
            Check(apps.Count == 2, "相同目标但 Shell 参数不同保留独立入口");
            shell.Arguments = ""; shell.WorkingDirectory = root;
            apps = AppDedup.Merge(new List<AppItem> { known }, null, new List<StoreAppScanner.Entry> { shell }, null);
            Check(apps.Count == 2, "Windows 标识相同但已读到不同起始位置，仍保留两种动作");

            var startup = App(main, "Demo"); startup.Source = AppPaths.SourceStartupFolder;
            var portable = App(architecture, "Demo"); portable.Source = AppPaths.SourcePortable;
            apps = AppDedup.Merge(new List<AppItem> { startup, portable }, null, null, null);
            Check(apps.Count == 1 && apps[0].Path == architecture && apps[0].AliasPaths.Contains(startup.Path),
                "启动文件夹不增加面板入口；已保存的同动作路径仍可继承隐藏设置");

            string userMenu = Path.Combine(root, "UserMenu"), commonMenu = Path.Combine(root, "CommonMenu");
            Directory.CreateDirectory(userMenu); Directory.CreateDirectory(commonMenu);
            string one = Path.Combine(userMenu, "同名.lnk"), two = Path.Combine(commonMenu, "同名.lnk");
            Link(one, core); Link(two, architecture, "--profile");
            Check(NativeScanner.Scan(root, new[] { userMenu, commonMenu }) && Catalog.Load(root).Apps.Count == 2,
                "重扫后同名不同动作不在发现阶段被丢弃");
            Link(two, core); ShortcutResolver.Clear();
            Check(NativeScanner.Scan(root, new[] { commonMenu, userMenu }) && Catalog.Load(root).Apps.Count == 1,
                "再次重扫把相同动作合并，扫描顺序不影响结果");
        }

        [STAThread] static int Main()
        {
            string root = Path.Combine(Path.GetTempPath(), "clover-panel-identity-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(Path.Combine(root, "config"));
            try
            {
                MultipleSources(Path.Combine(root, "Sources"));
                string exe = Path.Combine(root, "base.exe"), hans = Path.Combine(root, "tool-hans.exe"), old = Path.Combine(root, "old"); Directory.CreateDirectory(old);
                File.WriteAllBytes(exe, new byte[] { 1 }); File.WriteAllBytes(hans, new byte[] { 2 });
                string left = Path.Combine(root, "普通入口.lnk"), right = Path.Combine(root, "其他名称.lnk"); Link(left, exe); Link(right, exe);
                var apps = AppDedup.Merge(new List<AppItem> { App(left), App(right, "其他名称") }, null, null, new AppDedup.Stats());
                Check(apps.Count == 1 && apps[0].AliasPaths.Count == 1, "无EXE同名主快捷方式也按完整动作合并扫描来源");
                var reversed = AppDedup.Merge(new List<AppItem> { App(right, "其他名称"), App(left) }, null, null, new AppDedup.Stats());
                Check(reversed.Count == 1 && reversed[0].Path == apps[0].Path, "倒置扫描顺序保留同一稳定来源身份");
                var withBare = AppDedup.Merge(new List<AppItem> { App(exe, "base"), App(left) }, null, null, new AppDedup.Stats());
                Check(withBare.Count == 1 && withBare[0].Path == left && withBare[0].AliasPaths.Contains(exe), "裸EXE名字匹配也不能抢掉正式快捷方式优先级");
                var serializer = new JavaScriptSerializer();
                File.WriteAllText(Path.Combine(root, "config", "apps.json"), serializer.Serialize(new { apps = new[] { new { name = "应用", path = left }, new { name = "其他名称", path = right } } }));
                var sourceCatalog = Catalog.Load(root);
                Check(sourceCatalog.Apps.Count == 1, "没有注册表或商店来源时目录仍执行去重");
                HiddenApps.Load(root).Hide(sourceCatalog.Apps[0].AliasPaths[0]); sourceCatalog = Catalog.Load(root);
                new AppClassification(root).Apply(sourceCatalog.Apps, Settings.Load(root), HiddenApps.Load(root));
                Check(sourceCatalog.Apps.Count == 1 && sourceCatalog.Apps[0].Hidden, "合并来源别名的人工隐藏不被重扫或角色应用绕过");
                HiddenApps.Load(root).Show(sourceCatalog.Apps[0].AliasPaths[0]);
                string otherCwd = Path.Combine(root, "cwd"); Directory.CreateDirectory(otherCwd);
                string args = Path.Combine(root, "args.lnk"), argsCase = Path.Combine(root, "argcase.lnk"), cwd = Path.Combine(root, "cwd.lnk"), minimized = Path.Combine(root, "min.lnk"), admin = Path.Combine(root, "admin.lnk");
                Link(args, exe, "--profile Work"); Link(argsCase, exe, "--profile work"); Link(cwd, exe, "", otherCwd); Link(minimized, exe, "", root, 7); Link(admin, exe, "", root, 1, true);
                apps = AppDedup.Merge(new List<AppItem> { App(left), App(right), App(args), App(argsCase), App(cwd), App(minimized), App(admin) }, null, null, new AppDedup.Stats());
                Check(apps.Count == 6, "参数大小写、工作目录、窗口方式、提权的真实差异不误合并");
                Check(PanelAppIdentity.RelatedSources(apps, apps.Single(a => a.Path == args)).Count == 1,
                    "同EXE不同启动参数的其他用途不混入当前应用来源信息");
                string core = Path.Combine(root, "Tool.exe"), wrapper = Path.Combine(root, "ToolStart.exe"), formal = Path.Combine(root, "工具.lnk");
                File.Copy(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "csc.exe"), core); File.Copy(core, wrapper); Link(formal, wrapper, "--menu");
                var registration = new RegistryScanner.Entry { DisplayName = "工具", LaunchPath = core, Launchable = true, Version = "2" };
                Check(AppDedup.MatchesRegistration(App(formal), registration), "同目录启动器命名和同签名证书可关联安装登记");
                apps = AppDedup.Merge(new List<AppItem> { App(formal, "工具") }, new List<RegistryScanner.Entry> { registration }, null, new AppDedup.Stats());
                Check(apps.Count == 1 && apps[0].Path == formal && apps[0].AliasPaths.Contains(core), "官方启动器获保留，主EXE只作为来源别名");
                Check(ShortcutResolver.Read(formal).Arguments == "--menu", "安装关联不改写官方启动参数");
                string different = Path.Combine(old, "Tool.exe"); File.Copy(core, different); registration.LaunchPath = different;
                Check(!AppDedup.MatchesRegistration(App(formal), registration), "同签名不同安装目录不自动吞掉版本");
                File.WriteAllBytes(core, new byte[] { 3 }); registration.LaunchPath = core;
                Check(!AppDedup.MatchesRegistration(App(formal), registration), "未知／无签名主程序不能凭名字推断启动器关系");
                string oldExe = Path.Combine(old, "base.exe"); File.WriteAllBytes(oldExe, new byte[] { 4 });
                var current = App(exe, "Magpie"); current.Version = "2.0"; var previous = App(oldExe, "Magpie"); previous.Version = "1.0";
                var custom = new AppItem { Name = "Magpie", Path = "clover-entry:test", LaunchExecutable = hans, EntryPurpose = "汉化启动", EntryOwner = exe };
                var unrelated = App(hans, "其他应用"); unrelated.ReviewNotice = "无关说明";
                var sources = PanelAppIdentity.RelatedSources(new List<AppItem> { unrelated, previous, current, custom }, current);
                Check(sources.Count == 1 && sources[0] == current, "专属信息按真实目标过滤，不按全局或同名其它版本混入");
                sources = PanelAppIdentity.RelatedSources(new List<AppItem> { unrelated, previous, current, custom }, custom);
                Check(sources.Count == 1 && sources[0] == current, "自定义入口信息关联原应用，不误用汉化工具的独立身份");
                custom.Name = "独立工作配置";
                Check(PanelAppIdentity.RelatedSources(new List<AppItem> { current, unrelated }, custom).Single() == current,
                    "自定义入口改显示名不丢原应用来源关系"); custom.Name = "Magpie";
                Check(PanelAppIdentity.RelatedSources(null, current).Single() == current, "无全局目录仍显示当前应用本身信息");
                current.AliasPaths.Add(hans);
                Check(PanelAppIdentity.RelatedSources(new List<AppItem> { current, unrelated }, current).Count == 2, "已确认合并来源别名可关联不同启动器目标");
                current.AliasPaths.Clear();
                apps = new List<AppItem> { current, previous, custom }; PanelAppIdentity.Decorate(apps, root);
                Check(current.DisplayQualifier == "2.0" && previous.DisplayQualifier == "1.0" && custom.DisplayQualifier == "", "不同版本第二行区分且不覆盖明确用途");
                Check(current.HasCompanionCandidate && !custom.HasCompanionCandidate && !File.Exists(Path.Combine(root, "config", "launch-entries.json")), "发现汉化候选只读、不运行不自动登记");
                string json = Path.Combine(root, "config", "apps.json");
                File.WriteAllText(json, serializer.Serialize(new { apps = new[] { new { name = "Magpie", path = exe, version = "2.0" }, new { name = "Magpie", path = oldExe, version = "1.0" } } }));
                var catalog = Catalog.Load(root); Check(catalog.Apps.Count(a => a.Name == "Magpie") == 2, "读取目录不在去重前按同名吞掉不同版本");
                var versions = PanelAppIdentity.Alternatives(apps, current); PanelAppIdentity.KeepOnly(root, versions, current);
                catalog = Catalog.Load(root);
                Check(catalog.Apps.Single(a => a.Path == oldExe).Hidden && !catalog.Apps.Single(a => a.Path == exe).Hidden, "保存仅保留指定版本，重新扫描加载不带回旧版");
                new AppClassification(root).Apply(catalog.Apps, Settings.Load(root), HiddenApps.Load(root));
                Check(catalog.Apps.Single(a => a.Path == oldExe).Hidden, "角色重新应用不能绕过版本收起选择");
                Check(File.Exists(oldExe) && File.Exists(exe) && !custom.Hidden, "版本选择不删除文件、不收起已确认用途");
                string versionConfig = Path.Combine(root, "config", "panel-versions.json"); var data = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(versionConfig)); data["future"] = 42; File.WriteAllText(versionConfig, serializer.Serialize(data));
                PanelAppIdentity.ShowAll(root, versions); catalog = Catalog.Load(root);
                Check(catalog.Apps.All(a => !a.PanelSuppressed) && Convert.ToInt32(serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(versionConfig))["future"]) == 42, "恢复版本显示且保留未知字段");
                HiddenApps.Load(root).Hide(oldExe); PanelAppIdentity.KeepOnly(root, versions, current); PanelAppIdentity.ShowAll(root, versions); catalog = Catalog.Load(root);
                Check(catalog.Apps.Single(a => a.Path == oldExe).Hidden, "恢复版本选择不覆盖原有人工隐藏");
                File.WriteAllText(versionConfig, "{\"version\":99}"); string bytes = File.ReadAllText(versionConfig);
                try { PanelAppIdentity.KeepOnly(root, versions, current); Check(false, "未知版本拒绝覆盖"); } catch (IOException) { Check(File.ReadAllText(versionConfig) == bytes, "未知版本拒绝覆盖"); }
            }
            catch (Exception ex) { Check(false, "身份测试异常：" + ex); }
            finally { if (!Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException(); Directory.Delete(root, true); }
            Console.WriteLine("通过 " + passed + " 项，失败 " + failed + " 项"); return failed == 0 ? 0 : 1;
        }
    }
}
