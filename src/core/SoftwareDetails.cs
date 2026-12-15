using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Confidence = Clover.SoftwareInventory.Confidence;
using Instance = Clover.SoftwareInventory.Instance;
using Location = Clover.SoftwareInventory.Location;
using Purpose = Clover.SoftwareInventory.Purpose;

namespace Clover
{
    // Documented locations are clues about an instance's files, never a record of a write.
    static partial class SoftwareDetails
    {
        internal sealed class UserPaths
        {
            internal string Roaming, Local, Profile, Common, PipConfig, PipCache, PythonUserBase, PipNoCache, PythonNoUserSite;
            internal Func<string, string> DockerWslDisk;
            internal static UserPaths Current()
            {
                return new UserPaths
                {
                    Roaming = SoftwareInventory.LocalPath(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)),
                    Local = SoftwareInventory.LocalPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
                    Profile = SoftwareInventory.LocalPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
                    Common = SoftwareInventory.LocalPath(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)),
                    PipConfig = Environment.GetEnvironmentVariable("PIP_CONFIG_FILE"),
                    PipCache = Environment.GetEnvironmentVariable("PIP_CACHE_DIR"),
                    PipNoCache = Environment.GetEnvironmentVariable("PIP_NO_CACHE_DIR"),
                    PythonUserBase = Environment.GetEnvironmentVariable("PYTHONUSERBASE"),
                    PythonNoUserSite = Environment.GetEnvironmentVariable("PYTHONNOUSERSITE"),
                    DockerWslDisk = ReadDockerWslDisk,
                };
            }
        }

        internal static void AddKnownLocations(List<Instance> rows)
        {
            var user = UserPaths.Current();
            foreach (var row in rows) AddInstallerLocations(row);
            foreach (var row in rows.Where(i => !i.IsComponent))
            {
                AddTerminalLocations(row, user);
                AddStorePackageLocations(row, rows, user);
                var executables = row.Locations.Where(p => p.Purpose == Purpose.Program && p.Status == Confidence.Confirmed && !p.Directory)
                    .Select(p => p.Path).ToList();
                // MSI may publish an install directory without an executable. Only try these exact names
                // inside an installation directory that is uniquely attributable to this entry.
                if (row.Registration != null && !string.IsNullOrEmpty(row.OwnerDirectory) &&
                    !rows.Any(other => other != row && Overlap(other.OwnerDirectory, row.OwnerDirectory)))
                    foreach (string name in new[] { "Code.exe", "Code - Insiders.exe", "python.exe", "chrome.exe", "msedge.exe", "Docker Desktop.exe" })
                        executables.Add(Path.Combine(row.OwnerDirectory, name));
                foreach (string exe in executables.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(exe);
                    bool chrome = SoftwareInventory.Equal(name, "chrome.exe"), edge = SoftwareInventory.Equal(name, "msedge.exe");
                    if (!chrome && !edge && !SoftwareInventory.Equal(name, "python.exe") && !SoftwareInventory.Equal(name, "Code.exe")
                        && !SoftwareInventory.Equal(name, "Code - Insiders.exe") && !DesktopApplications.Contains(name)) continue;
                    if (rows.Any(other => other != row && (other.Targets.Contains(exe) || Under(exe, other.OwnerDirectory)))) continue;
                    var identity = ReadIdentity(exe);
                    if (identity == null) continue;
                    try
                    {
                        if (chrome || edge)
                        {
                            string root = DedicatedInstallRoot(exe, identity);
                            if (root.Length == 0) continue;
                            AddProgramRoot(row, rows, exe, root);
                            AddBrowserLocations(row, user, chrome ? @"Google\Chrome" : @"Microsoft\Edge");
                        }
                        else if (SoftwareInventory.Equal(name, "python.exe"))
                        {
                            if (!SoftwareInventory.Equal(identity.CompanyName, "Python Software Foundation") || !SoftwareInventory.Equal(identity.ProductName, "Python")
                                || !SoftwareInventory.Equal(identity.OriginalFilename, "python.exe") || identity.FileMajorPart < 3) continue;
                            bool interpreter = row.Targets.Contains(exe) || Under(exe, row.OwnerDirectory);
                            if (!interpreter) continue;
                            SoftwareInventory.AddLocation(row, Purpose.Program, exe, false, "Python 解释器", "安装位置和可执行文件的版本信息相符", entryTarget: true);
                            AddPythonLocations(row, user, exe, identity.FileMajorPart, identity.FileMinorPart);
                        }
                        else if (SoftwareInventory.Equal(name, "Code.exe") || SoftwareInventory.Equal(name, "Code - Insiders.exe"))
                        {
                            bool insiders = SoftwareInventory.Equal(name, "Code - Insiders.exe");
                            if (!SoftwareInventory.Equal(identity.CompanyName, "Microsoft Corporation")
                                || !(SoftwareInventory.Equal(identity.OriginalFilename, name) || SoftwareInventory.Equal(identity.OriginalFilename, "electron.exe"))
                                || !SoftwareInventory.Equal(identity.ProductName, insiders ? "Visual Studio Code - Insiders" : "Visual Studio Code")) continue;
                            SoftwareInventory.AddLocation(row, Purpose.Program, exe, false, "VS Code 程序文件", "可执行文件的产品与版本信息", entryTarget: true);
                            AddCodeLocations(row, user, exe, insiders);
                        }
                        else AddDesktopLocations(row, rows, user, exe, identity);
                    }
                    catch (Exception ex) { if (!SoftwareStorage.FileReadError(ex)) throw; }
                }
                AddGenericDesktopLocations(row, rows, user, executables);
            }
        }

        static void AddInstallerLocations(Instance row)
        {
            foreach (var registration in row.Registrations)
            {
                string cached = SoftwareInventory.LocalPath(registration.LocalPackage);
                if (registration.Msi && cached.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
                    SoftwareInventory.AddLocation(row, Purpose.Installer, cached, false, "Windows Installer 缓存",
                        "该 MSI 产品登记的 LocalPackage", knownRule: true);
                string source = SoftwareInventory.LocalPath(registration.InstallSource);
                string name = registration.PackageFileName;
                if (source.Length == 0) continue;
                if (!string.IsNullOrEmpty(name) && name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)
                    && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
                {
                    string package = Path.Combine(source, name);
                    var packageStatus = SoftwareInventory.Probe(package, false);
                    SoftwareInventory.AddLocation(row, Purpose.Installer, package, false, "登记的安装包",
                        "安装来源与登记的包文件名；未核对其中的产品或版本", packageStatus == Confidence.Restricted ? packageStatus : Confidence.Pending,
                        knownRule: true, presentUnverified: packageStatus == Confidence.Confirmed);
                }
                var status = SoftwareInventory.Probe(source, true);
                SoftwareInventory.AddLocation(row, Purpose.Installer, source, true, "登记的安装来源目录",
                    "Windows 安装记录的 InstallSource；整个目录不归这个软件所有", status == Confidence.Restricted ? status : Confidence.Pending,
                    knownRule: true, presentUnverified: status == Confidence.Confirmed, noFilePreview: true);
            }
        }

        static bool Under(string path, string root)
        { return !string.IsNullOrEmpty(root) && path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase); }

        static bool Overlap(string a, string b)
        { return !string.IsNullOrEmpty(a) && (SoftwareInventory.Equal(a, b) || Under(a, b) || Under(b, a)); }

        static string Join(string root, string part) { return string.IsNullOrEmpty(root) ? "" : Path.Combine(root, part); }

        static void Found(Instance row, Purpose purpose, string root, string name, bool directory, string use, string evidence,
            string shared = null, bool confirmed = false, bool retainUnavailable = false)
        {
            string path = SoftwareInventory.LocalPath(Join(root, name));
            if (path.Length == 0) return;
            var status = SoftwareInventory.Probe(path, directory);
            if (status == Confidence.Pending && !retainUnavailable) return;
            SoftwareInventory.AddLocation(row, purpose, path, directory, use, evidence, status == Confidence.Confirmed && !confirmed ? Confidence.Pending : status,
                knownRule: true, sharedScope: shared, presentUnverified: status == Confidence.Confirmed && !confirmed,
                retainUnavailable: retainUnavailable);
        }

        // Matching the official executable is done by AddKnownLocations; these rules only probe the documented paths.
        internal static void AddCodeLocations(Instance row, UserPaths user, string exe, bool insiders)
        {
            string portable = Join(Path.GetDirectoryName(exe), "data");
            var portableStatus = row.Registrations.Count == 0 ? SoftwareInventory.Probe(portable, true) : Confidence.Pending;
            bool local = portableStatus != Confidence.Pending;
            string data = local ? Join(portable, "user-data") : Join(user.Roaming, insiders ? "Code - Insiders" : "Code");
            string ext = local ? Join(portable, "extensions") : Join(user.Profile, insiders ? @".vscode-insiders\extensions" : @".vscode\extensions");
            string evidence = local ? "VS Code 便携模式的标准位置；当前运行未核实"
                : "VS Code 的当前账户默认位置；启动参数或环境变量可能另行指定";
            string shared = local ? null : "当前账户中的同渠道安装可能共用。";
            string extensionEvidence = evidence;
            data = KnownFolder(data, ref evidence);
            ext = KnownFolder(ext, ref extensionEvidence);
            if (portableStatus == Confidence.Restricted)
                SoftwareInventory.AddLocation(row, Purpose.Data, portable, true, "VS Code 便携数据目录", "VS Code 便携模式规则", portableStatus);
            Found(row, Purpose.Data, data, "", true, "VS Code 用户数据目录", evidence, shared);
            Found(row, Purpose.Data, data, "User\\workspaceStorage", true, "工作区状态", evidence, shared);
            Found(row, Purpose.Data, data, "User\\globalStorage", true, "扩展与全局状态", evidence, shared);
            Found(row, Purpose.Data, data, "User\\History", true, "本地文件历史", evidence, shared);
            Found(row, Purpose.Data, data, "User\\snippets", true, "用户代码片段", evidence, shared);
            Found(row, Purpose.Data, ext, "", true, "用户扩展目录", extensionEvidence, shared);
            Found(row, Purpose.Configuration, data, "User\\settings.json", false, "用户设置", evidence, shared);
            Found(row, Purpose.Configuration, data, "User\\keybindings.json", false, "键盘快捷方式", evidence, shared);
            Found(row, Purpose.Configuration, data, "User\\profiles", true, "用户配置文件", evidence, shared);
            foreach (string folder in new[] { "Cache", "Code Cache", "GPUCache", "CachedExtensionVSIXs" })
                Found(row, Purpose.Cache, data, folder, true, folder, evidence, shared);
            Found(row, Purpose.Logs, data, "logs", true, "VS Code 运行日志", evidence, shared);
        }

        internal static void AddPythonLocations(Instance row, UserPaths user, string exe, int major, int minor)
        {
            string home = Path.GetDirectoryName(exe);
            string version = "Python" + major + minor;
            Found(row, Purpose.Data, home, @"Lib\site-packages", true, "此安装下的第三方包", "由核对过的解释器位置及 Windows 安装布局发现",
                confirmed: true);
            if (string.IsNullOrEmpty(user.PythonUserBase) && string.IsNullOrEmpty(user.PythonNoUserSite))
                Found(row, Purpose.Data, user.Roaming, @"Python\" + version + @"\site-packages", true, "当前用户的 Python 包",
                    "由解释器的大版本和小版本查找的 Windows 默认用户包目录；虚拟环境和自定义目录可能不同",
                    "同一账户下相同大版本和小版本的 Python 安装可能共用。");

            if (SoftwareInventory.Probe(Join(home, @"Lib\site-packages\pip\__main__.py"), false) != Confidence.Confirmed) return;
            const string shared = "当前账户内多个带 pip 的 Python 安装可能共用。";
            Found(row, Purpose.Configuration, user.Common, @"pip\pip.ini", false, "pip 机器级配置",
                "pip 在 Windows 上的默认机器级配置文件；实际加载情况待核实",
                "此位置可能由其他账户和 Python 环境共用。");
            Found(row, Purpose.Configuration, user.Roaming, @"pip\pip.ini", false, "pip 用户配置",
                "pip 在 Windows 上的默认用户配置文件；其他级别的文件或环境变量可能覆盖", shared);
            Found(row, Purpose.Configuration, user.Profile, @"pip\pip.ini", false, "pip 旧版用户配置位置",
                "pip 在 Windows 上兼容的旧用户配置位置；是否加载待核实", shared);
            Found(row, Purpose.Configuration, home, "pip.ini", false, "此解释器环境的 pip 配置",
                "解释器目录下的 pip 配置候选；优先级和实际加载情况待核实");
            if (!string.IsNullOrEmpty(user.PipConfig))
                Found(row, Purpose.Configuration, SoftwareInventory.LocalPath(user.PipConfig), "", false, "环境变量指定的 pip 配置",
                    "归位进程可见的 PIP_CONFIG_FILE；解释器启动时的环境可能不同", shared, retainUnavailable: true);
            if (string.IsNullOrEmpty(user.PipNoCache))
            {
                bool custom = !string.IsNullOrEmpty(user.PipCache);
                Found(row, Purpose.Cache, custom ? SoftwareInventory.LocalPath(user.PipCache) : user.Local, custom ? "" : @"pip\Cache", true, "pip 下载缓存",
                    custom ? "归位进程可见的 PIP_CACHE_DIR；解释器启动时的环境可能不同" : "pip 在 Windows 上的默认缓存目录；实际位置可能另行配置",
                    custom ? shared + "自定义位置可能也有其他文件。" : shared, retainUnavailable: custom);
            }
        }

        internal static void AddBrowserLocations(Instance row, UserPaths user, string vendor)
        {
            string data = Join(user.Local, vendor + @"\User Data");
            string evidence = "浏览器当前账户的标准位置；使用其他配置时可能不同";
            const string shared = "当前账户内的同渠道安装可能共用。";
            data = KnownFolder(data, ref evidence);
            Found(row, Purpose.Data, data, "", true, "浏览器用户数据", evidence, shared);
            Found(row, Purpose.Configuration, data, "Local State", false, "浏览器配置", evidence, shared);
            Found(row, Purpose.Logs, data, "chrome_debug.log", false, "浏览器诊断日志", evidence, shared);
            if (SoftwareInventory.Probe(data, true) != Confidence.Confirmed || FileOps.CheckPathSafety(data) != FileOps.PathSafety.Safe) return;
            try
            {
                foreach (string profile in Directory.EnumerateDirectories(data).Take(128))
                {
                    string name = Path.GetFileName(profile);
                    int number;
                    if (!SoftwareInventory.Equal(name, "Default") && !(name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(name.Substring(8), out number))) continue;
                    if ((File.GetAttributes(profile) & FileAttributes.ReparsePoint) != 0) continue;
                    Found(row, Purpose.Configuration, profile, "Preferences", false, "浏览器个人资料配置", evidence, shared);
                    foreach (string cache in new[] { "Cache", "Code Cache", "GPUCache" })
                        Found(row, Purpose.Cache, profile, cache, true, name + " · " + cache, evidence, shared);
                }
            }
            catch (Exception ex) { if (!SoftwareStorage.FileReadError(ex)) throw; }
        }

        internal static void AddTerminalLocations(Instance row, UserPaths user)
        {
            if (!SoftwareInventory.Equal(row.Family, "Microsoft.WindowsTerminal_8wekyb3d8bbwe") && !SoftwareInventory.Equal(row.Family, "Microsoft.WindowsTerminalPreview_8wekyb3d8bbwe")) return;
            Found(row, Purpose.Configuration, user.Local, Path.Combine("Packages", row.Family, "LocalState", "settings.json"), false,
                "Windows Terminal 设置", "Windows Terminal 包族及其标准配置文件位置",
                "当前账户下的同包族版本可能共用。", confirmed: true);
        }

        internal const int PreviewLimit = 32;
        internal sealed class Preview
        {
            internal readonly List<FileItem> Items = new List<FileItem>();
            internal bool Limited;
            internal string Notice;
        }

        internal sealed class FileItem
        {
            internal string Path;
            internal bool Directory, Link;
            internal long Size = -1;
            internal DateTime Modified;
        }

        internal static Preview ReadFiles(string directory)
        {
            var result = new Preview();
            directory = SoftwareInventory.LocalPath(directory);
            if (directory.Length <= 3) { result.Notice = "没有可预览的软件目录。"; return result; }
            try
            {
                if (new DriveInfo(Path.GetPathRoot(directory)).DriveType == DriveType.Network)
                { result.Notice = "网络驱动器不在目录预览范围内。"; return result; }
                for (string part = directory; !string.IsNullOrEmpty(part); part = Path.GetDirectoryName(part))
                    if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    { result.Notice = "此路径含链接或重解析点，请在资源管理器中核对实际位置。"; return result; }
                foreach (string path in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (result.Items.Count == PreviewLimit) { result.Limited = true; break; }
                    FileAttributes attr = File.GetAttributes(path);
                    bool isDir = (attr & FileAttributes.Directory) != 0;
                    bool isLink = (attr & FileAttributes.ReparsePoint) != 0;
                    long size = -1;
                    DateTime modified = DateTime.MinValue;
                    try
                    {
                        if (isDir) modified = Directory.GetLastWriteTime(path);
                        else
                        {
                            FileInfo fi = new FileInfo(path);
                            modified = fi.LastWriteTime;
                            if (!isLink) size = fi.Length;
                        }
                    }
                    catch { }
                    result.Items.Add(new FileItem { Path = path, Directory = isDir, Link = isLink, Size = size, Modified = modified });
                }
            }
            catch (FileNotFoundException) { result.Notice = "位置或其中的文件在读取时已变化。"; }
            catch (DirectoryNotFoundException) { result.Notice = "位置或其中的目录在读取时已变化。"; }
            catch (IOException) { result.Notice = "目录未能完整读取。"; }
            catch (UnauthorizedAccessException) { result.Notice = "目录读取受限。"; }
            catch (System.Security.SecurityException) { result.Notice = "目录读取受限。"; }
            result.Items.Sort((a, b) => a.Directory == b.Directory ? StringComparer.CurrentCultureIgnoreCase.Compare(a.Path, b.Path) : a.Directory ? -1 : 1);
            return result;
        }
    }
}
