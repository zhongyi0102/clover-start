using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace Clover
{
    /// <summary>
    /// 按需提权（不整体提权）。
    ///
    /// ── 设计原则 ──
    ///
    ///   1. **应用本身永远普通权限运行** —— 不加 `requireAdministrator` manifest。
    ///   2. **只有真的被拒绝时才提示提权** —— 捕获 `UnauthorizedAccessException`
    ///      或 `Win32Exception` 的「拒绝访问」才弹框，不预先提权、不自动 UAC。
    ///   3. **用户点「重试」才触发 UAC** —— 默认焦点在「取消」，防误触。
    ///   4. **用户在 UAC 里点「否」→ Win32Exception 1223（ERROR_CANCELLED）
    ///      → 静默当作取消**，不报错、不弹二次提示。
    /// </summary>
    public static class Elevation
    {
        /// <summary>UAC 被用户取消的 Win32 错误码。</summary>
        public const int ErrorCancelled = 1223;

        /// <summary>日志回调（由 ui 层注入）。</summary>
        public static Action<string> Log = delegate { };

        // ========== 错误判定 ==========

        /// <summary>
        /// 这个异常是不是「权限不足」？
        ///
        /// 认三种：
        ///   · UnauthorizedAccessException
        ///   · Win32Exception 的 ERROR_ACCESS_DENIED (5)
        ///   · Win32Exception 的 ERROR_PRIVILEGE_NOT_HELD (1314)
        /// </summary>
        public static bool IsAccessDenied(Exception ex)
        {
            if (ex == null) return false;

            if (ex is UnauthorizedAccessException) return true;

            Win32Exception w = ex as Win32Exception;
            if (w != null)
            {
                if (w.NativeErrorCode == 5) return true;      // ERROR_ACCESS_DENIED
                if (w.NativeErrorCode == 1314) return true;   // ERROR_PRIVILEGE_NOT_HELD
            }

            // 内层异常也查一遍
            if (ex.InnerException != null) return IsAccessDenied(ex.InnerException);

            return false;
        }

        /// <summary>UAC 里点了「否」→ 静默当作取消。</summary>
        public static bool IsUserCancelled(Exception ex)
        {
            try
            {
                Win32Exception w = ex as Win32Exception;
                return w != null && w.NativeErrorCode == ErrorCancelled;
            }
            catch { return false; }
        }

        // ========== 提权启动 ==========

        /// <summary>
        /// 以管理员身份启动某个程序（runas）。
        ///
        /// 用户在 UAC 点「否」→ 返回 false，不抛异常。
        /// </summary>
        public static bool RunAs(string file, string arguments)
        {
            try
            {
                if (string.IsNullOrEmpty(file)) return false;
                if (!File.Exists(file) && !Directory.Exists(file)) return false;

                ProcessStartInfo psi = new ProcessStartInfo(file);
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                if (!string.IsNullOrEmpty(arguments)) psi.Arguments = arguments;

                Process.Start(psi);
                Log("已请求提权启动: " + file);
                return true;
            }
            catch (Exception ex)
            {
                if (IsUserCancelled(ex))
                {
                    Log("用户取消了 UAC（启动）: " + file);
                    return false;   // 静默
                }
                Log("提权启动失败: " + file + " -> " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 以管理员身份打开某个文件（用默认程序，runas）。
        ///
        /// 与 RunAs 的区别只是语义：这里 file 可以是任意文档，
        /// 由 shell 按关联程序打开；但 runas 对非 exe 通常无效，
        /// 所以调用方应只在「用默认程序打开被拒绝」时用它。
        /// </summary>
        public static bool OpenAs(string file)
        {
            try
            {
                if (string.IsNullOrEmpty(file)) return false;

                ProcessStartInfo psi = new ProcessStartInfo(file);
                psi.UseShellExecute = true;
                psi.Verb = "runas";

                Process.Start(psi);
                Log("已请求提权打开: " + file);
                return true;
            }
            catch (Exception ex)
            {
                if (IsUserCancelled(ex))
                {
                    Log("用户取消了 UAC（打开）: " + file);
                    return false;
                }
                Log("提权打开失败: " + file + " -> " + ex.Message);
                return false;
            }
        }

    }
}
