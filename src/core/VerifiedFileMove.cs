using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Clover
{
    /// <summary>Same-volume rename first; cross-volume transfers hold source identities,
    /// compare SHA-256 and publish without replacement. Only held identities are removed.
    /// Directory cleanup is not recursive: new children always remain.</summary>
    public static partial class VerifiedFileMove
    {
        internal const int MaxTreeEntries = 4096;
        public class Result
        {
            public bool Ok;
            public string Target = "", Message = "";
            public bool SourceStillExists;
            public bool TargetPublished, TargetVerified;
            public string Identity = "", Fingerprint = "";
        }
        internal static Action<string, string> TestStage = delegate { };
        internal static bool ForceCopyForTest = false;
        sealed class Held : IDisposable
        {
            internal string Relative, Hash;
            internal SafeFileHandle Handle;
            internal FileStream Stream;
            internal ByHandle Info;
            public void Dispose() { if (Stream != null) Stream.Dispose(); else if (Handle != null) Handle.Dispose(); }
        }
        sealed class Tree : IDisposable
        {
            internal readonly List<Held> Files = new List<Held>(), Dirs = new List<Held>();
            public void Dispose() { foreach (Held file in Files) file.Dispose(); for (int i = Dirs.Count - 1; i >= 0; i--) Dirs[i].Dispose(); }
        }
        public static Result Move(string source, string target) { return Transfer(source, target, true); }
        public static Result Copy(string source, string target) { return Transfer(source, target, false); }
        internal static Result Move(string source, string target, Func<string> locationProblem)
        { return Transfer(source, target, true, locationProblem: locationProblem); }
        internal static Result Copy(string source, string target, Func<string> locationProblem)
        { return Transfer(source, target, false, locationProblem: locationProblem); }
        internal static Result CopyDirectoryMatching(string source, string target, string fingerprint, Func<string> locationProblem = null)
        { return Transfer(source, target, false, fingerprint, locationProblem: locationProblem); }
        internal static Result MoveDirectoryMatching(string source, string target, string fingerprint, Func<string> locationProblem = null)
        { return Transfer(source, target, true, fingerprint, locationProblem: locationProblem); }
        public static Result MoveMatching(string source, string target, string identity, string fingerprint)
        { return MoveMatching(source, target, identity, fingerprint, null); }
        internal static Result MoveMatching(string source, string target, string identity, string fingerprint, Func<string> locationProblem)
        {
            if (string.IsNullOrEmpty(identity) || string.IsNullOrEmpty(fingerprint))
                return new Result { Target = target, Message = "旧记录缺少身份或内容凭证，请手动核对；未移动" };
            return Transfer(source, target, true, fingerprint, identity, locationProblem);
        }
        static string Identity(ByHandle info)
        { return info.Volume + ":" + info.IndexHigh + ":" + info.IndexLow + ":" + info.Creation.dwHighDateTime + ":" + info.Creation.dwLowDateTime; }
        static string Identity(Held held)
        {
            ByHandle info;
            if (!GetFileInformationByHandle(held.Handle, out info)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return Identity(info);
        }
        internal static string FingerprintDirectory(string path)
        {
            using (Tree tree = HoldTree(path, false)) return Fingerprint(tree);
        }
        static string Fingerprint(Tree tree)
        {
                List<string> values = new List<string>();
                foreach (Held dir in tree.Dirs) values.Add("D:" + dir.Relative);
                foreach (Held file in tree.Files) values.Add("F:" + file.Relative + ":" + file.Hash);
            return FingerprintValues(values);
        }

        static string FingerprintValues(List<string> values)
        {
                values.Sort(StringComparer.Ordinal);
                using (SHA256 sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", values.ToArray()))));
        }
        static Result Transfer(string source, string target, bool move, string expectedFingerprint = null,
            string expectedIdentity = null, Func<string> locationProblem = null)
        {
            Result result = new Result { Target = target ?? "" };
            FileOperationLifetime.Scope scope = null;
            SafeFileHandle parentHandle = null;
            try
            {
                scope = FileOperationLifetime.Enter((move ? "移动 " : "复制 ") + source + " → " + target);
                string src = Path.GetFullPath(source), dst = Path.GetFullPath(target); result.Target = dst;
                if (string.Equals(src.TrimEnd('\\'), dst.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) throw new IOException("源路径与目标路径相同");
                if (dst.StartsWith(src.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) throw new IOException("目标位于源文件夹内部");
                string parent = Path.GetDirectoryName(dst);
                Action check = delegate
                {
                    CheckCanceled();
                    if (locationProblem == null) return;
                    string issue = locationProblem();
                    if (issue != null) throw new IOException(issue);
                    if (!Directory.Exists(parent)) throw new DirectoryNotFoundException("目标文件夹暂不可用，未创建替代目录：" + parent);
                };
                check();
                ValidateAncestors(src); ValidateAncestors(dst);
                if (Exists(dst)) throw new IOException("目标已存在，未覆盖：" + dst);
                bool folder = Directory.Exists(src);
                if (!folder && !File.Exists(src)) throw new FileNotFoundException("源项目已不存在", src);
                if (locationProblem == null) Directory.CreateDirectory(parent);
                else parentHandle = Open(parent, false, true);
                check();
                if (move && !ForceCopyForTest && expectedFingerprint == null)
                {
                    if (folder) CheckTreeLinks(src);
                    string before;
                    int code;
                    // Permit the rename but retain a handle to the exact source identity.
                    using (SafeFileHandle handle = CreateFile(src, 0x80000000u, 5u, IntPtr.Zero, 3, 0x00200000u | (folder ? 0x02000000u : 0), IntPtr.Zero))
                    {
                        ByHandle info;
                        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out info)) throw new Win32Exception(Marshal.GetLastWin32Error());
                        before = Identity(info);
                        string issue = SourceIssue(info.Attributes);
                        if (issue != null) throw new IOException(issue + "：" + src);
                        check();
                        if (MoveFileEx(src, dst, 0))
                        {
                            result.Ok = result.TargetPublished = true;
                            // Unsupported/large trees remain moved but cannot be automatically undone.
                            try
                            {
                                if (folder) using (Tree tree = HoldTree(dst, false))
                                { Verify(before, Identity(tree.Dirs[0])); result.Identity = before; result.Fingerprint = Fingerprint(tree); }
                                else using (Held file = HoldFile(dst, "", false))
                                { Verify(before, Identity(file)); result.Identity = before; result.Fingerprint = file.Hash; }
                                result.TargetVerified = true;
                            }
                            catch (Exception ex) { result.Message = "已移动；自动还原凭证未建立：" + ex.Message; }
                            return result;
                        }
                        code = Marshal.GetLastWin32Error();
                    }
                    // Only ERROR_NOT_SAME_DEVICE allows copy. Access/lock/conflict failures never retry.
                    if (code != 17) throw new Win32Exception(code);
                }
                if (folder) TransferDirectory(src, dst, move, expectedFingerprint, expectedIdentity, result, check);
                else TransferFile(src, dst, move, expectedFingerprint, expectedIdentity, result, check);
                result.Ok = true; result.SourceStillExists = !move; return result;
            }
            catch (Exception ex)
            {
                if (scope != null) scope.Fail(); result.Message = ex.Message;
                if (result.TargetPublished) result.Message += "\r\n源：" + source + "\r\n目标：" + result.Target;
                try { result.SourceStillExists = Exists(source); } catch { result.SourceStillExists = true; }
                return result;
            }
            finally { if (parentHandle != null) parentHandle.Dispose(); if (scope != null) scope.Dispose(); }
        }
        static void TransferFile(string src, string dst, bool move, string expectedFingerprint, string expectedIdentity, Result result, Action check)
        {
            string temp = Temp(dst); bool published = false;
            try
            {
                using (Held source = HoldFile(src, "", move))
                {
                    if (expectedIdentity != null) Verify(expectedIdentity, Identity(source));
                    if (expectedFingerprint != null) Verify(expectedFingerprint, source.Hash);
                    CopyLocked(source, temp); TestStage("copied", temp);
                    using (Held copied = HoldFile(temp, "", false)) Verify(source.Hash, copied.Hash);
                    string publishedIdentity = ReadIdentity(temp);
                    check(); File.Move(temp, dst); published = result.TargetPublished = true;
                    using (Held target = HoldFile(dst, "", false))
                    {
                        Verify(publishedIdentity, Identity(target));
                        Verify(source.Hash, target.Hash);
                        result.TargetVerified = true; result.Identity = Identity(target); result.Fingerprint = target.Hash;
                        TestStage("published", dst); check();
                        if ((source.Info.Attributes & 1) != 0) File.SetAttributes(dst, File.GetAttributes(dst) | FileAttributes.ReadOnly);
                        if (move) DeleteHeld(source);
                    }
                }
            }
            catch (Exception ex) { throw new IOException((published ? "目标已发布，源项目未全部移除，请核对两处；" : "未发布目标，源项目保留；") + ex.Message, ex); }
            finally { if (!published) CleanupTemp(temp); }
        }
        static void TransferDirectory(string src, string dst, bool move, string expectedFingerprint, string expectedIdentity, Result result, Action check)
        {
            string temp = Temp(dst); bool published = false;
            try
            {
                using (Tree source = HoldTree(src, move))
                {
                    if (expectedIdentity != null) Verify(expectedIdentity, Identity(source.Dirs[0]));
                    if (expectedFingerprint != null) Verify(expectedFingerprint, Fingerprint(source));
                    check(); CreateNewDirectory(temp);
                    foreach (Held dir in source.Dirs) if (dir.Relative.Length > 0) CreateNewDirectory(Path.Combine(temp, dir.Relative));
                    foreach (Held file in source.Files) { CheckCanceled(); CopyLocked(file, Path.Combine(temp, file.Relative)); }
                    TestStage("copied", temp);
                    using (Tree copied = HoldTree(temp, false)) VerifyTrees(source, copied);
                    string publishedIdentity = ReadIdentity(temp, true);
                    check(); Directory.Move(temp, dst); published = result.TargetPublished = true;
                    using (Tree target = HoldTree(dst, false))
                    {
                        Verify(publishedIdentity, Identity(target.Dirs[0]));
                        VerifyTrees(source, target);
                        result.TargetVerified = true; result.Identity = Identity(target.Dirs[0]); result.Fingerprint = Fingerprint(target);
                        TestStage("published", dst); check();
                        foreach (Held file in source.Files)
                            if ((file.Info.Attributes & 1) != 0) File.SetAttributes(Path.Combine(dst, file.Relative), File.GetAttributes(Path.Combine(dst, file.Relative)) | FileAttributes.ReadOnly);
                        if (move)
                        {
                            foreach (Held file in source.Files) { CheckCanceled(); DeleteHeld(file); file.Dispose(); }
                            for (int i = source.Dirs.Count - 1; i >= 0; i--)
                            { CheckCanceled(); DeleteHeld(source.Dirs[i]); source.Dirs[i].Dispose(); }
                        }
                    }
                }
            }
            catch (Exception ex) { throw new IOException((published ? "目标已发布，源目录可能仍有未移动内容，请核对两处；" : "未发布目标，源目录保留；") + ex.Message, ex); }
            finally { if (!published) CleanupTemp(temp); }
        }

        internal static void CreateNewDirectory(string path)
        {
            if (!CreateDirectory(path, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        // Refuse placeholders even when a same-volume rename could move them without reading.
    static string SourceIssue(uint attributes)
        { return DeskStorage.SourceIssue((FileAttributes)attributes); }
        static Held HoldFile(string path, string relative, bool delete)
        {
            SafeFileHandle handle = Open(path, delete, false);
            try
            {
                ByHandle info;
                if (!GetFileInformationByHandle(handle, out info)) throw new Win32Exception(Marshal.GetLastWin32Error());
                // A plain stream copy cannot preserve EFS or named streams. Refuse instead of silently losing them.
                if ((info.Attributes & 0x4000) != 0) throw new IOException("加密文件不使用跨卷复制，请用资源管理器处理");
                CheckNamedStreams(path);
                Held held = new Held { Handle = handle, Stream = new FileStream(handle, FileAccess.Read), Relative = relative, Info = info };
                try { held.Hash = Hash(held.Stream); return held; } catch { held.Dispose(); throw; }
            }
            catch { handle.Dispose(); throw; }
        }
        static string ReadIdentity(string path, bool directory = false)
        {
            using (SafeFileHandle handle = Open(path, false, directory))
            {
                ByHandle info;
                if (!GetFileInformationByHandle(handle, out info)) throw new Win32Exception(Marshal.GetLastWin32Error());
                return Identity(info);
            }
        }
        static Tree HoldTree(string root, bool delete)
        {
            Tree tree = new Tree();
            try
            {
                Queue<string> paths = new Queue<string>(); paths.Enqueue("");
                while (paths.Count > 0)
                {
                    CheckCanceled(); string relative = paths.Dequeue(), full = Path.Combine(root, relative);
                    CheckTreeLimit(tree);
                    tree.Dirs.Add(new Held { Handle = Open(full, delete, true), Relative = relative });
                    CheckNamedStreams(full);
                    foreach (string dir in Directory.GetDirectories(full)) paths.Enqueue(Relative(root, dir));
                    foreach (string file in Directory.GetFiles(full))
                    {
                        CheckTreeLimit(tree);
                        tree.Files.Add(HoldFile(file, Relative(root, file), delete));
                    }
                }
                return tree;
            }
            catch { tree.Dispose(); throw; }
        }
        static void CheckTreeLimit(Tree tree)
        {
            if (tree.Dirs.Count + tree.Files.Count >= MaxTreeEntries)
                throw new IOException("单次核对最多支持 " + MaxTreeEntries + " 个文件和文件夹（含根目录），请分批处理");
        }
        static SafeFileHandle Open(string path, bool delete, bool directory)
        {
            string issue = DeskStorage.SourceIssue(File.GetAttributes(path));
            if (issue != null) throw new IOException(issue + "：" + path);
            SafeFileHandle handle = CreateFile(path, 0x80000000u | (delete ? 0x10000u : 0), directory ? 3u : 1u,
                IntPtr.Zero, 3, 0x00200000u | (directory ? 0x02000000u : 0), IntPtr.Zero);
            if (handle.IsInvalid) { int code = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(code); }
            ByHandle info;
            if (!GetFileInformationByHandle(handle, out info))
            { handle.Dispose(); throw new IOException("无法确认项目身份，未处理：" + path); }
            issue = SourceIssue(info.Attributes);
            if (issue != null) { handle.Dispose(); throw new IOException(issue + "：" + path); }
            return handle;
        }
        static void DeleteHeld(Held held)
        { if (!SetFileInformationByHandle(held.Handle, 4, new byte[] { 1 }, 1)) throw new Win32Exception(Marshal.GetLastWin32Error()); }
        static void CopyLocked(Held source, string target)
        {
            source.Stream.Position = 0;
            using (FileStream output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough))
            {
                byte[] buffer = new byte[65536]; int count;
                while ((count = source.Stream.Read(buffer, 0, buffer.Length)) != 0) { CheckCanceled(); output.Write(buffer, 0, count); }
                output.Flush(true);
                ByHandle info = source.Info;
                if (!SetFileTime(output.SafeFileHandle, ref info.Creation, ref info.Access, ref info.Write)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            // Keep normal file display semantics; readonly is applied after verification/publication.
            uint attributes = source.Info.Attributes & 0x2026u;
            File.SetAttributes(target, attributes == 0 ? FileAttributes.Normal : (FileAttributes)attributes);
        }
        static string Hash(FileStream stream)
        {
            stream.Position = 0;
            using (SHA256 sha = SHA256.Create())
            {
                byte[] buffer = new byte[65536]; int count;
                while ((count = stream.Read(buffer, 0, buffer.Length)) != 0) { CheckCanceled(); sha.TransformBlock(buffer, 0, count, buffer, 0); }
                sha.TransformFinalBlock(new byte[0], 0, 0); return Convert.ToBase64String(sha.Hash);
            }
        }
        static void Verify(string expected, string actual) { if (expected != actual) throw new IOException("内容校验不一致，不删除源项目"); }
        static void VerifyTrees(Tree source, Tree target)
        {
            if (source.Dirs.Count != target.Dirs.Count || source.Files.Count != target.Files.Count) throw new IOException("目录清单不一致");
            Dictionary<string, string> files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Held file in target.Files) files.Add(file.Relative, file.Hash); foreach (Held dir in target.Dirs) dirs.Add(dir.Relative);
            foreach (Held file in source.Files) { string hash; if (!files.TryGetValue(file.Relative, out hash)) throw new IOException("目标缺少文件"); Verify(file.Hash, hash); }
            foreach (Held dir in source.Dirs) if (!dirs.Contains(dir.Relative)) throw new IOException("目标缺少目录");
        }
        internal static void ValidateAncestors(string path)
        {
            string cursor = Path.GetFullPath(path);
            while (!string.IsNullOrEmpty(cursor))
            {
                try
                {
                    string issue = DeskStorage.SourceIssue(File.GetAttributes(cursor));
                    if (issue != null) throw new IOException(issue + "：" + cursor);
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                cursor = Path.GetDirectoryName(cursor);
            }
        }
        static void CheckTreeLinks(string root)
        {
            Queue<string> dirs = new Queue<string>(); dirs.Enqueue(root);
            while (dirs.Count > 0)
            {
                CheckCanceled(); string dir = dirs.Dequeue();
                foreach (string path in Directory.GetFileSystemEntries(dir))
                {
                    FileAttributes a = File.GetAttributes(path);
                    string issue = DeskStorage.SourceIssue(a);
                    if (issue != null) throw new IOException(issue + "：" + path);
                    if ((a & FileAttributes.Directory) != 0) dirs.Enqueue(path);
                }
            }
        }
        static string Relative(string root, string path) { return path.Substring(root.TrimEnd('\\').Length + 1); }
        static bool Exists(string path) { return File.Exists(path) || Directory.Exists(path); }
        static string Temp(string dst) { return Path.Combine(Path.GetDirectoryName(dst), ".clover-move-" + Guid.NewGuid().ToString("N")); }
        static void CheckCanceled() { if (FileOperationLifetime.CancellationRequested) throw new OperationCanceledException("操作已停止，未处理项目保留原处"); }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateDirectory(string path, IntPtr attributes);
        static void CleanupTemp(string path)
        {
            try
            {
                if (!Exists(path)) return;
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
                if (File.Exists(path)) { File.Delete(path); return; } if (!Directory.Exists(path)) return;
                List<string> dirs = new List<string>(); Queue<string> todo = new Queue<string>(); todo.Enqueue(path);
                while (todo.Count > 0)
                {
                    string dir = todo.Dequeue(); dirs.Add(dir);
                    foreach (string entry in Directory.GetFileSystemEntries(dir))
                    {
                        FileAttributes a = File.GetAttributes(entry);
                        if ((a & FileAttributes.ReparsePoint) != 0) continue;
                        if ((a & FileAttributes.Directory) != 0) todo.Enqueue(entry);
                        else
                        {
                            if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(entry, a & ~FileAttributes.ReadOnly);
                            File.Delete(entry);
                        }
                    }
                }
                for (int i = dirs.Count - 1; i >= 0; i--) Directory.Delete(dirs[i], false);
            }
            catch { }
        }
        [StructLayout(LayoutKind.Sequential)] struct ByHandle
        {
            internal uint Attributes; internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
            internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct StreamData
        { internal long Size; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] internal string Name; }
        static void CheckNamedStreams(string path)
        {
            StreamData data;
            IntPtr find = FindFirstStream(path, 0, out data, 0);
            if (find == new IntPtr(-1))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == 38 || error == 87 || error == 1) return; // no streams or filesystem does not support them
                throw new Win32Exception(error);
            }
            try
            {
                do { if (data.Name != "::$DATA") throw new IOException("文件含附加数据流，不使用跨卷复制，请用资源管理器处理"); }
                while (FindNextStream(find, out data));
                int error = Marshal.GetLastWin32Error(); if (error != 38) throw new Win32Exception(error);
            }
            finally { FindClose(find); }
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandle info);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, byte[] data, uint size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool MoveFileEx(string source, string target, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetFileTime(SafeFileHandle handle, ref System.Runtime.InteropServices.ComTypes.FILETIME creation, ref System.Runtime.InteropServices.ComTypes.FILETIME access, ref System.Runtime.InteropServices.ComTypes.FILETIME write);
        [DllImport("kernel32.dll", EntryPoint = "FindFirstStreamW", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr FindFirstStream(string path, int level, out StreamData data, uint flags);
        [DllImport("kernel32.dll", EntryPoint = "FindNextStreamW", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool FindNextStream(IntPtr find, out StreamData data);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool FindClose(IntPtr find);
    }
}
