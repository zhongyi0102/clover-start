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
        /// 剪切：把路径列表 + Preferred DropEffect=Move 放进剪贴板。
        /// 真正的移动发生在 Paste。
        /// </summary>
        public static OpResult Cut(List<string> paths, string sourceRoot)
        {
            try
            {
                if (paths == null || paths.Count == 0)
                    return OpResult.Fail(OpStatus.Invalid, "没有选中任何项目");

                foreach (string raw in paths)
                {
                    // 与 Delete / Paste 一致：先规范化再判保护，
                    // 否则 "C:\Temp\..\Windows" 这类路径会绕过前缀匹配。
                    string p;
                    if (!TryNormalize(raw, out p))
                        return OpResult.Fail(OpStatus.Invalid, "路径无效：" + raw);

                    if (!Fs.PathExists(p))
                        return OpResult.Fail(OpStatus.NotFound, "路径不存在：" + raw);

                    if (IsSourceRoot(p, sourceRoot))
                        return OpResult.Fail(OpStatus.SourceRoot,
                            "不能剪切来源文件夹本身；想去掉它请用「移除」");

                    // ★ Reparse Point 检查（fail-closed）
                    PathSafety ps = CheckPathSafety(p);
                    if (ps == PathSafety.ReparsePoint)
                        return OpResult.Fail(OpStatus.Protected,
                            "「" + Path.GetFileName(p) + "」路径上存在 Junction 或符号链接，已拒绝剪切");
                    if (ps == PathSafety.Indeterminate)
                        return OpResult.Fail(OpStatus.Invalid,
                            "无法确认「" + Path.GetFileName(p) + "」路径安全，已拒绝剪切");

                    string dir = Path.GetDirectoryName(p);
                    if (IsProtected(dir))
                        return OpResult.Fail(OpStatus.Protected,
                            "「" + Path.GetFileName(p) + "」所在位置受保护，不能剪切");
                }

                return OpResult.Success(null, paths.Count);
            }
            catch (Exception ex)
            {
                return OpResult.Fail(OpStatus.Failed, "剪切失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 粘贴到 destDir。
        ///
        /// 规则：
        ///   · 同卷 → 系统重命名式移动（快，不复制）
        ///   · 跨卷 → 交给系统文件操作（不自己复制再删除）
        ///   · 目标已存在 → **拒绝**（不覆盖）
        ///   · 禁止把文件夹粘贴到它自己的子目录里
        /// </summary>
        public static OpResult Paste(List<string> paths, string destDir, IntPtr hwnd)
        {
            FileOperationLifetime.Scope scope = null;
            try
            {
                scope = FileOperationLifetime.Enter("粘贴移动 → " + destDir);
                if (paths == null || paths.Count == 0)
                    return OpResult.Fail(OpStatus.Invalid, "剪贴板里没有可粘贴的项目");

                // ★ 目标目录先规范化：Path 前缀匹配判保护时，
                //   未规范化的 "C:\Temp\..\Windows" 会绕过 IsProtected。
                //   规范化失败直接拒绝 —— 不猜用户想粘到哪。
                string dest;
                if (!TryNormalize(destDir, out dest))
                    return OpResult.Fail(OpStatus.Invalid, "目标路径无效：" + destDir);

                if (!Fs.DirectoryExists(dest))
                    return OpResult.Fail(OpStatus.NotFound, "目标文件夹不存在");

                // ★ 目标目录 Reparse Point 检查（fail-closed）
                PathSafety psDest = CheckPathSafety(dest);
                if (psDest == PathSafety.ReparsePoint)
                    return OpResult.Fail(OpStatus.Protected,
                        "目标目录路径上存在 Junction 或符号链接，已拒绝粘贴（防止绕过保护）");
                if (psDest == PathSafety.Indeterminate)
                    return OpResult.Fail(OpStatus.Invalid,
                        "无法确认目标目录路径安全，已拒绝粘贴");

                if (IsProtected(dest))
                    return OpResult.Fail(OpStatus.Protected, "目标位置受保护，不能粘贴");

                // ---- 先全部预检，任何一个不合格就整批拒绝 ----
                List<string[]> plan = new List<string[]>();

                foreach (string rawSrc in paths)
                {
                    // 源路径同样规范化（"C:\a\..\b" 与 "C:\b" 要视为同一个）
                    string src;
                    if (!TryNormalize(rawSrc, out src))
                        return OpResult.Fail(OpStatus.Invalid, "源路径无效：" + rawSrc);

                    if (!Fs.PathExists(src))
                        return OpResult.Fail(OpStatus.NotFound, "源路径不存在：" + rawSrc);

                    // ★ 源路径 Reparse Point 检查（fail-closed）—— 不能只保护目标而漏掉源
                    PathSafety psSrc = CheckPathSafety(src);
                    if (psSrc == PathSafety.ReparsePoint)
                        return OpResult.Fail(OpStatus.Protected,
                            "源「" + rawSrc + "」路径上存在 Junction 或符号链接，已拒绝粘贴");
                    if (psSrc == PathSafety.Indeterminate)
                        return OpResult.Fail(OpStatus.Invalid,
                            "无法确认源「" + rawSrc + "」路径安全，已拒绝粘贴");

                    string name = Path.GetFileName(src.TrimEnd('\\'));
                    if (string.IsNullOrEmpty(name))
                        return OpResult.Fail(OpStatus.Invalid, "无法确定名称：" + src);

                    string dst = Path.Combine(dest, name);

                    // 禁止把文件夹粘贴到它自己的子目录
                    if (Fs.DirectoryExists(src) && IsInside(dest, src))
                        return OpResult.Fail(OpStatus.IntoItself,
                            "不能把「" + name + "」粘贴到它自己的子目录里");

                    // 源和目标是同一个位置 → 无需操作
                    if (string.Equals(
                        Path.GetDirectoryName(src.TrimEnd('\\')), dest,
                        StringComparison.OrdinalIgnoreCase))
                        return OpResult.Fail(OpStatus.AlreadyExists, "已经在目标位置了");

                    // 目标已存在 → 拒绝（绝不覆盖）
                    if (Fs.PathExists(dst))
                        return OpResult.Fail(OpStatus.AlreadyExists,
                            "「" + name + "」在目标位置已存在，不会覆盖");

                    plan.Add(new string[] { src, dst });
                }

                // ---- 执行 ----
                int done = 0;
                foreach (string[] pair in plan)
                {
                    if (CancellationRequested) return OpResult.Fail(OpStatus.Canceled, "移动已停止，未完成项保留原处（已完成 " + done + " 项）");
                    string src = pair[0], dst = pair[1];
                    string err;

                    bool ok;
                    if (Fs.IsSameVolume(src, dst))
                    {
                        // 同卷：系统重命名式移动
                        ok = Fs.MoveWithinVolume(src, dst, out err);
                    }
                    else
                    {
                        // 跨卷：交给系统文件操作
                        ok = Fs.MoveAcrossVolume(src, dst, hwnd, out err);
                    }

                    if (!ok)
                    {
                        Log("paste", src, "failed", err);
                        return OpResult.Fail(OpStatus.Failed,
                            "移动「" + Path.GetFileName(src) + "」失败：" + err
                            + (done > 0 ? "（已完成 " + done + " 项）" : ""));
                    }
                    done++;
                }

                Log("paste", dest, "ok", done + " 项");
                return OpResult.Success(dest, done);
            }
            catch (Exception ex)
            {
                if (scope != null) scope.Fail();
                Log("paste", destDir, "failed", ex.Message);
                return OpResult.Fail(OpStatus.Failed, "粘贴失败：" + ex.Message);
            }
            finally { if (scope != null) scope.Dispose(); }
        }

        // ========== 新建文件夹 ==========

        /// <summary>
        /// 在 dir 里新建文件夹。默认名「新建文件夹」，重名加序号 (2)(3)…
        /// 返回创建的完整路径。
        /// </summary>
        public static OpResult NewFolder(string dir)
        {
            try
            {
                if (string.IsNullOrEmpty(dir))
                    return OpResult.Fail(OpStatus.NotFound, "目标文件夹不存在");

                // 先规范化：受保护判定是前缀匹配，
                // "C:\Temp\..\Windows" 未规范化会绕过它。
                string baseDir;
                if (!TryNormalize(dir, out baseDir))
                    return OpResult.Fail(OpStatus.Invalid, "目标路径无效：" + dir);

                // ★ Reparse Point 检查（fail-closed）
                PathSafety psNew = CheckPathSafety(baseDir);
                if (psNew == PathSafety.ReparsePoint)
                    return OpResult.Fail(OpStatus.Protected,
                        "目标路径上存在 Junction 或符号链接，已拒绝新建（防止绕过保护）");
                if (psNew == PathSafety.Indeterminate)
                    return OpResult.Fail(OpStatus.Invalid,
                        "无法确认目标路径安全，已拒绝新建");

                // 受保护检查放在「存在性」之前 —— 受保护目录即便不存在也不该被当作可写
                if (IsProtected(baseDir))
                    return OpResult.Fail(OpStatus.Protected, "此位置受保护，不能新建文件夹");

                if (!Fs.DirectoryExists(baseDir))
                    return OpResult.Fail(OpStatus.NotFound, "目标文件夹不存在");

                const string BaseName = "新建文件夹";
                string name = BaseName;
                int n = 2;
                while (Fs.PathExists(Path.Combine(baseDir, name)))
                {
                    name = BaseName + " (" + n + ")";
                    n++;
                    if (n > 1000)
                        return OpResult.Fail(OpStatus.Failed, "重名次数过多");
                }

                string full = Path.Combine(baseDir, name);
                string err;
                if (!Fs.CreateDirectory(full, out err))
                {
                    Log("newfolder", full, "failed", err);
                    return OpResult.Fail(OpStatus.Failed, "新建文件夹失败：" + err);
                }

                Log("newfolder", full, "ok", name);
                return OpResult.Success(full, 1);
            }
            catch (Exception ex)
            {
                Log("newfolder", dir, "failed", ex.Message);
                return OpResult.Fail(OpStatus.Failed, "新建文件夹失败：" + ex.Message);
            }
        }

        // ========== Reparse Point 检测（R1 修复）==========

        /// <summary>
        /// 路径安全检查结果。
        /// </summary>
        public enum PathSafety
        {
            /// <summary>安全：路径上没有任何 Reparse Point。</summary>
            Safe = 0,
            /// <summary>路径上有 Reparse Point（Junction / 符号链接 / 其他）。</summary>
            ReparsePoint,
            /// <summary>无法确定（权限不足、IO 错误、路径不存在等）→ 调用方必须拒绝。</summary>
            Indeterminate,
        }

    }
}
