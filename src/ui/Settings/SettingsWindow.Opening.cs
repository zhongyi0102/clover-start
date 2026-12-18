using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Clover
{
    partial class SettingsWindow
    {
        TextBlock openingShortcutStatus;
        bool shortcutEditingError;

        void AddPanelOpeningSettings(Panel col)
        {
            col.Children.Add(SectionHeader("打开归位", null, true));

            StackPanel cardBody = new StackPanel();

            // ---- 行 1：全局快捷键 ----
            StackPanel shortcutBlock = new StackPanel { Margin = new Thickness(Ui.S.Lg, Ui.S.Md, Ui.S.Lg, Ui.S.Md) };
            shortcutBlock.Children.Add(Ui.T("全局快捷键", 13, Ui.Fg, FontWeights.Medium));
            TextBlock shortcutTip = Ui.T("按下组合键即可随时唤出面板，例如 Ctrl+Alt+空格。", 12, Ui.Sub);
            shortcutTip.TextWrapping = TextWrapping.Wrap;
            shortcutTip.Margin = new Thickness(0, 2, 0, Ui.S.Sm);
            shortcutBlock.Children.Add(shortcutTip);

            var tools = new WrapPanel();
            var input = new Wpf.Ui.Controls.TextBox
            {
                Text = settings.PanelShortcut,
                PlaceholderText = "例如 Ctrl+Alt+Space",
                FontFamily = Ui.YaHei,
                FontSize = 13,
                Width = 172,
                MinHeight = 32,
                Background = Ui.SearchBg,
                Foreground = Ui.Fg,
                CaretBrush = Ui.Fg,
                BorderBrush = Ui.Line,
                Padding = new Thickness(Ui.S.Sm, 4, Ui.S.Sm, 4),
                Margin = new Thickness(0, 0, Ui.S.Sm, Ui.S.Xs)
            };
            AutomationProperties.SetName(input, "打开归位的全局快捷键");
            tools.Children.Add(input);
            openingShortcutStatus = Ui.T("", 12, Ui.Sub);
            openingShortcutStatus.TextWrapping = TextWrapping.Wrap;
            openingShortcutStatus.Margin = new Thickness(0, Ui.S.Xs, 0, 0);
            AutomationProperties.SetLiveSetting(openingShortcutStatus, AutomationLiveSetting.Polite);
            Action apply = delegate
            {
                string issue = owner == null ? "面板尚未启动。" : owner.SetPanelShortcut(input.Text);
                shortcutEditingError = issue != null;
                openingShortcutStatus.Text = issue == null ? BuildHotkeyStatus() : issue + (owner == null ? "" : "\n当前：" + BuildHotkeyStatus());
                if (issue == null) input.Text = settings.PanelShortcut;
            };
            Button applyBtn = SmallButton("应用快捷键", apply);
            applyBtn.Margin = new Thickness(0, 0, Ui.S.Sm, Ui.S.Xs);
            tools.Children.Add(applyBtn);
            Button resetBtn = SmallButton("恢复默认", delegate { input.Text = PanelHotkey.Default; apply(); });
            resetBtn.Background = System.Windows.Media.Brushes.Transparent;
            resetBtn.BorderThickness = new Thickness(0);
            resetBtn.Margin = new Thickness(0, 0, 0, Ui.S.Xs);
            tools.Children.Add(resetBtn);
            input.KeyDown += delegate(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { apply(); e.Handled = true; } };
            shortcutBlock.Children.Add(tools);
            shortcutBlock.Children.Add(openingShortcutStatus);
            cardBody.Children.Add(shortcutBlock);

            cardBody.Children.Add(MakeCardDivider());

            // ---- 行 2：开始菜单入口 ----
            Grid startRow = new Grid { Margin = new Thickness(Ui.S.Lg, Ui.S.Md, Ui.S.Lg, Ui.S.Md) };
            startRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            startRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel startInfo = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, Ui.S.Md, 0) };
            startInfo.Children.Add(Ui.T("开始菜单入口", 13, Ui.Fg, FontWeights.Medium));
            TextBlock startTip = Ui.T("添加后可按 Windows 键搜索「归位」打开。", 12, Ui.Sub);
            startTip.TextWrapping = TextWrapping.Wrap;
            startTip.Margin = new Thickness(0, 2, 0, 0);
            startInfo.Children.Add(startTip);
            var startStatus = Ui.T("", 12, Ui.AccentText);
            startStatus.TextWrapping = TextWrapping.Wrap;
            startStatus.Margin = new Thickness(0, 2, 0, 0);
            startStatus.Visibility = Visibility.Collapsed;
            AutomationProperties.SetLiveSetting(startStatus, AutomationLiveSetting.Polite);
            startInfo.Children.Add(startStatus);
            Grid.SetColumn(startInfo, 0);
            startRow.Children.Add(startInfo);

            Button startEntry = null;
            startEntry = SmallButton("添加开始菜单入口", async delegate
            {
                startEntry.IsEnabled = false;
                try
                {
                    await StartupManager.RunSta(delegate { PanelStartShortcut.Install(Autostart.ExecutablePath(baseDir)); return true; });
                    startStatus.Text = "已添加。按 Windows 键搜索「归位」即可打开。";
                    startStatus.Visibility = Visibility.Visible;
                }
                catch (Exception ex)
                {
                    startStatus.Text = "添加未完成：" + ex.GetBaseException().Message;
                    startStatus.Visibility = Visibility.Visible;
                }
                finally { startEntry.IsEnabled = true; }
            });
            startEntry.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(startEntry, 1);
            startRow.Children.Add(startEntry);
            cardBody.Children.Add(startRow);

            col.Children.Add(MakeCard(cardBody, false));
        }
    }
}
