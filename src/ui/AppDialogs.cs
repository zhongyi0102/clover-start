using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Clover
{
    /// <summary>Owner-scoped mature in-window confirmations; cancel is the default.</summary>
    static class AppDialogs
    {
        static readonly DependencyProperty HostProperty = DependencyProperty.RegisterAttached("Host", typeof(Wpf.Ui.Controls.ContentDialogHost), typeof(AppDialogs));
        static readonly DependencyProperty BusyProperty = DependencyProperty.RegisterAttached("Busy", typeof(bool), typeof(AppDialogs), new PropertyMetadata(false));
        internal static bool Busy(Window window) { return (bool)window.GetValue(BusyProperty); }
        internal static void Register(Window window, Wpf.Ui.Controls.ContentDialogHost host)
        {
            window.SetValue(HostProperty, host);
            window.Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e) { if (Busy(window)) e.Cancel = true; };
        }
        internal static async Task<bool> ConfirmAsync(Window owner, string title, string message, string action = "继续")
        {
            owner.Dispatcher.VerifyAccess();
            // Direct callers (tests, commands before Application.Run) may not yet
            // have a dispatcher context. The library's async UI continuations need it.
            if (Busy(owner)) return false;
            Wpf.Ui.Controls.ContentDialogHost host = owner.GetValue(HostProperty) as Wpf.Ui.Controls.ContentDialogHost;
            if (host == null) throw new InvalidOperationException("Confirmation requires AppWindows host.");
            SynchronizationContext previousContext = SynchronizationContext.Current;
            if (previousContext == null) SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(owner.Dispatcher));
            owner.SetValue(BusyProperty, true);
            bool result = false;
            Exception failure = null;
            try
            {
                TextBox detail = new TextBox { Text = message, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                    BorderThickness = new Thickness(0), Background = Ui.Bg, Foreground = Ui.Fg,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = Math.Max(80, Math.Min(360, owner.ActualHeight - 200)) };
                Wpf.Ui.Controls.ContentDialog dialog = new Wpf.Ui.Controls.ContentDialog(host)
                    { Title = title, Content = detail, PrimaryButtonText = action, CloseButtonText = "取消",
                        DefaultButton = Wpf.Ui.Controls.ContentDialogButton.Close, FontFamily = Ui.YaHei };
                // ThemesDictionary does not initialize accent resources by itself. Without
                // this bridge the library primary button has white text on a transparent fill.
                // Keep the mature template/command, map only its colors to our semantic tokens.
                Action updateColors = delegate
                {
                    Color accent = Ui.Accent.Color;
                    uint rgb = (uint)(accent.R << 16 | accent.G << 8 | accent.B);
                    // AccentText is link text on AccentSoft, not text on a solid accent.
                    uint ink = WallpaperAppearance.Contrast(rgb, 0xFFFFFF) >= WallpaperAppearance.Contrast(rgb, 0)
                        ? 0xFFFFFFu : 0u;
                    SolidColorBrush foreground = new SolidColorBrush(Color.FromRgb((byte)(ink >> 16), (byte)(ink >> 8), (byte)ink));
                    foreach (string key in new[] { "AccentButtonBackground", "AccentButtonBackgroundPointerOver", "AccentButtonBackgroundPressed" })
                        dialog.Resources[key] = Ui.Accent.CloneCurrentValue();
                    foreach (string key in new[] { "AccentButtonForeground", "AccentButtonForegroundPointerOver", "AccentButtonForegroundPressed" })
                        dialog.Resources[key] = foreground;
                };
                updateColors(); Ui.ThemeChanged += updateColors;
                try { result = await dialog.ShowAsync(CancellationToken.None) == Wpf.Ui.Controls.ContentDialogResult.Primary; }
                finally { Ui.ThemeChanged -= updateColors; }
            }
            catch (Exception ex) { failure = ex; }
            if (owner.Dispatcher.CheckAccess()) owner.SetValue(BusyProperty, false);
            else await owner.Dispatcher.InvokeAsync(new Action(delegate { owner.SetValue(BusyProperty, false); }));
            if (previousContext == null) SynchronizationContext.SetSynchronizationContext(null);
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            return result;
        }
    }
}
