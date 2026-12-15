using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Clover
{
    /// <summary>
    /// Windows Vista+ Shell file operations. Runs on a dedicated STA because
    /// IFileOperation is an STA-only COM API. Per-item callbacks are the source
    /// of truth; disappearance of a source path is never treated as success.
    /// </summary>
    internal static class ShellFileOperation
    {
        internal sealed class RecycleBatch
        {
            public bool Unavailable;
            public bool Performed;
            public string Error;
            public List<FileOps.ItemResult> Items = new List<FileOps.ItemResult>();
        }

        internal sealed class MoveResult
        {
            public bool Unavailable;
            public bool Performed;
            public bool Success;
            public bool Canceled;
            public string Error;
        }

        internal static RecycleBatch Recycle(List<string> paths, IntPtr owner)
        {
            return Recycle(paths, owner, false);
        }

        internal static RecycleBatch Recycle(List<string> paths, IntPtr owner,
            bool showElevationPrompt, bool requireRecycle = false)
        {
            RecycleBatch batch = new RecycleBatch();
            if (paths == null || paths.Count == 0) return batch;
            RunSta(delegate { RecycleSta(paths, owner, batch, showElevationPrompt, requireRecycle); }, batch);
            return batch;
        }

        internal static MoveResult Move(string source, string destination, IntPtr owner)
        {
            MoveResult result = new MoveResult();
            RunSta(delegate { MoveSta(source, destination, owner, result); }, result);
            return result;
        }

        static void RecycleSta(List<string> paths, IntPtr owner, RecycleBatch batch,
            bool showElevationPrompt, bool requireRecycle)
        {
            IFileOperation operation = null;
            List<IShellItem> shellItems = new List<IShellItem>();
            List<DeleteSink> sinks = new List<DeleteSink>();
            DateTime started = DateTime.UtcNow;
            int performHr = 0;
            bool aborted = false;
            try
            {
                operation = (IFileOperation)new FileOperationComObject();
                uint flags = FOF_ALLOWUNDO | FOF_NOCONFIRMMKDIR | FOF_NOERRORUI
                    | FOF_WANTNUKEWARNING | FOFX_RECYCLEONDELETE;
                if (showElevationPrompt) flags |= FOFX_SHOWELEVATIONPROMPT;
                int hr = operation.SetOperationFlags(flags);
                if (Failed(hr)) throw new COMException("无法设置回收站操作选项", hr);
                if (owner != IntPtr.Zero)
                {
                    hr = operation.SetOwnerWindow(owner);
                    if (Failed(hr)) throw new COMException("无法设置文件操作所属窗口", hr);
                }

                foreach (string path in paths)
                {
                    DeleteSink sink = new DeleteSink(path, requireRecycle);
                    sinks.Add(sink);
                    IShellItem item;
                    hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref IID_IShellItem, out item);
                    if (Failed(hr) || item == null)
                    {
                        sink.QueueHResult = Failed(hr) ? hr : E_FAIL;
                        continue;
                    }
                    shellItems.Add(item);
                    hr = operation.DeleteItem(item, sink);
                    if (Failed(hr)) sink.QueueHResult = hr;
                }

                if (FileOps.CancellationRequested)
                {
                    foreach (DeleteSink sink in sinks) sink.QueueHResult = E_CANCEL;
                    aborted = true;
                    performHr = E_CANCEL;
                }
                else
                {
                    batch.Performed = true;
                    performHr = operation.PerformOperations();
                    int abortedHr = operation.GetAnyOperationsAborted(out aborted);
                    if (Failed(abortedHr)) aborted = false;
                }
            }
            catch (Exception ex)
            {
                batch.Error = ex.Message;
                if (!batch.Performed) batch.Unavailable = true;
                else performHr = HResult(ex);
            }
            finally
            {
                foreach (IShellItem item in shellItems) Release(item);
                Release(operation);
            }

            DateTime ended = DateTime.UtcNow;
            List<string> receiptFallback = new List<string>();
            foreach (DeleteSink sink in sinks)
            {
                if (sink.RejectedPermanentDelete)
                {
                    batch.Items.Add(new FileOps.ItemResult { Path = sink.Path, Outcome = FileOps.ItemOutcome.Canceled,
                        Message = "Windows 未将此项标记为回收，已取消。" });
                    continue;
                }
                if (sink.QueueHResult != 0)
                {
                    batch.Items.Add(Failure(sink.Path, sink.QueueHResult, false));
                    continue;
                }
                if (!sink.Called)
                {
                    int hr = Failed(performHr) ? performHr : E_FAIL;
                    batch.Items.Add(Failure(sink.Path, hr, aborted));
                    continue;
                }
                if (Failed(sink.DeleteHResult))
                {
                    batch.Items.Add(Failure(sink.Path, sink.DeleteHResult, aborted));
                    continue;
                }

                RecycleReceipt receipt = RecycleReceipt.FromPayload(sink.Path, sink.RecycledPath);
                FileOps.ItemResult itemResult = new FileOps.ItemResult
                {
                    Path = sink.Path,
                    Receipt = receipt,
                    ErrorCode = 0,
                    Outcome = receipt == null ? FileOps.ItemOutcome.Unconfirmed : FileOps.ItemOutcome.Succeeded,
                    Message = receipt == null ? "Shell 已完成删除，但尚未取得可验证的回收站身份" : null
                };
                batch.Items.Add(itemResult);
                if (receipt == null) receiptFallback.Add(sink.Path);
            }

            // Some Shell versions do not expose a filesystem path for the newly
            // created recycle item. Scan only those successful callbacks, never
            // failures, and never use source disappearance as evidence.
            if (receiptFallback.Count > 0)
            {
                List<RecycleReceipt> receipts = RecycleReceipt.Capture(receiptFallback, started, ended);
                foreach (FileOps.ItemResult item in batch.Items)
                {
                    if (item.Outcome != FileOps.ItemOutcome.Unconfirmed) continue;
                    RecycleReceipt receipt = receipts.Find(delegate(RecycleReceipt value)
                    {
                        return RecycleReceipt.SamePath(value.OriginalPath, item.Path);
                    });
                    if (receipt == null) continue;
                    item.Receipt = receipt;
                    item.Outcome = FileOps.ItemOutcome.Succeeded;
                    item.Message = null;
                }
            }
        }

        static void MoveSta(string source, string destination, IntPtr owner, MoveResult result)
        {
            IFileOperation operation = null;
            IShellItem sourceItem = null;
            IShellItem destinationFolder = null;
            MoveSink sink = new MoveSink();
            try
            {
                operation = (IFileOperation)new FileOperationComObject();
                int hr = operation.SetOperationFlags(FOF_NOCONFIRMMKDIR | FOF_NOERRORUI);
                if (Failed(hr)) throw new COMException("无法设置移动操作选项", hr);
                if (owner != IntPtr.Zero)
                {
                    hr = operation.SetOwnerWindow(owner);
                    if (Failed(hr)) throw new COMException("无法设置文件操作所属窗口", hr);
                }

                hr = SHCreateItemFromParsingName(source, IntPtr.Zero, ref IID_IShellItem, out sourceItem);
                if (Failed(hr) || sourceItem == null) throw new COMException("无法读取移动源", Failed(hr) ? hr : E_FAIL);
                string destinationDirectory = Path.GetDirectoryName(destination);
                hr = SHCreateItemFromParsingName(destinationDirectory, IntPtr.Zero, ref IID_IShellItem, out destinationFolder);
                if (Failed(hr) || destinationFolder == null) throw new COMException("无法读取目标目录", Failed(hr) ? hr : E_FAIL);
                hr = operation.MoveItem(sourceItem, destinationFolder, Path.GetFileName(destination), sink);
                if (Failed(hr)) throw new COMException("无法排入移动操作", hr);

                result.Performed = true;
                int performHr = operation.PerformOperations();
                bool aborted;
                int abortedHr = operation.GetAnyOperationsAborted(out aborted);
                if (Failed(abortedHr)) aborted = false;
                int actual = sink.Called ? sink.MoveHResult : performHr;
                result.Canceled = aborted || IsCanceled(actual);
                result.Success = sink.Called && !Failed(actual) && !result.Canceled;
                if (!result.Success)
                    result.Error = result.Canceled ? "操作被取消" : Describe(actual, "移动未完成");
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                if (!result.Performed) result.Unavailable = true;
            }
            finally
            {
                Release(destinationFolder);
                Release(sourceItem);
                Release(operation);
            }
        }

        static FileOps.ItemResult Failure(string path, int hr, bool aborted)
        {
            bool canceled = aborted || IsCanceled(hr);
            return new FileOps.ItemResult
            {
                Path = path,
                ErrorCode = hr,
                Outcome = canceled ? FileOps.ItemOutcome.Canceled : FileOps.ItemOutcome.Failed,
                Message = canceled ? "操作被取消" : Describe(hr, "回收失败")
            };
        }

        static void RunSta(Action action, object result)
        {
            Exception error = null;
            // Async FileOps workers already own an STA. Keep COM and cancellation
            // on that thread; compatibility callers still use the synchronous bridge.
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            {
                try { action(); } catch (Exception ex) { error = ex; }
            }
            else
            {
                Thread thread = new Thread(delegate()
                {
                    try { action(); }
                    catch (Exception ex) { error = ex; }
                });
                thread.IsBackground = true;
                thread.Name = "Clover Shell File Operation";
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                thread.Join();
            }
            if (error == null) return;

            RecycleBatch recycle = result as RecycleBatch;
            if (recycle != null)
            {
                recycle.Error = error.Message;
                recycle.Unavailable = !recycle.Performed;
                return;
            }
            MoveResult move = result as MoveResult;
            if (move != null)
            {
                move.Error = error.Message;
                move.Unavailable = !move.Performed;
            }
        }

        static string ShellPath(IShellItem item)
        {
            if (item == null) return null;
            IntPtr value = IntPtr.Zero;
            try
            {
                int hr = item.GetDisplayName(SIGDN_FILESYSPATH, out value);
                if (Failed(hr) || value == IntPtr.Zero)
                {
                    if (value != IntPtr.Zero) { Marshal.FreeCoTaskMem(value); value = IntPtr.Zero; }
                    hr = item.GetDisplayName(SIGDN_DESKTOPABSOLUTEPARSING, out value);
                    if (Failed(hr) || value == IntPtr.Zero) return null;
                }
                return Marshal.PtrToStringUni(value);
            }
            catch { return null; }
            finally { if (value != IntPtr.Zero) Marshal.FreeCoTaskMem(value); }
        }

        static bool Failed(int hr) { return hr < 0; }
        static bool IsCanceled(int hr)
        {
            uint value = unchecked((uint)hr);
            return value == 0x800704C7u || value == 0x80270000u;
        }
        static int HResult(Exception ex)
        {
            COMException com = ex as COMException;
            return com == null ? E_FAIL : com.ErrorCode;
        }
        static string Describe(int hr, string fallback)
        {
            try
            {
                Exception ex = Marshal.GetExceptionForHR(hr);
                if (ex != null && !string.IsNullOrEmpty(ex.Message)) return ex.Message + "（0x" + unchecked((uint)hr).ToString("X8") + "）";
            }
            catch { }
            return fallback + "（0x" + unchecked((uint)hr).ToString("X8") + "）";
        }
        static void Release(object value)
        {
            try { if (value != null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value); }
            catch { }
        }

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        sealed class DeleteSink : ProgressSinkBase
        {
            internal readonly string Path;
            readonly bool requireRecycle;
            internal bool RejectedPermanentDelete;
            internal int QueueHResult;
            internal int DeleteHResult;
            internal bool Called;
            internal string RecycledPath;

            internal DeleteSink(string path, bool requireRecycle) { Path = path; this.requireRecycle = requireRecycle; }
            public override int PreDeleteItem(uint flags, IShellItem item)
            {
                if (requireRecycle && (flags & TSF_DELETE_RECYCLE_IF_POSSIBLE) == 0)
                { RejectedPermanentDelete = true; return E_CANCEL; }
                return FileOps.CancellationRequested ? E_CANCEL : S_OK;
            }
            public override int PostDeleteItem(uint flags, IShellItem item, int deleteResult, IShellItem newlyCreated)
            {
                Called = true;
                DeleteHResult = deleteResult;
                RecycledPath = ShellPath(newlyCreated);
                return S_OK;
            }
        }

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        sealed class MoveSink : ProgressSinkBase
        {
            internal bool Called;
            internal int MoveHResult;
            public override int PostMoveItem(uint flags, IShellItem item, IShellItem destination,
                string newName, int moveResult, IShellItem newlyCreated)
            {
                Called = true;
                MoveHResult = moveResult;
                return S_OK;
            }
        }

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        abstract class ProgressSinkBase : IFileOperationProgressSink
        {
            public virtual int StartOperations() { return S_OK; }
            public virtual int FinishOperations(int result) { return S_OK; }
            public virtual int PreRenameItem(uint flags, IShellItem item, string newName) { return S_OK; }
            public virtual int PostRenameItem(uint flags, IShellItem item, string newName, int result, IShellItem newlyCreated) { return S_OK; }
            public virtual int PreMoveItem(uint flags, IShellItem item, IShellItem destination, string newName) { return S_OK; }
            public virtual int PostMoveItem(uint flags, IShellItem item, IShellItem destination, string newName, int result, IShellItem newlyCreated) { return S_OK; }
            public virtual int PreCopyItem(uint flags, IShellItem item, IShellItem destination, string newName) { return S_OK; }
            public virtual int PostCopyItem(uint flags, IShellItem item, IShellItem destination, string newName, int result, IShellItem newlyCreated) { return S_OK; }
            public virtual int PreDeleteItem(uint flags, IShellItem item) { return S_OK; }
            public virtual int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem newlyCreated) { return S_OK; }
            public virtual int PreNewItem(uint flags, IShellItem destination, string newName) { return S_OK; }
            public virtual int PostNewItem(uint flags, IShellItem destination, string newName, string templateName, uint attributes, int result, IShellItem newItem) { return S_OK; }
            public virtual int UpdateProgress(uint total, uint completed) { return S_OK; }
            public virtual int ResetTimer() { return S_OK; }
            public virtual int PauseTimer() { return S_OK; }
            public virtual int ResumeTimer() { return S_OK; }
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            [PreserveSig] int BindToHandler(IntPtr bindContext, ref Guid handler, ref Guid riid, out IntPtr result);
            [PreserveSig] int GetParent(out IShellItem parent);
            [PreserveSig] int GetDisplayName(uint displayName, out IntPtr name);
            [PreserveSig] int GetAttributes(uint mask, out uint attributes);
            [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
        }

        [ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileOperationProgressSink
        {
            [PreserveSig] int StartOperations();
            [PreserveSig] int FinishOperations(int result);
            [PreserveSig] int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string newName);
            [PreserveSig] int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string newName, int result, IShellItem newlyCreated);
            [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string newName);
            [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string newName, int result, IShellItem newlyCreated);
            [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string newName);
            [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string newName, int result, IShellItem newlyCreated);
            [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
            [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem newlyCreated);
            [PreserveSig] int PreNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string newName);
            [PreserveSig] int PostNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string newName,
                [MarshalAs(UnmanagedType.LPWStr)] string templateName, uint attributes, int result, IShellItem newItem);
            [PreserveSig] int UpdateProgress(uint total, uint completed);
            [PreserveSig] int ResetTimer();
            [PreserveSig] int PauseTimer();
            [PreserveSig] int ResumeTimer();
        }

        [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileOperation
        {
            [PreserveSig] int Advise(IFileOperationProgressSink sink, out uint cookie);
            [PreserveSig] int Unadvise(uint cookie);
            [PreserveSig] int SetOperationFlags(uint flags);
            [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
            [PreserveSig] int SetProgressDialog(IntPtr dialog);
            [PreserveSig] int SetProperties(IntPtr changes);
            [PreserveSig] int SetOwnerWindow(IntPtr owner);
            [PreserveSig] int ApplyPropertiesToItem(IShellItem item);
            [PreserveSig] int ApplyPropertiesToItems(IntPtr items);
            [PreserveSig] int RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string newName, IFileOperationProgressSink sink);
            [PreserveSig] int RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string newName);
            [PreserveSig] int MoveItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string newName, IFileOperationProgressSink sink);
            [PreserveSig] int MoveItems(IntPtr items, IShellItem destination);
            [PreserveSig] int CopyItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string copyName, IFileOperationProgressSink sink);
            [PreserveSig] int CopyItems(IntPtr items, IShellItem destination);
            [PreserveSig] int DeleteItem(IShellItem item, IFileOperationProgressSink sink);
            [PreserveSig] int DeleteItems(IntPtr items);
            [PreserveSig] int NewItem(IShellItem destination, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name,
                [MarshalAs(UnmanagedType.LPWStr)] string templateName, IFileOperationProgressSink sink);
            [PreserveSig] int PerformOperations();
            [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
        }

        [ComImport, Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), ClassInterface(ClassInterfaceType.None)]
        class FileOperationComObject { }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        static extern int SHCreateItemFromParsingName([MarshalAs(UnmanagedType.LPWStr)] string path,
            IntPtr bindContext, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

        static Guid IID_IShellItem = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
        const int S_OK = 0;
        const int E_FAIL = unchecked((int)0x80004005);
        const int E_CANCEL = unchecked((int)0x800704C7);
        const uint FOF_ALLOWUNDO = 0x0040;
        const uint FOF_NOCONFIRMMKDIR = 0x0200;
        const uint FOF_NOERRORUI = 0x0400;
        const uint FOF_WANTNUKEWARNING = 0x4000;
        const uint FOFX_SHOWELEVATIONPROMPT = 0x00040000;
        const uint FOFX_RECYCLEONDELETE = 0x00080000;
        const uint TSF_DELETE_RECYCLE_IF_POSSIBLE = 0x80;
        const uint SIGDN_DESKTOPABSOLUTEPARSING = 0x80028000;
        const uint SIGDN_FILESYSPATH = 0x80058000;
    }
}
