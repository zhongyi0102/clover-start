using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Clover
{
    /// <summary>启动项管理的纯逻辑层；不执行命令、不删除启动定义。</summary>
    static class StartupManager
    {
        internal enum Kind { Run, StartupFolder, Task, RunOnce, Service, Driver }
        internal enum State { Enabled, Disabled, Unknown }

        internal sealed class Entry
        {
            public Kind Kind { get; set; }
            public string Id { get; set; }
            public string Name { get; set; }
            public string Location { get; set; }
            public string ValueName { get; set; }
            public string Command { get; set; }
            public string Executable { get; set; }
            public string Arguments { get; set; }
            public string Publisher { get; set; }
            public string Fingerprint { get; set; }
            public string StateToken { get; set; }
            public string UserSid { get; set; }
            public string Trigger { get; set; }
            public string Limitation { get; set; }
            public bool AllUsers { get; set; }
            public bool Wow32 { get; set; }
            public bool CanChange { get; set; }
            public bool NeedsConfirmation { get; set; }
            public State State { get; set; }
            public ManagedStartup.Plan ManagedPlan;
            public DateTime CreatedUtc;
            public string Ownership { get { return ManagedPlan == null ? "软件／系统原有（或未核对）" : "归位创建"; } }
            public string ExecutionStatus = "未读取运行状态（启用不等于正在运行）";
            public Entry() { Id = Name = Location = ValueName = Command = Executable = Arguments = Publisher = Fingerprint = StateToken = UserSid = Trigger = Limitation = ""; }
            public string Source { get { return Kind == Kind.Run ? "注册表 Run" : Kind == Kind.StartupFolder ? "启动文件夹" : Kind == Kind.Task ? "计划任务" : Kind == Kind.RunOnce ? "RunOnce（一次性）" : Kind == Kind.Service ? "自动服务（只读）" : "启动驱动（只读）"; } }
            public string Scope { get { return AllUsers ? "所有用户／机器级" : "当前用户"; } }
            public string Status { get { return State == State.Enabled ? "已启用" : State == State.Disabled ? "已禁用" : "状态未知"; } }
            public string PublisherDisplay { get { return string.IsNullOrWhiteSpace(Publisher) ? "—" : Publisher; } }
            public string LocationLabel
            {
                get
                {
                    if (Kind == Kind.Service) return "自动服务 (只读)";
                    if (Kind == Kind.Driver) return "启动驱动 (只读)";
                    string kind = Kind == Kind.Run ? "注册表" : Kind == Kind.StartupFolder ? "启动文件夹" : Kind == Kind.Task ? "计划任务" : "RunOnce";
                    return kind + " (" + (AllUsers ? "所有用户" : "当前用户") + ")";
                }
            }
            public bool IsEnabled { get { return State == State.Enabled; } }
            public Entry Copy() { return (Entry)MemberwiseClone(); }
        }
        internal sealed class Inventory
        {
            public readonly List<Entry> Entries = new List<Entry>();
            public readonly List<string> Warnings = new List<string>();
        }
        internal interface IPlatform
        {
            Inventory Scan();
            Entry Read(Entry locator);
            void SetEnabled(Entry current, bool enabled);
        }
        internal sealed class Receipt
        {
            public Entry After;
            public bool BeforeEnabled;
        }
        internal sealed class Result
        {
            public bool Success, Changed, AccessDenied, Unconfirmed;
            public string Message = "";
            public Entry Current;
            public Receipt Receipt;
        }
        internal sealed class Batch
        {
            public readonly List<Result> Results = new List<Result>();
            public readonly List<Receipt> Receipts = new List<Receipt>();
            public int Skipped;
        }
        internal static Batch ChangeMany(IPlatform platform, IEnumerable<Entry> selected, bool enabled, Func<bool> canceled = null)
        {
            Batch batch = new Batch();
            foreach (Entry entry in selected.GroupBy(e => e.Id).Select(g => g.First()).Take(200).ToArray())
            {
                if (canceled != null && canceled()) break;
                if (!entry.CanChange || entry.State == State.Unknown) { batch.Skipped++; continue; }
                Result result = Change(platform, entry.Copy(), enabled); batch.Results.Add(result);
                if (result.Receipt != null) batch.Receipts.Add(result.Receipt);
            }
            return batch;
        }
        // 串行覆盖整个核对／修改／回读事务。外部写入没有 CAS API，冲突会显式停止。
        static readonly object Gate = StartupStateHub.Gate;

        internal static Result Change(IPlatform platform, Entry expected, bool enabled)
        {
            Result result = ChangeCore(platform, expected, enabled);
            if (result.Changed || result.Unconfirmed) StartupStateHub.Publish();
            return result;
        }
        static Result ChangeCore(IPlatform platform, Entry expected, bool enabled)
        {
            lock (Gate)
            {
                Result result = new Result();
                bool attempted = false;
                bool written = false;
                try
                {
                    if (platform == null || expected == null) throw new InvalidOperationException("未选择启动项。");
                    Entry current = platform.Read(expected);
                    result.Current = current;
                    if (!SameSnapshot(expected, current)) throw new InvalidOperationException("启动项已被外部修改或替换，请刷新后核对。");
                    if (!current.CanChange || current.State == State.Unknown)
                        throw new InvalidOperationException(string.IsNullOrEmpty(current.Limitation) ? "此项目仅可查看。" : current.Limitation);
                    bool previous = current.State == State.Enabled;
                    if (previous == enabled) { result.Success = true; result.Message = "状态未改变。"; return result; }
                    attempted = true;
                    platform.SetEnabled(current, enabled);
                    written = true;
                    Entry after = platform.Read(current);
                    result.Current = after;
                    if (after == null || !SameDefinition(current, after) || after.State != (enabled ? State.Enabled : State.Disabled))
                        throw new InvalidOperationException("修改后的状态未能确认；请刷新或在系统工具中核对，不要重复点击。");
                    result.Success = result.Changed = true;
                    result.Receipt = new Receipt { After = after.Copy(), BeforeEnabled = previous };
                    result.Message = "已" + (enabled ? "启用" : "禁用") + "；只影响下一次自动启动，不结束当前进程。";
                }
                catch (Exception ex)
                {
                    result.AccessDenied = !written && IsDenied(ex);
                    result.Unconfirmed = attempted && !result.AccessDenied;
                    result.Message = result.AccessDenied ? "权限不足。可主动授权修改此项目，归位本身仍以普通权限运行。" : ex.Message;
                }
                return result;
            }
        }
        internal static Result Undo(IPlatform platform, Receipt receipt)
        {
            return receipt == null ? new Result { Message = "本次窗口没有可撤销的修改。" } : Change(platform, receipt.After, receipt.BeforeEnabled);
        }
        internal static bool SameDefinition(Entry a, Entry b)
        {
            return a != null && b != null && a.Kind == b.Kind && a.Id == b.Id && a.UserSid == b.UserSid
                && a.AllUsers == b.AllUsers && a.Wow32 == b.Wow32 && a.Location == b.Location
                && a.ValueName == b.ValueName && !string.IsNullOrEmpty(a.Fingerprint) && a.Fingerprint == b.Fingerprint;
        }
        internal static bool SameSnapshot(Entry a, Entry b)
        {
            return SameDefinition(a, b) && a.State == b.State && a.StateToken == b.StateToken;
        }
        internal static bool IsDenied(Exception ex)
        {
            if (ex == null) return false;
            return ex is UnauthorizedAccessException || ex is System.Security.SecurityException
                || ex.HResult == unchecked((int)0x80070005) || IsDenied(ex.InnerException);
        }
        internal static string Hash(string text)
        {
            using (SHA256 hash = SHA256.Create()) return Convert.ToBase64String(hash.ComputeHash(System.Text.Encoding.UTF8.GetBytes(text ?? "")));
        }
        internal static IEnumerable<Entry> Filter(Inventory inventory, int tab, string query, int state, int scope)
        {
            query = (query ?? "").Trim();
            return inventory.Entries.Where(e => (tab == 0 ? e.Kind == Kind.Run || e.Kind == Kind.StartupFolder || e.ManagedPlan != null : tab == 1 ? e.Kind == Kind.Task : e.Kind == Kind.RunOnce || e.Kind == Kind.Service || e.Kind == Kind.Driver)
                && (state == 0 || state == 1 && e.State == State.Enabled || state == 2 && e.State == State.Disabled || state == 3 && (!e.CanChange || e.State == State.Unknown)
                    || state == 4 && e.State != State.Disabled)
                && (scope == 0 || scope == 1 && !e.AllUsers || scope == 2 && e.AllUsers)
                && (query.Length == 0 || (e.Name + " " + e.Publisher + " " + e.Command + " " + e.Location).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0))
                .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.Id, StringComparer.Ordinal);
        }
        internal static int OtherEnabled(Inventory inventory, Entry item)
        {
            if (item == null || string.IsNullOrEmpty(item.Executable)) return 0;
            return inventory.Entries.Count(e => e.Id != item.Id && e.State == State.Enabled
                && StartupDuplicates.SameTarget(e.Executable, item.Executable));
        }
        internal static Task<T> RunSta<T>(Func<T> work)
        {
            TaskCompletionSource<T> completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Thread thread = new Thread(delegate()
            {
                try { completion.SetResult(work()); } catch (Exception ex) { completion.SetException(ex); }
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return completion.Task;
        }
    }
}
