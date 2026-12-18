using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Clover
{
    /// <summary>
    /// 智能整理规则管理。规则按从上到下的顺序匹配；编辑只改配置，不碰文件。
    /// </summary>
    class DesktopOrganizeRulesDialog
    {
        readonly Window dlg;
        readonly string baseDir;
        readonly Dictionary<string, string> desks;
        readonly DesktopOrganizeRules store;
        readonly StackPanel list;
        readonly TextBlock empty;

        public DesktopOrganizeRulesDialog(Window owner, string baseDir,
            Dictionary<string, string> desks)
        {
            this.baseDir = baseDir ?? "";
            this.desks = desks ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            store = DesktopOrganizeRules.Load(this.baseDir);

            dlg = AppWindows.Create(AppWindowKind.Workspace);
            dlg.Title = AppBrand.Text("四叶草 · 整理规则");
            dlg.Width = 760;
            dlg.Height = 590;
            dlg.MinWidth = 600;
            dlg.MinHeight = 430;
            dlg.Owner = owner;
            dlg.WindowStartupLocation = owner != null
                ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
            dlg.ResizeMode = ResizeMode.CanResize;
            dlg.ShowInTaskbar = false;
            dlg.Background = Ui.Bg;

            Grid shell = new Grid();
            shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            StackPanel header = new StackPanel();
            header.Margin = new Thickness(Ui.S.Xl, Ui.S.Lg, Ui.S.Xl, Ui.S.Md);

            TextBlock title = Ui.T("智能整理规则", 15, Ui.Fg, FontWeights.SemiBold);
            header.Children.Add(title);

            TextBlock hint = Ui.T(
                "从上到下匹配；多条命中时采用最前一条。执行前仍会逐项预览。",
                11, Ui.Sub);
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Margin = new Thickness(0, Ui.S.Xs, 0, 0);
            header.Children.Add(hint);
            Grid.SetRow(header, 0);
            shell.Children.Add(header);

            StackPanel actions = new StackPanel();
            actions.Orientation = Orientation.Horizontal;
            actions.Margin = new Thickness(Ui.S.Xl, 0, Ui.S.Xl, Ui.S.Md);
            actions.Children.Add(ActionButton("新建规则", true, delegate { AddRule(); }, "新建整理规则"));
            Grid.SetRow(actions, 1);
            shell.Children.Add(actions);

            ScrollViewer scroll = new ScrollViewer();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            scroll.Margin = new Thickness(Ui.S.Xl, 0, Ui.S.Xl, 0);

            list = new StackPanel();
            list.Orientation = Orientation.Vertical;
            empty = Ui.T("还没有规则。新建一条规则后，再从桌面收纳页预览执行。", 11.5, Ui.Sub);
            empty.TextWrapping = TextWrapping.Wrap;
            empty.Margin = new Thickness(0, Ui.S.Lg, 0, 0);
            list.Children.Add(empty);
            scroll.Content = list;
            Grid.SetRow(scroll, 2);
            shell.Children.Add(scroll);

            StackPanel footer = new StackPanel();
            footer.Orientation = Orientation.Horizontal;
            footer.HorizontalAlignment = HorizontalAlignment.Right;
            footer.Margin = new Thickness(Ui.S.Xl, Ui.S.Md, Ui.S.Xl, Ui.S.Lg);
            footer.Children.Add(ActionButton("关闭", false, delegate { dlg.Close(); }, "关闭规则管理"));
            Grid.SetRow(footer, 3);
            shell.Children.Add(footer);

            DialogChrome.UseCloseOnlyTitleBar(dlg, shell);
            AppWindows.Escape(dlg, null);
            Refresh();
        }

        public void Show()
        {
            try
            {
                AppWindows.ShowWorkspace("organize-rules", dlg);
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "显示智能整理规则");
            }
        }

        internal Window WindowForTest { get { return dlg; } }

        void Refresh()
        {
            list.Children.Clear();
            if (store.Items.Count == 0)
            {
                list.Children.Add(empty);
                return;
            }

            for (int i = 0; i < store.Items.Count; i++)
                list.Children.Add(RuleRow(store.Items[i], i));
        }

        FrameworkElement RuleRow(DesktopOrganizeRule rule, int index)
        {
            Border box = new Border();
            box.Background = Ui.SearchBg;
            box.BorderBrush = Ui.Line;
            box.BorderThickness = new Thickness(1);
            box.CornerRadius = new CornerRadius(Ui.R.Sm);
            box.Padding = new Thickness(Ui.S.Md);
            box.Margin = new Thickness(0, 0, 0, Ui.S.Sm);

            Grid row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel text = new StackPanel();
            text.Orientation = Orientation.Vertical;

            StackPanel nameLine = new StackPanel();
            nameLine.Orientation = Orientation.Horizontal;

            CheckBox enabled = new CheckBox();
            enabled.IsChecked = rule.Enabled;
            enabled.VerticalAlignment = VerticalAlignment.Center;
            enabled.ToolTip = "启用或停用这条规则";
            AutomationProperties.SetName(enabled, "启用规则 " + (rule.Name ?? ""));
            enabled.Checked += delegate { rule.Enabled = true; SaveAndRefresh(false); };
            enabled.Unchecked += delegate { rule.Enabled = false; SaveAndRefresh(false); };
            nameLine.Children.Add(enabled);

            TextBlock name = Ui.T((index + 1) + ". " + (rule.Name ?? ""), 12.5, Ui.Fg,
                FontWeights.SemiBold);
            name.Margin = new Thickness(Ui.S.Sm, 0, 0, 0);
            nameLine.Children.Add(name);
            text.Children.Add(nameLine);

            TextBlock condition = Ui.T(DesktopOrganizePlanner.ConditionSummary(rule), 10.5, Ui.Sub);
            condition.TextWrapping = TextWrapping.Wrap;
            condition.Margin = new Thickness(24, Ui.S.Xs, 0, 0);
            text.Children.Add(condition);

            TextBlock result = Ui.T(ActionSummary(rule), 10.5, Ui.Sub);
            result.TextWrapping = TextWrapping.Wrap;
            result.Margin = new Thickness(24, 2, 0, 0);
            text.Children.Add(result);

            Grid.SetColumn(text, 0);
            row.Children.Add(text);

            StackPanel buttons = new StackPanel();
            buttons.Orientation = Orientation.Horizontal;
            buttons.VerticalAlignment = VerticalAlignment.Center;
            buttons.Margin = new Thickness(Ui.S.Md, 0, 0, 0);
            buttons.Children.Add(SmallButton("上移", delegate { Move(index, -1); }, index > 0));
            buttons.Children.Add(SmallButton("下移", delegate { Move(index, 1); }, index + 1 < store.Items.Count));
            buttons.Children.Add(SmallButton("编辑", delegate { EditRule(rule, index); }, true));
            buttons.Children.Add(SmallButton("删除", delegate { DeleteRule(rule, index); }, true));
            Grid.SetColumn(buttons, 1);
            row.Children.Add(buttons);

            box.Child = row;
            return box;
        }

        static string ActionSummary(DesktopOrganizeRule rule)
        {
            string action = DesktopOrganizeRules.ActionText(rule.Action);
            if (rule.Action == DesktopRuleAction.Ignore) return "动作：忽略";
            string kind = rule.TargetKind == DesktopRuleTargetKind.Desk ? "桌面" : "文件夹";
            return "动作：" + action + "到" + kind + "「" + (rule.Target ?? "") + "」";
        }

        async void AddRule()
        {
            if (store.Items.Count >= DesktopOrganizeRules.MaxRules)
            {
                MessageBox.Show(dlg, "最多支持 " + DesktopOrganizeRules.MaxRules + " 条规则。",
                    AppBrand.Text("四叶草 · 整理规则"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            DesktopOrganizeRule rule = new DesktopOrganizeRule();
            rule.Id = Guid.NewGuid().ToString("N");
            rule.TargetKind = DesktopRuleTargetKind.Desk;
            foreach (KeyValuePair<string, string> kv in desks) { rule.Target = kv.Key; break; }

            DesktopOrganizeRule edited = await DesktopOrganizeRuleEditorDialog.Edit(dlg, rule, desks, true);
            if (edited == null) return;
            store.Items.Add(edited);
            SaveAndRefresh(true);
        }

        async void EditRule(DesktopOrganizeRule rule, int index)
        {
            DesktopOrganizeRule edited = await DesktopOrganizeRuleEditorDialog.Edit(dlg, rule, desks, false);
            if (edited == null) return;
            store.Items[index] = edited;
            SaveAndRefresh(true);
        }

        void DeleteRule(DesktopOrganizeRule rule, int index)
        {
            if (!TextPromptDialog.Confirm(dlg, "删除规则",
                "删除「" + (rule.Name ?? "") + "」？\r\n\r\n这只删除规则，不会移动或删除任何文件。",
                "删除规则", true)) return;
            store.Items.RemoveAt(index);
            SaveAndRefresh(true);
        }

        void Move(int index, int offset)
        {
            int target = index + offset;
            if (index < 0 || target < 0 || index >= store.Items.Count || target >= store.Items.Count)
                return;
            DesktopOrganizeRule rule = store.Items[index];
            store.Items.RemoveAt(index);
            store.Items.Insert(target, rule);
            SaveAndRefresh(true);
        }

        void SaveAndRefresh(bool rebuild)
        {
            string error;
            if (!store.Save(out error))
            {
                MessageBox.Show(dlg, "规则未能保存：\r\n" + error,
                    AppBrand.Text("四叶草 · 整理规则"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (rebuild) Refresh();
        }

        static Border ActionButton(string label, bool primary, Action onClick, string automationName)
        {
            Border button = InteractiveBorder(label, primary, onClick, 32, 14);
            AutomationProperties.SetName(button, automationName);
            return button;
        }

        static Border SmallButton(string label, Action onClick, bool enabled)
        {
            Border button = InteractiveBorder(label, false, onClick, 28, 10);
            button.Margin = new Thickness(Ui.S.Xs, 0, 0, 0);
            button.IsEnabled = enabled;
            button.Opacity = enabled ? 1 : 0.4;
            AutomationProperties.SetName(button, label + "规则");
            return button;
        }

        internal static Border InteractiveBorder(string label, bool primary, Action onClick,
            double height, double horizontalPadding)
        {
            Border b = new Border();
            b.Height = height;
            b.MinWidth = 64;
            b.CornerRadius = new CornerRadius(Ui.R.Sm);
            b.Padding = new Thickness(horizontalPadding, 0, horizontalPadding, 0);
            b.Margin = new Thickness(0, 0, Ui.S.Sm, 0);
            b.Cursor = Cursors.Hand;
            b.Focusable = true;
            b.Background = primary ? Ui.Accent : Ui.SearchBg;
            b.BorderBrush = primary ? Ui.Accent : Ui.Line;
            b.BorderThickness = new Thickness(primary ? 0 : 1);

            TextBlock text = Ui.T(label, 11.5,
                primary ? Brushes.White : Ui.Fg,
                primary ? FontWeights.SemiBold : FontWeights.Normal);
            text.VerticalAlignment = VerticalAlignment.Center;
            text.HorizontalAlignment = HorizontalAlignment.Center;
            b.Child = text;

            b.MouseEnter += delegate { if (b.IsEnabled) b.Opacity = 0.84; };
            b.MouseLeave += delegate { if (b.IsEnabled) b.Opacity = 1; };
            b.GotKeyboardFocus += delegate { if (!primary) b.Background = Ui.AccentSoft; };
            b.LostKeyboardFocus += delegate { if (!primary) b.Background = Ui.SearchBg; };
            b.MouseLeftButtonUp += delegate
            {
                if (b.IsEnabled && onClick != null) onClick();
            };
            b.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (!b.IsEnabled || (e.Key != Key.Enter && e.Key != Key.Space)) return;
                if (onClick != null) onClick();
                e.Handled = true;
            };
            return b;
        }
    }

}
