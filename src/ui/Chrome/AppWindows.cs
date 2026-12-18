using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;

namespace Clover
{
    enum AppWindowKind { Workspace, Editor, Confirmation, Overlay, Recovery }

    /// <summary>All windows declare lifetime/interaction, not bespoke title-bar hooks.</summary>
    static class AppWindows
    {
        static readonly DependencyProperty KindProperty = DependencyProperty.RegisterAttached(
            "Kind", typeof(AppWindowKind), typeof(AppWindows), new PropertyMetadata(AppWindowKind.Confirmation));
        static readonly DependencyProperty AttachedProperty = DependencyProperty.RegisterAttached(
            "Attached", typeof(bool), typeof(AppWindows), new PropertyMetadata(false));
        static readonly DependencyProperty BodyProperty = DependencyProperty.RegisterAttached("Body", typeof(ContentControl), typeof(AppWindows));
        static readonly Dictionary<string, Window> workspaces = new Dictionary<string, Window>();

        internal static Window Create(AppWindowKind kind)
        {
            UiDependencies.Ensure();
            Window window = kind == AppWindowKind.Recovery ? new Window() : CreateFluent();
            Register(window, kind);
            return window;
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        static Window CreateFluent() { return new Wpf.Ui.Controls.FluentWindow(); }
        internal static AppWindowKind Kind(Window window) { return (AppWindowKind)window.GetValue(KindProperty); }
        internal static void Register(Window window, AppWindowKind kind)
        {
            window.SetValue(KindProperty, kind);
            if (kind == AppWindowKind.Overlay || kind == AppWindowKind.Recovery) return;
            window.Loaded += delegate { Clamp(window); };
            window.SourceInitialized += delegate
            {
                HwndSource source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
                if (source != null) source.AddHook(delegate(IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled)
                {
                    if (msg == 0x02E0 || msg == 0x0232) window.Dispatcher.BeginInvoke(new Action(delegate { if (window.IsVisible) Clamp(window); }));
                    return IntPtr.Zero;
                });
            };
        }
        internal static void Clamp(Window window)
        {
            if (window.WindowState != WindowState.Normal) return;
            Rect area = WindowPos.WorkAreaDip(window);
            window.MinWidth = Math.Min(window.MinWidth, area.Width);
            window.MinHeight = Math.Min(window.MinHeight, area.Height);
            window.MaxWidth = area.Width; window.MaxHeight = area.Height;
            if (!double.IsNaN(window.Width)) window.Width = Math.Min(window.Width, area.Width);
            if (!double.IsNaN(window.Height)) window.Height = Math.Min(window.Height, area.Height);
            if (double.IsNaN(window.Left) || double.IsNaN(window.Top)) return;
            double width = double.IsNaN(window.Width) ? window.ActualWidth : window.Width;
            double height = double.IsNaN(window.Height) ? window.ActualHeight : window.Height;
            window.Left = Math.Max(area.Left, Math.Min(window.Left, area.Right - width));
            window.Top = Math.Max(area.Top, Math.Min(window.Top, area.Bottom - height));
        }
        internal static void RestoreAndActivate(Window window)
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            if (!window.IsVisible) window.Show();
            window.Activate();
        }
        internal static void ShowWorkspace(string key, Window window)
        {
            Window existing;
            if (workspaces.TryGetValue(key, out existing) && existing != window)
            { window.Close(); RestoreAndActivate(existing); return; }
            workspaces[key] = window;
            window.Closed += delegate { Window current; if (workspaces.TryGetValue(key, out current) && current == window) workspaces.Remove(key); };
            Attach(window); RestoreAndActivate(window);
        }
        internal static bool ActivateWorkspace(string key)
        {
            Window existing;
            if (!workspaces.TryGetValue(key, out existing)) return false;
            RestoreAndActivate(existing); return true;
        }
        internal static Action ShowPage(Window window, UIElement page)
        {
            ContentControl body = window.GetValue(BodyProperty) as ContentControl;
            if (body == null) throw new InvalidOperationException("Editor requires AppWindows workspace.");
            Grid pages = body.Content as Grid;
            UIElement previous = null;
            foreach (UIElement item in pages.Children) if (item.Visibility == Visibility.Visible) previous = item;
            IInputElement focus = Keyboard.FocusedElement;
            if (previous != null) previous.Visibility = Visibility.Collapsed;
            pages.Children.Add(page);
            return delegate
            {
                // Keep the page in the same resource ancestry. Removing controls
                // mid-storyboard can invalidate animated default values in WPF.
                page.Visibility = Visibility.Collapsed;
                if (previous != null) previous.Visibility = Visibility.Visible;
                UIElement element = focus as UIElement;
                if (element != null && element.IsVisible) element.Focus();
            };
        }
        internal static void Attach(Window window)
        {
            if ((bool)window.GetValue(AttachedProperty)) return;
            window.SetValue(AttachedProperty, true);
            bool workspace = Kind(window) == AppWindowKind.Workspace;
            if (workspace)
            {
                window.Owner = null; window.Topmost = false; window.ShowInTaskbar = true;
                window.ResizeMode = ResizeMode.CanResize;
                if (window.WindowStartupLocation == WindowStartupLocation.CenterOwner)
                    window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
            if (Kind(window) == AppWindowKind.Overlay || Kind(window) == AppWindowKind.Recovery) return;
            UIElement content = window.Content as UIElement;
            window.Content = null;
            Shell(window, content, workspace);
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Shell(Window window, UIElement content, bool workspace)
        {
            Wpf.Ui.Controls.FluentWindow fluent = window as Wpf.Ui.Controls.FluentWindow;
            if (fluent == null) return;
            Wpf.Ui.Markup.ThemesDictionary theme = new Wpf.Ui.Markup.ThemesDictionary
                { Theme = Ui.AppliedTheme == Ui.ThemeMode.Dark ? Wpf.Ui.Appearance.ApplicationTheme.Dark : Wpf.Ui.Appearance.ApplicationTheme.Light };
            window.Resources.MergedDictionaries.Add(theme);
            window.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
            // 让 WPF UI 控件（导航选中条、输入框聚焦线等）跟随归位的主题强调色，不再出现默认的 Windows 蓝。
            window.Resources["SystemAccentColorPrimaryBrush"] = Ui.Accent;
            window.Resources["AccentFillColorDefaultBrush"] = Ui.Accent;
            window.Resources["AccentTextFillColorPrimaryBrush"] = Ui.AccentText;
            Action update = delegate
            {
                theme.Theme = Ui.AppliedTheme == Ui.ThemeMode.Dark ? Wpf.Ui.Appearance.ApplicationTheme.Dark : Wpf.Ui.Appearance.ApplicationTheme.Light;
                // Fluent theme background manager can set a local window brush;
                // restore the project's mutable semantic brush after its update.
                window.Background = Ui.Bg;
            };
            Ui.ThemeChanged += update;
            window.Closed += delegate { Ui.ThemeChanged -= update; };
            fluent.ExtendsContentIntoTitleBar = true;
            window.Background = Ui.Bg;
            Wpf.Ui.Controls.TitleBar bar = new Wpf.Ui.Controls.TitleBar
            { Height = 40, ShowMinimize = workspace, ShowMaximize = workspace, ShowClose = true,
                Background = Ui.Bg, Foreground = Ui.Fg, FontFamily = Ui.YaHei };
            bar.SetBinding(Wpf.Ui.Controls.TitleBar.TitleProperty, new Binding("Title") { Source = window });
            Grid grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(bar);
            Grid pages = new Grid(); if (content != null) pages.Children.Add(content);
            ContentControl body = new ContentControl { Content = pages, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
            window.SetValue(BodyProperty, body); Grid.SetRow(body, 1); grid.Children.Add(body);
            Grid overlay = new Grid(); overlay.Children.Add(grid);
            Wpf.Ui.Controls.ContentDialogHost dialogHost = new Wpf.Ui.Controls.ContentDialogHost();
            overlay.Children.Add(dialogHost); AppDialogs.Register(window, dialogHost);
            window.Content = new Border { Background = Ui.Bg, BorderBrush = Ui.Line, BorderThickness = new Thickness(1), Child = overlay };
        }
        internal static void Escape(Window window, Func<bool> first)
        {
            window.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Handled || e.Key != Key.Escape) return;
                if (first == null || !first()) window.Close();
                e.Handled = true;
            };
        }
    }
}
