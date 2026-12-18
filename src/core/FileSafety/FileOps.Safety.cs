using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Clover
{
    /// <summary>
    /// 所有会改动用户文件的操做的**唯一入口**。
    ///
    /// ── 为什么集中在这一个类 ──
    ///
    /// 界面层（src\ui）**不得直接调用** File.Move / File.Delete /
    /// Directory.Move / Directory.Delete / File.Replace。全部走这里：
    ///
    ///   · 删除必须进回收站（不能静默永久删除）
    ///   · 绝不覆盖已有文件
    ///   · 受保护目录要拒绝
    ///   · 失败只记日志、不重试、不删原文件
    ///   · 每次操作追加到 config\file-ops-log.json（只追加，超 1000 条裁剪最旧）
    ///
    /// ── 可注入 ──
    ///
    /// 系统调用通过 IFileSystem 接口封装，测试用 FakeFileSystem 替换，
    /// 这样 FileOpsTest 能在临时目录里验证全部逻辑，**不碰真实回收站**。
    /// </summary>
    public static partial class FileOps
    {
        /// <summary>
        /// 检查 path 从根到目标之间**每一个已存在的路径组件**是否带 ReparsePoint 属性。
        ///
        /// ── 为什么必须逐组件检查 ──
        ///
        /// 只查最后一层不够：`D:\safe\junction\to\Windows` 里，
        /// `to` 本身可能不是 Reparse Point，但它的父级 `junction` 是。
        /// 只查叶子会漏掉中间组件。
        ///
        /// ── 为什么不用 Path.GetFullPath 就够 ──
        ///
        /// GetFullPath 是纯字符串运算，只处理 `.` 和 `..`，
        /// 完全不碰文件系统，因此对 Junction / 符号链接零感知。
        /// 已实证：`C:\Users\All Users`（Junction → C:\ProgramData）
        /// 规范化后仍是 `C:\Users\All Users`。
        ///
        /// ── fail-closed ──
        ///
        /// 任何异常（权限不足 / IO 错误 / 路径过长）都返回 Indeterminate，
        /// 调用方据此**拒绝操作**。不退回原始字符串继续 —— 那正是漏洞来源。
        /// </summary>
        /// <param name="path">已规范化的绝对路径</param>
        public static PathSafety CheckPathSafety(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return PathSafety.Indeterminate;

                // 逐级向上，检查每个已存在的组件
                string cur = path.TrimEnd('\\');
                if (cur.Length == 0) return PathSafety.Indeterminate;

                // 防御性上限：正常路径不会超过 64 层
                for (int depth = 0; depth < 64; depth++)
                {
                    // 盘符根（"C:"）或 UNC 根（"\\\\server\\share"）→ 到此为止
                    if (cur.Length <= 2 || (cur.Length == 3 && cur[1] == ':' && cur[2] == '\\'))
                        break;
                    if (cur.StartsWith(@"\\\\"))
                    {
                        // UNC：检查到 \\\\server\\share 就不再往上
                        string[] parts = cur.TrimStart('\\').Split('\\');
                        if (parts.Length <= 2) break;
                    }

                    FileAttributes attr;
                    try
                    {
                        attr = File.GetAttributes(cur);
                    }
                    catch (FileNotFoundException)
                    {
                        // 这一层不存在：继续往上查父级
                        // （新建文件/新建文件夹的目标本来就不存在，其父级仍要检查）
                        string parent0 = Path.GetDirectoryName(cur);
                        if (string.IsNullOrEmpty(parent0) || parent0 == cur) break;
                        cur = parent0.TrimEnd('\\');
                        continue;
                    }
                    catch (DirectoryNotFoundException)
                    {
                        string parent0 = Path.GetDirectoryName(cur);
                        if (string.IsNullOrEmpty(parent0) || parent0 == cur) break;
                        cur = parent0.TrimEnd('\\');
                        continue;
                    }

                    if ((attr & FileAttributes.ReparsePoint) != 0)
                        return PathSafety.ReparsePoint;

                    string parent = Path.GetDirectoryName(cur);
                    if (string.IsNullOrEmpty(parent) || parent == cur) break;
                    cur = parent.TrimEnd('\\');
                }

                return PathSafety.Safe;
            }
            catch
            {
                // 任何未预期异常 → 无法确定 → 调用方必须拒绝
                return PathSafety.Indeterminate;
            }
        }

        /// <summary>
        /// 组合判定：路径安全 + 不受保护，才允许修改。
        ///
        /// 返回 null 表示允许；否则返回应报给用户的失败结果。
        /// </summary>
        static OpResult GuardPath(string fullPath, string what)
        {
            try
            {
                PathSafety ps = CheckPathSafety(fullPath);
                if (ps == PathSafety.ReparsePoint)
                    return OpResult.Fail(OpStatus.Protected,
                        "「" + what + "」路径上存在 Junction 或符号链接，已拒绝操作（防止绕过保护）");
                if (ps == PathSafety.Indeterminate)
                    return OpResult.Fail(OpStatus.Invalid,
                        "「" + what + "」无法确认路径安全（权限不足或路径异常），已拒绝操作");

                string dir = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
                if (IsProtected(dir))
                    return OpResult.Fail(OpStatus.Protected, "「" + what + "」所在位置受保护");

                return null;   // 允许
            }
            catch (Exception ex)
            {
                return OpResult.Fail(OpStatus.Invalid, "「" + what + "」路径检查失败：" + ex.Message);
            }
        }

        // ========== 受保护目录判定 ==========

        /// <summary>
        /// 该路径是否受保护（不能做修改类操作）。
        ///
        /// **判定必须精确**，不能用前缀匹配误伤用户文件夹下的 Desktop / Documents：
        ///
        ///   · 驱动器根（C:\）           → 精确匹配
        ///   · 用户文件夹根（C:\Users\x） → 只精确匹配，其下子目录不受保护
        ///   · Windows / Program Files / Program Files (x86) / ProgramData → 整棵树
        /// </summary>
        public static bool IsProtected(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return false;

                string p = path.TrimEnd('\\');
                if (p.Length == 0) return false;

                // ---- 1. 驱动器根：精确匹配 ----
                // "C:" 或 "C:\" 都算根；"C:\Users" 不算
                if (p.Length == 2 && p[1] == ':') return true;

                // ---- 2. 用户文件夹根：只精确匹配 ----
                // C:\Users\xxx → 保护；C:\Users\xxx\Desktop → 不保护
                string usersRoot = null;
                try
                {
                    string profile = Environment.GetFolderPath(
                        Environment.SpecialFolder.UserProfile);
                    if (!string.IsNullOrEmpty(profile))
                        usersRoot = profile.TrimEnd('\\');
                }
                catch { }

                if (!string.IsNullOrEmpty(usersRoot)
                    && string.Equals(p, usersRoot, StringComparison.OrdinalIgnoreCase))
                    return true;

                // ---- 3. 系统目录：整棵树 ----
                foreach (string sys in SystemTreeRoots())
                {
                    if (string.IsNullOrEmpty(sys)) continue;
                    string s = sys.TrimEnd('\\');
                    if (s.Length == 0) continue;

                    if (string.Equals(p, s, StringComparison.OrdinalIgnoreCase)) return true;
                    if (p.StartsWith(s + "\\", StringComparison.OrdinalIgnoreCase)) return true;
                }

                return false;
            }
            catch { return false; }
        }

        /// <summary>整棵树受保护的系统目录列表。</summary>
        static List<string> SystemTreeRoots()
        {
            List<string> list = new List<string>();
            try
            {
                string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (!string.IsNullOrEmpty(win)) list.Add(win);

                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (!string.IsNullOrEmpty(pf)) list.Add(pf);

                string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                if (!string.IsNullOrEmpty(pf86)) list.Add(pf86);

                // ProgramData 没有 SpecialFolder 枚举，用 CommonApplicationData 的父目录
                string cad = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                if (!string.IsNullOrEmpty(cad))
                {
                    // C:\ProgramData → 取 C:\ProgramData 本身
                    string parent = Path.GetDirectoryName(cad.TrimEnd('\\'));
                    string pd = Path.Combine(parent ?? cad, "ProgramData");
                    list.Add(pd);
                    list.Add(cad);   // 有些系统 CommonApplicationData 就是 ProgramData
                }
            }
            catch { }
            return list;
        }

        // ========== 路径规范化 ==========

        /// <summary>
        /// 路径规范化：
        ///   · GetFullPath 展开相对路径和 ".."（这是判保护前必须做的一步）
        ///   · 统一反斜杠（/ → \）
        ///   · 去掉尾部斜杠（但盘符根 D:\ 保留）
        ///   · 不做大小写转换（比较时用 OrdinalIgnoreCase）
        /// </summary>
        public static bool TryNormalize(string raw, out string normalized)
        {
            normalized = null;
            try
            {
                if (string.IsNullOrWhiteSpace(raw)) return false;

                string p = raw.Trim().Trim('"');
                if (p.Length == 0) return false;

                p = p.Replace('/', '\\');
                p = Path.GetFullPath(p);

                // 去尾部斜杠，但 "D:\" 这种盘符根要保留
                if (p.Length > 3 && p.EndsWith("\\")) p = p.TrimEnd('\\');

                if (p.Length == 0) return false;
                normalized = p;
                return true;
            }
            catch { return false; }
        }

        /// <summary>path 是不是 sourceRoot 本身（不能对来源文件夹做修改）。</summary>
        public static bool IsSourceRoot(string path, string sourceRoot)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(sourceRoot)) return false;
                return string.Equals(
                    path.TrimEnd('\\'), sourceRoot.TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>child 是否在 parent 内部（含深层子目录）。</summary>
        public static bool IsInside(string child, string parent)
        {
            try
            {
                if (string.IsNullOrEmpty(child) || string.IsNullOrEmpty(parent)) return false;
                string c = child.TrimEnd('\\');
                string p = parent.TrimEnd('\\');
                if (c.Length == 0 || p.Length == 0) return false;

                if (string.Equals(c, p, StringComparison.OrdinalIgnoreCase)) return true;
                return c.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        // ========== 日志（只追加，超 1000 条裁剪最旧）==========

        /// <summary>
        /// 追加一条操作日志。**写失败不影响操作**（调用方已经完成实际操作）。
        ///
        /// 记录内容：时间、操作、路径、结果。**不含文件内容**。
        /// </summary>
        static void Log(string op, string path, string result, string detail)
        {
            LogBatch(new List<object> { LogEntry(op, path, result, detail) });
        }

        static object LogEntry(string op, string path, string result, string detail)
        {
            Dictionary<string, object> entry = new Dictionary<string, object>();
            entry["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            entry["op"] = op ?? "";
            entry["path"] = path ?? "";
            entry["result"] = result ?? "";
            if (!string.IsNullOrEmpty(detail)) entry["detail"] = detail;
            return entry;
        }

        internal static Action<int> LogBatchWritten = delegate { };
        static void LogBatch(List<object> batch)
        {
            try
            {
                lock (logGate)
                {
                    if (string.IsNullOrEmpty(logPath) || batch == null || batch.Count == 0) return;
                    List<object> entries = ReadLogEntries();
                    entries.AddRange(batch);

                // 超过上限 → 裁剪最旧的
                    if (entries.Count > MaxLogEntries)
                        entries.RemoveRange(0, entries.Count - MaxLogEntries);

                    Dictionary<string, object> root = new Dictionary<string, object>();
                    root["ops"] = entries;

                    System.Web.Script.Serialization.JavaScriptSerializer ser =
                        new System.Web.Script.Serialization.JavaScriptSerializer();
                    ser.MaxJsonLength = int.MaxValue;
                    JsonIO.WriteResult written = JsonIO.WriteAtomic(logPath, ser.Serialize(root));
                    if (!written.Success) Warn("写 file-ops-log.json 失败: " + written.ErrorMessage);
                    try { LogBatchWritten(batch.Count); } catch { }
                }
            }
            catch (Exception ex)
            {
                // 日志失败不影响操作
                try { Warn("写 file-ops-log.json 失败: " + ex.Message); } catch { }
            }
        }

        /// <summary>读现有日志条目（损坏 → 空列表）。</summary>
        static List<object> ReadLogEntries()
        {
            List<object> list = new List<object>();
            try
            {
                if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath)) return list;

                string json = File.ReadAllText(logPath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json)) return list;

                System.Web.Script.Serialization.JavaScriptSerializer ser =
                    new System.Web.Script.Serialization.JavaScriptSerializer();
                ser.MaxJsonLength = int.MaxValue;
                Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(json);
                if (d == null) return list;

                object arr;
                if (!d.TryGetValue("ops", out arr) || arr == null) return list;

                foreach (object o in JsonIO.AsArray(arr))
                {
                    if (o != null) list.Add(o);
                }
            }
            catch { }
            return list;
        }

        /// <summary>读日志条目数（测试用）。</summary>
        public static int LogCount()
        {
            try { lock (logGate) return ReadLogEntries().Count; }
            catch { return 0; }
        }

        // ========== 真实实现 ==========

        /// <summary>真实的系统调用实现（生产用）。</summary>
        public class RealFileSystem : IFileSystem, IRecycleResults, IElevatedRecycleResults, IRequiredRecycleResults
        {
            List<ItemResult> IRequiredRecycleResults.RecycleOnlyWithResults(List<string> paths, IntPtr hwnd)
            {
                ShellFileOperation.RecycleBatch batch = ShellFileOperation.Recycle(paths, hwnd, false, true);
                if (!batch.Unavailable) return batch.Items;
                var failed = new List<ItemResult>();
                foreach (string path in paths) failed.Add(new ItemResult { Path = path, Outcome = ItemOutcome.Failed,
                    Message = "Windows 回收操作不可用，原文件已保留。" });
                return failed;
            }

            public List<ItemResult> RecycleWithResults(List<string> paths, IntPtr hwnd)
            {
                if (paths == null || paths.Count == 0) return new List<ItemResult>();
                ShellFileOperation.RecycleBatch batch = ShellFileOperation.Recycle(paths, hwnd);
                if (!batch.Unavailable) return batch.Items;

                // Compatibility fallback only when IFileOperation failed before
                // PerformOperations. Never repeat an operation after it may have run.
                if (CancellationRequested)
                {
                    List<ItemResult> canceled = new List<ItemResult>();
                    foreach (string path in paths) canceled.Add(new ItemResult { Path = path,
                        Outcome = ItemOutcome.Canceled, Message = "操作已取消，未执行兼容回收" });
                    return canceled;
                }
                return LegacyRecycleWithResults(paths, hwnd, batch.Error);
            }

            public List<ItemResult> RecycleElevatedWithResults(List<string> paths, IntPtr hwnd)
            {
                if (paths == null || paths.Count == 0) return new List<ItemResult>();
                ShellFileOperation.RecycleBatch batch = ShellFileOperation.Recycle(paths, hwnd, true);
                if (!batch.Unavailable) return batch.Items;

                // 提权路径绝不回退到 SHFileOperation 或 cmd 永久删除。COM 在执行前
                // 不可用时，逐项明确失败；一旦 PerformOperations 开始也不会重试。
                List<ItemResult> failed = new List<ItemResult>();
                foreach (string path in paths)
                    failed.Add(new ItemResult { Path = path, Outcome = ItemOutcome.Failed,
                        Message = string.IsNullOrEmpty(batch.Error) ? "无法启动提权回收操作" : batch.Error });
                return failed;
            }

            List<ItemResult> LegacyRecycleWithResults(List<string> paths, IntPtr hwnd, string reason)
            {
                DateTime start = DateTime.UtcNow;
                string error;
                bool ok = LegacyDeleteToRecycleBin(paths, hwnd, out error);
                List<RecycleReceipt> receipts = RecycleReceipt.Capture(paths, start, DateTime.UtcNow);
                List<ItemResult> result = new List<ItemResult>();
                foreach (string path in paths)
                {
                    // SHFileOperation provides no per-item receipt on failure. A vanished
                    // source is NOT evidence of recycling; never grant it an undo entry.
                    bool exists = PathExists(path);
                    RecycleReceipt receipt = receipts.Find(r => RecycleReceipt.SamePath(r.OriginalPath, path));
                    result.Add(new ItemResult { Path = path, Receipt = receipt, Outcome = ok && receipt != null ? ItemOutcome.Succeeded
                        : !exists ? ItemOutcome.Unconfirmed : error == "操作被取消" ? ItemOutcome.Canceled
                        : ItemOutcome.Failed, Message = error ?? reason });
                }
                return result;
            }

            public bool DeleteToRecycleBin(List<string> paths, IntPtr hwnd, out string error)
            {
                error = null;
                try
                {
                    if (paths == null || paths.Count == 0) return true;

                    List<ItemResult> results = RecycleWithResults(paths, hwnd);
                    if (results.Count != paths.Count)
                    {
                        error = "没有取得完整的逐项回收结果";
                        return false;
                    }
                    foreach (ItemResult result in results)
                    {
                        if (result != null && result.Outcome == ItemOutcome.Succeeded) continue;
                        error = result == null ? "没有取得逐项回收结果"
                            : string.IsNullOrEmpty(result.Message) ? "回收未完成" : result.Message;
                        return false;
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }

            bool LegacyDeleteToRecycleBin(List<string> paths, IntPtr hwnd, out string error)
            {
                error = null;
                try
                {
                    if (paths == null || paths.Count == 0) return true;

                    // SHFileOperation + FOF_ALLOWUNDO：移到回收站
                    //             + FOF_WANTNUKEWARNING：如果确实无法进回收站，
                    //               系统会弹「将永久删除」警告，而不是静默删掉
                    //             + FOF_NOCONFIRMATION 之外不要再加别的，避免绕过确认
                    SHFILEOPSTRUCT op = new SHFILEOPSTRUCT();
                    op.hwnd = hwnd;
                    op.wFunc = FO_DELETE;
                    op.pFrom = BuildDoubleNullTerminated(paths);
                    op.pTo = null;
                    op.fFlags = FOF_ALLOWUNDO | FOF_WANTNUKEWARNING
                        | FOF_NOERRORUI | FOF_NOCONFIRMMKDIR;

                    int r = SHFileOperation(ref op);
                    if (r != 0)
                    {
                        error = "系统返回错误码 " + r;
                        return false;
                    }
                    if (op.fAnyOperationsAborted)
                    {
                        error = "操作被取消";
                        return false;
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }

            public bool MoveWithinVolume(string src, string dst, out string error)
            {
                error = null;
                try
                {
                    if (Directory.Exists(src)) Directory.Move(src, dst);
                    else File.Move(src, dst);
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }

            public bool MoveAcrossVolume(string src, string dst, IntPtr hwnd, out string error)
            {
                error = null;
                try
                {
                    // IFileOperation preserves Shell move semantics and provides an
                    // actual per-item completion HRESULT through the progress sink.
                    ShellFileOperation.MoveResult move = ShellFileOperation.Move(src, dst, hwnd);
                    if (!move.Unavailable)
                    {
                        error = move.Error;
                        return move.Success;
                    }

                    // Compatibility fallback is allowed only before the COM operation
                    // reached PerformOperations.
                    return LegacyMoveAcrossVolume(src, dst, hwnd, out error);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }

            bool LegacyMoveAcrossVolume(string src, string dst, IntPtr hwnd, out string error)
            {
                error = null;
                try
                {
                    SHFILEOPSTRUCT op = new SHFILEOPSTRUCT();
                    op.hwnd = hwnd;
                    op.wFunc = FO_MOVE;
                    op.pFrom = BuildDoubleNullTerminated(new List<string> { src });
                    op.pTo = dst + "\0\0";
                    op.fFlags = FOF_NOCONFIRMMKDIR;

                    int r = SHFileOperation(ref op);
                    if (r != 0)
                    {
                        error = "系统返回错误码 " + r;
                        return false;
                    }
                    if (op.fAnyOperationsAborted)
                    {
                        error = "操作被取消";
                        return false;
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }

            public bool CreateDirectory(string path, out string error)
            {
                error = null;
                try
                {
                    Directory.CreateDirectory(path);
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }

            public bool FileExists(string path)
            {
                try { return File.Exists(path); } catch { return false; }
            }

            public bool DirectoryExists(string path)
            {
                try { return Directory.Exists(path); } catch { return false; }
            }

            public bool PathExists(string path)
            {
                try { return File.Exists(path) || Directory.Exists(path); }
                catch { return false; }
            }

            public bool IsSameVolume(string a, string b)
            {
                try
                {
                    string ra = VolumeRoot(a), rb = VolumeRoot(b);
                    return string.Equals(ra, rb, StringComparison.OrdinalIgnoreCase);
                }
                catch { return false; }
            }

            public string VolumeRoot(string path)
            {
                try
                {
                    if (string.IsNullOrEmpty(path)) return "";
                    string r = Path.GetPathRoot(path);
                    return r ?? "";
                }
                catch { return ""; }
            }

            public DriveType GetDriveType(string volumeRoot)
            {
                try
                {
                    if (string.IsNullOrEmpty(volumeRoot)) return DriveType.Unknown;
                    return new DriveInfo(volumeRoot).DriveType;
                }
                catch { return DriveType.Unknown; }
            }

            /// <summary>SHFileOperation 要求以 \0 分隔、\0\0 结尾的双 null 串。</summary>
            static string BuildDoubleNullTerminated(List<string> paths)
            {
                StringBuilder sb = new StringBuilder();
                foreach (string p in paths)
                {
                    if (string.IsNullOrEmpty(p)) continue;
                    sb.Append(p);
                    sb.Append('\0');
                }
                sb.Append('\0');
                return sb.ToString();
            }

            // ---- P/Invoke ----

            const uint FO_DELETE = 0x0003;
            const uint FO_MOVE = 0x0001;

            const ushort FOF_ALLOWUNDO = 0x0040;         // 进回收站
            const ushort FOF_WANTNUKEWARNING = 0x4000;   // 无法进回收站时警告
            const ushort FOF_NOCONFIRMMKDIR = 0x0200;
            const ushort FOF_NOERRORUI = 0x0400;

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            struct SHFILEOPSTRUCT
            {
                public IntPtr hwnd;
                public uint wFunc;
                public string pFrom;
                public string pTo;
                public ushort fFlags;
                [MarshalAs(UnmanagedType.Bool)]
                public bool fAnyOperationsAborted;
                public IntPtr hNameMappings;
                public string lpszProgressTitle;
            }

            [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
            static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);
        }
    }
}
