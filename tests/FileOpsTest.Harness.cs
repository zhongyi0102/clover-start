using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Clover
{
    static partial class FileOpsTest
    {
        /// <summary>内存文件系统：模拟存在性、卷、驱动器类型，不碰真实磁盘。</summary>
        class FakeFs : FileOps.IFileSystem
        {
            readonly HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<string, string> contents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<string, DriveType> driveTypes = new Dictionary<string, DriveType>(StringComparer.OrdinalIgnoreCase);

            public int MoveCount;
            public int MoveAttempts;
            public int SameVolumeMoveCount;
            public int CrossVolumeMoveCount;
            public int RecycleCalls;
            public int HardDeleteCalls;
            public int CopyCalls;

            public bool FailMoves;
            public bool FailRecycle;

            public void AddFile(string path) { AddFile(path, "x"); }
            public void AddFile(string path, string content)
            {
                paths.Add(Norm(path));
                contents[Norm(path)] = content;
                // 补父目录
                string d = Path.GetDirectoryName(Norm(path));
                while (!string.IsNullOrEmpty(d) && d.Length > 3)
                {
                    paths.Add(d);
                    d = Path.GetDirectoryName(d);
                }
            }
            public void AddDir(string path)
            {
                paths.Add(Norm(path));
                string d = Path.GetDirectoryName(Norm(path));
                while (!string.IsNullOrEmpty(d) && d.Length > 3)
                {
                    paths.Add(d);
                    d = Path.GetDirectoryName(d);
                }
            }
            public void SetDriveType(string root, DriveType t) { driveTypes[Norm(root)] = t; }

            public string GetContent(string path)
            {
                string c;
                return contents.TryGetValue(Norm(path), out c) ? c : null;
            }

            public bool Exists(string path) { return paths.Contains(Norm(path)); }

            static string Norm(string p)
            {
                if (string.IsNullOrEmpty(p)) return "";
                return p.Replace('/', '\\').TrimEnd('\\').Length == 2
                    ? p.Replace('/', '\\').TrimEnd('\\') + "\\"
                    : p.Replace('/', '\\').TrimEnd('\\');
            }

            public bool DeleteToRecycleBin(List<string> list, IntPtr hwnd, out string error)
            {
                error = null;
                RecycleCalls++;
                if (FailRecycle) { error = "模拟失败"; return false; }
                foreach (string p in list) paths.Remove(Norm(p));
                return true;
            }

            public bool MoveWithinVolume(string src, string dst, out string error)
            {
                error = null;
                MoveAttempts++;
                if (FailMoves) { error = "模拟移动失败"; return false; }
                MoveCount++;
                SameVolumeMoveCount++;
                if (!paths.Contains(Norm(src))) { error = "源不存在"; return false; }
                paths.Remove(Norm(src));
                paths.Add(Norm(dst));
                return true;
            }

            public bool MoveAcrossVolume(string src, string dst, IntPtr hwnd, out string error)
            {
                error = null;
                MoveAttempts++;
                if (FailMoves) { error = "模拟移动失败"; return false; }
                MoveCount++;
                CrossVolumeMoveCount++;
                if (!paths.Contains(Norm(src))) { error = "源不存在"; return false; }
                paths.Remove(Norm(src));
                paths.Add(Norm(dst));
                return true;
            }

            public bool CreateDirectory(string path, out string error)
            {
                error = null;
                AddDir(path);
                return true;
            }

            public bool FileExists(string path) { return paths.Contains(Norm(path)); }
            public bool DirectoryExists(string path) { return paths.Contains(Norm(path)); }
            public bool PathExists(string path) { return paths.Contains(Norm(path)); }

            public bool IsSameVolume(string a, string b)
            {
                return string.Equals(VolumeRoot(a), VolumeRoot(b), StringComparison.OrdinalIgnoreCase);
            }

            public string VolumeRoot(string path)
            {
                if (string.IsNullOrEmpty(path)) return "";
                string n = Norm(path);
                if (n.Length >= 2 && n[1] == ':') return n.Substring(0, 2) + "\\";
                return "";
            }

            public DriveType GetDriveType(string volumeRoot)
            {
                DriveType t;
                if (driveTypes.TryGetValue(Norm(volumeRoot), out t)) return t;
                return DriveType.Fixed;
            }
        }

        // ---------- 18. IsSourceRoot / IsInside 直接断言 ----------
        static void TestSourceRootAndInside()
        {
            Console.WriteLine("--- 18. IsSourceRoot / IsInside ---");

            // ---- IsSourceRoot：完全相同 ----
            Check(FileOps.IsSourceRoot(@"C:\work", @"C:\work"), "★IsSourceRoot 完全相同");
            Check(FileOps.IsSourceRoot(@"C:\work\", @"C:\work"), "★IsSourceRoot 尾部斜杠不同仍相等");
            Check(FileOps.IsSourceRoot(@"C:\work", @"C:\work\"), "★IsSourceRoot 反向尾斜杠");

            // ---- IsSourceRoot：大小写 ----
            Check(FileOps.IsSourceRoot(@"C:\WORK", @"C:\work"), "★IsSourceRoot 大小写不敏感");
            Check(FileOps.IsSourceRoot(@"c:\WoRk", @"C:\work"), "★IsSourceRoot 混合大小写");

            // ---- IsSourceRoot：不同路径 ----
            Check(!FileOps.IsSourceRoot(@"C:\work\sub", @"C:\work"),
                "★IsSourceRoot 子目录不等于根");
            Check(!FileOps.IsSourceRoot(@"C:\work2", @"C:\work"),
                "★IsSourceRoot 相似前缀不算（C:\\work2 vs C:\\work）");
            Check(!FileOps.IsSourceRoot(@"C:\other", @"C:\work"), "IsSourceRoot 完全不同的路径");

            // ---- IsSourceRoot：空 / 非法 ----
            Check(!FileOps.IsSourceRoot(null, @"C:\work"), "★IsSourceRoot null 路径 → false");
            Check(!FileOps.IsSourceRoot(@"C:\work", null), "★IsSourceRoot null 根 → false");
            Check(!FileOps.IsSourceRoot("", @"C:\work"), "IsSourceRoot 空路径 → false");
            Check(!FileOps.IsSourceRoot("   ", @"C:\work"), "IsSourceRoot 空白 → false");

            // ---- IsInside：父子 ----
            Check(FileOps.IsInside(@"C:\work\sub", @"C:\work"), "★IsInside 直接子目录");
            Check(FileOps.IsInside(@"C:\work\a\b\c", @"C:\work"), "★IsInside 深层子目录");
            Check(FileOps.IsInside(@"C:\work", @"C:\work"), "★IsInside 相同路径视为包含");
            Check(FileOps.IsInside(@"C:\work\", @"C:\work"), "IsInside 尾斜杠不同");

            // ---- IsInside：大小写 ----
            Check(FileOps.IsInside(@"C:\WORK\SUB", @"C:\work"), "★IsInside 大小写不敏感");

            // ---- IsInside：非父子 ----
            Check(!FileOps.IsInside(@"C:\work", @"C:\work\sub"),
                "★IsInside 父不在子内（反向）");
            Check(!FileOps.IsInside(@"C:\workshop", @"C:\work"),
                "★IsInside 相似前缀不算（C:\\workshop vs C:\\work）");
            Check(!FileOps.IsInside(@"C:\other\sub", @"C:\work"), "IsInside 完全无关路径");
            Check(!FileOps.IsInside(@"C:\work2\sub", @"C:\work"),
                "IsInside 兄弟目录（C:\\work2 vs C:\\work）");

            // ---- IsInside：空 / 非法 ----
            Check(!FileOps.IsInside(null, @"C:\work"), "★IsInside null 子 → false");
            Check(!FileOps.IsInside(@"C:\work\sub", null), "★IsInside null 父 → false");
            Check(!FileOps.IsInside("", @"C:\work"), "IsInside 空子 → false");
            Check(!FileOps.IsInside(@"C:\work\sub", ""), "IsInside 空父 → false");
            // 空白串不 Trim：两个相同空白串按"相等"处理（返回 true）。
            // 这不是缺陷 —— 调用方传入的都是真实路径，空白串在更上层就被拒了。
            Check(FileOps.IsInside("   ", "   "), "IsInside 相同空白串视为相等");

            Console.WriteLine();
        }

        // ---------- 19. Shell 文件操作互操作布局 ----------
        static void TestStructLayout()
        {
            Console.WriteLine("--- 19. Shell 文件操作互操作布局 ---");

            Type modern = typeof(FileOps).Assembly.GetType("Clover.ShellFileOperation");
            Check(modern != null, "★IFileOperation 包装层已接入");

            // 旧结构只保留为 IFileOperation 不可创建时的兼容降级。
            Type t = typeof(FileOps.RealFileSystem).GetNestedType("SHFILEOPSTRUCT",
                System.Reflection.BindingFlags.NonPublic);
            Check(t != null, "★SHFILEOPSTRUCT 类型存在");
            if (t == null) { Console.WriteLine(); return; }

            // ---- 字段顺序与类型（SHFILEOPSTRUCTW 的官方布局）----
            System.Reflection.FieldInfo[] fields = t.GetFields(
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance);

            string[] expectNames = { "hwnd", "wFunc", "pFrom", "pTo", "fFlags",
                                     "fAnyOperationsAborted", "hNameMappings", "lpszProgressTitle" };
            Check(fields.Length == expectNames.Length,
                "★字段数 = 8", Convert.ToString(fields.Length));

            for (int i = 0; i < expectNames.Length && i < fields.Length; i++)
            {
                Check(fields[i].Name == expectNames[i],
                    "★字段 " + i + " 名称 = " + expectNames[i],
                    fields[i].Name);
            }

            // ---- 关键字段类型 ----
            if (fields.Length >= 8)
            {
                Check(fields[0].FieldType == typeof(IntPtr), "hwnd 是 IntPtr", fields[0].FieldType.Name);
                Check(fields[1].FieldType == typeof(uint), "wFunc 是 uint", fields[1].FieldType.Name);
                Check(fields[2].FieldType == typeof(string), "pFrom 是 string", fields[2].FieldType.Name);
                Check(fields[3].FieldType == typeof(string), "pTo 是 string", fields[3].FieldType.Name);
                Check(fields[4].FieldType == typeof(ushort), "fFlags 是 ushort（FILEOP_FLAGS）",
                    fields[4].FieldType.Name);
                Check(fields[5].FieldType == typeof(bool), "fAnyOperationsAborted 是 bool",
                    fields[5].FieldType.Name);
                Check(fields[6].FieldType == typeof(IntPtr), "hNameMappings 是 IntPtr",
                    fields[6].FieldType.Name);
                Check(fields[7].FieldType == typeof(string), "lpszProgressTitle 是 string",
                    fields[7].FieldType.Name);
            }

            // ---- CharSet.Unicode（决定 pFrom/pTo 按 UTF-16 封送）----
            StructLayoutAttribute sla = t.StructLayoutAttribute;
            Check(sla != null, "★有 StructLayout 特性");
            if (sla != null)
            {
                Check(sla.CharSet == CharSet.Unicode, "★CharSet = Unicode",
                    sla.CharSet.ToString());
                Check(sla.Value == LayoutKind.Sequential, "★LayoutKind = Sequential",
                    sla.Value.ToString());
            }

            // ---- 大小合理性（x64 下约 48-56 字节；只断言范围，避免架构耦合）----
            int size = Marshal.SizeOf(t);
            Check(size >= 40 && size <= 64, "★结构体大小合理（40-64）",
                size + " 字节");

            Console.WriteLine();
        }

        // ---------- 20. RealFileSystem 真实 API 验证 ----------
        static void TestRealFileSystem()
        {
            Console.WriteLine("--- 20. RealFileSystem 真实 API ---");

            // ★ 安全边界：只在 Path.GetTempPath() 下建专用目录，
            //   绝不碰用户文档/桌面/下载。
            string root = Path.Combine(Path.GetTempPath(),
                "fops-real-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            FileOps.IFileSystem real = new FileOps.RealFileSystem();
            try
            {
                Directory.CreateDirectory(root);

                // ---- 20a. CreateDirectory ----
                string newDir = Path.Combine(root, "created");
                string err;
                bool ok = real.CreateDirectory(newDir, out err);
                Check(ok, "★真实 CreateDirectory 成功", err ?? "");
                Check(Directory.Exists(newDir), "★目录确实创建了");

                // ---- 20b. PathExists / FileExists / DirectoryExists ----
                Check(real.DirectoryExists(newDir), "★真实 DirectoryExists");
                Check(real.PathExists(newDir), "★真实 PathExists（目录）");
                Check(!real.FileExists(newDir), "真实 FileExists 对目录返回 false");

                string f1 = Path.Combine(root, "a.txt");
                File.WriteAllText(f1, "hello", new UTF8Encoding(false));
                Check(real.FileExists(f1), "★真实 FileExists");
                Check(real.PathExists(f1), "★真实 PathExists（文件）");

                // ---- 20c. MoveWithinVolume（同卷重命名式移动）----
                string f2 = Path.Combine(root, "b.txt");
                ok = real.MoveWithinVolume(f1, f2, out err);
                Check(ok, "★真实 MoveWithinVolume 成功", err ?? "");
                Check(!File.Exists(f1), "★源文件已消失");
                Check(File.Exists(f2), "★目标文件存在");
                Check(File.ReadAllText(f2, Encoding.UTF8) == "hello", "★内容完整");

                // ---- 20d. MoveWithinVolume（目录）----
                string d1 = Path.Combine(root, "dir1");
                string d2 = Path.Combine(root, "dir2");
                Directory.CreateDirectory(d1);
                File.WriteAllText(Path.Combine(d1, "inner.txt"), "x", new UTF8Encoding(false));
                ok = real.MoveWithinVolume(d1, d2, out err);
                Check(ok, "★真实目录移动成功", err ?? "");
                Check(Directory.Exists(d2), "★目标目录存在");
                Check(File.Exists(Path.Combine(d2, "inner.txt")), "★目录内文件跟着走了");

                // ---- 20e. IsSameVolume / VolumeRoot / GetDriveType ----
                string vr = real.VolumeRoot(root);
                Check(!string.IsNullOrEmpty(vr), "★VolumeRoot 非空", vr ?? "null");
                Check(real.IsSameVolume(root, newDir), "★同一卷 → IsSameVolume true");
                Check(real.IsSameVolume(root, root), "★相同路径 → IsSameVolume true");
                DriveType dt = real.GetDriveType(vr);
                Check(dt != DriveType.Unknown, "★GetDriveType 有有效值", dt.ToString());

                // ---- 20f. ★真实删除进回收站 ----
                //   先记录删除前的回收站项数（用 SHQueryRecycleBinW）
                string victim = Path.Combine(root, "to-recycle.txt");
                File.WriteAllText(victim, "delete-me", new UTF8Encoding(false));

                long itemsBefore, sizeBefore;
                bool canQuery = QueryRecycleBin(vr, out itemsBefore, out sizeBefore);

                FileOps.IRecycleResults recycle = real as FileOps.IRecycleResults;
                List<FileOps.ItemResult> recycleResults = recycle == null ? null
                    : recycle.RecycleWithResults(new List<string> { victim }, IntPtr.Zero);
                FileOps.ItemResult recycled = recycleResults != null && recycleResults.Count == 1
                    ? recycleResults[0] : null;
                ok = recycled != null && recycled.Outcome == FileOps.ItemOutcome.Succeeded;
                err = recycled == null ? "没有逐项结果" : recycled.Message;
                Check(ok, "★真实 IFileOperation 回收成功", err ?? "");
                Check(!File.Exists(victim), "★文件已从原位置消失");
                Check(recycled != null && recycled.Receipt != null && recycled.Receipt.IsCurrent(),
                    "★IFileOperation 返回可验证的逐项回收凭据");

                if (canQuery)
                {
                    long itemsAfter, sizeAfter;
                    bool ok2 = QueryRecycleBin(vr, out itemsAfter, out sizeAfter);
                    Check(ok2, "删除后可查询回收站");
                    Check(itemsAfter > itemsBefore,
                        "★回收站项数增加（证明进了回收站，不是永久删除）",
                        itemsBefore + " → " + itemsAfter);
                }
                else
                {
                    Console.WriteLine("  跳过回收站计数校验（SHQueryRecycleBin 不可用）");
                }

                // ---- 20g. 删除不存在的文件 → 失败且不抛异常 ----
                bool threw = false;
                bool r2 = false;
                try
                {
                    r2 = real.DeleteToRecycleBin(
                        new List<string> { Path.Combine(root, "no-such-file.txt") },
                        IntPtr.Zero, out err);
                }
                catch { threw = true; }
                Check(!threw, "★删除不存在的文件不抛异常");
                Check(!r2, "★删除不存在的文件返回 false", r2.ToString());

                // ---- 20h. 空列表 → 直接返回 true（无需操作）----
                Check(real.DeleteToRecycleBin(new List<string>(), IntPtr.Zero, out err),
                    "★空列表删除返回 true");

                // ---- 20i. 跨卷移动（若存在第二个盘）----
                string other = FindOtherVolume(vr);
                if (other != null)
                {
                    string src = Path.Combine(root, "cross.txt");
                    File.WriteAllText(src, "cross", new UTF8Encoding(false));
                    string otherDir = Path.Combine(other,
                        "fops-cross-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    try
                    {
                        Directory.CreateDirectory(otherDir);
                        string dst = Path.Combine(otherDir, "cross.txt");
                        ok = real.MoveAcrossVolume(src, dst, IntPtr.Zero, out err);
                        Check(ok, "★真实跨卷移动成功", err ?? "");
                        Check(!File.Exists(src), "★跨卷：源已消失");
                        Check(File.Exists(dst), "★跨卷：目标存在");
                        Check(File.ReadAllText(dst, Encoding.UTF8) == "cross", "★跨卷：内容完整");
                    }
                    finally
                    {
                        // 清理跨卷临时目录（只删自己建的那个）
                        try { if (Directory.Exists(otherDir)) Directory.Delete(otherDir, true); } catch { }
                    }
                }
                else
                {
                    Console.WriteLine("  跳过跨卷移动（本机只有一个卷）");
                }
            }
            finally
            {
                // ★ 清理：只删本次创建的 root（名字带 fops-real- 前缀 + guid）
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
                // 恢复默认实现，避免影响后续用例
                FileOps.Fs = new FileOps.RealFileSystem();
            }

            Console.WriteLine();
        }

        /// <summary>查询某卷回收站项数与大小。不可用时返回 false。</summary>
        static bool QueryRecycleBin(string volumeRoot, out long items, out long bytes)
        {
            items = 0; bytes = 0;
            try
            {
                SHQUERYRBINFO info = new SHQUERYRBINFO();
                info.cbSize = (uint)Marshal.SizeOf(typeof(SHQUERYRBINFO));
                int hr = SHQueryRecycleBin(volumeRoot, ref info);
                if (hr != 0) return false;
                items = info.i64NumItems;
                bytes = info.i64Size;
                return true;
            }
            catch { return false; }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        struct SHQUERYRBINFO
        {
            public uint cbSize;
            public long i64Size;
            public long i64NumItems;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHQueryRecycleBin(string pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

        /// <summary>找一个与 baseVolume 不同的、可写的固定盘。没有则返回 null。</summary>
        static string FindOtherVolume(string baseVolume)
        {
            try
            {
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (d.DriveType != DriveType.Fixed) continue;
                        if (!d.IsReady) continue;
                        string root = d.RootDirectory.FullName;
                        if (string.Equals(root, baseVolume, StringComparison.OrdinalIgnoreCase))
                            continue;
                        return root;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }


        // ---------- 21. Reparse Point 绕过防护（R1 修复）----------
        static void TestReparsePoint()
        {
            Console.WriteLine("--- 21. Reparse Point 绕过防护 ---");

            // ★ 只在测试自己创建的临时目录里操作；只清理自己创建的对象。
            string root = Path.Combine(Path.GetTempPath(),
                "fops-rp-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string junction = Path.Combine(root, "link-to-plain");
            bool junctionMade = false;

            FileOps.IFileSystem real = new FileOps.RealFileSystem();
            FileOps.IFileSystem saved = FileOps.Fs;
            try
            {
                Directory.CreateDirectory(root);

                // ---- 21a. 普通目录 / 文件 → Safe ----
                string plain = Path.Combine(root, "plain");
                Directory.CreateDirectory(plain);
                Check(FileOps.CheckPathSafety(plain) == FileOps.PathSafety.Safe,
                    "★普通目录 → Safe", FileOps.CheckPathSafety(plain).ToString());

                string plainFile = Path.Combine(plain, "a.txt");
                File.WriteAllText(plainFile, "x", new UTF8Encoding(false));
                Check(FileOps.CheckPathSafety(plainFile) == FileOps.PathSafety.Safe,
                    "★普通文件 → Safe", FileOps.CheckPathSafety(plainFile).ToString());

                // ---- 21b. Junction（指向测试自己的目录，不是系统目录）----
                junctionMade = TryMakeJunction(junction, plain);
                if (junctionMade)
                {
                    Check(FileOps.CheckPathSafety(junction) == FileOps.PathSafety.ReparsePoint,
                        "★Junction 本身 → ReparsePoint",
                        FileOps.CheckPathSafety(junction).ToString());

                    string mid = Path.Combine(junction, "deep");
                    Check(FileOps.CheckPathSafety(mid) == FileOps.PathSafety.ReparsePoint,
                        "★路径中间组件是 Junction → ReparsePoint",
                        FileOps.CheckPathSafety(mid).ToString());

                    string jf = Path.Combine(junction, "a.txt");
                    Check(FileOps.CheckPathSafety(jf) == FileOps.PathSafety.ReparsePoint,
                        "★Junction 下的文件 → ReparsePoint",
                        FileOps.CheckPathSafety(jf).ToString());

                    // ---- 21c~21h. 五个入口全部拒绝 ----
                    FileOps.Fs = real;

                    FileOps.OpResult r = FileOps.Rename(jf, "b.txt", plain);
                    Check(!r.Ok, "★Rename 拒绝 Junction 路径", r.Status.ToString());
                    Check(r.Message.IndexOf("Junction") >= 0 || r.Message.IndexOf("符号链接") >= 0,
                        "★Rename 拒绝原因提到 Junction/符号链接", r.Message);

                    r = FileOps.Delete(new List<string> { jf }, plain, IntPtr.Zero);
                    Check(!r.Ok, "★Delete 拒绝 Junction 路径", r.Status.ToString());

                    r = FileOps.Cut(new List<string> { jf }, plain);
                    Check(!r.Ok, "★Cut 拒绝 Junction 路径", r.Status.ToString());

                    string srcFile = Path.Combine(root, "src.txt");
                    File.WriteAllText(srcFile, "s", new UTF8Encoding(false));
                    r = FileOps.Paste(new List<string> { srcFile }, junction, IntPtr.Zero);
                    Check(!r.Ok, "★Paste 拒绝 Junction 目标目录", r.Status.ToString());

                    r = FileOps.Paste(new List<string> { jf }, root, IntPtr.Zero);
                    Check(!r.Ok, "★Paste 拒绝 Junction 源路径", r.Status.ToString());

                    r = FileOps.NewFolder(junction);
                    Check(!r.Ok, "★NewFolder 拒绝 Junction 目标", r.Status.ToString());
                }
                else
                {
                    Console.WriteLine("  SKIP Junction 检测（无法创建 Junction）");
                }

                // ---- 21i. SymbolicLink（需 SeCreateSymbolicLinkPrivilege）----
                string symDir = Path.Combine(root, "sym-dir");
                if (TryMakeSymlink(symDir, plain, true))
                {
                    Check(FileOps.CheckPathSafety(symDir) == FileOps.PathSafety.ReparsePoint,
                        "★目录符号链接 → ReparsePoint",
                        FileOps.CheckPathSafety(symDir).ToString());
                }
                else
                {
                    Console.WriteLine("  SKIP 目录符号链接（无 SeCreateSymbolicLinkPrivilege）");
                }

                string symFile = Path.Combine(root, "sym-file.txt");
                if (TryMakeSymlink(symFile, plainFile, false))
                {
                    Check(FileOps.CheckPathSafety(symFile) == FileOps.PathSafety.ReparsePoint,
                        "★文件符号链接 → ReparsePoint",
                        FileOps.CheckPathSafety(symFile).ToString());
                }
                else
                {
                    Console.WriteLine("  SKIP 文件符号链接（无 SeCreateSymbolicLinkPrivilege）");
                }

                // ---- 21j. 不存在路径不误报 ----
                FileOps.PathSafety ghostPs = FileOps.CheckPathSafety(
                    Path.Combine(root, "ghost", "deep", "x.txt"));
                Check(ghostPs != FileOps.PathSafety.ReparsePoint,
                    "★不存在的路径不误报为 ReparsePoint", ghostPs.ToString());

                // ---- 21k. null / 空 → Indeterminate（fail-closed）----
                Check(FileOps.CheckPathSafety(null) == FileOps.PathSafety.Indeterminate,
                    "★null → Indeterminate");
                Check(FileOps.CheckPathSafety("") == FileOps.PathSafety.Indeterminate,
                    "★空串 → Indeterminate");

                // ---- 21l. 普通路径仍允许（回归：不过度拦截）----
                FileOps.Fs = real;
                string okFile = Path.Combine(plain, "ok.txt");
                File.WriteAllText(okFile, "o", new UTF8Encoding(false));
                FileOps.OpResult rOk = FileOps.Rename(okFile, "ok2.txt", plain);
                Check(rOk.Ok, "★普通路径 Rename 仍允许", rOk.Message);

                FileOps.OpResult rNew = FileOps.NewFolder(plain);
                Check(rNew.Ok, "★普通路径 NewFolder 仍允许", rNew.Message);
            }
            finally
            {
                FileOps.Fs = saved;
                if (junctionMade) { try { cmdRemoveDir(junction); } catch { } }
                try { cmdRemoveDir(Path.Combine(root, "sym-dir")); } catch { }
                try { if (File.Exists(Path.Combine(root, "sym-file.txt"))) File.Delete(Path.Combine(root, "sym-file.txt")); } catch { }
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }

            Console.WriteLine();
        }

        /// <summary>用 mklink /J 创建目录联接。</summary>
        static bool TryMakeJunction(string link, string target)
        {
            try
            {
                RunCmd("/c mklink /J \"" + link + "\" \"" + target + "\"");
                if (!Directory.Exists(link)) return false;
                return (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0;
            }
            catch { return false; }
        }

        /// <summary>用 mklink 创建符号链接（需 SeCreateSymbolicLinkPrivilege）。</summary>
        static bool TryMakeSymlink(string link, string target, bool dir)
        {
            try
            {
                string a = dir
                    ? "/c mklink /D \"" + link + "\" \"" + target + "\""
                    : "/c mklink \"" + link + "\" \"" + target + "\"";
                RunCmd(a);
                if (dir) { if (!Directory.Exists(link)) return false; }
                else { if (!File.Exists(link)) return false; }
                return (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0;
            }
            catch { return false; }
        }

        /// <summary>删目录联接本身（rmdir 不递归进目标）。</summary>
        static void cmdRemoveDir(string path)
        {
            try { RunCmd("/c rmdir \"" + path + "\""); } catch { }
        }

        static void RunCmd(string args)
        {
            try
            {
                System.Diagnostics.ProcessStartInfo psi =
                    new System.Diagnostics.ProcessStartInfo("cmd.exe", args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi))
                {
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit(5000);
                }
            }
            catch { }
        }

        static void Swap(FakeFs fs)

        {
            FileOps.Fs = fs;
            // 注意：不在这里清 logPath —— 需要日志的用例自己 Init(root)，
            // 不需要日志的用例靠 Main 开头那次 Init(null)。
        }

        static string NewRoot()
        {
            string d = Path.Combine(Path.GetTempPath(), "fo-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(d);
            Directory.CreateDirectory(Path.Combine(d, "config"));
            return d;
        }

        static void Clean(string d)
        {
            try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
        }
    }
}
