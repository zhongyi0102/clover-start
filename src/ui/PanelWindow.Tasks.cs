using System;

namespace Clover
{
    /// <summary>面板任务行高亮纯判定（原侧栏任务列表已移除，保留供 ActiveRowTest 复核）。</summary>
    partial class PanelWindow
    {
        public static bool IsActiveRow(IntPtr rowHwnd, IntPtr cachedActive)
        {
            return rowHwnd != IntPtr.Zero && rowHwnd == cachedActive;
        }
    }
}
