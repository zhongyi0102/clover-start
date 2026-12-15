using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Web.Script.Serialization;

namespace Clover
{
    static class LaunchEntriesTest
    {
        static int passed, failed;
        static void Check(bool ok, string name) { if (ok) passed++; else failed++; Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name); }
        static void Refused(Action action, string name) { try { action(); Check(false, name); } catch (IOException) { Check(true, name); } }
        static AppItem App(string path, string name = "Sunshine") { return new AppItem { Path = path, Name = name, Source = AppPaths.SourceStartMenu }; }
        static RegistryScanner.Entry Registration(string exe) { return new RegistryScanner.Entry { DisplayName = "Sunshine", LaunchPath = exe, Launchable = true, Version = "2.0", Publisher = "LizardByte" }; }
        static void Link(string path, string exe, string args, string directory, int style = 1, bool admin = false)
        {
            object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")), shortcut = null;
            try
            {
                shortcut = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
                foreach (var item in new Dictionary<string, object> { { "TargetPath", exe }, { "Arguments", args }, { "WorkingDirectory", directory }, { "WindowStyle", style } })
                    shortcut.GetType().InvokeMember(item.Key, BindingFlags.SetProperty, null, shortcut, new[] { item.Value });
                shortcut.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
                if (admin) { byte[] bytes = File.ReadAllBytes(path); bytes[21] |= 0x20; File.WriteAllBytes(path, bytes); }
            }
            finally { if (shortcut != null) Marshal.FinalReleaseComObject(shortcut); Marshal.FinalReleaseComObject(shell); }
        }
        [STAThread] static int Main()
        {
            string temp = Path.Combine(Path.GetTempPath(), "clover-launch-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(temp);
            try
            {
                string exe = Path.Combine(temp, "sunshine.exe"), launcher = Path.Combine(temp, "app-hans.exe"), alternate = Path.Combine(temp, "work");
                File.WriteAllBytes(exe, new byte[] { 1, 2, 3 }); File.WriteAllBytes(launcher, new byte[] { 4, 5, 6 }); Directory.CreateDirectory(alternate);
                string primary = Path.Combine(temp, "Sunshine.lnk"); Link(primary, exe, "--shortcut", temp);
                var result = AppDedup.Merge(new List<AppItem> { App(primary) }, new List<RegistryScanner.Entry> { Registration(exe) }, null, new AppDedup.Stats());
                Check(result.Count == 1 && result[0].Path == primary, "安装登记只补信息，不产生裸EXE磁贴");
                Check(ShortcutResolver.Read(result[0].Path).Arguments == "--shortcut", "正式入口参数保留");
                Check(result[0].Version == "2.0" && result[0].Publisher == "LizardByte", "登记元数据补充到正式入口");
                Check(result[0].AliasPaths.SequenceEqual(new[] { exe }), "旧EXE身份作为别名保留");
                string conflictRoot = Path.Combine(temp, "conflict"); var conflictSettings = Settings.Load(conflictRoot);
                conflictSettings.LowValueMarked.Add(exe); conflictSettings.ActiveAppRoles.Add(primary); conflictSettings.Save();
                var registrations = new List<RegistryScanner.Entry> { Registration(exe) };
                var conflicts = LaunchEntries.ConflictedRegistrations(new List<AppItem> { App(primary) }, registrations, conflictRoot);
                Check(conflicts.Count == 1 && registrations.Count == 0, "两处手动角色冲突时登记不被合并");
                TestConflictFiltering(temp, exe, primary);
                var hidden = HiddenApps.Load(conflictRoot); hidden.Hide(primary);
                registrations = new List<RegistryScanner.Entry> { Registration(exe) };
                Check(LaunchEntries.ConflictedRegistrations(new List<AppItem> { App(primary) }, registrations, conflictRoot).Count == 1, "隐藏状态冲突保留待核对，不借另一来源恢复");
                string profile = Path.Combine(temp, "Profile.lnk"), cwd = Path.Combine(temp, "Working.lnk"), minimized = Path.Combine(temp, "Min.lnk"), admin = Path.Combine(temp, "Admin.lnk");
                Link(profile, exe, "--profile Work", temp); Link(cwd, exe, "--shortcut", alternate); Link(minimized, exe, "--shortcut", temp, 7); Link(admin, exe, "--shortcut", temp, 1, true);
                result = AppDedup.Merge(new List<AppItem> { App(primary), App(profile), App(cwd), App(minimized), App(admin) }, new List<RegistryScanner.Entry> { Registration(exe) }, null, new AppDedup.Stats());
                Check(result.Count == 5, "参数、起始位置、窗口方式和提权不同各自保留");
                Check(ShortcutResolver.Read(admin).RunAs && ShortcutResolver.Read(minimized).WindowStyle == 7, "解析真实快捷方式的提权和窗口属性");
                var usage = UsageStore.Load(temp); usage.Record(exe); var catalog = new Catalog(); catalog.Apps = result; catalog.ApplyUsage(usage);
                Check(result.Sum(a => a.Usage) == 1, "别名历史只计一次，不重复分配给所有配置");
                Check(usage.GetRecentDays(new[] { primary, exe, exe }, DateTime.UtcNow.Ticks) == 1, "合并近期天数去重");
                var entry = new LaunchEntries.Entry { Owner = exe, Name = "测试软件", Purpose = "汉化启动", Executable = "\"" + launcher + "\"", Arguments = "--profile Work", Directory = alternate };
                int shortcutsBeforeSave = Directory.GetFiles(temp, "*.lnk").Length;
                entry = LaunchEntries.Save(temp, entry, null);
                Check(LaunchEntries.Load(temp).Count == 1 && entry.Executable == launcher, "外层引号规范化并持久保存独立入口");
                Check(Directory.GetFiles(temp, "*.lnk").Length == shortcutsBeforeSave, "添加面板入口不创建快捷方式");
                catalog = new Catalog(); catalog.Apps.Add(App(primary)); LaunchEntries.Apply(catalog, temp);
                var custom = catalog.Apps.Single(LaunchEntries.IsCustom);
                Check(catalog.Apps.Count == 2 && custom.Path == LaunchEntries.Identity(entry.Id), "独立磁贴使用稳定身份且原入口保留");
                Check(LaunchEntries.Label(custom) == "测试软件 · 汉化启动" && custom.EntryOwner == exe, "用途有标识、分组关联原安装");
                using (var prepared = LaunchEntries.Prepare(custom))
                {
                    Check(prepared.Info.FileName == launcher && prepared.Info.Arguments == "--profile Work" && prepared.Info.WorkingDirectory == alternate, "启动请求准确使用目标、参数和起始位置");
                    Refused(delegate { File.WriteAllBytes(launcher, new byte[] { 9, 9, 9 }); }, "核对后至发送期间阻止目标改写");
                    Refused(delegate { File.Delete(launcher); }, "核对后至发送期间阻止目标替换");
                }
                Refused(delegate { LaunchEntries.Save(temp, new LaunchEntries.Entry { Owner = exe, Name = "重复", Executable = launcher, Arguments = entry.Arguments, Directory = alternate }, null); }, "同目标参数起始位置不重复登记");
                Refused(delegate { LaunchEntries.Save(temp, entry, "stale"); }, "外部版本冲突不覆盖");
                string config = Path.Combine(temp, "config", "launch-entries.json"); var serializer = new JavaScriptSerializer();
                var data = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(config)); data["future"] = 17;
                var records = JsonIO.AsArray(data["entries"]); ((Dictionary<string, object>)records[0])["futureField"] = "保留";
                JsonIO.WriteAtomicStrict(config, serializer.Serialize(data));
                var revised = LaunchEntries.Load(temp)[0]; string oldRevision = revised.Revision; revised.Purpose = "工作配置"; LaunchEntries.Save(temp, revised, oldRevision);
                Check(LaunchEntries.Load(temp)[0].Id == entry.Id && revised.Revision != oldRevision, "编辑不改变身份且更新版本");
                data = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(config));
                Check(Convert.ToInt32(data["future"]) == 17 && Convert.ToString(((Dictionary<string, object>)JsonIO.AsArray(data["entries"])[0])["futureField"]) == "保留", "未知顶层及入口字段保留");
                catalog = new Catalog(); catalog.Apps.Add(App(primary)); LaunchEntries.Apply(catalog, temp); custom = catalog.Apps.Single(LaunchEntries.IsCustom);
                File.WriteAllBytes(launcher, new byte[] { 4, 5, 7 });
                Refused(delegate { LaunchEntries.StartInfo(custom); }, "同大小内容更新拒绝启动，不回退原入口");
                DateTime written = File.GetLastWriteTimeUtc(launcher); byte[] contents = File.ReadAllBytes(launcher); string oldIdentity = LaunchEntries.Fingerprint(launcher);
                File.Move(launcher, launcher + ".old"); File.WriteAllBytes(launcher, contents); File.SetLastWriteTimeUtc(launcher, written);
                Check(LaunchEntries.Fingerprint(launcher) != oldIdentity, "同内容同时间替换仍由Windows文件身份识别");
                var candidates = LaunchEntries.Discover(App(exe));
                Check(candidates.Count == 1 && candidates[0].Executable == launcher && candidates[0].SuggestOnTile && candidates[0].Evidence.Contains("尚未确认"), "汉化候选有依据但未经认证");
                string generic = Path.Combine(temp, "launcher.exe"), unrelatedToken = Path.Combine(temp, "hansome-launcher.exe"), internalTool = Path.Combine(temp, "pycharm-launcher.exe");
                foreach (string path in new[] { generic, unrelatedToken, internalTool }) File.WriteAllBytes(path, new byte[] { 1 });
                candidates = LaunchEntries.Discover(App(exe));
                Check(candidates.Count == 4 && candidates.Count(c => c.SuggestOnTile) == 1, "通用launcher、IDE辅助和非独立hans词不触发主动标识");
                Check(candidates.Single(c => c.Executable == generic).Evidence.Contains("内部辅助"), "不明启动器只保留手动核对并解释可能是辅助程序");
                Check(LaunchEntries.Load(temp).Count == 1, "发现候选不自动保存或运行");
                Refused(delegate { LaunchEntries.Remove(temp, entry.Id, oldRevision); }, "移除前核对修订号，不删已重新编辑的入口");
                LaunchEntries.Remove(temp, LaunchEntries.Load(temp)[0]);
                Check(LaunchEntries.Load(temp).Count == 0 && File.Exists(launcher) && File.Exists(primary), "移除仅删除面板定义，不删EXE或原入口");
                data["version"] = 99; JsonIO.WriteAtomicStrict(config, serializer.Serialize(data));
                Refused(delegate { LaunchEntries.Load(temp); }, "未知配置版本拒绝加载");
                Refused(delegate { LaunchEntries.Save(temp, entry, null); }, "未知版本不被覆盖");
                JsonIO.WriteAtomicStrict(config, "{\"version\":1,\"entries\":\"bad\"}");
                Refused(delegate { LaunchEntries.Load(temp); }, "坏列表类型明确拒绝");
                string blocked = Path.Combine(temp, "blocked"); Directory.CreateDirectory(Path.Combine(blocked, "config", "launch-entries.json"));
                Refused(delegate { LaunchEntries.Save(blocked, entry, null); }, "无法保存时不报告成功");
                var search = SearchRanking.Merge(new List<SearchResult> { new SearchResult { Name = "相同 · 工作配置", Path = "clover-entry:a", Source = "工作配置" }, new SearchResult { Name = "相同 · 工作配置", Path = "clover-entry:b", Source = "工作配置" } }, null, "工作", 10);
                Check(search.Count == 2, "搜索不吞同名用途的不同独立入口");
                string probe = Path.Combine(temp, "probe.exe"); File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), probe);
                using (var prepared = LaunchEntries.Prepare(new AppItem { LaunchExecutable = probe, LaunchArguments = "/d /c exit 0", LaunchDirectory = temp, EntryFingerprint = LaunchEntries.Fingerprint(probe) }))
                using (var process = Process.Start(prepared.Info))
                    Check(process.WaitForExit(5000) && process.ExitCode == 0, "持有身份句柄时真实发送隔离本地进程启动请求");
            }
            catch (Exception ex) { Check(false, "测试异常：" + ex); }
            finally { if (!Path.GetFullPath(temp).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException(); Directory.Delete(temp, true); }
            Console.WriteLine("通过 " + passed + " 项，失败 " + failed + " 项"); return failed == 0 ? 0 : 1;
        }
        static void TestConflictFiltering(string temp, string exe, string primary)
        {
            string root = Path.Combine(temp, "conflict-filtering"), config = Path.Combine(root, "config"); Directory.CreateDirectory(config);
            string shell = AppPaths.FromAumid("TestPackage!App"), missingExe = Path.Combine(temp, "missing.exe"), missingLink = Path.Combine(temp, "Missing.lnk");
            Link(missingLink, missingExe, "", temp);
            var hidden = HiddenApps.Load(root); hidden.Hide(shell); hidden.Hide(missingLink);
            var runtime = new RegistryScanner.Entry { DisplayName = "Microsoft Visual C++ Runtime", Launchable = false, LaunchPath = "" };
            var whitespace = new RegistryScanner.Entry { DisplayName = "Bad whitespace", Launchable = true, LaunchPath = "   " };
            var nullPath = new RegistryScanner.Entry { DisplayName = "Null path", Launchable = false, LaunchPath = null };
            var disabledInventory = Registration(exe); disabledInventory.DisplayName = "Unlaunchable inventory"; disabledInventory.Launchable = false;
            var missing = Registration(missingExe); missing.DisplayName = "Missing target";
            var apps = new List<AppItem> { App(shell), App(missingLink), null, new AppItem { Name = "Missing path", Path = null }, App(primary) };
            var registrations = new List<RegistryScanner.Entry> { runtime, whitespace, nullPath, disabledInventory, missing, null, Registration(exe) };
            var reasons = new Dictionary<RegistryScanner.Entry, string>();
            var conflicts = LaunchEntries.ConflictedRegistrations(apps, registrations, root, reasons);
            Check(conflicts.Count == 0 && reasons.Count == 0, "Shell／失效快捷方式的空目标不匹配无启动路径登记");
            Check(registrations.Count == 7, "无效登记留给普通过滤，不搬到冲突显示分支");
            Check(LaunchEntries.Target(new AppItem { Path = null }) == "", "缺少路径返回未知目标，不抛异常");
            Check(!LaunchEntries.IsLaunchableRegistration(runtime) && !LaunchEntries.IsLaunchableRegistration(whitespace)
                && !LaunchEntries.IsLaunchableRegistration(nullPath) && !LaunchEntries.IsLaunchableRegistration(disabledInventory)
                && !LaunchEntries.IsLaunchableRegistration(missing) && !LaunchEntries.IsLaunchableRegistration(null), "冲突显示拒绝空白／null／失效／不可启动登记");
            Check(LaunchEntries.IsLaunchableRegistration(Registration(exe)), "现有有效EXE登记仍可参与核对");

            hidden.Hide(primary);
            registrations = new List<RegistryScanner.Entry> { runtime, Registration(exe) }; reasons.Clear();
            conflicts = LaunchEntries.ConflictedRegistrations(apps, registrations, root, reasons);
            Check(conflicts.Count == 1 && registrations.Count == 1 && ReferenceEquals(registrations[0], runtime), "仅真实同目标隐藏冲突被提取");
            Check(reasons[conflicts[0]] == "隐藏设置不同", "真实隐藏冲突明确具体原因");

            var serializer = new JavaScriptSerializer();
            JsonIO.WriteAtomicStrict(Path.Combine(config, "apps.json"), serializer.Serialize(new Dictionary<string, object> {
                { "apps", new object[] { new Dictionary<string, object> { { "name", "Sunshine" }, { "path", primary } },
                    new Dictionary<string, object> { { "name", "Shell test" }, { "path", shell } } } } }));
            JsonIO.WriteAtomicStrict(Path.Combine(config, "registry-apps.json"), serializer.Serialize(new Dictionary<string, object> {
                { "apps", new object[] { new Dictionary<string, object> { { "name", "Microsoft Visual C++ Runtime" }, { "launchable", false }, { "launchPath", "" } },
                    new Dictionary<string, object> { { "name", "Sunshine" }, { "launchable", true }, { "launchPath", exe }, { "version", "2.0" } } } } }));
            var catalog = Catalog.Load(root);
            Check(catalog.Apps.All(a => !string.IsNullOrWhiteSpace(a.Path) && !a.Name.Contains("Visual C++")), "完整目录加载不把运行库或空路径显示成磁贴");
            var actualConflict = catalog.Apps.Find(a => a.Path == primary);
            Check(actualConflict != null && actualConflict.Name == "Sunshine" && actualConflict.ReviewNotice.Contains("隐藏设置不同")
                && !catalog.Apps.Any(a => a.Path == exe || a.Name.Contains("设置不同")),
                "真实冲突附在正式入口详情，不制造额外可启动磁贴");
            Check(catalog.Apps.Find(a => a.Path == primary).Hidden && HiddenApps.Load(root).IsHidden(primary), "修复不改写用户隐藏设置");

            hidden.Show(primary); hidden.Show(missingLink); hidden.Show(shell);
            string classification = Path.Combine(config, "app-classification.json"), bytes = "{\"roles\":\"unsupported\"}";
            File.WriteAllText(classification, bytes);
            string unrelatedExe = Path.Combine(temp, "unrelated.exe"); File.WriteAllBytes(unrelatedExe, new byte[] { 1 });
            var unrelated = Registration(unrelatedExe); unrelated.DisplayName = "Unrelated";
            registrations = new List<RegistryScanner.Entry> { runtime, Registration(exe), unrelated }; reasons.Clear();
            conflicts = LaunchEntries.ConflictedRegistrations(apps, registrations, root, reasons);
            Check(conflicts.Count == 1 && reasons[conflicts[0]] == "分类配置需核对", "分类读取异常仅暂缓真实同目标合并，不冒充全部设置冲突");
            Check(registrations.Count == 2 && registrations.Contains(runtime) && registrations.Contains(unrelated), "异常配置不移出运行库和无关登记");
            Check(File.ReadAllText(classification) == bytes, "核对异常不覆盖原分类配置");
            File.WriteAllText(classification, "{"); File.WriteAllText(classification + ".bak", "{");
            registrations = new List<RegistryScanner.Entry> { runtime, Registration(exe), unrelated };
            Check(LaunchEntries.ConflictedRegistrations(apps, registrations, root).Count == 1 && registrations.Contains(runtime), "主文件与备份损坏也不把空身份变成冲突");
            File.WriteAllText(classification + ".bak", "{\"roles\":{}}");
            registrations = new List<RegistryScanner.Entry> { runtime, Registration(exe), unrelated };
            Check(LaunchEntries.ConflictedRegistrations(apps, registrations, root).Count == 1 && registrations.Contains(unrelated), "使用备份仅标记受影响的有效同目标登记");
            File.WriteAllText(classification, "{\"roles\":{}}");
            catalog = Catalog.Load(root);
            Check(catalog.Apps.Count(a => a.Name == "Sunshine") == 1 && !catalog.Apps.Any(a => a.Path == exe || a.Name.Contains("设置冲突")), "设置无冲突时恢复正式入口合并，不遗留错误冲突磁贴");
            Check(ShortcutResolver.Read(catalog.Apps.Single(a => a.Path == primary).Path).Arguments == "--shortcut", "恢复合并仍保留正式快捷方式参数");
            Check(AppDedup.Merge(null, new List<RegistryScanner.Entry> { whitespace }, null, new AppDedup.Stats()).Count == 0,
                "普通去重也过滤空白启动路径");
        }
    }
}
