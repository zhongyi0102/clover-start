using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Clover
{
    partial class PanelWindow
    {
        StackPanel deskRecovery;
        TextBlock deskRecoveryReason, deskRecoveryPath;
        Button deskRetry, deskRelink;
        bool deskRelinking;
        bool deskDeviceCheckQueued;
        internal bool DeskLocationUnavailable { get; private set; }

        void BuildDeskRecoverySurface()
        {
            deskRecovery = new StackPanel { Margin = new Thickness(Ui.S.Md), Visibility = Visibility.Collapsed };
            deskRecovery.Children.Add(Ui.T("收纳位置暂不可用", 16, Ui.Fg, FontWeights.SemiBold));
            deskRecoveryReason = Ui.T("", 13, Ui.Fg);
            deskRecoveryReason.TextWrapping = TextWrapping.Wrap;
            AutomationProperties.SetLiveSetting(deskRecoveryReason, AutomationLiveSetting.Polite);
            deskRecovery.Children.Add(deskRecoveryReason);
            deskRecoveryPath = Ui.T("", 12, Ui.Sub);
            deskRecoveryPath.TextWrapping = TextWrapping.Wrap;
            deskRecoveryPath.Margin = new Thickness(0, Ui.S.Xs, 0, Ui.S.Sm);
            deskRecovery.Children.Add(deskRecoveryPath);
            var actions = new WrapPanel();
            deskRetry = MakeDeskToolButton("重新检查", "重新读取原目录", RetryDeskLocation, true);
            deskRelink = MakeDeskToolButton("重新定位…", "选择包含原收纳文件夹的上一级目录", RelinkDeskLocation);
            actions.Children.Add(deskRetry);
            actions.Children.Add(deskRelink);
            deskRecovery.Children.Add(actions);
            Grid.SetRow(deskRecovery, 2);
            Panel.SetZIndex(deskRecovery, 6);
            deskPanel.Children.Add(deskRecovery);
        }

        internal void ReportDeskLocation(string name, string path, string problem)
        {
            if (current != name || deskRecovery == null) return;
            DeskLocationUnavailable = problem != null;
            deskRecovery.Visibility = DeskLocationUnavailable ? Visibility.Visible : Visibility.Collapsed;
            if (DeskLocationUnavailable)
            {
                deskRecoveryReason.Text = problem;
                deskRecoveryPath.Text = "原位置：" + (path ?? "");
                if (deskDropHint != null) deskDropHint.SetVisible(false);
                deskRelink.IsEnabled = !deskRelinking && !DeskStorageReadOnly;
            }
            if (deskCanvas != null) deskCanvas.Visibility = DeskLocationUnavailable ? Visibility.Hidden : Visibility.Visible;
            UpdateDeskSelectionActions();
            UpdateDeskFooter();
        }

        void RetryDeskLocation()
        {
            if (deskRelinking || DeskTransferPending || deskView == null) return;
            deskView.Load(current);
            RebuildDeskToolRow();
            if (!DeskLocationUnavailable) SetDeskNotice("已重新连接原收纳位置");
        }

        internal void QueueDeskLocationCheck()
        {
            if (deskDeviceCheckQueued || panelClosed || !IsVisible || !IsDeskTab(current) || deskView == null) return;
            deskDeviceCheckQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
            {
                deskDeviceCheckQueued = false;
                if (!panelClosed && IsVisible && IsDeskTab(current) && !DeskTransferPending && !deskView.IsInteracting)
                    deskView.Load(current);
            }));
        }

        async void RelinkDeskLocation()
        {
            if (deskRelinking || DeskTransferPending || DeskStorageReadOnly || virtualDesks == null) return;
            string name = current;
            string picked = SettingsWindow.ChooseFolder(virtualDesks.Root,
                "选择原来的收纳根目录（其中应有「" + name + "」文件夹）", false);
            if (string.IsNullOrEmpty(picked)) return;
            deskRelinking = DeskTransferPending = true;
            settings.DesktopOperationsSuspended = true;
            deskRetry.IsEnabled = deskRelink.IsEnabled = false;
            var candidate = virtualDesks.Snapshot();
            try
            {
                string result = await FileOperationLifetime.RunStaAsync("重新关联桌面收纳", () => candidate.Relink(picked, name, candidate.VolumeId));
                if (panelClosed || ErrorLog.ShuttingDown) return;
                if (result != null) { deskRecoveryReason.Text = result; return; }
                virtualDesks.Root = candidate.Root;
                virtualDesks.VolumeId = candidate.VolumeId;
            }
            catch (Exception ex) { if (!panelClosed) deskRecoveryReason.Text = "重新定位未完成：" + ex.Message; return; }
            finally
            {
                settings.DesktopOperationsSuspended = false;
                deskRelinking = DeskTransferPending = false;
                deskRetry.IsEnabled = true;
                deskRelink.IsEnabled = !DeskStorageReadOnly;
            }
            RetryDeskLocation();
        }

        internal static Func<string> DeskDestinationCheck(string path, string volume)
        { return DeskStorage.Guard(path, volume); }

        static string DescribeDeskScan(DeskCollector.ScanResult scan)
        {
            return string.Join("\n", scan.Unavailable.Concat(scan.CloudOrLinked.Take(8))
                .Concat(scan.CloudOrLinked.Count > 8 ? new[] { "另有 " + (scan.CloudOrLinked.Count - 8) + " 个在线或链接项目留在原处。" } : new string[0]));
        }
    }
}
