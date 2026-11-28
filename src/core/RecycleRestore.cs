using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace Clover
{
    public static class RecycleRestore
    {
        public sealed class Result
        {
            public int Restored, Failed, Unconfirmed;
            public string Message { get { return "已还原 " + Restored + " 项，未完成 " + Failed
                + " 项，未确认 " + Unconfirmed + " 项。"
                + (Failed + Unconfirmed > 0 ? "\r\n未完成或未确认的项目请到回收站核对；不会覆盖原位置已有内容。" : ""); } }
        }

        // Injected operations let tests prove identity, failure and partial results without touching the recycle bin.
        internal static Result Execute(List<RecycleReceipt> receipts, Func<string, bool> exists,
            Func<RecycleReceipt, bool> valid, Func<RecycleReceipt, bool> request,
            Func<RecycleReceipt, bool> verified, Action pause, int polls, Func<bool> canceled = null)
        {
            Result result = new Result();
            List<RecycleReceipt> pending = new List<RecycleReceipt>();
            HashSet<string> used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (RecycleReceipt receipt in receipts)
            {
                if (FileOperationLifetime.CancellationRequested || (canceled != null && canceled())) { result.Unconfirmed++; continue; }
                try
                {
                    if (receipt == null || !used.Add(receipt.MetadataPath ?? "")
                        || exists(receipt.OriginalPath) || !valid(receipt)) { result.Failed++; continue; }
                    if (FileOperationLifetime.CancellationRequested || (canceled != null && canceled())) { result.Unconfirmed++; continue; }
                    if (!request(receipt)) { result.Failed++; continue; }
                    pending.Add(receipt);
                }
                catch { result.Failed++; }
            }
            for (int i = 0; i <= polls && pending.Count > 0; i++)
            {
                for (int j = pending.Count - 1; j >= 0; j--)
                    if (verified(pending[j])) { result.Restored++; pending.RemoveAt(j); }
                if (FileOperationLifetime.CancellationRequested || (canceled != null && canceled())) break;
                if (pending.Count > 0 && i < polls) pause();
            }
            result.Unconfirmed += pending.Count;
            return result;
        }

        public static Result Restore(List<RecycleReceipt> receipts, Func<bool> canceled = null)
        {
            if (receipts == null) return new Result();
            try
            {
                using (FileOperationLifetime.Scope scope = FileOperationLifetime.Enter("回收站还原", canceled))
                {
                    Result result = Execute(receipts, p => File.Exists(p) || Directory.Exists(p), r => r.IsCurrent(),
                        Request, Verify, delegate { Thread.Sleep(50); }, 40, canceled);
                    if (result.Failed + result.Unconfirmed > 0) scope.Fail();
                    return result;
                }
            }
            catch (OperationCanceledException) { return new Result { Unconfirmed = receipts == null ? 0 : receipts.Count }; }
        }

        static bool Verify(RecycleReceipt receipt)
        {
            try
            {
                if (File.Exists(receipt.MetadataPath) || File.Exists(receipt.PayloadPath) || Directory.Exists(receipt.PayloadPath)) return false;
                if (Directory.Exists(receipt.OriginalPath)) return true;
                return File.Exists(receipt.OriginalPath) && new FileInfo(receipt.OriginalPath).Length == receipt.Size;
            }
            catch { return false; }
        }

        static bool Request(RecycleReceipt receipt)
        {
            object shell = null, bin = null, item = null;
            try
            {
                Type type = Type.GetTypeFromProgID("Shell.Application");
                if (type == null) return false;
                shell = Activator.CreateInstance(type);
                bin = type.InvokeMember("NameSpace", BindingFlags.InvokeMethod, null, shell, new object[] { 10 });
                if (bin == null) return false;
                item = bin.GetType().InvokeMember("ParseName", BindingFlags.InvokeMethod, null, bin, new object[] { receipt.PayloadPath });
                if (item == null) return false;
                string actual = Convert.ToString(item.GetType().InvokeMember("Path", BindingFlags.GetProperty, null, item, null));
                if (!RecycleReceipt.SamePath(actual, receipt.PayloadPath) || !receipt.IsCurrent()
                    || File.Exists(receipt.OriginalPath) || Directory.Exists(receipt.OriginalPath)) return false;
                // Canonical Shell verb, not a localized display label. No fallback guessing.
                item.GetType().InvokeMember("InvokeVerb", BindingFlags.InvokeMethod, null, item, new object[] { "undelete" });
                return true;
            }
            catch { return false; }
            finally
            {
                foreach (object value in new object[] { item, bin, shell })
                    try { if (value != null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value); } catch { }
            }
        }
    }
}
