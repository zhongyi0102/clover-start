using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Clover
{
    static class PanelStartShortcut
    {
        const string Marker = "归位 · 打开应用面板 (CloverStart.Panel)";
        internal static string PathIn(string programs) { return Path.Combine(programs, "归位.lnk"); }

        internal static void Install(string executable)
        { Install(executable, Environment.GetFolderPath(Environment.SpecialFolder.Programs)); }

        internal static void Install(string executable, string programs)
        {
            if (string.IsNullOrEmpty(programs) || !File.Exists(executable)
                || !string.Equals(Path.GetFileName(executable), "CloverStart.exe", StringComparison.OrdinalIgnoreCase))
                throw new IOException("开始菜单或归位程序的位置不可用。");
            string path = PathIn(programs);
            Directory.CreateDirectory(programs);
            string temp = Path.Combine(programs, ".clover-" + Guid.NewGuid().ToString("N") + ".lnk");
            object shell = null, link = null;
            try
            {
                shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
                bool exists = File.Exists(path);
                if (exists)
                {
                    link = Invoke(shell, "CreateShortcut", BindingFlags.InvokeMethod, path);
                    if (!Owned(link)) throw new IOException("开始菜单已有同名快捷方式，请先核对，原入口已保留。");
                    if (string.Equals(Read(link, "TargetPath"), executable, StringComparison.OrdinalIgnoreCase) && Read(link, "Arguments") == "--show") return;
                    Release(link); link = null;
                }
                link = Invoke(shell, "CreateShortcut", BindingFlags.InvokeMethod, temp);
                Invoke(link, "TargetPath", BindingFlags.SetProperty, executable);
                Invoke(link, "WorkingDirectory", BindingFlags.SetProperty, Path.GetDirectoryName(executable));
                Invoke(link, "Arguments", BindingFlags.SetProperty, "--show");
                Invoke(link, "Description", BindingFlags.SetProperty, Marker);
                Invoke(link, "Save", BindingFlags.InvokeMethod);
                if (exists) File.Replace(temp, path, null); else File.Move(temp, path);
            }
            finally
            {
                Release(link); Release(shell);
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        internal static void Remove(string executable)
        { Remove(executable, Environment.GetFolderPath(Environment.SpecialFolder.Programs)); }

        internal static void Remove(string executable, string programs)
        {
            if (string.IsNullOrEmpty(programs)) return;
            string path = PathIn(programs);
            if (!File.Exists(path)) return;
            object shell = null, link = null;
            try
            {
                shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
                link = Invoke(shell, "CreateShortcut", BindingFlags.InvokeMethod, path);
                if (Owned(link) && string.Equals(Read(link, "TargetPath"), executable, StringComparison.OrdinalIgnoreCase)) File.Delete(path);
            }
            finally { Release(link); Release(shell); }
        }

        static bool Owned(object link)
        { return Read(link, "Description") == Marker && string.Equals(Path.GetFileName(Read(link, "TargetPath")), "CloverStart.exe", StringComparison.OrdinalIgnoreCase); }

        static string Read(object target, string property) { return Convert.ToString(Invoke(target, property, BindingFlags.GetProperty)); }
        static object Invoke(object target, string member, BindingFlags kind, params object[] args)
        { return target.GetType().InvokeMember(member, kind, null, target, args); }
        static void Release(object value) { if (value != null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value); }
    }
}
