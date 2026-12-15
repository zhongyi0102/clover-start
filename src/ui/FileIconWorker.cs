using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Media;

namespace Clover
{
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
                        thread.Name = "CloverStart.FileIcons";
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
