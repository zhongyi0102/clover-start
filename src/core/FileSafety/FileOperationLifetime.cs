using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Clover
{
    /// <summary>One-way shutdown boundary shared by deletes, transfers and restore.
    /// Batch completion never depends on a UI callback.</summary>
    public static class FileOperationLifetime
    {
        static readonly object gate = new object();
        static readonly ManualResetEvent drained = new ManualResetEvent(true);
        static readonly Dictionary<string, Scope> pending = new Dictionary<string, Scope>();
        static readonly List<object> history = new List<object>();
        static volatile bool stopping;
        static string statePath;
        static bool stateAvailable = true;
        [ThreadStatic] static Scope current;
        public static bool Stopping { get { return stopping; } }
        public static bool CancellationRequested { get { return stopping || (current != null && current.Canceled); } }
        public static void Init(string baseDir)
        {
            lock (gate)
            {
                statePath = Path.Combine(baseDir, "config", "file-operation-state.json");
                stateAvailable = true;
                history.Clear();
                try
                {
                    string text = File.Exists(statePath) ? File.ReadAllText(statePath) : null;
                    if (File.Exists(statePath) && string.IsNullOrWhiteSpace(text)) throw new IOException("操作状态记录为空");
                    if (!string.IsNullOrEmpty(text))
                    {
                        Dictionary<string, object> root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(text);
                        if (root == null || !root.ContainsKey("pending") || !root.ContainsKey("history")) throw new IOException("操作状态记录格式无效");
                        object entries;
                        if (root != null && root.TryGetValue("history", out entries)) history.AddRange(JsonIO.AsArray(entries));
                        if (root != null && root.TryGetValue("pending", out entries)) foreach (object item in JsonIO.AsArray(entries))
                        {
                            Dictionary<string, object> record = item as Dictionary<string, object>;
                            if (record == null) continue;
                            record["status"] = "interrupted"; history.Add(record);
                            Log.Warn("上次文件操作未完成确认，不会自动重试：" + new JavaScriptSerializer().Serialize(record));
                        }
                    }
                }
                catch (Exception ex) { stateAvailable = false; try { Log.Warn("读取文件操作状态失败，保留原记录并停止新文件任务：" + ex.Message); } catch { } }
                if (stateAvailable) Save();
            }
        }
        public sealed class Scope : IDisposable
        {
            internal string Id, Name;
            internal Func<bool> Cancel;
            internal Scope Previous;
            internal bool Nested;
            internal DateTime Started = DateTime.UtcNow;
            internal string Status = "completed";
            internal bool Canceled { get { try { return (Cancel != null && Cancel()) || (Previous != null && Previous.Canceled); } catch { return true; } } }
            internal readonly List<string> Steps = new List<string>();
            public void Fail() { Status = "failed-or-unconfirmed"; if (Previous != null) Previous.Fail(); }
            internal object Record(string status) { return new Dictionary<string, object> { { "id", Id }, { "operation", Name }, { "startedUtc", Started.ToString("o") }, { "status", status }, { "steps", Steps.ToArray() } }; }
            public void Dispose()
            {
                if (current == this) current = Previous;
                if (Nested) return;
                lock (gate)
                {
                    if (!pending.Remove(Id)) return;
                    history.Add(Record(stopping || Canceled ? "stopped-check-results" : Status));
                    try { Save(); } finally { if (pending.Count == 0) drained.Set(); }
                }
            }
        }
        public static Scope Enter(string name, Func<bool> canceled = null)
        {
            if (CancellationRequested || (canceled != null && canceled())) throw new OperationCanceledException("文件操作已停止");
            Scope scope = current != null ? new Scope { Nested = true, Name = name, Cancel = canceled } : Register(name, canceled);
            if (scope.Nested)
            {
                Scope batch = current; while (batch.Previous != null) batch = batch.Previous;
                lock (gate) { batch.Steps.Add(name); if (!Save()) throw new IOException("无法登记本项文件操作，未开始操作"); }
            }
            scope.Previous = current; current = scope; return scope;
        }
        static Scope Register(string name, Func<bool> canceled)
        {
            lock (gate)
            {
                if (stopping) throw new OperationCanceledException("程序正在退出，未开始文件操作");
                if (!stateAvailable) throw new IOException("上次文件操作记录无法读取，请先核对 config\\file-operation-state.json；未开始操作");
                Scope scope = new Scope { Id = Guid.NewGuid().ToString("N"), Name = name, Cancel = canceled };
                pending.Add(scope.Id, scope); drained.Reset();
                if (!Save()) { pending.Remove(scope.Id); if (pending.Count == 0) drained.Set(); throw new IOException("无法保存文件操作状态，未开始操作"); }
                return scope;
            }
        }
        public static Task<T> RunStaAsync<T>(string name, Func<T> work, Func<bool> canceled = null)
        {
            Scope scope;
            try { scope = Register(name, canceled); }
            catch (OperationCanceledException) { TaskCompletionSource<T> rejected = new TaskCompletionSource<T>(); rejected.SetCanceled(); return rejected.Task; }
            catch (Exception ex) { TaskCompletionSource<T> rejected = new TaskCompletionSource<T>(); rejected.SetException(ex); return rejected.Task; }
            TaskCompletionSource<T> completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                Thread worker = new Thread(delegate()
                {
                    T result = default(T); Exception error = null; current = scope;
                    try { if (CancellationRequested) throw new OperationCanceledException("文件操作已停止"); result = work(); }
                    catch (Exception ex) { error = ex; scope.Fail(); }
                    finally { scope.Dispose(); current = null; }
                    if (error is OperationCanceledException) completion.SetCanceled();
                    else if (error != null) completion.SetException(error); else completion.SetResult(result);
                });
                worker.Name = "Clover " + name; worker.IsBackground = true;
                worker.SetApartmentState(ApartmentState.STA); worker.Start();
            }
            catch (Exception ex) { scope.Fail(); scope.Dispose(); completion.SetException(ex); }
            return completion.Task;
        }
        public static void RequestShutdown() { stopping = true; }
        public static bool WaitForPending(int milliseconds)
        {
            // Do not acquire the persistence lock: a stalled disk must not extend the exit deadline.
            return drained.WaitOne(Math.Max(0, milliseconds));
        }
        static bool Save()
        {
            if (string.IsNullOrEmpty(statePath)) return true;
            try
            {
            while (history.Count > 30) history.RemoveAt(0);
            List<object> active = new List<object>(); foreach (Scope scope in pending.Values) active.Add(scope.Record("pending"));
            JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            JsonIO.WriteResult saved = JsonIO.WriteAtomicStrict(statePath, serializer.Serialize(new Dictionary<string, object> { { "pending", active }, { "history", history } }));
            if (!saved.Success) { try { Log.Warn("文件操作状态保存失败：" + saved.ErrorMessage); } catch { } }
            return saved.Success;
            }
            catch { return false; }
        }
    }
}
