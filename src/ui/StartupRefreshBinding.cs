using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>焦点返回和内部修改合并成只读刷新；忙碌时保留一次补读，不重入修改。</summary>
    sealed class StartupRefreshBinding : IDisposable
    {
        readonly Window window;
        readonly Func<Task> refresh;
        readonly Func<bool> blocked;
        bool disposed, running, queued, scheduled;
        internal bool Idle { get { return !running && !queued && !scheduled; } }
        internal StartupRefreshBinding(Window window, Func<Task> refresh, Func<bool> blocked)
        {
            this.window = window; this.refresh = refresh; this.blocked = blocked;
            window.Activated += Activated; window.Closed += Closed; StartupStateHub.Changed += Changed;
        }
        void Activated(object sender, EventArgs e) { Request(); }
        void Closed(object sender, EventArgs e) { Dispose(); }
        void Changed() { Request(); }
        internal void Request()
        {
            if (disposed || window.Dispatcher.HasShutdownStarted) return;
            if (!window.Dispatcher.CheckAccess()) { window.Dispatcher.BeginInvoke(new Action(Request)); return; }
            queued = true; Resume();
        }
        internal void Resume()
        {
            if (disposed || running || scheduled || !queued || blocked != null && blocked()) return;
            scheduled = true;
            window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(async delegate
            {
                scheduled = false;
                if (disposed || blocked != null && blocked()) return;
                running = true; queued = false;
                try { await refresh(); } catch (Exception ex) { Ui.LogError(ex, "刷新启动状态"); }
                finally { running = false; if (!disposed) Resume(); }
            }));
        }
        public void Dispose()
        {
            if (disposed) return; disposed = true; queued = false;
            window.Activated -= Activated; window.Closed -= Closed; StartupStateHub.Changed -= Changed;
        }
    }
}
