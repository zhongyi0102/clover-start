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
    /// <summary>整理执行前的逐项预览；只有“移动/复制”行可勾选。</summary>
    class DesktopOrganizePreviewDialog
    {
        readonly Window dlg;
        readonly DesktopOrganizePlan plan;
        readonly TextBlock summary;
        bool confirmed;

        public DesktopOrganizePreviewDialog(Window owner, DesktopOrganizePlan plan,
            int scanSkipped, string syncNotice = null)
        {
            this.plan = plan ?? new DesktopOrganizePlan();
            dlg = AppWindows.Create(AppWindowKind.Confirmation);
            dlg.Title = AppBrand.Text("四叶草 · 智能整理预览");
            dlg.Width = 980;
            dlg.Height = 620;
            dlg.MinWidth = 760;
            dlg.MinHeight = 430;
            dlg.Owner = owner;
            dlg.WindowStartupLocation = owner != null
                ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
            dlg.ResizeMode = ResizeMode.CanResize;
            dlg.ShowInTaskbar = false;
            dlg.Background = Ui.Bg;

            Grid root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            StackPanel header = new StackPanel();
            header.Margin = new Thickness(Ui.S.Xl, Ui.S.Lg, Ui.S.Xl, Ui.S.Sm);
            TextBlock title = Ui.T("检查后再执行", 15, Ui.Fg, FontWeights.SemiBold);
            header.Children.Add(title);
            summary = Ui.T("", 11, Ui.Sub);
            summary.Margin = new Thickness(0, Ui.S.Xs, 0, 0);
            summary.TextWrapping = TextWrapping.Wrap;
            AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
            header.Children.Add(summary);
            Grid.SetRow(header, 0); root.Children.Add(header);

            TextBlock safety = Ui.T(
                "同名项目会在预览中自动改名，绝不覆盖。预览后源或目标发生变化时，该项会停止并要求重新预览。",
                10.5, Ui.Sub);
            safety.TextWrapping = TextWrapping.Wrap;
            safety.Margin = new Thickness(Ui.S.Xl, 0, Ui.S.Xl, Ui.S.Md);
            if (scanSkipped > 0)
                safety.Text += " 另有 " + scanSkipped + " 个位置或项目无法整理，已跳过。";
            if (!string.IsNullOrEmpty(syncNotice)) safety.Text += "\n" + syncNotice;
            Grid.SetRow(safety, 1); root.Children.Add(safety);

            FrameworkElement headings = MakeHeadings();
            Grid.SetRow(headings, 2); root.Children.Add(headings);

            ScrollViewer scroll = new ScrollViewer();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.Margin = new Thickness(Ui.S.Xl, 0, Ui.S.Xl, 0);
            StackPanel rows = new StackPanel();
            foreach (DesktopOrganizePlanItem item in this.plan.Items)
                rows.Children.Add(MakeRow(item));
            scroll.Content = rows;
            Grid.SetRow(scroll, 3); root.Children.Add(scroll);

            StackPanel footer = new StackPanel();
            footer.Orientation = Orientation.Horizontal;
            footer.HorizontalAlignment = HorizontalAlignment.Right;
            footer.Margin = new Thickness(Ui.S.Xl, Ui.S.Md, Ui.S.Xl, Ui.S.Lg);
            Border cancel = DesktopOrganizeRulesDialog.InteractiveBorder("取消", false,
                delegate { dlg.Close(); }, 32, 14);
            Border execute = DesktopOrganizeRulesDialog.InteractiveBorder("执行选中项", true,
                delegate
                {
                    if (SelectedCount() <= 0) return;
                    confirmed = true;
                    dlg.Close();
                }, 32, 14);
            AutomationProperties.SetName(cancel, "取消智能整理");
            AutomationProperties.SetName(execute, "执行选中的整理项目");
            footer.Children.Add(cancel);
            footer.Children.Add(execute);
            Grid.SetRow(footer, 4); root.Children.Add(footer);

            DialogChrome.UseCloseOnlyTitleBar(dlg, root);
            dlg.PreviewKeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key == Key.Escape) { dlg.Close(); e.Handled = true; }
            };
            dlg.Loaded += delegate { cancel.Focus(); };
            RefreshSummary();
        }

        public bool ShowDialog()
        {
            try
            {
                DialogChrome.Attach(dlg);
                dlg.ShowDialog();
                return confirmed;
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "显示智能整理预览");
                return false;
            }
        }

        internal Window WindowForTest { get { return dlg; } }

        FrameworkElement MakeHeadings()
        {
            Grid row = MakeColumns();
            row.Margin = new Thickness(Ui.S.Xl, 0, Ui.S.Xl, Ui.S.Xs);
            AddCell(row, "执行", 0, true);
            AddCell(row, "来源", 1, true);
            AddCell(row, "命中规则", 2, true);
            AddCell(row, "动作", 3, true);
            AddCell(row, "最终位置 / 状态", 4, true);
            return row;
        }

        FrameworkElement MakeRow(DesktopOrganizePlanItem item)
        {
            Border border = new Border();
            border.BorderBrush = Ui.Line;
            border.BorderThickness = new Thickness(0, 1, 0, 0);
            border.Padding = new Thickness(0, Ui.S.Sm, 0, Ui.S.Sm);

            Grid row = MakeColumns();
            CheckBox choose = new CheckBox();
            choose.IsChecked = item.Selected;
            choose.IsEnabled = item.Executable;
            choose.Opacity = item.Executable ? 1 : 0.4;
            choose.HorizontalAlignment = HorizontalAlignment.Center;
            choose.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetName(choose, "执行 " + item.Name);
            choose.Checked += delegate { item.Selected = true; RefreshSummary(); };
            choose.Unchecked += delegate { item.Selected = false; RefreshSummary(); };
            Grid.SetColumn(choose, 0); row.Children.Add(choose);

            StackPanel source = new StackPanel();
            TextBlock name = Ui.T(item.Name, 11.5, Ui.Fg, FontWeights.SemiBold);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.ToolTip = item.Source;
            source.Children.Add(name);
            TextBlock sourcePath = Ui.T(item.SourceLabel + " · " + item.Source, 9.5, Ui.Sub);
            sourcePath.TextTrimming = TextTrimming.CharacterEllipsis;
            sourcePath.ToolTip = item.Source;
            source.Children.Add(sourcePath);
            Grid.SetColumn(source, 1); row.Children.Add(source);

            string rules = item.MatchedRules.Count == 0
                ? "—" : string.Join("、", item.MatchedRules.ToArray());
            TextBlock ruleText = Ui.T(rules, 10.5, item.MatchedRules.Count == 0 ? Ui.Sub : Ui.Fg);
            ruleText.TextWrapping = TextWrapping.Wrap;
            ruleText.ToolTip = rules;
            Grid.SetColumn(ruleText, 2); row.Children.Add(ruleText);

            TextBlock action = Ui.T(ActionText(item), 10.5,
                item.Executable ? Ui.AccentText : Ui.Sub,
                item.Executable ? FontWeights.SemiBold : FontWeights.Normal);
            Grid.SetColumn(action, 3); row.Children.Add(action);

            string destination = item.Executable ? item.TargetPath : StateText(item);
            if (!string.IsNullOrWhiteSpace(item.Reason))
                destination += (destination.Length == 0 ? "" : "\r\n") + item.Reason;
            TextBlock target = Ui.T(destination, 10.5, item.Executable ? Ui.Fg : Ui.Sub);
            target.TextWrapping = TextWrapping.Wrap;
            target.ToolTip = item.Executable ? item.TargetPath : item.Reason;
            Grid.SetColumn(target, 4); row.Children.Add(target);

            border.Child = row;
            return border;
        }

        static Grid MakeColumns()
        {
            Grid grid = new Grid();
            grid.MinWidth = 900;
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            return grid;
        }

        static void AddCell(Grid row, string text, int column, bool heading)
        {
            TextBlock cell = Ui.T(text, 10.5, Ui.Sub,
                heading ? FontWeights.SemiBold : FontWeights.Normal);
            cell.Margin = new Thickness(Ui.S.Xs, 0, Ui.S.Xs, 0);
            Grid.SetColumn(cell, column);
            row.Children.Add(cell);
        }

        static string ActionText(DesktopOrganizePlanItem item)
        {
            if (item.State == DesktopPlanState.Ignored) return "忽略";
            if (!item.Executable) return "不执行";
            return DesktopOrganizeRules.ActionText(item.Action);
        }

        static string StateText(DesktopOrganizePlanItem item)
        {
            switch (item.State)
            {
                case DesktopPlanState.Ignored: return "保留原位";
                case DesktopPlanState.Unmatched: return "未匹配";
                case DesktopPlanState.InvalidTarget: return "目标不可用";
                case DesktopPlanState.Missing: return "源项目不存在";
                default: return "不执行";
            }
        }

        int SelectedCount()
        {
            int count = 0;
            foreach (DesktopOrganizePlanItem item in plan.Items)
                if (item != null && item.Executable && item.Selected) count++;
            return count;
        }

        void RefreshSummary()
        {
            int selected = SelectedCount();
            int nonExecutable = plan.Items.Count - plan.ReadyCount;
            summary.Text = "已选择 " + selected + " 项；可执行 " + plan.ReadyCount
                + " 项；忽略、未匹配或不可执行 " + nonExecutable + " 项。";
        }
    }
}
