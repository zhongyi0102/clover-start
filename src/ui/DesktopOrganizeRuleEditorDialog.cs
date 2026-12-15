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
    /// <summary>单条规则编辑表单。校验在“保存”时一次性展示，不在打开时标红。</summary>
    static class DesktopOrganizeRuleEditorDialog
    {
        sealed class TargetChoice
        {
            public string Name = "";
            public string Path = "";
            public override string ToString() { return Name; }
        }

        public static System.Threading.Tasks.Task<DesktopOrganizeRule> Edit(Window owner, DesktopOrganizeRule source,
            Dictionary<string, string> desks, bool isNew)
        {
            DesktopOrganizeRule result = null;
            System.Threading.Tasks.TaskCompletionSource<DesktopOrganizeRule> completion = new System.Threading.Tasks.TaskCompletionSource<DesktopOrganizeRule>();
            Action restore = null;
            Action finish = null;
            DesktopOrganizeRule working = DesktopOrganizeRules.Sanitize(source);
            Dictionary<string, string> deskMap = desks
                ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            Window dlg = owner;

            ScrollViewer scroll = new ScrollViewer();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            StackPanel root = new StackPanel();
            root.Margin = new Thickness(Ui.S.Xl);

            TextBlock title = Ui.T(isNew ? "新建整理规则" : "编辑整理规则",
                15, Ui.Fg, FontWeights.SemiBold);
            root.Children.Add(title);
            TextBlock intro = Ui.T("所有条件同时满足才算命中；留空表示不限制。", 11, Ui.Sub);
            intro.Margin = new Thickness(0, Ui.S.Xs, 0, Ui.S.Lg);
            root.Children.Add(intro);

            TextBox name = Input(working.Name);
            AddField(root, "规则名称", name, "例如：截图归档");

            TextBox pattern = Input(working.NamePattern);
            AddField(root, "文件名通配符", pattern,
                "支持 * 和 ?；多个模式用分号分开。例如：Screenshot*;截图*");

            TextBox extensions = Input(working.Extensions);
            AddField(root, "扩展名", extensions,
                "不区分大小写；可写 jpg;png 或 .jpg;.png。文件夹只会命中留空的规则。");

            Grid sizeRow = new Grid();
            sizeRow.ColumnDefinitions.Add(new ColumnDefinition());
            sizeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Ui.S.Md) });
            sizeRow.ColumnDefinitions.Add(new ColumnDefinition());
            TextBox minMb = Input(BytesToMb(working.MinSizeBytes));
            TextBox maxMb = Input(BytesToMb(working.MaxSizeBytes));
            Grid.SetColumn(minMb, 0); sizeRow.Children.Add(minMb);
            Grid.SetColumn(maxMb, 2); sizeRow.Children.Add(maxMb);
            AddField(root, "大小范围（MB）", sizeRow, "左边最小、右边最大；仅应用于文件。");

            Grid dateRow = new Grid();
            dateRow.ColumnDefinitions.Add(new ColumnDefinition());
            dateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Ui.S.Md) });
            dateRow.ColumnDefinitions.Add(new ColumnDefinition());
            TextBox after = Input(working.ModifiedAfter);
            TextBox before = Input(working.ModifiedBefore);
            Grid.SetColumn(after, 0); dateRow.Children.Add(after);
            Grid.SetColumn(before, 2); dateRow.Children.Add(before);
            AddField(root, "修改日期（yyyy-MM-dd）", dateRow, "左边起点、右边终点；两端都包含。");

            ComboBox action = Combo();
            action.Style = new Style(typeof(ComboBox));
            action.Items.Add("移动");
            action.Items.Add("复制");
            action.Items.Add("忽略");
            action.SelectedIndex = working.Action == DesktopRuleAction.Copy ? 1
                : (working.Action == DesktopRuleAction.Ignore ? 2 : 0);
            AddField(root, "动作", action, "忽略规则用于明确保留项目，不做任何文件写入。");

            ComboBox targetKind = Combo();
            targetKind.Style = new Style(typeof(ComboBox));
            targetKind.Items.Add("桌面收纳标签");
            targetKind.Items.Add("本地文件夹");
            targetKind.SelectedIndex = working.TargetKind == DesktopRuleTargetKind.Folder ? 1 : 0;
            AddField(root, "目标类型", targetKind, "桌面标签会跟随存放根目录；本地文件夹使用绝对路径。");

            ComboBox deskTarget = Combo();
            deskTarget.Style = new Style(typeof(ComboBox));
            foreach (KeyValuePair<string, string> kv in deskMap)
            {
                TargetChoice choice = new TargetChoice { Name = kv.Key, Path = kv.Value };
                deskTarget.Items.Add(choice);
                if (string.Equals(kv.Key, working.Target, StringComparison.OrdinalIgnoreCase))
                    deskTarget.SelectedItem = choice;
            }
            if (deskTarget.SelectedIndex < 0 && deskTarget.Items.Count > 0) deskTarget.SelectedIndex = 0;

            Grid folderTarget = new Grid();
            folderTarget.ColumnDefinitions.Add(new ColumnDefinition());
            folderTarget.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            TextBox folder = Input(working.TargetKind == DesktopRuleTargetKind.Folder ? working.Target : "");
            Grid.SetColumn(folder, 0); folderTarget.Children.Add(folder);
            Border browse = DesktopOrganizeRulesDialog.InteractiveBorder("选择…", false, delegate
            {
                string picked = PickFolder(folder.Text, dlg);
                if (picked != null) folder.Text = picked;
            }, 32, 12);
            browse.Margin = new Thickness(Ui.S.Sm, 0, 0, 0);
            AutomationProperties.SetName(browse, "选择目标文件夹");
            Grid.SetColumn(browse, 1); folderTarget.Children.Add(browse);

            StackPanel targetHost = new StackPanel();
            targetHost.Children.Add(deskTarget);
            targetHost.Children.Add(folderTarget);
            AddField(root, "目标", targetHost, "移动和复制永不覆盖同名项目；预览会显示最终改名后的路径。");

            CheckBox enabled = new CheckBox();
            enabled.Content = "启用这条规则";
            enabled.IsChecked = working.Enabled;
            enabled.Foreground = Ui.Fg;
            enabled.Margin = new Thickness(0, Ui.S.Sm, 0, 0);
            root.Children.Add(enabled);

            TextBlock error = Ui.T("", 11, Ui.Fg);
            error.TextWrapping = TextWrapping.Wrap;
            error.Margin = new Thickness(0, Ui.S.Md, 0, 0);
            error.Visibility = Visibility.Collapsed;
            AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
            root.Children.Add(error);

            StackPanel footer = new StackPanel();
            footer.Orientation = Orientation.Horizontal;
            footer.HorizontalAlignment = HorizontalAlignment.Right;
            footer.Margin = new Thickness(0, Ui.S.Lg, 0, 0);

            Border cancel = DesktopOrganizeRulesDialog.InteractiveBorder("取消", false,
                delegate { if (finish != null) finish(); }, 32, 14);
            Border save = DesktopOrganizeRulesDialog.InteractiveBorder("保存规则", true, null, 32, 14);
            AutomationProperties.SetName(cancel, "取消编辑规则");
            AutomationProperties.SetName(save, "保存整理规则");
            footer.Children.Add(cancel);
            footer.Children.Add(save);
            root.Children.Add(footer);

            Action updateTargetVisibility = delegate
            {
                bool ignore = action.SelectedIndex == 2;
                bool useFolder = targetKind.SelectedIndex == 1;
                targetKind.IsEnabled = !ignore;
                targetKind.Opacity = ignore ? 0.45 : 1;
                deskTarget.Visibility = !ignore && !useFolder ? Visibility.Visible : Visibility.Collapsed;
                folderTarget.Visibility = !ignore && useFolder ? Visibility.Visible : Visibility.Collapsed;
            };
            action.SelectionChanged += delegate { updateTargetVisibility(); };
            targetKind.SelectionChanged += delegate { updateTargetVisibility(); };
            updateTargetVisibility();

            Action doSave = null;
            doSave = delegate
            {
                DesktopOrganizeRule candidate = working.Clone();
                candidate.Name = name.Text;
                candidate.NamePattern = pattern.Text;
                candidate.Extensions = extensions.Text;
                string parseError;
                candidate.MinSizeBytes = ParseMb(minMb.Text, out parseError);
                if (parseError != null) { ShowError(error, "最小大小：" + parseError); minMb.Focus(); return; }
                candidate.MaxSizeBytes = ParseMb(maxMb.Text, out parseError);
                if (parseError != null) { ShowError(error, "最大大小：" + parseError); maxMb.Focus(); return; }
                candidate.ModifiedAfter = after.Text;
                candidate.ModifiedBefore = before.Text;
                candidate.Action = action.SelectedIndex == 1 ? DesktopRuleAction.Copy
                    : (action.SelectedIndex == 2 ? DesktopRuleAction.Ignore : DesktopRuleAction.Move);
                candidate.TargetKind = targetKind.SelectedIndex == 1
                    ? DesktopRuleTargetKind.Folder : DesktopRuleTargetKind.Desk;
                TargetChoice selectedDesk = deskTarget.SelectedItem as TargetChoice;
                candidate.Target = candidate.TargetKind == DesktopRuleTargetKind.Folder
                    ? folder.Text : (selectedDesk == null ? "" : selectedDesk.Name);
                candidate.Enabled = enabled.IsChecked == true;

                string validation = DesktopOrganizeRules.Validate(candidate);
                if (validation != null)
                {
                    ShowError(error, validation);
                    if (string.IsNullOrWhiteSpace(candidate.Name)) name.Focus();
                    return;
                }
                candidate = DesktopOrganizeRules.Sanitize(candidate);
                if (string.IsNullOrEmpty(candidate.Id)) candidate.Id = Guid.NewGuid().ToString("N");
                result = candidate;
                if (finish != null) finish();
            };
            AttachAction(save, doSave);

            scroll.Content = root;
            string initial = name.Text + "\u001f" + pattern.Text + "\u001f" + extensions.Text + "\u001f" + minMb.Text + "\u001f" + maxMb.Text
                + "\u001f" + after.Text + "\u001f" + before.Text + "\u001f" + folder.Text + "\u001f" + action.SelectedIndex + "\u001f" + targetKind.SelectedIndex + "\u001f" + deskTarget.SelectedIndex + "\u001f" + enabled.IsChecked;
            Func<bool> canLeave = delegate
            {
                string current = name.Text + "\u001f" + pattern.Text + "\u001f" + extensions.Text + "\u001f" + minMb.Text + "\u001f" + maxMb.Text
                    + "\u001f" + after.Text + "\u001f" + before.Text + "\u001f" + folder.Text + "\u001f" + action.SelectedIndex + "\u001f" + targetKind.SelectedIndex + "\u001f" + deskTarget.SelectedIndex + "\u001f" + enabled.IsChecked;
                return result != null || current == initial || TextPromptDialog.Confirm(dlg, "放弃未保存规则", "返回会放弃本次输入；已保存的整理规则和文件不变。", "放弃输入", true);
            };
            System.ComponentModel.CancelEventHandler closing = delegate(object sender, System.ComponentModel.CancelEventArgs e) { e.Cancel = true; if (finish != null) finish(); };
            bool finished = false;
            finish = delegate
            {
                if (finished) return;
                if (!canLeave()) return;
                finished = true;
                dlg.Closing -= closing;
                if (restore != null) restore();
                completion.TrySetResult(result);
            };
            scroll.KeyDown += delegate(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) { e.Handled = true; finish(); } };
            scroll.Loaded += delegate { name.Focus(); name.SelectAll(); };
            try
            {
                restore = AppWindows.ShowPage(dlg, scroll);
                dlg.Closing += closing;
            }
            catch (Exception ex) { Ui.LogError(ex, "编辑智能整理规则"); completion.TrySetResult(null); }
            return completion.Task;
        }

        static void AddField(Panel root, string label, UIElement control, string hint)
        {
            TextBlock l = Ui.T(label, 11.5, Ui.Fg, FontWeights.SemiBold);
            l.Margin = new Thickness(0, Ui.S.Md, 0, Ui.S.Xs);
            root.Children.Add(l);
            root.Children.Add(control);
            TextBlock h = Ui.T(hint, 10, Ui.Sub);
            h.TextWrapping = TextWrapping.Wrap;
            h.Margin = new Thickness(0, 3, 0, 0);
            root.Children.Add(h);
        }

        static void AttachAction(Border button, Action action)
        {
            button.MouseLeftButtonUp += delegate
            {
                if (button.IsEnabled && action != null) action();
            };
            button.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (!button.IsEnabled || (e.Key != Key.Enter && e.Key != Key.Space)) return;
                if (action != null) action();
                e.Handled = true;
            };
        }

        static TextBox Input(string text)
        {
            TextBox box = new TextBox();
            box.Text = text ?? "";
            box.Height = 32;
            box.FontFamily = Ui.YaHei;
            box.FontSize = 12;
            box.Foreground = Ui.Fg;
            box.Background = Ui.SearchBg;
            box.BorderBrush = Ui.Line;
            box.BorderThickness = new Thickness(1);
            box.Padding = new Thickness(Ui.S.Sm, 0, Ui.S.Sm, 0);
            box.VerticalContentAlignment = VerticalAlignment.Center;
            return box;
        }

        static ComboBox Combo()
        {
            ComboBox box = new ComboBox();
            box.Height = 32;
            box.FontFamily = Ui.YaHei;
            box.FontSize = 12;
            box.Foreground = Ui.Fg;
            box.Background = Ui.SearchBg;
            box.BorderBrush = Ui.Line;
            box.Padding = new Thickness(Ui.S.Sm, 0, Ui.S.Sm, 0);
            return box;
        }

        static string PickFolder(string current, Window owner)
        {
            try
            {
                using (System.Windows.Forms.FolderBrowserDialog pick =
                    new System.Windows.Forms.FolderBrowserDialog())
                {
                    pick.Description = "选择智能整理的目标文件夹";
                    pick.ShowNewFolderButton = true;
                    if (!string.IsNullOrWhiteSpace(current) && Directory.Exists(current))
                        pick.SelectedPath = current;
                    return pick.ShowDialog() == System.Windows.Forms.DialogResult.OK
                        ? pick.SelectedPath : null;
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(owner, "打不开选目录窗口：" + ex.Message,
                    AppBrand.Text("四叶草 · 整理规则"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return null;
            }
        }

        static long ParseMb(string raw, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(raw)) return -1;
            double mb;
            if (!double.TryParse(raw.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.CurrentCulture, out mb)
                && !double.TryParse(raw.Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out mb))
            {
                error = "请输入数字，或留空表示不限。";
                return -1;
            }
            if (mb < 0) { error = "不能小于 0。"; return -1; }
            double bytes = mb * 1024d * 1024d;
            if (bytes > long.MaxValue) { error = "数值太大。"; return -1; }
            return (long)Math.Round(bytes);
        }

        static string BytesToMb(long bytes)
        {
            if (bytes < 0) return "";
            return (bytes / 1024d / 1024d).ToString("0.###",
                System.Globalization.CultureInfo.CurrentCulture);
        }

        static void ShowError(TextBlock error, string text)
        {
            error.Text = "无法保存：" + text;
            error.Visibility = Visibility.Visible;
            AutomationProperties.SetHelpText(error, error.Text);
            error.Focusable = true;
            error.Focus();
        }
    }

}
