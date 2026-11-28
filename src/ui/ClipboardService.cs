using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace Clover
{
    /// <summary>统一处理 Windows 剪贴板写入及短暂占用冲突。</summary>
    static class ClipboardService
    {
        const int ClipboardBusy = unchecked((int)0x800401D0);
        internal const int MaxAttempts = 10;
        internal const int RetryDelayMs = 20;

        public static bool TrySetText(string text, out string error)
        {
            return TryWrite(delegate { Clipboard.SetText(text ?? ""); }, Thread.Sleep, out error);
        }

        public static bool TrySetFiles(IEnumerable<string> paths, out string error)
        {
            List<string> copy = paths == null ? new List<string>() : new List<string>(paths);
            return TryWrite(delegate
            {
                StringCollection files = new StringCollection();
                foreach (string path in copy)
                    if (!string.IsNullOrWhiteSpace(path)) files.Add(path);
                DataObject data = new DataObject();
                data.SetFileDropList(files);
                Clipboard.SetDataObject(data, true);
            }, Thread.Sleep, out error);
        }

        internal static bool TryWrite(Action write, Action<int> delay, out string error)
        {
            error = null;
            if (write == null)
            {
                error = "没有可写入剪贴板的内容。";
                return false;
            }
            for (int attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                try
                {
                    write();
                    return true;
                }
                catch (COMException ex)
                {
                    if (ex.ErrorCode != ClipboardBusy)
                    {
                        error = "写入剪贴板失败：" + ex.Message;
                        return false;
                    }
                    if (attempt == MaxAttempts)
                    {
                        error = "剪贴板正被其他程序占用，请稍后重试。";
                        return false;
                    }
                    if (delay != null) delay(RetryDelayMs);
                }
                catch (Exception ex)
                {
                    error = "写入剪贴板失败：" + ex.Message;
                    return false;
                }
            }
            error = "写入剪贴板失败。";
            return false;
        }
    }
}
