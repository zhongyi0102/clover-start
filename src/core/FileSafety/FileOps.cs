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
        // ========== 可注入的系统调用 ==========

        /// <summary>系统文件操作的抽象。测试替换成假实现。</summary>
        public interface IFileSystem
        {
            /// <summary>移到回收站。返回 true = 成功。</summary>
            bool DeleteToRecycleBin(List<string> paths, IntPtr hwnd, out string error);

            /// <summary>同卷移动（系统重命名式，不复制）。</summary>
            bool MoveWithinVolume(string src, string dst, out string error);

            /// <summary>跨卷移动（交给系统文件操作，不自己复制再删除）。</summary>
            bool MoveAcrossVolume(string src, string dst, IntPtr hwnd, out string error);

            /// <summary>新建目录。</summary>
            bool CreateDirectory(string path, out string error);

            bool FileExists(string path);
            bool DirectoryExists(string path);
            bool PathExists(string path);

            /// <summary>两个路径是否在同一卷。</summary>
            bool IsSameVolume(string a, string b);

            /// <summary>卷根（"C:\" / "D:\"）。</summary>
            string VolumeRoot(string path);

            /// <summary>驱动器类型（Fixed / Removable / Network / ...）。</summary>
            DriveType GetDriveType(string volumeRoot);
        }

        public enum ItemOutcome { Succeeded, Failed, Canceled, Unconfirmed }
        public class ItemResult
        {
            public string Path;
            public ItemOutcome Outcome;
            public string Message;
            public int ErrorCode;
            public RecycleReceipt Receipt;
        }
        // Optional richer contract; existing filesystem adapters remain compatible.
        public interface IRecycleResults
        {
            List<ItemResult> RecycleWithResults(List<string> paths, IntPtr hwnd);
        }
        public interface IElevatedRecycleResults
        {
            List<ItemResult> RecycleElevatedWithResults(List<string> paths, IntPtr hwnd);
        }
        internal interface IRequiredRecycleResults
        {
            List<ItemResult> RecycleOnlyWithResults(List<string> paths, IntPtr hwnd);
        }

        /// <summary>当前使用的实现。测试替换它。</summary>
        public static IFileSystem Fs = new RealFileSystem();

        /// <summary>告警回调（core 层不直接依赖 UI 的日志）。</summary>
        public static Action<string> Warn = delegate { };

        /// <summary>日志文件路径（由 Init 设置）。</summary>
        static string logPath;
        static readonly object logGate = new object();
        internal static bool CancellationRequested
        {
            get { return FileOperationLifetime.CancellationRequested; }
        }

        /// <summary>停止接受新批次；已提交的 Shell 操作协作式取消并保留回执。</summary>
        public static void RequestShutdown() { FileOperationLifetime.RequestShutdown(); }

        public static bool WaitForPending(int milliseconds)
        {
            return FileOperationLifetime.WaitForPending(milliseconds);
        }

        /// <summary>日志最多保留多少条。</summary>
        public const int MaxLogEntries = 1000;

        /// <summary>初始化（设置日志路径）。</summary>
        public static void Init(string baseDir)
        {
            lock (logGate)
            {
                try
                {
                    logPath = string.IsNullOrEmpty(baseDir)
                        ? null
                        : Path.Combine(baseDir, "config", "file-ops-log.json");
                }
                catch { logPath = null; }
            }
        }

        // ========== 结果类型 ==========

        public enum OpStatus
        {
            Ok = 0,
            /// <summary>名称为空。</summary>
            EmptyName,
            /// <summary>含非法字符 \ / : * ? " < > |</summary>
            InvalidChars,
            /// <summary>末尾是点或空格。</summary>
            TrailingDotOrSpace,
            /// <summary>保留名（CON/PRN/AUX/NUL/COM1-9/LPT1-9）。</summary>
            ReservedName,
            /// <summary>超过 255 字符。</summary>
            NameTooLong,
            /// <summary>目标已存在（不区分大小写）。</summary>
            AlreadyExists,
            /// <summary>路径不存在。</summary>
            NotFound,
            /// <summary>受保护目录。</summary>
            Protected,
            /// <summary>该位置没有回收站（可移动盘 / 网络盘）。</summary>
            NoRecycleBin,
            /// <summary>不能对来源文件夹本身做修改。</summary>
            SourceRoot,
            /// <summary>不能把文件夹粘贴到它自己的子目录。</summary>
            IntoItself,
            /// <summary>系统调用失败。</summary>
            Failed,
            /// <summary>参数非法。</summary>
            Invalid,
            Partial,
            Canceled,
            Unconfirmed,
        }

        /// <summary>一次操作的结果。</summary>
        public class OpResult
        {
            public OpStatus Status = OpStatus.Ok;
            /// <summary>给用户看的一句话（失败原因）。</summary>
            public string Message = "";
            /// <summary>成功时的产物路径（重命名/新建）。</summary>
            public string Path = "";
            /// <summary>成功处理的条数（批量删除/粘贴）。</summary>
            public int Count;
            public List<ItemResult> Items = new List<ItemResult>();

            public bool Ok { get { return Status == OpStatus.Ok; } }

            public static OpResult Fail(OpStatus s, string msg)
            {
                OpResult r = new OpResult();
                r.Status = s;
                r.Message = msg ?? "";
                return r;
            }

            public static OpResult Success(string path, int count)
            {
                OpResult r = new OpResult();
                r.Status = OpStatus.Ok;
                r.Path = path ?? "";
                r.Count = count;
                return r;
            }
        }

        // ========== 重命名 ==========

        /// <summary>
        /// 重命名（不移动、不覆盖）。
        ///
        /// 校验顺序：空 → 长度 → 非法字符 → 末尾点/空格 → 保留名 → 同名 → 受保护 → 来源根
        /// </summary>
        public static OpResult Rename(string path, string newName, string sourceRoot)
        {
            try
            {
                // ★ 先规范化：Path.GetDirectoryName 不会解析 ".."，
                //   传 "C:\Temp\..\Windows\a.txt" 时 dir 会是 "C:\Temp\..\Windows"，
                //   而 IsProtected 是字符串前缀匹配 —— 保护就绕过去了。
                //   必须先 GetFullPath 再判保护。
                string full;
                if (!TryNormalize(path, out full))
                    return OpResult.Fail(OpStatus.Invalid, "路径无效");

                if (!Fs.PathExists(full))
                    return OpResult.Fail(OpStatus.NotFound, "路径不存在");

                OpResult v = ValidateName(newName);
                if (!v.Ok) return v;

                string name = (newName ?? "").Trim();
                string dir = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(dir))
                    return OpResult.Fail(OpStatus.Invalid, "无法确定父目录");

                // 不能对来源文件夹本身做修改
                if (IsSourceRoot(full, sourceRoot))
                    return OpResult.Fail(OpStatus.SourceRoot,
                        "不能修改来源文件夹本身；想去掉它请用「移除」");

                // ★ Reparse Point 检查：逐组件确认路径上没有 Junction / 符号链接。
                //   任何可疑（含无法确认）都拒绝 —— 不退回原始字符串继续。
                PathSafety ps = CheckPathSafety(full);
                if (ps == PathSafety.ReparsePoint)
                    return OpResult.Fail(OpStatus.Protected,
                        "路径上存在 Junction 或符号链接，已拒绝重命名（防止绕过保护）");
                if (ps == PathSafety.Indeterminate)
                    return OpResult.Fail(OpStatus.Invalid,
                        "无法确认路径安全（权限不足或路径异常），已拒绝重命名");

                // 受保护目录（用规范化后的真实父目录）
                if (IsProtected(dir))
                    return OpResult.Fail(OpStatus.Protected, "此位置受保护，不能重命名");

                string dst = Path.Combine(dir, name);

                // 规范化后重新比较：path 可能是 "C:\a\.\b.txt"，full 是 "C:\a\b.txt"
                bool sameIgnoringCase = string.Equals(full, dst, StringComparison.OrdinalIgnoreCase);
                bool exactlySame = string.Equals(full, dst, StringComparison.Ordinal);

                if (exactlySame)
                    return OpResult.Fail(OpStatus.AlreadyExists, "名称没有变化");

                // 目标已存在 → 拒绝
                // 例外：仅大小写变化（a.txt → A.txt）在 Windows 上是允许的，
                // 但必须确认目标不是"另一个文件"—— 大小写不敏感比较相等即视为同一个。
                if (Fs.PathExists(dst))
                {
                    if (!sameIgnoringCase)
                        return OpResult.Fail(OpStatus.AlreadyExists,
                            "「" + name + "」已存在，不会覆盖");
                    // sameIgnoringCase 且不是 exactlySame → 仅大小写变化，允许
                }


                // 仅大小写变化：Windows 上直接 Move 到"同名不同大小写"会失败，
                // 需要先改成一个临时名再改成目标名。
                if (sameIgnoringCase && !exactlySame)
                {
                    string tmp = Path.Combine(dir, Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp-rename");
                    string err;
                    if (!Fs.MoveWithinVolume(full, tmp, out err))
                    {
                        Log("rename", full, "failed", err);
                        return OpResult.Fail(OpStatus.Failed, "重命名失败：" + err);
                    }
                    if (!Fs.MoveWithinVolume(tmp, dst, out err))
                    {
                        // 回滚
                        string err2;
                        Fs.MoveWithinVolume(tmp, full, out err2);
                        Log("rename", full, "failed", err);
                        return OpResult.Fail(OpStatus.Failed, "重命名失败：" + err);
                    }
                    Log("rename", full, "ok", dst);
                    return OpResult.Success(dst, 1);
                }

                string e2;
                if (!Fs.MoveWithinVolume(full, dst, out e2))
                {
                    Log("rename", full, "failed", e2);
                    return OpResult.Fail(OpStatus.Failed, "重命名失败：" + e2);
                }

                Log("rename", full, "ok", dst);
                return OpResult.Success(dst, 1);
            }
            catch (Exception ex)
            {
                Log("rename", path, "failed", ex.Message);   // catch 里用原始入参（full 可能未赋值）
                return OpResult.Fail(OpStatus.Failed, "重命名失败：" + ex.Message);
            }
        }

        /// <summary>校验一个文件名（不含路径）。</summary>
        public static OpResult ValidateName(string name)
        {
            try
            {
                if (string.IsNullOrEmpty(name) || name.Trim().Length == 0)
                    return OpResult.Fail(OpStatus.EmptyName, "名称不能为空");

                // 先查末尾点/空格 —— 必须在 Trim 之前，
                // 否则 "abc " 被 Trim 成 "abc" 就永远查不出来了。
                // Windows 上 "abc." 和 "abc " 实际会创建成 "abc"，导致名字与用户输入不符。
                if (name.EndsWith(".") || name.EndsWith(" "))
                    return OpResult.Fail(OpStatus.TrailingDotOrSpace,
                        "名称不能以点或空格结尾");

                string n = name.Trim();

                if (n.Length > 255)
                    return OpResult.Fail(OpStatus.NameTooLong, "名称不能超过 255 个字符");

                // 非法字符
                char[] bad = new char[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };
                foreach (char c in bad)
                {
                    if (n.IndexOf(c) >= 0)
                        return OpResult.Fail(OpStatus.InvalidChars,
                            "名称不能包含 \\ / : * ? \" < > |");
                }
                // 控制字符
                foreach (char c in n)
                {
                    if (c < 32)
                        return OpResult.Fail(OpStatus.InvalidChars, "名称不能包含控制字符");
                }

                // 保留名：CON PRN AUX NUL COM1-9 LPT1-9（扩展名不算，CON.txt 也保留）
                string stem = n;
                int dot = n.IndexOf('.');
                if (dot > 0) stem = n.Substring(0, dot);
                stem = stem.Trim().ToUpperInvariant();

                if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL")
                    return OpResult.Fail(OpStatus.ReservedName,
                        "「" + stem + "」是系统保留名，不能使用");

                if (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")))
                {
                    char d = stem[3];
                    if (d >= '1' && d <= '9')
                        return OpResult.Fail(OpStatus.ReservedName,
                            "「" + stem + "」是系统保留名，不能使用");
                }

                return OpResult.Success(null, 0);
            }
            catch (Exception ex)
            {
                return OpResult.Fail(OpStatus.Invalid, "名称校验失败：" + ex.Message);
            }
        }

        // ========== 删除 ==========

        /// <summary>
        /// 删除（走回收站）。批量。
        ///
        /// **调用方必须先弹自己的确认框**（显示文件名或数量 + 「将移到回收站」）。
        /// 这里不再弹确认 —— 只做「能不能删」的判定和实际删除。
        /// </summary>
        public static OpResult Delete(List<string> paths, string sourceRoot, IntPtr hwnd)
        {
            return DeleteCore(paths, sourceRoot, hwnd, false);
        }

        internal static OpResult RecycleOnly(List<string> paths, IntPtr hwnd)
        {
            return DeleteCore(paths, null, hwnd, false, requireRecycle: true);
        }

        /// <summary>
        /// 通过 Shell 的按需提权界面移到回收站。仅应传入普通删除中明确返回
        /// Access Denied 的项目；不会降级为永久删除，也不会在结果不明时重试。
        /// </summary>
        public static OpResult DeleteElevated(List<string> paths, string sourceRoot, IntPtr hwnd)
        {
            return DeleteCore(paths, sourceRoot, hwnd, true);
        }

        /// <summary>整批预检、Shell 和日志都在专用 STA 执行；调用方不用阻塞 UI。</summary>
        public static async Task<OpResult> DeleteAsync(List<string> paths, string sourceRoot, IntPtr hwnd,
            bool elevated = false, Func<bool> canceled = null, Func<string> locationProblem = null)
        {
            List<string> snapshot = paths == null ? null : new List<string>(paths);
            try
            {
                return await FileOperationLifetime.RunStaAsync("回收 " + (snapshot == null ? "" : string.Join("|", snapshot.ToArray())), delegate
                {
                    return DeleteCore(snapshot, sourceRoot, hwnd, elevated, locationProblem: locationProblem);
                }, canceled).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return OpResult.Fail(OpStatus.Canceled, "文件操作已停止，未提交到系统"); }
            catch (Exception ex)
            {
                return OpResult.Fail(OpStatus.Failed, "无法启动文件操作：" + ex.Message);
            }
        }

        static OpResult DeleteCore(List<string> paths, string sourceRoot, IntPtr hwnd, bool elevated, bool requireRecycle = false, Func<string> locationProblem = null)
        {
            FileOperationLifetime.Scope scope = null;
            try
            {
                scope = FileOperationLifetime.Enter("回收 " + (paths == null ? "" : string.Join("|", paths.ToArray())));
                if (paths == null || paths.Count == 0)
                    return OpResult.Fail(OpStatus.Invalid, "没有选中任何项目");

                // ---- 逐个校验，任何一个不合格就整批拒绝（不做半途而废的删除）----
                // 规范化后的路径单独收集：实际删除和日志都用它，
                // 否则 "C:\Temp\..\Windows\a.dll" 会绕过 IsProtected 的前缀匹配。
                List<string> norm = new List<string>();

                foreach (string raw in paths)
                {
                    if (CancellationRequested)
                        return OpResult.Fail(OpStatus.Canceled, "文件操作已取消，未提交到系统");
                    string p;
                    if (!TryNormalize(raw, out p))
                        return OpResult.Fail(OpStatus.Invalid, "路径无效：" + raw);

                    if (!Fs.PathExists(p))
                        return OpResult.Fail(OpStatus.NotFound, "路径不存在：" + raw);

                    if (IsSourceRoot(p, sourceRoot))
                        return OpResult.Fail(OpStatus.SourceRoot,
                            "不能删除来源文件夹本身；想去掉它请用「移除」");

                    // ★ Reparse Point 检查（fail-closed）
                    PathSafety ps = CheckPathSafety(p);
                    if (ps == PathSafety.ReparsePoint)
                        return OpResult.Fail(OpStatus.Protected,
                            "「" + Path.GetFileName(p) + "」路径上存在 Junction 或符号链接，已拒绝删除");
                    if (ps == PathSafety.Indeterminate)
                        return OpResult.Fail(OpStatus.Invalid,
                            "无法确认「" + Path.GetFileName(p) + "」路径安全，已拒绝删除");

                    string dir = Path.GetDirectoryName(p);
                    if (IsProtected(dir))
                        return OpResult.Fail(OpStatus.Protected,
                            "「" + Path.GetFileName(p) + "」所在位置受保护，不能删除");

                    // 可移动盘 / 网络盘：没有回收站
                    string vol = Fs.VolumeRoot(p);
                    DriveType dt = Fs.GetDriveType(vol);
                    if (dt == DriveType.Removable || dt == DriveType.Network)
                        return OpResult.Fail(OpStatus.NoRecycleBin,
                            "此位置没有回收站（" + vol + "），不能删除");

                    norm.Add(p);
                }

                if (CancellationRequested)
                    return OpResult.Fail(OpStatus.Canceled, "文件操作已取消，未提交到系统");
                string issue = locationProblem == null ? null : locationProblem();
                if (issue != null) return OpResult.Fail(OpStatus.NotFound, issue);
                List<ItemResult> outcomes;
                if (requireRecycle)
                {
                    var recycle = Fs as IRequiredRecycleResults;
                    if (recycle == null) return OpResult.Fail(OpStatus.NoRecycleBin, "无法确认可移到回收站，已取消。");
                    outcomes = recycle.RecycleOnlyWithResults(norm, hwnd);
                }
                else if (elevated)
                {
                    IElevatedRecycleResults elevatedFs = Fs as IElevatedRecycleResults;
                    if (elevatedFs == null)
                        return OpResult.Fail(OpStatus.Failed, "当前文件操作实现不支持提权回收");
                    outcomes = elevatedFs.RecycleElevatedWithResults(norm, hwnd);
                }
                else
                {
                    IRecycleResults detailed = Fs as IRecycleResults;
                    if (detailed != null) outcomes = detailed.RecycleWithResults(norm, hwnd);
                    else
                    {
                        string err;
                        bool ok = Fs.DeleteToRecycleBin(norm, hwnd, out err);
                        outcomes = new List<ItemResult>();
                        foreach (string path in norm)
                            outcomes.Add(new ItemResult { Path = path, Outcome = ok ? ItemOutcome.Succeeded
                                : Fs.PathExists(path) ? ItemOutcome.Failed : ItemOutcome.Unconfirmed, Message = err });
                    }
                }
                OpResult result = ReconcileDelete(norm, outcomes);
                if (!result.Ok) scope.Fail();
                return result;
            }
            catch (OperationCanceledException) { return OpResult.Fail(OpStatus.Canceled, "文件操作已停止，未提交到系统"); }
            catch (Exception ex)
            {
                if (scope != null) scope.Fail();
                Log("delete", paths == null ? "" : string.Join("|", paths.ToArray()),
                    "failed", ex.Message);
                return OpResult.Fail(OpStatus.Failed, "删除失败：" + ex.Message);
            }
            finally { if (scope != null) scope.Dispose(); }
        }

        internal static OpResult ReconcileDelete(List<string> requested, List<ItemResult> reported)
        {
            OpResult result = new OpResult();
            int failed = 0, canceled = 0, unknown = 0;
            string detail = null;
            List<object> logs = new List<object>();
            foreach (string path in requested)
            {
                ItemResult match = null;
                if (reported != null) foreach (ItemResult item in reported)
                {
                    if (item == null || !string.Equals(path, item.Path, StringComparison.OrdinalIgnoreCase)) continue;
                    if (match != null) { match = null; break; } // Ambiguous duplicate report is not proof.
                    match = item;
                }
                ItemResult outcome = new ItemResult { Path = path,
                    Outcome = match == null ? ItemOutcome.Unconfirmed : match.Outcome,
                    Message = match == null ? "没有逐项确认结果" : match.Message,
                    ErrorCode = match == null ? 0 : match.ErrorCode,
                    Receipt = match == null ? null : match.Receipt };
                result.Items.Add(outcome);
                if (outcome.Outcome == ItemOutcome.Succeeded) result.Count++;
                else if (outcome.Outcome == ItemOutcome.Canceled) canceled++;
                else if (outcome.Outcome == ItemOutcome.Failed) failed++;
                else unknown++;
                if (detail == null && !string.IsNullOrEmpty(outcome.Message)) detail = outcome.Message;
                logs.Add(LogEntry("delete", path, outcome.Outcome.ToString().ToLowerInvariant(), outcome.Message));
            }
            LogBatch(logs);
            result.Status = result.Count == requested.Count ? OpStatus.Ok : result.Count > 0 ? OpStatus.Partial
                : unknown > 0 ? OpStatus.Unconfirmed : canceled > 0 ? OpStatus.Canceled : OpStatus.Failed;
            result.Message = "已移到回收站 " + result.Count + " 项，失败 " + failed + " 项，取消 " + canceled
                + " 项，未确认 " + unknown + " 项。" + (detail == null ? "" : "\r\n" + detail)
                + (unknown > 0 ? "\r\n未确认项目不会加入撤销，请检查原位置和回收站。" : "");
            return result;
        }

        public static bool IsAccessDenied(ItemResult result)
        {
            if (result == null || result.Outcome != ItemOutcome.Failed) return false;
            uint error = unchecked((uint)result.ErrorCode);
            return error == 0x80070005u || error == 0x80030005u;
        }

        // ========== 剪切 / 粘贴 ==========

    }
}
