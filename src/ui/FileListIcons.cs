using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Media;

namespace Clover
{
    /// <summary>文件类型图标的有界缓存与单个 STA 队列；同类型只提取一次。</summary>
    static class FileListIcons
    {
        internal const int Capacity = 96;
        static readonly object gate = new object();
        static readonly BoundedLruCache<string, ImageSource> cache =
            new BoundedLruCache<string, ImageSource>(Capacity, StringComparer.OrdinalIgnoreCase);
        static readonly FileIconWorker worker = new FileIconWorker(delegate(string key)
        {
            return IconCache.GetFileType(key.StartsWith("type:") ? key.Substring(5) : "", key == "folder");
        }, 2000);

        internal static string Key(string extension, bool folder)
        {
            if (folder) return "folder";
            string ext = (extension ?? "").Trim().ToLowerInvariant();
            if (ext.Length > 0 && ext[0] != '.') ext = "." + ext;
            return "type:" + ext;
        }

        internal static bool HasOwnIcon(string extension)
        {
            string key = Key(extension, false);
            return key == "type:.exe" || key == "type:.ico" || key == "type:.msi"
                || key == "type:.url" || key == "type:.appref-ms";
        }

        internal static bool TryGet(string key, out ImageSource source)
        { lock (gate) return cache.TryGetValue(key, out source); }

        // 未命中时仅排队，不在 UI 线程查询 Shell；命中可同步回调。
        internal static void GetAsync(string key, Action<ImageSource> completed)
        {
            ImageSource source;
            lock (gate)
            {
                if (!cache.TryGetValue(key, out source))
                {
                    worker.Enqueue(key, delegate(ImageSource result)
                    {
                        lock (gate) cache.Set(key, result);
                        if (completed != null) completed(result);
                    });
                    return;
                }
            }
            if (completed != null) completed(source);
        }

        internal static int CountForTest { get { lock (gate) return cache.Count; } }
    }

    // One STA thread, one watchdog. A hung Shell extension disables this worker
    // for the process lifetime; queued callers receive their fallback exactly once.
    internal sealed class FileIconWorker
    {
        readonly object gate = new object();
        readonly Func<string, ImageSource> loader;
        readonly int timeout;
        readonly Queue<string> queue = new Queue<string>();
        readonly Dictionary<string, List<Action<ImageSource>>> waiting =
            new Dictionary<string, List<Action<ImageSource>>>(StringComparer.OrdinalIgnoreCase);
        bool running, stalled;
        int generation;
        object ticket;
        internal FileIconWorker(Func<string, ImageSource> loader, int timeout)
        { this.loader = loader; this.timeout = timeout; }

        // 清缓存后旧工作仍可结束，但不得交付旧结果或覆盖新同路径回调。
        internal void ClearPending()
        {
            lock (gate) { generation++; queue.Clear(); waiting.Clear(); }
        }

        internal void Enqueue(string key, Action<ImageSource> callback)
        {
            lock (gate)
            {
                if (!stalled)
                {
                    List<Action<ImageSource>> list;
                    if (!waiting.TryGetValue(key, out list))
                    {
                        waiting[key] = list = new List<Action<ImageSource>>();
                        queue.Enqueue(key);
                    }
                    list.Add(callback);
                    if (!running)
                    {
                        running = true;
                        Thread thread = new Thread(Run);
                        thread.IsBackground = true;
                        thread.Name = "CloverStart.FileTypeIcons";
                        thread.SetApartmentState(ApartmentState.STA);
                        thread.Start();
                    }
                    return;
                }
            }
            Deliver(new List<Action<ImageSource>> { callback }, null);
        }

        void Run()
        {
            while (true)
            {
                string key;
                int version;
                object own = new object();
                lock (gate)
                {
                    if (stalled || queue.Count == 0) { running = false; return; }
                    key = queue.Dequeue();
                    version = generation;
                    ticket = own;
                }
                ImageSource source = null;
                List<Action<ImageSource>> callbacks;
                using (Timer watchdog = new Timer(delegate { Timeout(own); }, null, timeout, System.Threading.Timeout.Infinite))
                {
                    try { source = loader(key); if (source != null && !source.IsFrozen) source.Freeze(); }
                    catch { source = null; }
                    lock (gate)
                    {
                        if (stalled) return;
                        if (version != generation) { ticket = null; continue; }
                        if (!ReferenceEquals(ticket, own)) continue;
                        ticket = null;
                        callbacks = waiting[key];
                        waiting.Remove(key);
                    }
                }
                Deliver(callbacks, source);
            }
        }

        void Timeout(object own)
        {
            List<Action<ImageSource>> callbacks = new List<Action<ImageSource>>();
            lock (gate)
            {
                if (stalled || !ReferenceEquals(ticket, own)) return;
                stalled = true;
                ticket = null;
                foreach (List<Action<ImageSource>> list in waiting.Values) callbacks.AddRange(list);
                waiting.Clear(); queue.Clear();
            }
            Deliver(callbacks, null);
        }

        static void Deliver(List<Action<ImageSource>> callbacks, ImageSource source)
        {
            foreach (Action<ImageSource> callback in callbacks)
                {
                    try { if (callback != null) callback(source); } catch { }
                }
        }
    }
}
