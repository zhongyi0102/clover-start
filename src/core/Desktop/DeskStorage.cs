using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Clover
{
    static class DeskStorage
    {
        const FileAttributes Recall = (FileAttributes)(0x00040000 | 0x00400000);

        internal static bool IsOnlineOnly(FileAttributes attributes)
        { return (attributes & (FileAttributes.Offline | Recall)) != 0; }

        internal static string SourceIssue(FileAttributes attributes)
        {
            if (IsOnlineOnly(attributes)) return "仅在线或尚未下载，已留在原处";
            if ((attributes & FileAttributes.ReparsePoint) != 0) return "链接或同步占位项目，已留在原处";
            return null;
        }

        internal static bool IsOneDrivePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            foreach (string root in OneDriveRoots()) if (Under(root, path)) return true;
            return false;
        }

        static List<string> OneDriveRoots()
        {
            var roots = new List<string>();
            foreach (string key in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
                roots.Add(Environment.GetEnvironmentVariable(key));
            try
            {
                using (var accounts = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts"))
                    if (accounts != null)
                        foreach (string name in accounts.GetSubKeyNames())
                            using (var account = accounts.OpenSubKey(name))
                                if (account != null) roots.Add(account.GetValue("UserFolder") as string);
            }
            catch { /* Environment variables still cover the default accounts. */ }
            return roots;
        }

        internal static bool Under(string root, string path)
        {
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(path)) return false;
            try
            {
                string prefix = Path.GetFullPath(root).TrimEnd('\\', '/');
                string candidate = Path.GetFullPath(path).TrimEnd('\\', '/');
                return string.Equals(candidate, prefix, StringComparison.OrdinalIgnoreCase)
                    || candidate.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        internal static Func<string> Guard(string path, string volume = null)
        { return () => Problem(path, volume); }

        internal static void RequireDirectory(string path, string volume = null)
        {
            string issue = Problem(path, volume);
            if (issue != null) throw new IOException(issue + "：" + path);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumePathName(string fileName, StringBuilder volume, int length);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumeInformation(string root, IntPtr name, uint nameLength,
            out uint serial, out uint componentLength, out uint flags, IntPtr fileSystem, uint fileSystemLength);

        internal static string Volume(string path)
        {
            try
            {
                var volume = new StringBuilder(260);
                uint serial, component, flags;
                if (GetVolumePathName(Path.GetFullPath(path), volume, volume.Capacity)
                    && GetVolumeInformation(volume.ToString(), IntPtr.Zero, 0, out serial, out component, out flags, IntPtr.Zero, 0))
                    return serial.ToString("X8");
            }
            catch { }
            return "";
        }

        internal static string Problem(string path, string volume = null)
        {
            if (string.IsNullOrWhiteSpace(path)) return "没有可用的收纳位置";
            try
            {
                string drive = Path.GetPathRoot(path);
                if (!string.IsNullOrEmpty(drive) && drive.Length == 3 && !new DriveInfo(drive).IsReady)
                    return "收纳盘未连接或尚未就绪";
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) == 0) return "这个位置已不是文件夹";
                if (IsOnlineOnly(attributes)) return "收纳目录仅在线，内容暂不可用";
                if (FileOps.CheckPathSafety(path) != FileOps.PathSafety.Safe) return "收纳路径包含链接或无法安全访问";
                if (!string.IsNullOrEmpty(volume) && !string.Equals(volume, Volume(path), StringComparison.OrdinalIgnoreCase))
                    return "当前磁盘与原收纳盘不一致，请重新定位";
                return null;
            }
            catch (UnauthorizedAccessException) { return "没有权限读取这个位置"; }
            catch (FileNotFoundException) { return "原文件夹找不到，可能已移动或盘符已改变"; }
            catch (DirectoryNotFoundException) { return "原文件夹找不到，可能已移动或盘符已改变"; }
            catch (Exception ex)
            { return "无法读取这个位置：" + ex.Message; }
        }
    }
}
