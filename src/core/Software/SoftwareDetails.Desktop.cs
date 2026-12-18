using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Confidence = Clover.SoftwareInventory.Confidence;
using Entry = Clover.SoftwareInventory.Entry;
using Instance = Clover.SoftwareInventory.Instance;
using Purpose = Clover.SoftwareInventory.Purpose;

namespace Clover
{
    static partial class SoftwareDetails
    {
        static readonly HashSet<string> DesktopApplications = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "Docker Desktop.exe", "idea64.exe", "pycharm64.exe", "Everything.exe", "GitHubDesktop.exe", "MySQLWorkbench.exe", "FSViewer.exe", "karing.exe",
            "EXCEL.EXE", "WINWORD.EXE", "POWERPNT.EXE" };

        static FileVersionInfo ReadIdentity(string executable)
        {
            try
            {
                if (SoftwareInventory.Probe(executable, false) == Confidence.Confirmed) return FileVersionInfo.GetVersionInfo(executable);
            }
            catch (Exception ex) { if (!SoftwareStorage.FileReadError(ex)) throw; }
            return null;
        }

        static bool IsProduct(FileVersionInfo info, string product, params string[] publishers)
        { return SoftwareInventory.Equal(info.ProductName, product) && publishers.Any(p => SoftwareInventory.Equal(info.CompanyName, p)); }

        static string DedicatedInstallRoot(string executable, FileVersionInfo info)
        {
            string name = Path.GetFileName(executable), folder = Path.GetDirectoryName(executable);
            if (SoftwareInventory.Equal(name, "chrome.exe") && SoftwareInventory.Equal(info.OriginalFilename, name)
                && IsProduct(info, "Google Chrome", "Google LLC", "Google Inc.")
                && folder.EndsWith(@"\Google\Chrome\Application", StringComparison.OrdinalIgnoreCase)) return folder;
            if (SoftwareInventory.Equal(name, "msedge.exe") && SoftwareInventory.Equal(info.OriginalFilename, name)
                && IsProduct(info, "Microsoft Edge", "Microsoft Corporation")
                && folder.EndsWith(@"\Microsoft\Edge\Application", StringComparison.OrdinalIgnoreCase)) return folder;
            if (SoftwareInventory.Equal(name, "MySQLWorkbench.exe") && SoftwareInventory.Equal(info.OriginalFilename, name)
                && IsProduct(info, "MySQL Workbench", "Oracle Corporation")
                && Regex.IsMatch(Path.GetFileName(folder), @"\AMySQL Workbench(?: \d+\.\d+)(?: CE)?\z", RegexOptions.IgnoreCase)) return folder;
            return "";
        }

        // These registrations omit both InstallLocation and an executable. Require independent OS
        // evidence for the exact executable before connecting a launcher entry to an uninstall identity.
        internal static void LinkSparseRegistrations(List<Instance> rows, Entry[] entries)
        {
            var targets = entries.Where(e => e.Status == Confidence.Confirmed && e.FileEvidence && !e.Hidden && !e.Custom
                && string.IsNullOrEmpty(e.Aumid) && !string.IsNullOrEmpty(e.Target)).Select(e => e.Target)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (string executable in targets)
            {
                string name = Path.GetFileName(executable);
                bool workbench = SoftwareInventory.Equal(name, "MySQLWorkbench.exe");
                if (!workbench && !SoftwareInventory.Equal(name, "chrome.exe") && !SoftwareInventory.Equal(name, "msedge.exe")) continue;
                var info = ReadIdentity(executable);
                if (info == null) continue;
                string root = DedicatedInstallRoot(executable, info);
                if (root.Length == 0 || FileOps.CheckPathSafety(root) != FileOps.PathSafety.Safe
                    || rows.Any(other => other.Targets.Contains(executable) || Under(executable, other.OwnerDirectory))) continue;
                var matches = rows.Where(r => r.Registration != null && r.Registration.Msi && !r.IsComponent
                    && string.IsNullOrEmpty(r.OwnerDirectory) && r.Targets.Count == 0
                    && r.Registrations.All(rec => string.IsNullOrWhiteSpace(rec.Metadata.InstallLocation))
                    && (SoftwareInventory.Equal(r.Name, info.ProductName) || workbench && SoftwareInventory.Equal(r.Name, Path.GetFileName(root)))
                    && SoftwareInventory.Equal(r.Publisher, info.CompanyName) && SoftwareInventory.Equal(r.Version, info.ProductVersion)).ToArray();
                if (matches.Length != 1) continue;
                var row = matches[0];
                if (!(workbench ? SoftwareMsiEvidence.OwnsExecutable(row.Registration, executable)
                    : AppPathMatches(row.Registration, executable))) continue;
                if (AddProgramRoot(row, rows, executable, root))
                    SoftwareInventory.AddLocation(row, Purpose.Program, executable, false, "应用程序文件",
                        workbench ? "Windows Installer 的组件路径" : "Windows 应用路径与安装登记的产品和版本一致", entryTarget: true);
            }
        }

        static bool AppPathMatches(RegistryScanner.Installation registration, string executable)
        {
            // A machine-wide App Paths entry cannot establish ownership of a per-user install.
            bool user = registration.Scope == "当前用户";
            var roamingLocal = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (user != SoftwareStorage.Contains(roamingLocal, executable)) return false;
            try
            {
                var hive = user ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
                var views = Environment.Is64BitOperatingSystem ? new[] { RegistryView.Registry64, RegistryView.Registry32 }
                    : new[] { RegistryView.Registry32 };
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var view in views)
                    using (var key = RegistryKey.OpenBaseKey(hive, view))
                    using (var app = key.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + Path.GetFileName(executable)))
                        if (app != null)
                        {
                            string path = SoftwareInventory.LocalPath(app.GetValue("") as string);
                            if (path.Length != 0) paths.Add(path);
                        }
                return paths.Count == 1 && paths.Contains(executable);
            }
            catch (Exception ex) { if (!SoftwareStorage.FileReadError(ex)) throw; return false; }
        }

        static bool AddProgramRoot(Instance row, List<Instance> rows, string executable, string root)
        {
            if (!string.IsNullOrEmpty(row.OwnerDirectory) || !SoftwareInventory.SpecificDirectory(root)
                || !Under(executable, root) || SoftwareInventory.Probe(root, true) != Confidence.Confirmed
                || FileOps.CheckPathSafety(root) != FileOps.PathSafety.Safe
                || rows.Any(r => r != row && (Overlap(r.OwnerDirectory, root) || r.Targets.Any(target => Under(target, root))))) return false;
            row.OwnerDirectory = root;
            row.Targets.Add(executable);
            SoftwareInventory.AddLocation(row, Purpose.Program, root, true, "应用专用目录", "已核对的程序位置和产品布局");
            return true;
        }

        static void AddDesktopLocations(Instance row, List<Instance> rows, UserPaths user, string executable, FileVersionInfo info)
        {
            string name = Path.GetFileName(executable);
            if (SoftwareInventory.Equal(name, "Docker Desktop.exe") && SoftwareInventory.Equal(info.OriginalFilename, name)
                && (IsProduct(info, "Docker Desktop Launcher", "Docker Inc.") || IsProduct(info, "Docker Desktop", "Docker Inc.")))
                AddDockerLocations(row, user);
            else if ((SoftwareInventory.Equal(name, "idea64.exe") || SoftwareInventory.Equal(name, "pycharm64.exe"))
                && SoftwareInventory.Equal(info.OriginalFilename, name) && SoftwareInventory.Equal(info.CompanyName, "JetBrains s.r.o."))
                AddJetBrainsLocations(row, user, executable, info.ProductName);
            else if (SoftwareInventory.Equal(name, "Everything.exe") && IsProduct(info, "Everything", "voidtools"))
            {
                Found(row, Purpose.Configuration, user.Roaming, @"Everything\Everything.ini", false, "Everything 设置", "Everything 的当前账户设置", confirmed: true);
                Found(row, Purpose.Configuration, row.OwnerDirectory, "Everything.ini", false, "程序目录中的设置", "Everything 支持在程序目录保存设置", confirmed: true);
                Found(row, Purpose.Data, user.Roaming, @"Everything\Run History.csv", false, "搜索和运行历史", "Everything 的当前账户历史文件", confirmed: true);
                Found(row, Purpose.Cache, user.Local, @"Everything\Everything.db", false, "文件索引数据库", "Everything 的当前账户索引", confirmed: true);
                Found(row, Purpose.Cache, row.OwnerDirectory, "Everything.db", false, "程序目录中的索引", "Everything 支持在程序目录保存索引", confirmed: true);
            }
            else if (SoftwareInventory.Equal(name, "GitHubDesktop.exe") && IsProduct(info, "GitHub Desktop", "GitHub, Inc."))
                AddElectronLocations(row, user, "GitHub Desktop");
            else if (SoftwareInventory.Equal(name, "MySQLWorkbench.exe") && IsProduct(info, "MySQL Workbench", "Oracle Corporation"))
            {
                string root = DedicatedInstallRoot(executable, info);
                if (root.Length != 0) AddProgramRoot(row, rows, executable, root);
                const string evidence = "MySQL Workbench 的当前账户目录";
                string data = Join(user.Roaming, @"MySQL\Workbench");
                Found(row, Purpose.Data, data, "", true, "Workbench 用户资料", evidence, confirmed: true);
                Found(row, Purpose.Configuration, data, "connections.xml", false, "数据库连接配置", evidence, confirmed: true);
                Found(row, Purpose.Configuration, data, "wb_options.xml", false, "Workbench 设置", evidence, confirmed: true);
                Found(row, Purpose.Cache, data, "cache", true, "Workbench 缓存", evidence, confirmed: true);
                Found(row, Purpose.Logs, data, "log", true, "Workbench 日志", evidence, confirmed: true);
            }
            else if (SoftwareInventory.Equal(name, "FSViewer.exe") && IsProduct(info, "FastStone Image Viewer", "FastStone Corporation"))
            {
                string data = Join(user.Local, @"FastStone\FSIV");
                const string evidence = "FastStone Image Viewer 的当前账户目录";
                Found(row, Purpose.Data, data, "", true, "FastStone 用户资料", evidence, confirmed: true);
                Found(row, Purpose.Configuration, data, "FSSettings.db", false, "FastStone 设置", evidence, confirmed: true);
            }
            else if (SoftwareInventory.Equal(name, "karing.exe") && IsProduct(info, "karing", "karing", "Supernova Nebula LLC"))
            {
                string data = Join(user.Roaming, @"karing\karing");
                const string evidence = "Karing 的当前账户目录";
                Found(row, Purpose.Data, data, "", true, "Karing 用户资料与备份", evidence, confirmed: true);
                foreach (string file in new[] { "karing_setting.json", "karing_routing_group.json" })
                    Found(row, Purpose.Configuration, data, file, false, "Karing 设置", evidence, confirmed: true);
                foreach (string folder in new[] { "cache", "webviewCache" })
                    Found(row, Purpose.Cache, data, folder, true, folder == "cache" ? "Karing 缓存" : "网页缓存", evidence, confirmed: true);
                foreach (string file in new[] { "app.log", "service_core.log", "service_error.log" })
                    Found(row, Purpose.Logs, data, file, false, "Karing 日志", evidence, confirmed: true);
            }
            else if (SoftwareInventory.Equal(name, "EXCEL.EXE") && SoftwareInventory.Equal(info.OriginalFilename, name)
                && IsProduct(info, "Microsoft Office", "Microsoft Corporation"))
            {
                const string evidence = "Excel 的当前账户目录";
                string data = Join(user.Roaming, @"Microsoft\Excel");
                Found(row, Purpose.Data, data, "", true, "Excel 模板和用户设置", evidence, confirmed: true);
                Found(row, Purpose.Configuration, data, "Excel15.xlb", false, "工具栏设置", evidence, confirmed: true);
            }
            else if (SoftwareInventory.Equal(name, "WINWORD.EXE") && SoftwareInventory.Equal(info.OriginalFilename, name)
                && IsProduct(info, "Microsoft Office", "Microsoft Corporation"))
            {
                Found(row, Purpose.Data, user.Roaming, @"Microsoft\Word", true, "Word 用户资料与自动恢复", "Word 的当前账户目录", confirmed: true);
                Found(row, Purpose.Data, user.Roaming, @"Microsoft\Templates\Normal.dotm", false, "Word 默认模板", "Word 的默认模板位置", confirmed: true);
            }
            else if (SoftwareInventory.Equal(name, "POWERPNT.EXE") && SoftwareInventory.Equal(info.OriginalFilename, name)
                && IsProduct(info, "Microsoft Office", "Microsoft Corporation"))
                Found(row, Purpose.Data, user.Roaming, @"Microsoft\PowerPoint", true, "PowerPoint 用户资料与自动恢复", "PowerPoint 的当前账户目录", confirmed: true);
        }

        static void AddElectronLocations(Instance row, UserPaths user, string product)
        {
            string root = Join(user.Roaming, product);
            string evidence = product + " 的当前账户界面资料目录";
            Found(row, Purpose.Data, root, "", true, "应用界面资料", evidence, confirmed: true);
            foreach (string file in new[] { "Preferences", "Local State", "window-state.json" })
                Found(row, Purpose.Configuration, root, file, false, "界面设置", evidence, confirmed: true);
            foreach (string cache in new[] { "Cache", "Code Cache", "GPUCache" })
                Found(row, Purpose.Cache, root, cache, true, cache == "Cache" ? "网页缓存" : cache == "Code Cache" ? "脚本缓存" : "图形缓存",
                    evidence, confirmed: true);
            Found(row, Purpose.Logs, root, "logs", true, "应用日志", evidence, confirmed: true);
        }

        internal static void AddDockerLocations(Instance row, UserPaths user)
        {
            string roaming = Join(user.Roaming, "Docker"), local = Join(user.Local, "Docker");
            const string settings = "settings-store.json", legacy = "settings.json";
            const string evidence = "Docker Desktop 的当前账户目录";
            bool modern = SoftwareInventory.Probe(Join(roaming, settings), false) != Confidence.Pending;
            string config = modern ? settings : legacy;
            Found(row, Purpose.Configuration, roaming, config, false, "Docker Desktop 设置", evidence, confirmed: true);
            foreach (string file in new[] { "config.json", "daemon.json", "windows-daemon.json" })
                Found(row, Purpose.Configuration, user.Profile, Path.Combine(".docker", file), false, "Docker 客户端与引擎设置",
                    "当前账户的 Docker 客户端目录，也可能供其他 Docker 环境使用", confirmed: true);
            Found(row, Purpose.Data, roaming, "extensions", true, "Docker Desktop 扩展", evidence, confirmed: true);
            Found(row, Purpose.Logs, local, "log", true, "Docker Desktop 日志", evidence, confirmed: true);
            AddElectronLocations(row, user, "Docker Desktop");

            var preferences = ReadSmallJson(Join(roaming, config));
            string custom = TextProperty(preferences, "CustomWslDistroDir");
            // If a custom location is set, a disk left at the default path may belong to an old instance.
            if (!string.IsNullOrWhiteSpace(custom) || preferences != null || SoftwareInventory.Probe(Join(roaming, config), false) == Confidence.Pending)
            {
                bool configured = !string.IsNullOrWhiteSpace(custom);
                string root = configured ? ExtendedLocalPath(custom) : Join(local, "wsl");
                string source = configured ? "Docker Desktop 设置中的磁盘位置" : "Docker Desktop 的默认磁盘目录";
                if (root.Length > 3)
                {
                    bool foundDisk = false;
                    foreach (string part in new[] { @"disk\docker_data.vhdx", "docker_data.vhdx", @"data\docker_data.vhdx" })
                    {
                        var status = SoftwareInventory.Probe(Join(root, part), false);
                        if (status == Confidence.Pending) continue;
                        if (configured && status == Confidence.Restricted) continue;
                        SoftwareInventory.AddLocation(row, Purpose.Data, Join(root, part), false, "镜像、容器和数据卷", source, status, knownRule: true);
                        foundDisk = true;
                        break;
                    }
                    if (configured && !foundDisk)
                        SoftwareInventory.AddLocation(row, Purpose.Data, root, true, "设置中的 Docker 数据目录", source,
                            Confidence.Pending, knownRule: true, retainUnavailable: true);
                }
            }
            if (user.DockerWslDisk == null) return;
            Found(row, Purpose.Data, user.DockerWslDisk("docker-desktop"), "", false, "Docker 的 WSL 系统盘",
                "当前用户的 Docker WSL 发行版登记", confirmed: true, retainUnavailable: true);
            Found(row, Purpose.Data, user.DockerWslDisk("docker-desktop-data"), "", false, "旧版 Docker 数据盘",
                "当前用户的 Docker 数据发行版登记", confirmed: true, retainUnavailable: true);
        }

        static string ReadDockerWslDisk(string distribution)
        {
            try
            {
                using (var root = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss"))
                {
                    if (root == null) return "";
                    foreach (string name in root.GetSubKeyNames())
                        using (var key = root.OpenSubKey(name))
                        {
                            if (key == null || !SoftwareInventory.Equal(key.GetValue("DistributionName") as string, distribution)) continue;
                            string disk = key.GetValue("VhdFileName") as string ?? "ext4.vhdx";
                            string path = ExtendedLocalPath(key.GetValue("BasePath") as string);
                            if (path.Length > 3 && disk.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && disk.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase))
                                return Path.Combine(path, disk);
                        }
                }
            }
            catch (Exception ex) { if (!SoftwareStorage.FileReadError(ex)) throw; }
            return "";
        }

        static void AddJetBrainsLocations(Instance row, UserPaths user, string executable, string product)
        {
            string installed = Path.GetDirectoryName(Path.GetDirectoryName(executable));
            var metadata = ReadSmallJson(Join(installed, "product-info.json"));
            string directory = TextProperty(metadata, "dataDirectoryName"), code = TextProperty(metadata, "productCode");
            string prefix = code == "IU" ? "IntelliJIdea" : code == "IC" ? "IdeaIC" : code == "PY" ? "PyCharm" : code == "PC" ? "PyCharmCE" : "";
            if (prefix.Length == 0 || !Regex.IsMatch(directory, @"\A" + prefix + @"20\d\d\.\d+(?:-EAP)?\z", RegexOptions.IgnoreCase)
                || !(product.StartsWith("IntelliJ IDEA", StringComparison.OrdinalIgnoreCase) && (code == "IU" || code == "IC")
                    || product.StartsWith("PyCharm", StringComparison.OrdinalIgnoreCase) && (code == "PY" || code == "PC"))) return;
            string configEvidence = "与安装版本对应的 JetBrains 用户目录", systemEvidence = configEvidence;
            string config = KnownFolder(Join(user.Roaming, Path.Combine("JetBrains", directory)), ref configEvidence);
            string system = KnownFolder(Join(user.Local, Path.Combine("JetBrains", directory)), ref systemEvidence);
            Found(row, Purpose.Configuration, config, "options", true, "IDE 设置", configEvidence, confirmed: true);
            Found(row, Purpose.Configuration, config, "idea.properties", false, "IDE 路径设置", configEvidence, confirmed: true);
            Found(row, Purpose.Data, config, "", true, "IDE 配置、插件和用户资料", configEvidence, confirmed: true);
            Found(row, Purpose.Data, system, "LocalHistory", true, "本地历史", systemEvidence, confirmed: true);
            Found(row, Purpose.Data, system, "", true, "IDE 索引和本地数据目录", systemEvidence, confirmed: true);
            foreach (string name in new[] { "caches", "index", "jcef_cache" })
                Found(row, Purpose.Cache, system, name, true, name == "index" ? "项目索引" : "IDE 缓存", systemEvidence, confirmed: true);
            Found(row, Purpose.Logs, system, "log", true, "IDE 日志", systemEvidence, confirmed: true);
        }

        static Dictionary<string, object> ReadSmallJson(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                if (FileOps.CheckPathSafety(path) != FileOps.PathSafety.Safe) return null;
                using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(input))
                {
                    const int limit = 512 * 1024;
                    if (input.Length > limit) return null;
                    var text = new StringBuilder((int)input.Length);
                    var buffer = new char[4096];
                    int read;
                    while ((read = reader.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        if (text.Length + read > limit) return null;
                        text.Append(buffer, 0, read);
                    }
                    return new JavaScriptSerializer { MaxJsonLength = limit, RecursionLimit = 32 }
                        .Deserialize<Dictionary<string, object>>(text.ToString());
                }
            }
            catch (Exception ex) { if (!SoftwareStorage.FileReadError(ex) && !(ex is InvalidOperationException)) throw; return null; }
        }

        static string TextProperty(Dictionary<string, object> data, string name)
        {
            if (data == null) return "";
            return data.Where(pair => SoftwareInventory.Equal(pair.Key, name)).Select(pair => pair.Value as string).FirstOrDefault() ?? "";
        }

        static string ExtendedLocalPath(string path)
        { return SoftwareInventory.LocalPath(path != null && path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path.Substring(4) : path); }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);

        // Only resolve a known location for display and measurement. The file operation guard still rejects links.
        internal static string KnownFolder(string path, ref string evidence)
        {
            if (string.IsNullOrEmpty(path) || FileOps.CheckPathSafety(path) != FileOps.PathSafety.ReparsePoint) return path;
            try
            {
                if (new DriveInfo(Path.GetPathRoot(path)).DriveType != DriveType.Fixed) return path;
                using (var handle = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
                {
                    if (handle.IsInvalid) return path;
                    var output = new StringBuilder(1024);
                    uint size = GetFinalPathNameByHandle(handle, output, (uint)output.Capacity, 0);
                    if (size == 0 || size >= output.Capacity) return path;
                    string actual = ExtendedLocalPath(output.ToString());
                    if (actual.Length <= 3 || !SoftwareInventory.Equal(Path.GetFileName(path), Path.GetFileName(actual))
                        || new DriveInfo(Path.GetPathRoot(actual)).DriveType != DriveType.Fixed || FileOps.IsProtected(actual)
                        || FileOps.CheckPathSafety(actual) != FileOps.PathSafety.Safe || SoftwareInventory.Probe(actual, true) != Confidence.Confirmed) return path;
                    evidence += "；实际目录由 " + path + " 指向";
                    return actual;
                }
            }
            catch (Exception ex) { if (!SoftwareStorage.FileReadError(ex)) throw; return path; }
        }
    }
}
