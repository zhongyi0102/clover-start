using System;
using System.Threading;

namespace Clover
{
    /// <summary>自身自启和全机管理共享事务边界；通知仅用于重新读取，不携带猜测状态。</summary>
    static class StartupStateHub
    {
        internal static readonly object Gate = new object();
        internal static event Action Changed;
        static long revision;
        internal static long Revision { get { return Interlocked.Read(ref revision); } }
        internal static void Publish()
        {
            Interlocked.Increment(ref revision);
            Action handlers = Changed;
            if (handlers == null) return;
            foreach (Action handler in handlers.GetInvocationList())
                try { handler(); } catch { /* 界面已关闭不影响真实操作结果。 */ }
        }
    }
}
