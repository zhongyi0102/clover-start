using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace Clover
{
    /// <summary>One-way fault boundary: stop side effects, restore, choose, shutdown.
    /// No path returns the damaged UI to normal operation.</summary>
    sealed class FaultRecovery
    {
        int faulted;
        public bool IsFaulted { get { return faulted != 0; } }
        public bool RestartRequested { get; private set; }

        public void Handle(Action record, Action stop, Action restore, Func<bool> chooseRestart,
            Action shutdown)
        {
            if (Interlocked.Exchange(ref faulted, 1) != 0) return;
            try
            {
                Try(record);
                Try(stop);
                Try(restore);
                RestartRequested = chooseRestart != null && chooseRestart();
            }
            catch { RestartRequested = false; }
            finally { Try(shutdown); }
        }

        static void Try(Action action) { try { if (action != null) action(); } catch { } }

        internal static bool ChooseRestart()
        {
            // Use a separate, minimal native window; never reuse the faulty panel.
            Window dialog = AppWindows.Create(AppWindowKind.Recovery);
            dialog.Title = AppBrand.Caption("异常恢复"); dialog.SizeToContent = SizeToContent.WidthAndHeight;
            dialog.ResizeMode = ResizeMode.NoResize; dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.ShowInTaskbar = true; dialog.Background = Ui.Bg; dialog.FontFamily = Ui.YaHei;
            StackPanel body = new StackPanel { Margin = new Thickness(Ui.S.Lg), MaxWidth = 400 };
            body.Children.Add(Ui.T("界面发生异常", 16, Ui.Fg, FontWeights.SemiBold));
            TextBlock detail = Ui.T("后台维护已停止，已尝试恢复系统任务栏。详细信息已写入 config\\error.log。\n\n当前实例将退出。安全模式重启不会更改你的设置。若文件操作尚未完成，请检查原位置和回收站。", 13, Ui.Fg);
            detail.Margin = new Thickness(0, Ui.S.Md, 0, Ui.S.Md);
            detail.TextWrapping = TextWrapping.Wrap;
            body.Children.Add(detail);
            StackPanel actions = new StackPanel { Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right };
            Button exit = new Button { Content = "退出", IsCancel = true,
                Padding = new Thickness(12, 6, 12, 6), Foreground = Ui.Fg, Background = Ui.SearchBg,
                BorderBrush = Ui.Line, BorderThickness = new Thickness(1), Template = UiButtons.Template(Ui.R.Sm) };
            Button restart = new Button { Content = "安全模式重启", Margin = new Thickness(Ui.S.Sm, 0, 0, 0),
                Padding = new Thickness(12, 6, 12, 6), Foreground = Ui.Fg, Background = Ui.SearchBg,
                BorderBrush = Ui.Line, BorderThickness = new Thickness(1), Template = UiButtons.Template(Ui.R.Sm) };
            exit.Click += delegate { dialog.DialogResult = false; };
            restart.Click += delegate { dialog.DialogResult = true; };
            actions.Children.Add(exit); actions.Children.Add(restart); body.Children.Add(actions);
            dialog.Content = body;
            dialog.Loaded += delegate { exit.Focus(); };
            try { return dialog.ShowDialog() == true; }
            finally { dialog.Close(); }
        }
    }
}
