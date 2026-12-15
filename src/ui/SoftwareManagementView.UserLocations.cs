using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Instance = Clover.SoftwareInventory.Instance;
using Purpose = Clover.SoftwareInventory.Purpose;

namespace Clover
{
    sealed partial class SoftwareManagementView
    {
        Button userLocationButton;
        ContentControl userLocationHost;
        bool userLocationEditing;
        int userLocationKind;
        static readonly Purpose[] UserLocationKinds = { Purpose.Data, Purpose.Configuration, Purpose.Cache, Purpose.Logs };

        void ToggleUserLocationForm()
        {
            if (Busy || !SnapshotCurrent || detail == null) return;
            userLocationEditing = !userLocationEditing;
            RenderUserLocationForm(userLocationEditing);
        }

        internal bool DismissUserLocationForm()
        {
            if (!userLocationEditing || Busy) return false;
            userLocationEditing = false;
            RenderUserLocationForm();
            if (userLocationButton != null) userLocationButton.Focus();
            return true;
        }

        void RenderUserLocationForm(bool focus = false)
        {
            if (userLocationHost == null) return;
            userLocationHost.Content = null;
            if (!userLocationEditing || userLocationButton == null) return;
            var form = new StackPanel { Margin = new Thickness(0, Ui.S.Sm, 0, 0) };
            form.Children.Add(Paragraph("选择位置的用途，再选择文件夹。补充位置只用于查看和统计。"));
            var tools = new WrapPanel();
            var kinds = new ComboBox { ItemsSource = new[] { "用户数据", "配置", "缓存", "日志" }, SelectedIndex = userLocationKind,
                MinHeight = 30, MinWidth = 94, FontFamily = Ui.YaHei, Background = Ui.SearchBg, Foreground = Ui.Fg,
                BorderBrush = Ui.Line, Template = StartupManagerWindow.ComboTemplate(), Margin = new Thickness(0, 0, Ui.S.Sm, Ui.S.Xs) };
            AutomationProperties.SetName(kinds, "补充文件夹的用途");
            kinds.SelectionChanged += delegate { if (kinds.SelectedIndex >= 0) userLocationKind = kinds.SelectedIndex; };
            tools.Children.Add(kinds);
            tools.Children.Add(ActionButton("选择文件夹…", delegate
            {
                if (Busy || detail == null) return;
                string selected = null;
                picking = true;
                try { selected = SettingsWindow.ChooseFolder(SoftwareStorage.InstallPath(detail), "选择这个软件实际使用的文件夹", false); }
                finally { picking = false; UpdateBusyControls(); }
                if (!string.IsNullOrEmpty(selected)) ChangeUserLocation(detail, UserLocationKinds[userLocationKind], selected, false);
            }));
            tools.Children.Add(ActionButton("取消", delegate { DismissUserLocationForm(); }));
            form.Children.Add(tools);
            userLocationHost.Content = form;
            if (focus) kinds.Focus();
        }

        async void ChangeUserLocation(Instance row, Purpose purpose, string path, bool remove)
        {
            if (disposed || Busy || !SnapshotCurrent || detail != row) return;
            SetWriting(true);
            DetailNotice(remove ? "正在移除位置关联…" : "正在核对所选位置…");
            try
            {
                await Task.Run(() => SoftwareUserLocations.Change(baseDir, row, purpose, path, remove));
                userLocationEditing = false;
                RenderUserLocationForm();
                DetailNotice(remove ? "已移除关联，文件仍在原处。" : "已补充位置，正在重新统计。");
                dirty = true;
            }
            catch (Exception ex) { if (!disposed) DetailNotice("未完成：" + ex.GetBaseException().Message); }
            finally { CompleteWrite(); }
        }
    }
}
