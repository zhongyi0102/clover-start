using System;
using System.Collections.Generic;

namespace Clover
{
    /// <summary>
    /// 磁贴拖拽重排的纯逻辑边界与目标槽位计算（零 WPF 依赖，可独立单测）。
    /// 保证固定项不能拖入普通区、普通项不能越界拖到固定项之前，并计算最终重排索引。
    /// </summary>
    static class TileDragPlanner
    {
        public static int ClampTargetIndex(int sourceIndex, int candidateIndex, int totalCount, int pinnedCount, bool inCommonTab)
        {
            if (totalCount <= 0) return -1;
            int minIdx = 0;
            int maxIdx = totalCount - 1;
            if (inCommonTab && pinnedCount > 0 && pinnedCount < totalCount)
            {
                if (sourceIndex < pinnedCount)
                    maxIdx = pinnedCount - 1;
                else
                    minIdx = pinnedCount;
            }
            if (candidateIndex < minIdx) return minIdx;
            if (candidateIndex > maxIdx) return maxIdx;
            return candidateIndex;
        }

        public static bool ApplyReorder<T>(List<T> items, int fromIndex, int toIndex)
        {
            if (items == null || fromIndex < 0 || fromIndex >= items.Count) return false;
            if (toIndex < 0 || toIndex >= items.Count || fromIndex == toIndex) return false;
            T moving = items[fromIndex];
            items.RemoveAt(fromIndex);
            items.Insert(toIndex, moving);
            return true;
        }
    }
}
