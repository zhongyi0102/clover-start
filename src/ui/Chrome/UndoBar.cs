using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>
    /// 底部「撤销」提示条。
    ///
    /// ── 为什么自己画而不是用 MessageBox ──
    ///
    /// 删除单个文件是高频操作，弹模态框会打断节奏。
    /// 提示条不抢焦点、5 秒自动消失、点「撤销」就把文件从回收站还原。
    ///
    /// ── 还原怎么实现 ──
    ///
    /// 只使用本次删除的 $I 元数据回执定位具体 Shell 项，调用 canonical undelete。
    /// 后台 STA 请求、有限核对实际结果，绝不按显示名匹配历史同名文件。
    /// </summary>
    class UndoBar
    {
        /// <summary>提示条停留时间。</summary>
        const int LifetimeMs = 5000;

        readonly Border root;
        readonly TextBlock message;
        readonly Button undoBtn;
        readonly Button keepBtn;
        readonly StackPanel host;

        DispatcherTimer timer;
        Action undoAction;
        Action keepAction;

        /// <summary>
        /// 点任一按钮后把焦点还给原处（不跳搜索框、不触发「点击面板外收起」）。
        /// 由调用方注入 —— UndoBar 不知道自己该还给谁。
        /// </summary>
        public Action OnFocusBack;

        /// <summary>
        /// 可见性变化回调（true = 刚显示，false = 刚隐藏）。
        ///
        /// 给宿主用的：提示条挂在 `toastHost` 上，而那个容器默认关掉命中
        /// （否则空容器会挡住底下的分类栏折叠按钮）。显示时要把它打开，
        /// 隐藏时要关回去 —— 这个时机只有 UndoBar 自己知道。
        /// </summary>
        public Action<bool> OnVisibilityChanged;

        /// <summary>当前是否可见。</summary>
        public bool IsVisible
        {
            get { try { return root != null && root.Visibility == Visibility.Visible; } catch { return false; } }
        }

        /// <summary>
        /// 构造。host 是放在面板底部的容器（通常是 filesPanel 的最后一个子元素位置）。
        /// </summary>
        public UndoBar(StackPanel host)
        {
            this.host = host;

            root = new Border();
            root.CornerRadius = new CornerRadius(Ui.R.Sm);
            root.Background = Ui.SearchBg;
            root.BorderBrush = Ui.Line;
            root.BorderThickness = new Thickness(1);
            root.Padding = new Thickness(Ui.S.Sm, 6, Ui.S.Sm, 6);
            root.Margin = new Thickness(0, Ui.S.Xs, 0, 0);
            root.Visibility = Visibility.Collapsed;

            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            g.ColumnDefinitions[1].Width = GridLength.Auto;
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions[2].Width = GridLength.Auto;

            message = Ui.T("", 11, Ui.Fg);
            message.VerticalAlignment = VerticalAlignment.Center;
            message.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(message, 0);
            g.Children.Add(message);

            undoBtn = new Button();
            undoBtn.Template = UiButtons.Template(Ui.R.Sm);
            undoBtn.Padding = new Thickness(10, 2, 10, 2);
            undoBtn.Cursor = System.Windows.Input.Cursors.Hand;
            undoBtn.Background = Brushes.Transparent;
            undoBtn.BorderBrush = Ui.Accent;
            undoBtn.BorderThickness = new Thickness(1);
            undoBtn.Margin = new Thickness(Ui.S.Sm, 0, 0, 0);
            undoBtn.HorizontalContentAlignment = HorizontalAlignment.Center;
            undoBtn.VerticalContentAlignment = VerticalAlignment.Center;

            TextBlock ub = Ui.T("撤销", 10.5, Ui.Accent);
            ub.VerticalAlignment = VerticalAlignment.Center;
            undoBtn.Content = ub;
            System.Windows.Automation.AutomationProperties.SetName(undoBtn, "撤销");

            undoBtn.Click += delegate
            {
                try
                {
                    Action a = undoAction;
                    Hide();
                    if (a != null) a();
                    FocusBack();
                }
                catch (Exception ex) { Ui.LogError(ex, "撤销删除"); }
            };

            // ---- 「保留」按钮（仅桌面移除场景显示）----
            keepBtn = new Button();
            keepBtn.Template = UiButtons.Template(Ui.R.Sm);
            keepBtn.Padding = new Thickness(10, 2, 10, 2);
            keepBtn.Cursor = System.Windows.Input.Cursors.Hand;
            keepBtn.Background = Ui.Accent;
            keepBtn.BorderBrush = Ui.Accent;
            keepBtn.BorderThickness = new Thickness(1);
            keepBtn.Margin = new Thickness(Ui.S.Sm, 0, 0, 0);
            keepBtn.Visibility = Visibility.Collapsed;
            keepBtn.HorizontalContentAlignment = HorizontalAlignment.Center;
            keepBtn.VerticalContentAlignment = VerticalAlignment.Center;

            TextBlock kb = Ui.T("保留", 10.5, Brushes.White);
            kb.VerticalAlignment = VerticalAlignment.Center;
            keepBtn.Content = kb;
            System.Windows.Automation.AutomationProperties.SetName(keepBtn, "保留");

            keepBtn.Click += delegate
            {
                try
                {
                    Action a = keepAction;
                    Hide();
                    if (a != null) a();
                    FocusBack();
                }
                catch (Exception ex) { Ui.LogError(ex, "保留桌面快捷方式"); }
            };

            Grid.SetColumn(undoBtn, 1);
            g.Children.Add(undoBtn);

            Grid.SetColumn(keepBtn, 2);
            g.Children.Add(keepBtn);

            root.Child = g;

            if (host != null) host.Children.Add(root);
        }

        /// <summary>
        /// 显示提示。text 例如「已移到回收站：a.txt」。
        ///
        /// undo 为 null → 不显示「撤销」按钮（批量部分失败场景）。
        /// keep 为 null → 不显示「保留」按钮（普通删除场景，只有桌面移除才给保留）。
        /// </summary>
        public void Show(string text, Action undo)
        {
            Show(text, undo, null, LifetimeMs);
        }

        /// <summary>显示无操作按钮的短提示，可自定义停留时间。</summary>
        public void Show(string text, Action undo, int lifetimeMs)
        {
            Show(text, undo, null, lifetimeMs);
        }

        /// <summary>
        /// 显示提示（三参数版）。
        ///
        /// keep = 「保留」按钮的回调（还原 + 加入保留名单）。
        /// 桌面快捷方式被移除时传它，让用户能一键把东西留下来。
        /// </summary>
        public void Show(string text, Action undo, Action keep)
        {
            Show(text, undo, keep, LifetimeMs);
        }

        void Show(string text, Action undo, Action keep, int lifetimeMs)
        {
            try
            {
                message.Text = text ?? "";
                undoAction = undo;
                keepAction = keep;
                undoBtn.Visibility = undo == null ? Visibility.Collapsed : Visibility.Visible;
                keepBtn.Visibility = keep == null ? Visibility.Collapsed : Visibility.Visible;

                root.Visibility = Visibility.Visible;
                if (Ui.ReducedMotion)
                {
                    root.BeginAnimation(UIElement.OpacityProperty, null);
                    root.Opacity = 1;
                }
                else
                {
                    root.Opacity = 0;
                    DoubleAnimation fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150));
                    root.BeginAnimation(UIElement.OpacityProperty, fade);
                }

                NotifyVisibility(true);

                // 重开计时（连删多次时每次都刷新 5 秒）
                if (timer == null)
                {
                    timer = new DispatcherTimer();
                    timer.Tick += delegate
                    {
                        timer.Stop();
                        Hide();
                    };
                }
                timer.Stop();
                timer.Interval = TimeSpan.FromMilliseconds(Math.Max(250, lifetimeMs));
                timer.Start();
            }
            catch (Exception ex) { Ui.LogError(ex, "显示撤销提示"); }
        }

        /// <summary>
        /// 把焦点还给原处。
        ///
        /// 不调 `Activate()`、不碰搜索框 —— 否则会跳焦点、还可能触发
        /// 「点击面板外自动收起」。只调调用方注入的回调（通常是列表的 Focus）。
        /// </summary>
        void FocusBack()
        {
            try
            {
                if (OnFocusBack != null) OnFocusBack();
            }
            catch { }
        }

        /// <summary>立即隐藏。</summary>
        /// <summary>立即隐藏。</summary>
        public void Hide()
        {
            try
            {
                if (timer != null) timer.Stop();
                undoAction = null;
                if (root == null) return;

                if (Ui.ReducedMotion)
                {
                    root.BeginAnimation(UIElement.OpacityProperty, null);
                    root.Opacity = 1;
                    root.Visibility = Visibility.Collapsed;
                    NotifyVisibility(false);
                }
                else
                {
                    DoubleAnimation fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(120));
                    fade.Completed += delegate
                    {
                        try { root.Visibility = Visibility.Collapsed; } catch { }
                        NotifyVisibility(false);
                    };
                    root.BeginAnimation(UIElement.OpacityProperty, fade);
                }
            }
            catch { }
        }

        void NotifyVisibility(bool on)
        {
            try
            {
                if (OnVisibilityChanged != null) OnVisibilityChanged(on);
            }
            catch { }
        }

        // ========== 撤销实现 ==========

        /// <summary>
        /// 精确回执在后台还原；五秒超时只报告未确认，且不继续发出批量请求。
        /// </summary>
        public static void RestoreReceiptsAsync(List<RecycleReceipt> receipts, Dispatcher dispatcher, Action<RecycleRestore.Result> completed, Action<RecycleRestore.Result> persist = null)
        {
            receipts = receipts == null ? new List<RecycleReceipt>() : new List<RecycleReceipt>(receipts);
            int delivered = 0;
            System.Threading.Timer watchdog = null;
            Action<RecycleRestore.Result> deliver = delegate(RecycleRestore.Result result)
            {
                if (System.Threading.Interlocked.Exchange(ref delivered, 1) != 0) return;
                if (watchdog != null) watchdog.Dispose();
                try
                {
                    if (!dispatcher.HasShutdownStarted && !ErrorLog.ShuttingDown)
                        dispatcher.BeginInvoke(new Action(delegate { if (!ErrorLog.ShuttingDown) completed(result); }));
                }
                catch { }
            };
            watchdog = new System.Threading.Timer(delegate
            { deliver(new RecycleRestore.Result { Unconfirmed = receipts.Count }); }, null, 5000, System.Threading.Timeout.Infinite);
            System.Threading.Tasks.Task<RecycleRestore.Result> task = FileOperationLifetime.RunStaAsync("回收站撤销", delegate
            {
                RecycleRestore.Result result = RecycleRestore.Restore(receipts, delegate { return System.Threading.Volatile.Read(ref delivered) != 0; });
                if (persist != null) persist(result);
                return result;
            });
            task.ContinueWith(delegate(System.Threading.Tasks.Task<RecycleRestore.Result> done)
            {
                if (done.IsFaulted) { Exception observed = done.Exception; }
                deliver(done.Status == System.Threading.Tasks.TaskStatus.RanToCompletion ? done.Result
                    : new RecycleRestore.Result { Unconfirmed = receipts.Count });
            }, System.Threading.Tasks.TaskScheduler.Default);
        }
    }
}
