using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Clover
{
    /// <summary>Cached sections: navigating never reconstructs controls or their state.</summary>
    sealed class SettingsNavigation
    {
        static readonly DependencyProperty NavigationProperty = DependencyProperty.RegisterAttached("Navigation", typeof(SettingsNavigation), typeof(SettingsNavigation));
        internal static SettingsNavigation For(Window window) { return (SettingsNavigation)window.GetValue(NavigationProperty); }
        internal readonly Grid Root = new Grid();
        internal readonly TextBox Search = new TextBox();
        internal SettingsWindow.Section Current { get; private set; }
        internal ScrollViewer Page(SettingsWindow.Section section) { return pages[section]; }
        readonly Wpf.Ui.Controls.NavigationView navigation = new Wpf.Ui.Controls.NavigationView();
        readonly Dictionary<SettingsWindow.Section, ScrollViewer> pages = new Dictionary<SettingsWindow.Section, ScrollViewer>();
        readonly Dictionary<SettingsWindow.Section, Wpf.Ui.Controls.NavigationViewItem> items = new Dictionary<SettingsWindow.Section, Wpf.Ui.Controls.NavigationViewItem>();
        readonly Dictionary<FrameworkElement, string> keywords = new Dictionary<FrameworkElement, string>();
        readonly ContentControl host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        readonly ListBox results = new ListBox();
        readonly List<FrameworkElement> matches = new List<FrameworkElement>();

        internal SettingsNavigation(Window window, StackPanel column,
            Dictionary<SettingsWindow.Section, FrameworkElement> anchors, ScrollViewer first)
        {
            window.SetValue(NavigationProperty, this);
            SettingsWindow.Section section = SettingsWindow.Section.General;
            Dictionary<SettingsWindow.Section, StackPanel> columns = new Dictionary<SettingsWindow.Section, StackPanel>();
            foreach (SettingsWindow.Section s in Enum.GetValues(typeof(SettingsWindow.Section))) columns[s] = new StackPanel();
            List<UIElement> controls = new List<UIElement>();
            foreach (UIElement control in column.Children) controls.Add(control);
            column.Children.Clear();
            foreach (UIElement control in controls)
            {
                foreach (KeyValuePair<SettingsWindow.Section, FrameworkElement> anchor in anchors)
                    if (anchor.Value == control) section = anchor.Key;
                columns[section].Children.Add(control);
                FrameworkElement element = control as FrameworkElement;
                if (element != null) keywords[element] = Text(control);
            }
            foreach (SettingsWindow.Section s in Enum.GetValues(typeof(SettingsWindow.Section)))
            {
                ScrollViewer scroll = s == SettingsWindow.Section.General ? first : new ScrollViewer
                    { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Padding = first.Padding, Template = first.Template };
                scroll.Content = columns[s]; pages[s] = scroll;
                Wpf.Ui.Controls.NavigationViewItem item = new Wpf.Ui.Controls.NavigationViewItem { Content = Label(s), Tag = s };
                item.Click += delegate { Select((SettingsWindow.Section)item.Tag); };
                navigation.MenuItems.Add(item); items[s] = item;
            }
            navigation.OpenPaneLength = 176; navigation.IsBackButtonVisible = Wpf.Ui.Controls.NavigationViewBackButtonVisible.Collapsed;
            navigation.IsPaneToggleVisible = true; navigation.PaneDisplayMode = Wpf.Ui.Controls.NavigationViewPaneDisplayMode.Left;
            navigation.Transition = Wpf.Ui.Animations.Transition.None;
            navigation.Loaded += delegate { navigation.ReplaceContent(host); };
            Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            DockPanel searchRow = new DockPanel { Margin = new Thickness(Ui.S.Lg, Ui.S.Md, Ui.S.Lg, Ui.S.Sm) };
            TextBlock label = Ui.T("查找设置", 12, Ui.Sub); label.Margin = new Thickness(0, 0, Ui.S.Sm, 0); label.VerticalAlignment = VerticalAlignment.Center;
            searchRow.Children.Add(label);
            Search.Background = Ui.SearchBg; Search.Foreground = Ui.Fg; Search.CaretBrush = Ui.Fg; Search.BorderBrush = Ui.Line;
            Search.Padding = new Thickness(Ui.S.Sm); AutomationProperties.SetName(Search, "查找设置");
            Search.TextChanged += delegate { Find(); }; searchRow.Children.Add(Search); Root.Children.Add(searchRow);
            Grid.SetRow(navigation, 1); Root.Children.Add(navigation);
            results.Background = Ui.Bg; results.Foreground = Ui.Fg; results.BorderBrush = Ui.Line;
            results.MouseDoubleClick += delegate { OpenResult(); };
            results.KeyDown += delegate(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { OpenResult(); e.Handled = true; } };
            window.SizeChanged += delegate
            {
                Wpf.Ui.Controls.NavigationViewPaneDisplayMode mode = window.ActualWidth < 720
                    ? Wpf.Ui.Controls.NavigationViewPaneDisplayMode.Top : Wpf.Ui.Controls.NavigationViewPaneDisplayMode.Left;
                if (navigation.PaneDisplayMode == mode) return;
                StopLayoutAnimations(navigation);
                navigation.PaneDisplayMode = mode;
                navigation.ApplyTemplate(); navigation.ReplaceContent(host);
            };
            Select(SettingsWindow.Section.General);
        }
        internal void Select(SettingsWindow.Section section)
        {
            Current = section;
            foreach (KeyValuePair<SettingsWindow.Section, Wpf.Ui.Controls.NavigationViewItem> pair in items) pair.Value.IsActive = pair.Key == section;
            host.Content = pages[section];
        }
        void Find()
        {
            if (string.IsNullOrWhiteSpace(Search.Text)) { Select(Current); return; }
            results.Items.Clear(); matches.Clear();
            foreach (KeyValuePair<FrameworkElement, string> pair in keywords)
            {
                if (pair.Value.IndexOf(Search.Text.Trim(), StringComparison.OrdinalIgnoreCase) < 0) continue;
                SettingsWindow.Section section = SectionOf(pair.Key);
                string text = pair.Value.Replace("\n", " · ").Trim();
                matches.Add(pair.Key);
                results.Items.Add(new ListBoxItem { Content = new TextBlock { Text = Label(section) + " · " + text, TextWrapping = TextWrapping.Wrap,
                    Foreground = Ui.Fg, Margin = new Thickness(Ui.S.Sm) } });
            }
            if (matches.Count == 0) results.Items.Add("没有匹配的设置");
            host.Content = results;
        }
        SettingsWindow.Section SectionOf(FrameworkElement control)
        {
            foreach (KeyValuePair<SettingsWindow.Section, ScrollViewer> pair in pages)
                if (((StackPanel)pair.Value.Content).Children.Contains(control)) return pair.Key;
            return Current;
        }
        void OpenResult()
        {
            int index = results.SelectedIndex;
            if (index < 0 || index >= matches.Count) return;
            FrameworkElement target = matches[index]; Search.Clear(); Select(SectionOf(target));
            target.Dispatcher.BeginInvoke(new Action(delegate { target.BringIntoView(); target.Focus(); }));
        }
        internal bool HandleEscape()
        { if (Search.Text.Length == 0) return false; Search.Clear(); Search.Focus(); return true; }
        static string Label(SettingsWindow.Section section)
        { return new[] { "常规", "任务栏", "桌面收纳", "维护与诊断" }[(int)section]; }
        static void StopLayoutAnimations(DependencyObject node)
        {
            FrameworkElement element = node as FrameworkElement;
            if (element != null)
            {
                // Stop old pane storyboards before changing a template's Auto width.
                element.BeginAnimation(FrameworkElement.WidthProperty, null);
                element.BeginAnimation(FrameworkElement.HeightProperty, null);
            }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) StopLayoutAnimations(VisualTreeHelper.GetChild(node, i));
        }
        static string Text(DependencyObject node)
        {
            TextBlock text = node as TextBlock;
            if (text != null) return text.Text + "\n";
            string result = "";
            foreach (object child in LogicalTreeHelper.GetChildren(node))
            {
                DependencyObject dependency = child as DependencyObject;
                result += dependency != null ? Text(dependency) : Convert.ToString(child) + "\n";
            }
            return result;
        }
    }
}
