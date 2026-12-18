using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Clover
{
    partial class SettingsWindow
    {
        readonly Dictionary<string, string> restorePaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ProfileBackup.Plan restorePlan;
        TextBlock backupStatus;
        StackPanel backupInputs, restorePreview;
        WrapPanel pendingRestoreActions;
        Button restartRestore, cancelRestore;
        bool profileBusy, profileConfirming;

        void AddBackupSettings(Panel col)
        {
            col.Children.Add(SectionHeader("备份与恢复", null, true));
            StackPanel cardBody = new StackPanel();
            TextBlock backupTip = Ui.T("面板设置包括主题、常用、分类、快捷键和手动添加的入口；软件本体、壁纸文件和系统自启不在备份内。", 12, Ui.Sub);
            backupTip.TextWrapping = TextWrapping.Wrap;
            backupTip.Margin = new Thickness(0, 0, 0, Ui.S.Md);
            cardBody.Children.Add(backupTip);

            backupInputs = new StackPanel();
            cardBody.Children.Add(backupInputs);
            var options = new WrapPanel { Margin = new Thickness(0, 0, 0, Ui.S.Xs) };
            var settingsChoice = BackupChoice("面板设置", true);
            var filesChoice = BackupChoice("收纳文件", false);
            options.Children.Add(settingsChoice);
            options.Children.Add(filesChoice);
            backupInputs.Children.Add(options);
            var actions = new WrapPanel();
            actions.Children.Add(BackupButton("创建备份…", () => ExportBackup(settingsChoice.IsChecked == true, filesChoice.IsChecked == true)));
            actions.Children.Add(BackupButton("从备份恢复…", ReadBackup));
            backupInputs.Children.Add(actions);
            restorePreview = new StackPanel();
            backupInputs.Children.Add(restorePreview);
            backupStatus = Ui.T(ProfileBackup.ReadStatus(baseDir) ?? "", 12, Ui.Sub);
            backupStatus.TextWrapping = TextWrapping.Wrap;
            backupStatus.Margin = new Thickness(0, Ui.S.Xs, 0, 0);
            AutomationProperties.SetLiveSetting(backupStatus, AutomationLiveSetting.Polite);
            cardBody.Children.Add(backupStatus);
            pendingRestoreActions = new WrapPanel { Margin = new Thickness(0, Ui.S.Xs, 0, 0) };
            restartRestore = BackupButton("重新启动归位", RequestProfileRestart);
            cancelRestore = BackupButton("取消本次恢复…", CancelProfileRestore);
            pendingRestoreActions.Children.Add(restartRestore);
            pendingRestoreActions.Children.Add(cancelRestore);
            cardBody.Children.Add(pendingRestoreActions);
            col.Children.Add(MakeCard(cardBody));
            UpdatePendingRestoreActions();
            dlg.Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e)
            {
                if (profileBusy) { e.Cancel = true; backupStatus.Text = "备份或恢复正在进行，请等待结果后关闭。"; }
            };
            dlg.Activated += delegate
            {
                if (!profileBusy && backupStatus.Text.Length == 0) backupStatus.Text = ProfileBackup.ReadStatus(baseDir) ?? "";
            };
        }

        static CheckBox BackupChoice(string text, bool enabled)
        {
            return new CheckBox { Content = text, IsChecked = enabled, Foreground = Ui.Fg, Margin = new Thickness(0, 0, Ui.S.Md, Ui.S.Sm) };
        }

        static Button BackupButton(string text, Action action)
        {
            var button = SmallButton(text, action);
            button.Margin = new Thickness(0, 0, Ui.S.Sm, Ui.S.Xs);
            return button;
        }

        void ProfileBusy(bool busy, string status = null)
        {
            profileBusy = busy;
            backupInputs.IsEnabled = !busy;
            pendingRestoreActions.IsEnabled = !busy;
            if (status != null) backupStatus.Text = status;
        }

        async void ExportBackup(bool settingsCopy, bool filesCopy)
        {
            if (profileBusy || profileConfirming) return;
            if (!settingsCopy && !filesCopy) { backupStatus.Text = "请先选中要备份的内容。"; return; }
            string target = ChooseFolder(null, "选择存放新备份的位置", true);
            if (string.IsNullOrEmpty(target)) return;
            if (panel != null && panel.DeskTransferPending) { backupStatus.Text = "桌面收纳正在处理文件，请稍后再备份。"; return; }
            ProfileBusy(true, "正在创建备份…");
            try
            {
                var storage = new VirtualDesks(baseDir);
                storage.Load();
                if (string.IsNullOrEmpty(storage.Root)) storage.Root = VirtualDesks.DefaultRoot(baseDir);
                string saved = await FileOperationLifetime.RunStaAsync("备份归位", () => ProfileBackup.Create(baseDir, storage, target, settingsCopy, filesCopy));
                backupStatus.Text = "备份已完成：" + saved;
            }
            catch (Exception ex) { backupStatus.Text = "备份未完成：" + ex.Message; }
            finally { ProfileBusy(false); }
        }

        async void ReadBackup()
        {
            if (profileBusy || profileConfirming) return;
            if (ProfileBackup.HasPending(baseDir)) { backupStatus.Text = ProfileBackup.ReadStatus(baseDir) ?? "请先完成或取消待恢复项目。"; return; }
            string folder = ChooseFolder(null, "选择之前生成的「归位备份」文件夹", false);
            if (string.IsNullOrEmpty(folder)) return;
            ProfileBusy(true, "正在读取备份和检查应用路径…");
            try
            {
                var plan = await Task.Run(() => ProfileBackup.Inspect(folder));
                var checks = await Task.Run(() => ProfileBackup.CheckPaths(plan, null));
                restorePlan = plan;
                restorePaths.Clear();
                BuildRestorePreview(checks, plan.HasSettings, plan.HasDesks);
                backupStatus.Text = "请选好要恢复的内容，再确认恢复。";
            }
            catch (Exception ex) { backupStatus.Text = "读取未完成：" + ex.GetBaseException().Message; }
            finally { ProfileBusy(false); }
        }

        void BuildRestorePreview(List<ProfileBackup.PathCheck> checks, bool settingsCopy, bool filesCopy)
        {
            restorePreview.Children.Clear();
            restorePreview.Children.Add(SectionHeader("恢复预览", restorePlan.Folder));
            int cfgCount = 0;
            foreach (string key in restorePlan.Files.Keys)
                if (!string.Equals(key, ProfileBackup.DeskLayout, StringComparison.OrdinalIgnoreCase)) cfgCount++;
            string diffLine = "变更概览：" + cfgCount + " 份配置文件"
                + (restorePlan.HasDesks ? " · 包含桌面收纳目录" : " · 不含桌面收纳目录")
                + (checks.Count > 0 ? " · " + checks.Count + " 处路径待核对" : " · 所有路径均与本机匹配");
            TextBlock diffSummary = Ui.T(diffLine, 12, Ui.Sub);
            diffSummary.TextWrapping = TextWrapping.Wrap;
            diffSummary.Margin = new Thickness(0, 0, 0, Ui.S.Xs);
            restorePreview.Children.Add(diffSummary);
            var choices = new WrapPanel();
            var restoreSettings = BackupChoice("恢复面板设置", settingsCopy);
            var restoreFiles = BackupChoice("恢复收纳文件", filesCopy);
            if (restorePlan.HasSettings) choices.Children.Add(restoreSettings);
            if (restorePlan.HasDesks) choices.Children.Add(restoreFiles);
            restorePreview.Children.Add(choices);
            if (checks.Count > 0)
            {
                var list = new ListBox { ItemsSource = checks, DisplayMemberPath = "Display", Background = Ui.SearchBg,
                    Foreground = Ui.Fg, BorderBrush = Ui.Line, MaxHeight = 170, Margin = new Thickness(0, 0, 0, Ui.S.Sm) };
                var template = new DataTemplate(typeof(ProfileBackup.PathCheck));
                var text = new FrameworkElementFactory(typeof(TextBlock));
                text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Display"));
                text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
                template.VisualTree = text;
                list.ClearValue(ItemsControl.DisplayMemberPathProperty);
                list.ItemTemplate = template;
                ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
                AutomationProperties.SetName(list, "需要重新定位的备份路径");
                var pathHint = Ui.T("旧电脑上的这些位置需要核对。选一项可以重新定位，也可以先恢复并保留待核对记录。", 12, Ui.Sub);
                pathHint.TextWrapping = TextWrapping.Wrap;
                var pathControls = new StackPanel();
                pathControls.Children.Add(pathHint);
                pathControls.Children.Add(list);
                var relink = BackupButton("重新定位所选…", () => RelinkBackupPath(list.SelectedItem as ProfileBackup.PathCheck,
                    restoreSettings.IsChecked == true, restoreFiles.IsChecked == true));
                relink.HorizontalAlignment = HorizontalAlignment.Left;
                relink.IsEnabled = false;
                list.SelectionChanged += delegate { relink.IsEnabled = list.SelectedItem != null; };
                pathControls.Children.Add(relink);
                pathControls.Visibility = settingsCopy ? Visibility.Visible : Visibility.Collapsed;
                restoreSettings.Checked += delegate { pathControls.Visibility = Visibility.Visible; };
                restoreSettings.Unchecked += delegate { pathControls.Visibility = Visibility.Collapsed; };
                restorePreview.Children.Add(pathControls);
            }
            var actions = new WrapPanel();
            actions.Children.Add(BackupButton("确认恢复…", () => RestoreBackup(restoreSettings.IsChecked == true, restoreFiles.IsChecked == true)));
            actions.Children.Add(BackupButton("关闭恢复预览", delegate { restorePreview.Children.Clear(); restorePlan = null; restorePaths.Clear(); }));
            restorePreview.Children.Add(actions);
        }

        async void RelinkBackupPath(ProfileBackup.PathCheck check, bool settingsCopy, bool filesCopy)
        {
            if (profileBusy || profileConfirming || check == null || restorePlan == null) return;
            string path;
            if (check.Directory) path = ChooseFolder(null, "选择这个文件夹在本机的新位置", false);
            else
            {
                var picker = new Microsoft.Win32.OpenFileDialog { Title = "选择「" + Path.GetFileName(check.OldPath) + "」在本机的位置", CheckFileExists = true };
                path = picker.ShowDialog(dlg) == true ? picker.FileName : null;
            }
            if (string.IsNullOrEmpty(path)) return;
            ProfileBusy(true, "正在核对新的位置…");
            try
            {
                var candidate = new Dictionary<string, string>(restorePaths, StringComparer.OrdinalIgnoreCase);
                var plan = restorePlan;
                var updated = await Task.Run(delegate
                {
                    candidate[check.OldPath] = ProfileBackup.ValidateReplacement(check.OldPath, path, check.Directory);
                    return ProfileBackup.CheckPaths(plan, candidate);
                });
                restorePaths[check.OldPath] = candidate[check.OldPath];
                BuildRestorePreview(updated, settingsCopy, filesCopy);
                backupStatus.Text = "已更新恢复预览。";
            }
            catch (Exception ex) { backupStatus.Text = "重新定位未完成：" + ex.GetBaseException().Message; }
            finally { ProfileBusy(false); }
        }

        async void RestoreBackup(bool settingsCopy, bool filesCopy)
        {
            if (profileBusy || profileConfirming || restorePlan == null) return;
            if (!settingsCopy && !filesCopy) { backupStatus.Text = "请先选中要恢复的内容。"; return; }
            string output = filesCopy ? ChooseFolder(null, "选择恢复文件的位置。归位会在里面建立一个新文件夹。", true) : null;
            if (filesCopy && string.IsNullOrEmpty(output)) return;
            profileConfirming = true;
            try
            {
                string note = (settingsCopy ? "所选面板设置会在下次启动时生效。当前设置会先备份。\n" : "")
                    + (filesCopy ? "收纳文件会复制到「" + output + "」下的新文件夹。原收纳文件仍保留。\n" : "")
                    + "请确认这个备份来自你信任的位置。";
                if (!await AppDialogs.ConfirmAsync(dlg, "恢复归位备份", note, "恢复所选内容")) return;
                if (panel != null && panel.DeskTransferPending) { backupStatus.Text = "桌面收纳正在处理文件，请稍后恢复。"; return; }
                ProfileBusy(true, "正在准备恢复…");
                var plan = restorePlan;
                var replacements = new Dictionary<string, string>(restorePaths, StringComparer.OrdinalIgnoreCase);
                string root = await FileOperationLifetime.RunStaAsync("准备恢复归位", () => ProfileBackup.Queue(baseDir, plan, settingsCopy, filesCopy, output, replacements));
                backupStatus.Text = "恢复已准备好。重新启动归位后生效。" + (string.IsNullOrEmpty(root) ? "" : "\n文件已复制到：" + root);
                UpdatePendingRestoreActions();
                restorePreview.Children.Clear(); restorePlan = null; restorePaths.Clear();
            }
            catch (Exception ex) { backupStatus.Text = "恢复未完成：" + ex.Message; }
            finally
            {
                profileConfirming = false; ProfileBusy(false);
                if (ProfileBackup.HasPending(baseDir)) restartRestore.Focus();
            }
        }

        void UpdatePendingRestoreActions()
        { pendingRestoreActions.Visibility = ProfileBackup.HasPending(baseDir) ? Visibility.Visible : Visibility.Collapsed; }

        async void CancelProfileRestore()
        {
            if (profileBusy || profileConfirming || !ProfileBackup.HasPending(baseDir)) return;
            profileConfirming = true;
            try
            {
                if (!await AppDialogs.ConfirmAsync(dlg, "取消本次恢复", "已经复制的收纳文件会保留。如果上次恢复中断，可能需要重启才能还原已经写入的设置。", "取消本次恢复")) return;
                ProfileBusy(true, "正在取消待恢复项目…");
                await Task.Run(() => ProfileBackup.CancelQueued(baseDir));
                backupStatus.Text = ProfileBackup.ReadStatus(baseDir) ?? "已取消待恢复项目。";
            }
            catch (Exception ex) { backupStatus.Text = "取消未完成：" + ex.GetBaseException().Message; }
            finally { profileConfirming = false; ProfileBusy(false); UpdatePendingRestoreActions(); }
        }

        void RequestProfileRestart()
        {
            if (profileBusy || profileConfirming || (panel != null && panel.DeskTransferPending) || !FileOperationLifetime.WaitForPending(0) || startupWriting)
            { backupStatus.Text = "还有操作尚未结束，请完成后再重新启动。"; return; }
            if (owner == null || Application.Current == null) { backupStatus.Text = "退出归位后重新打开，即可应用恢复。"; return; }
            ProfileBackup.RestartRequested = true;
            Application.Current.Shutdown();
        }
    }
}
