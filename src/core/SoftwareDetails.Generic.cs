using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Confidence = Clover.SoftwareInventory.Confidence;
using Instance = Clover.SoftwareInventory.Instance;
using Purpose = Clover.SoftwareInventory.Purpose;

namespace Clover
{
    static partial class SoftwareDetails
    {
        static readonly HashSet<string> GenericFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "app", "apps", "application", "applications", "bin", "client", "common", "config", "core",
            "data", "desktop", "dist", "driver", "drivers", "editor", "electron", "engine", "file", "files",
            "game", "games", "helper", "host", "install", "installer", "launcher", "lib", "local",
            "main", "manager", "media", "microsoft", "player", "plugin", "plugins", "portable",
            "program", "programs", "runtime", "server", "service", "settings", "setup", "shared",
            "shell", "software", "start", "studio", "system", "temp", "test", "tool", "tools",
            "update", "updater", "user", "utils", "viewer", "windows", "work"
        };

        /// <summary>
        /// 为任意微软商店 / MSIX 打包应用自动补齐操作系统固定的包数据目录：
        /// %LOCALAPPDATA%\Packages\&lt;PackageFamily&gt;\LocalState / RoamingState / LocalCache。
        /// </summary>
        static void AddStorePackageLocations(Instance row, List<Instance> all, UserPaths user)
        {
            if (string.IsNullOrEmpty(row.Family) || string.IsNullOrEmpty(user.Local)) return;
            // Windows Terminal 已有专属精细规则（AddTerminalLocations），不重复展开。
            if (SoftwareInventory.Equal(row.Family, "Microsoft.WindowsTerminal_8wekyb3d8bbwe")
                || SoftwareInventory.Equal(row.Family, "Microsoft.WindowsTerminalPreview_8wekyb3d8bbwe")) return;
            string packageRoot = Path.Combine(user.Local, "Packages", row.Family);
            if (SoftwareInventory.Probe(packageRoot, true) == Confidence.Pending) return;

            bool sharedFamily = all.Count(other => !other.IsComponent && SoftwareInventory.Equal(other.Family, row.Family)) > 1;
            string shared = sharedFamily ? "同一包族的并存版本共用此目录" : null;
            string evidence = "Windows 应用包数据目录（PackageFamilyName）";

            AddIfPresent(row, Purpose.Data, Path.Combine(packageRoot, "LocalState"), "应用本地数据", evidence, shared);
            AddIfPresent(row, Purpose.Configuration, Path.Combine(packageRoot, "RoamingState"), "应用漫游配置", evidence, shared);
            AddIfPresent(row, Purpose.Cache, Path.Combine(packageRoot, "LocalCache"), "应用本地缓存", evidence, shared);
        }

        /// <summary>
        /// 为未命中专属规则的桌面软件补充通用数据 / 配置 / 缓存 / 日志目录发现。
        ///
        /// 防误归属守则：
        ///   1. 跳过通用词与过短名称（&lt; 4 字符）
        ///   2. 跳过软件自身的程序安装目录（如安装到 %LOCALAPPDATA%\Programs\X 或 %LOCALAPPDATA%\X 的软件）
        ///   3. 若目录已被其他实例声明为程序目录或所有权目录，跳过不抢占
        ///   4. 先命中常见桌面软件精确规则，再按软件名 / 产品名安全探测 AppData / LocalAppData / ProgramData
        /// </summary>
        static void AddGenericDesktopLocations(Instance row, List<Instance> all, UserPaths user, List<string> executables)
        {
            if (row == null || row.IsComponent) return;

            // 1. 常见高频桌面软件精确规则（含中文/国产常用软件与主流工具）
            AddPopularDesktopLocations(row, user, executables);

            // 已有专属或常见规则识别出数据/配置目录时，不再做宽泛探测，避免噪音。
            bool hasDataOrConfig = row.Locations.Any(p =>
                p.Purpose == Purpose.Data || p.Purpose == Purpose.Configuration || p.Purpose == Purpose.Cache);
            if (hasDataOrConfig) return;

            // 2. 通用安全探测：从产品名 / 显示名 / 主程序名提取可辨识目录名
            FileVersionInfo identity = null;
            string mainExe = executables.FirstOrDefault(e => !string.IsNullOrEmpty(e));
            if (!string.IsNullOrEmpty(mainExe)) identity = ReadIdentity(mainExe);

            List<string> candidates = BuildCandidateNames(row, mainExe, identity);
            if (candidates.Count == 0) return;

            string publisher = CleanFolderToken(identity != null && !string.IsNullOrWhiteSpace(identity.CompanyName)
                ? identity.CompanyName : row.Publisher);

            string[] roots = new[] { user.Roaming, user.Local, user.Common };
            string[] rootLabels = new[] { "Roaming 应用数据", "Local 应用数据", "ProgramData 共享数据" };

            for (int r = 0; r < roots.Length; r++)
            {
                string root = roots[r];
                if (string.IsNullOrEmpty(root)) continue;

                foreach (string cand in candidates)
                {
                    if (TryAttachGenericRoot(row, all, Path.Combine(root, cand), rootLabels[r]))
                        break;
                    if (!string.IsNullOrEmpty(publisher) && !SoftwareInventory.Equal(publisher, cand)
                        && TryAttachGenericRoot(row, all, Path.Combine(root, publisher, cand), rootLabels[r]))
                        break;
                }
            }
        }

        static void AddPopularDesktopLocations(Instance row, UserPaths user, List<string> executables)
        {
            HashSet<string> exeNames = new HashSet<string>(
                executables.Select(e => Path.GetFileName(e) ?? ""), StringComparer.OrdinalIgnoreCase);

            if (exeNames.Contains("Obsidian.exe"))
            {
                AddElectronBundle(row, Path.Combine(user.Roaming, "obsidian"), "Obsidian 数据目录");
            }
            else if (exeNames.Contains("obs64.exe") || exeNames.Contains("obs32.exe"))
            {
                string obs = Path.Combine(user.Roaming, "obs-studio");
                AddIfPresent(row, Purpose.Configuration, Path.Combine(obs, "basic"), "OBS 场景与配置", "OBS Studio 官方目录规则");
                AddIfPresent(row, Purpose.Logs, Path.Combine(obs, "logs"), "OBS 运行日志", "OBS Studio 官方目录规则");
                AddIfPresent(row, Purpose.Data, obs, "OBS 数据目录", "OBS Studio 官方目录规则");
            }
            else if (exeNames.Contains("WeChat.exe") || exeNames.Contains("Weixin.exe"))
            {
                AddIfPresent(row, Purpose.Data, Path.Combine(user.Roaming, @"Tencent\WeChat"), "微信本地数据", "微信目录规则");
                AddIfPresent(row, Purpose.Data, Path.Combine(user.Roaming, @"Tencent\xwechat"), "微信（新版）数据", "微信目录规则");
            }
            else if (exeNames.Contains("QQ.exe"))
            {
                AddIfPresent(row, Purpose.Data, Path.Combine(user.Roaming, @"Tencent\QQ"), "QQ 本地数据", "QQ 目录规则");
                AddIfPresent(row, Purpose.Data, Path.Combine(user.Roaming, @"Tencent\QQNT"), "QQNT 数据目录", "QQ 目录规则");
            }
            else if (exeNames.Contains("Feishu.exe") || exeNames.Contains("Lark.exe"))
            {
                AddElectronBundle(row, Path.Combine(user.Roaming, "LarkShell"), "飞书数据目录");
                AddIfPresent(row, Purpose.Cache, Path.Combine(user.Local, "Feishu"), "飞书本地缓存", "飞书目录规则");
            }
            else if (exeNames.Contains("steam.exe"))
            {
                if (!string.IsNullOrEmpty(row.OwnerDirectory))
                {
                    AddIfPresent(row, Purpose.Data, Path.Combine(row.OwnerDirectory, "userdata"), "Steam 用户存档与配置", "Steam 目录规则");
                    AddIfPresent(row, Purpose.Logs, Path.Combine(row.OwnerDirectory, "logs"), "Steam 运行日志", "Steam 目录规则");
                    AddIfPresent(row, Purpose.Cache, Path.Combine(row.OwnerDirectory, "appcache"), "Steam 应用缓存", "Steam 目录规则");
                }
                AddIfPresent(row, Purpose.Cache, Path.Combine(user.Local, "Steam"), "Steam 网页与着色器缓存", "Steam 目录规则");
            }
            else if (exeNames.Contains("Cursor.exe"))
            {
                AddElectronBundle(row, Path.Combine(user.Roaming, "Cursor"), "Cursor 用户数据");
                AddIfPresent(row, Purpose.Data, Path.Combine(user.Profile, ".cursor"), "Cursor 扩展与配置", "Cursor 目录规则");
            }
            else if (exeNames.Contains("Antigravity.exe"))
            {
                AddElectronBundle(row, Path.Combine(user.Roaming, "Antigravity"), "Antigravity 用户数据");
                AddIfPresent(row, Purpose.Data, Path.Combine(user.Profile, ".antigravity"), "Antigravity 扩展与配置", "Antigravity 目录规则");
            }
            else if (exeNames.Contains("Notion.exe"))
            {
                AddElectronBundle(row, Path.Combine(user.Roaming, "Notion"), "Notion 用户数据");
            }
            else if (exeNames.Contains("Telegram.exe"))
            {
                AddIfPresent(row, Purpose.Data, Path.Combine(user.Roaming, @"Telegram Desktop\tdata"), "Telegram 本地消息与缓存", "Telegram 目录规则");
            }
            else if (exeNames.Contains("Discord.exe"))
            {
                AddElectronBundle(row, Path.Combine(user.Roaming, "discord"), "Discord 用户数据");
            }
            else if (exeNames.Contains("PotPlayerMini64.exe") || exeNames.Contains("PotPlayerMini.exe"))
            {
                AddIfPresent(row, Purpose.Configuration, Path.Combine(user.Roaming, "PotPlayerMini64"), "PotPlayer 配置目录", "PotPlayer 目录规则");
                AddIfPresent(row, Purpose.Configuration, Path.Combine(user.Roaming, "PotPlayerMini"), "PotPlayer 配置目录", "PotPlayer 目录规则");
            }
            else if (exeNames.Contains("JianyingPro.exe"))
            {
                AddIfPresent(row, Purpose.Data, Path.Combine(user.Local, @"JianyingPro\User Data"), "剪映用户数据与草稿", "剪映目录规则");
            }
            else if (exeNames.Contains("wps.exe") || exeNames.Contains("ksolaunch.exe"))
            {
                AddIfPresent(row, Purpose.Data, Path.Combine(user.Roaming, @"kingsoft\office6"), "WPS 配置与文档缓存", "WPS Office 目录规则");
                AddIfPresent(row, Purpose.Cache, Path.Combine(user.Local, @"kingsoft\WPS Office"), "WPS 本地缓存与更新", "WPS Office 目录规则");
            }
            else if (exeNames.Contains("vmware.exe") || exeNames.Contains("vmplayer.exe"))
            {
                AddIfPresent(row, Purpose.Configuration, Path.Combine(user.Roaming, "VMware"), "VMware 用户配置", "VMware 目录规则");
                AddIfPresent(row, Purpose.Data, Path.Combine(user.Common, "VMware"), "VMware 系统配置与日志", "VMware 目录规则");
            }
            else if (exeNames.Contains("MongoDBCompass.exe"))
            {
                AddElectronBundle(row, Path.Combine(user.Roaming, "MongoDB Compass"), "MongoDB Compass 连接与数据");
            }
            else if (exeNames.Contains("WeType.exe") || exeNames.Contains("WeTypeServer.exe")
                || (!string.IsNullOrEmpty(row.OwnerDirectory) && row.OwnerDirectory.EndsWith(@"\WeType", StringComparison.OrdinalIgnoreCase)))
            {
                AddIfPresent(row, Purpose.Data, Path.Combine(user.Roaming, @"Tencent\WeType"), "微信输入法词库与配置", "微信输入法目录规则");
                AddIfPresent(row, Purpose.Cache, Path.Combine(user.Local, @"Tencent\WeType"), "微信输入法本地缓存", "微信输入法目录规则");
            }
            else if (exeNames.Contains("deno.exe"))
            {
                AddIfPresent(row, Purpose.Cache, Path.Combine(user.Local, "deno"), "Deno 依赖与编译缓存", "Deno 官方缓存目录");
            }
        }

        static void AddElectronBundle(Instance row, string dataDir, string label)
        {
            if (string.IsNullOrEmpty(dataDir) || SoftwareInventory.Probe(dataDir, true) == Confidence.Pending) return;
            AddIfPresent(row, Purpose.Data, dataDir, label, "Electron / Chromium 应用数据目录");
            AddIfPresent(row, Purpose.Cache, Path.Combine(dataDir, "Cache"), "应用缓存", "Electron 缓存子目录");
            AddIfPresent(row, Purpose.Cache, Path.Combine(dataDir, "Code Cache"), "代码缓存", "Electron 缓存子目录");
            AddIfPresent(row, Purpose.Cache, Path.Combine(dataDir, "GPUCache"), "GPU 缓存", "Electron 缓存子目录");
            AddIfPresent(row, Purpose.Logs, Path.Combine(dataDir, "logs"), "运行日志", "Electron 日志子目录");
        }

        static bool TryAttachGenericRoot(Instance row, List<Instance> all, string candidateDir, string sourceLabel)
        {
            string full = SoftwareInventory.LocalPath(candidateDir);
            if (full.Length == 0) return false;
            var status = SoftwareInventory.Probe(full, true);
            if (status == Confidence.Pending) return false;

            // 排除程序自身的安装目录（许多现代软件直接装在 %LOCALAPPDATA%\<Name> 下）
            if (!string.IsNullOrEmpty(row.OwnerDirectory) && Overlap(full, row.OwnerDirectory)) return false;
            if (row.Locations.Any(p => p.Purpose == Purpose.Program && Overlap(full, p.Directory ? p.Path : Path.GetDirectoryName(p.Path))))
                return false;
            // 排除属于其他已知软件的程序安装目录
            if (all.Any(other => other != row && !string.IsNullOrEmpty(other.OwnerDirectory) && Overlap(full, other.OwnerDirectory)))
                return false;

            // 仅当目录非空时才归属（空壳目录不展示）
            if (status == Confidence.Confirmed)
            {
                try { if (!Directory.EnumerateFileSystemEntries(full).Any()) return false; }
                catch { }
            }

            string evidence = "按软件名称匹配的 " + sourceLabel;
            AddIfPresent(row, Purpose.Data, full, sourceLabel, evidence);

            // 识别常见子目录（缓存 / 日志 / 配置），让空间构成更清晰
            AddIfPresent(row, Purpose.Cache, Path.Combine(full, "Cache"), "应用缓存", evidence);
            AddIfPresent(row, Purpose.Cache, Path.Combine(full, "Code Cache"), "代码缓存", evidence);
            AddIfPresent(row, Purpose.Cache, Path.Combine(full, "GPUCache"), "GPU 缓存", evidence);
            AddIfPresent(row, Purpose.Logs, Path.Combine(full, "logs"), "运行日志", evidence);
            AddIfPresent(row, Purpose.Logs, Path.Combine(full, "Logs"), "运行日志", evidence);
            AddIfPresent(row, Purpose.Configuration, Path.Combine(full, "config"), "配置目录", evidence);
            return true;
        }

        static void AddIfPresent(Instance row, Purpose purpose, string path, string use, string evidence, string shared = null)
        {
            string full = SoftwareInventory.LocalPath(path);
            if (full.Length == 0) return;
            var status = SoftwareInventory.Probe(full, true);
            if (status == Confidence.Pending) return;
            SoftwareInventory.AddLocation(row, purpose, full, true, use, evidence, status, knownRule: true, sharedScope: shared);
        }

        static List<string> BuildCandidateNames(Instance row, string mainExe, FileVersionInfo identity)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> add = delegate(string raw)
            {
                string clean = CleanFolderToken(raw);
                if (clean.Length < 4 || GenericFolderNames.Contains(clean)) return;
                if (seen.Add(clean)) result.Add(clean);
            };

            if (identity != null) add(identity.ProductName);
            add(row.Name);
            if (!string.IsNullOrEmpty(mainExe)) add(Path.GetFileNameWithoutExtension(mainExe));
            return result;
        }

        static string CleanFolderToken(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim();
            // 去掉末尾版本号与位数后缀，如 "MyApp 2025.3.1" / "MyApp (12.1.0)" / "MyApp (64-bit)" / "MyApp x64"
            s = Regex.Replace(s, @"\s*(\((64|32)-?bit\)|\(\d+(\.\d+){1,4}\)|x64|x86|64-?bit|32-?bit)\s*$", "", RegexOptions.IgnoreCase).Trim();
            s = Regex.Replace(s, @"\s+v?\d+(\.\d+){1,3}\s*$", "", RegexOptions.IgnoreCase).Trim();
            if (s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "";
            return s;
        }
    }
}
