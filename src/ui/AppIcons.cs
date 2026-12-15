using System;
using System.Collections.Generic;
using System.Windows.Media;

namespace Clover
{
    /// <summary>
    /// 应用图标获取（需要 WPF）。
    ///
    /// 从 Native 里拆出来：Native 现在是纯 P/Invoke（core 层），
    /// 而 ImageSource 属于 WPF，不能出现在 core 层。
    ///
    /// 实际实现走 IconCache（内存 + 磁盘 PNG 缓存，key 含文件修改时间），
    /// 这里只保留一层进程内字典，避免同一路径反复算 key。
    /// </summary>
    static class AppIcons
    {
        static readonly object Gate = new object();
        internal const int MemoryCacheCapacity = 128;
        static readonly BoundedLruCache<string, ImageSource> Cache =
            new BoundedLruCache<string, ImageSource>(MemoryCacheCapacity,
                StringComparer.OrdinalIgnoreCase);
        static readonly FileIconWorker worker = new FileIconWorker(IconCache.Get, 2000);
        static int generation;

        public static ImageSource Get(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            ImageSource cached;
            lock (Gate)
            {
                if (Cache.TryGetValue(path, out cached)) return cached;
            }

            // 同步入口也只查缓存，未命中后台补齐，不允许 UI 等待 Shell。
            GetAsync(path, null);
            return null;
        }

        /// <summary>
        /// 只查进程内缓存，不碰磁盘、Shell 或快捷方式解析。
        /// 返回 true 时 image 可以为 null（表示此前已确认取不到图标）。
        /// </summary>
        public static bool TryGetCached(string path, out ImageSource image)
        {
            image = null;
            if (string.IsNullOrEmpty(path)) return false;
            lock (Gate) return Cache.TryGetValue(path, out image);
        }

        /// <summary>
        /// 在单个 STA 后台工作队列中读取图标。相同路径的并发请求会合并；
        /// 缓存命中时原线程立即回调，未命中时在工作线程回调，调用方负责
        /// 切回自己的 Dispatcher。
        /// </summary>
        public static void GetAsync(string path, Action<ImageSource> completed)
        {
            if (string.IsNullOrEmpty(path))
            {
                if (completed != null) completed(null);
                return;
            }

            ImageSource cached;
            int version;
            bool hit;
            lock (Gate)
            {
                hit = Cache.TryGetValue(path, out cached);
                version = generation;
                if (!hit)
                {
                    worker.Enqueue(path, delegate(ImageSource result)
                    {
                        lock (Gate)
                        {
                            if (version != generation) return;
                            Cache.Set(path, result);
                        }
                        if (completed != null) completed(result);
                    });
                }
            }
            if (hit) { if (completed != null) completed(cached); return; }
        }

        /// <summary>清掉进程内缓存（重新扫描后调用，让改了图标的程序重新取图）。</summary>
        public static void Clear()
        {
            lock (Gate)
            {
                generation++;
                Cache.Clear();
                worker.ClearPending();
            }
        }

        internal static int CachedCountForTest
        {
            get { lock (Gate) return Cache.Count; }
        }
    }
}
