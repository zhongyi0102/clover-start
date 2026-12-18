using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Clover
{
    partial class PanelWindow
    {
        int healthCheckTicket;

        /// <summary>
        /// 轻量只读「归位体检」面板内浮层：后台线程扫描固定文件、应用快捷方式与低价值状态，提供一键直达入口。
        /// 不执行自动删除或静默修复。
        /// </summary>
        void ShowHealthCheckSheet()
        {
            try
            {
                int ticket = ++healthCheckTicket;
                string dirSnapshot = baseDir;
                List<AppItem> appsSnapshot = catalog == null || catalog.Apps == null
                    ? new List<AppItem>()
                    : new List<AppItem>(catalog.Apps);

                // 先立即展示加载态，避免网络盘/外接盘 IO 阻塞 UI 线程
                StackPanel loadingRoot = new StackPanel();
                loadingRoot.Children.Add(Ui.T("归位体检（只读）", 16, Ui.Fg, FontWeights.SemiBold));
                TextBlock loadingSub = Ui.T("正在后台检查固定文件与快捷方式（只读扫描，不会修改或删除任何文件）…", 12, Ui.Sub);
                loadingSub.TextWrapping = TextWrapping.Wrap;
                loadingSub.Margin = new Thickness(0, 8, 0, Ui.S.Md);
                loadingRoot.Children.Add(loadingSub);
                Button cancelLoading = MakeSheetActionButton("关闭", false, delegate { ClosePanelSheet(); });
                cancelLoading.HorizontalAlignment = HorizontalAlignment.Right;
                loadingRoot.Children.Add(cancelLoading);
                ShowPanelSheet(loadingRoot, 540);

                Task.Run(delegate
                {
                    return HealthCheck.Run(dirSnapshot, appsSnapshot);
                }).ContinueWith(delegate(Task<HealthCheck.Report> t)
                {
                    if (t.IsFaulted || t.IsCanceled) return;
                    HealthCheck.Report report = t.Result;
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (ticket != healthCheckTicket || !IsPanelSheetOpen) return;
                        RenderHealthCheckSheet(report);
                    }));
                });
            }
            catch (Exception ex) { Ui.LogError(ex, "显示归位体检"); }
        }

        void RenderHealthCheckSheet(HealthCheck.Report report)
        {
            try
            {
                Grid root = new Grid();
                root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                TextBlock title = Ui.T("归位体检（只读）", 16, Ui.Fg, FontWeights.SemiBold);
                Grid.SetRow(title, 0);
                root.Children.Add(title);

                string summaryLine = report.SummaryText() + "  ·  只读扫描，不会修改或删除任何文件。";
                if (report.SkippedUncCount > 0)
                    summaryLine += "（已快速跳过 " + report.SkippedUncCount + " 处网络路径）";
                TextBlock summary = Ui.T(summaryLine, 12, Ui.Sub);
                summary.TextWrapping = TextWrapping.Wrap;
                summary.Margin = new Thickness(0, 4, 0, Ui.S.Md);
                Grid.SetRow(summary, 1);
                root.Children.Add(summary);

                StackPanel body = new StackPanel();
                body.Children.Add(BuildHealthRow("失联的固定文件", report.MissingPinnedFiles.Count, "项",
                    report.MissingPinnedFiles.Count == 0 ? "所有固定文件与文件夹均正常可达" : "可在「桌面收纳」中检查或移除失效条目"));
                body.Children.Add(BuildHealthRow("失效的应用快捷方式", report.BrokenAppShortcuts.Count, "项",
                    report.BrokenAppShortcuts.Count == 0 ? "面板内的本地快捷方式均指向有效目标" : "建议重新扫描应用或在「全部」中隐藏失效项"));
                body.Children.Add(BuildHealthRow("低价值应用候选", report.LowValueCount, "项",
                    report.LowValueCount == 0 ? "暂无待核对的低价值应用" : "卸载器、帮助文档等可按需恢复为正常应用"));
                body.Children.Add(BuildHealthRow("托管快捷方式", report.ManagedShortcutsCount, "项",
                    "手动拖入面板收纳的本地程序快捷方式"));

                if (report.MissingPinnedFiles.Count > 0)
                    body.Children.Add(BuildHealthDetails("失联固定文件明细", report.MissingPinnedFiles));
                if (report.BrokenAppShortcuts.Count > 0)
                    body.Children.Add(BuildHealthDetails("失效快捷方式明细", report.BrokenAppShortcuts));

                ScrollViewer scroller = new ScrollViewer
                {
                    Content = body,
                    MaxHeight = 320,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                };
                Grid.SetRow(scroller, 2);
                root.Children.Add(scroller);

                DockPanel footer = new DockPanel { Margin = new Thickness(0, Ui.S.Md, 0, 0) };
                StackPanel leftBtns = new StackPanel { Orientation = Orientation.Horizontal };
                if (report.LowValueCount > 0)
                {
                    Button lowBtn = MakeSheetActionButton("查看低价值清单", false, delegate
                    {
                        ClosePanelSheet();
                        ShowLowValueList();
                    });
                    lowBtn.Margin = new Thickness(0, 0, Ui.S.Xs, 0);
                    leftBtns.Children.Add(lowBtn);
                }
                Button startupBtn = MakeSheetActionButton("启动项管理", false, delegate
                {
                    ClosePanelSheet();
                    HandoffToWorkspace(delegate { StartupManagerWindow.Open(this, null); });
                });
                startupBtn.Margin = new Thickness(0, 0, Ui.S.Xs, 0);
                leftBtns.Children.Add(startupBtn);

                Button deskBtn = MakeSheetActionButton("打开桌面收纳", false, delegate
                {
                    ClosePanelSheet();
                    SwitchCategory(VirtualDesktopCategory);
                });
                leftBtns.Children.Add(deskBtn);
                DockPanel.SetDock(leftBtns, Dock.Left);
                footer.Children.Add(leftBtns);

                Button closeBtn = MakeSheetActionButton("关闭", true, delegate { ClosePanelSheet(); });
                DockPanel.SetDock(closeBtn, Dock.Right);
                footer.Children.Add(closeBtn);

                Grid.SetRow(footer, 3);
                root.Children.Add(footer);

                ShowPanelSheet(root, 540);
            }
            catch (Exception ex) { Ui.LogError(ex, "渲染归位体检"); }
        }

        Border BuildHealthRow(string label, int count, string unit, string desc)
        {
            Border card = new Border
            {
                Background = Ui.SearchBg,
                BorderBrush = Ui.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(Ui.R.Sm),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, Ui.S.Xs)
            };
            DockPanel dp = new DockPanel();
            TextBlock badge = Ui.T(count + " " + unit, 13, count > 0 ? Ui.AccentText : Ui.Sub, FontWeights.SemiBold);
            badge.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(badge, Dock.Right);
            dp.Children.Add(badge);

            StackPanel text = new StackPanel();
            text.Children.Add(Ui.T(label, 12.5, Ui.Fg, FontWeights.Medium));
            TextBlock sub = Ui.T(desc, 11, Ui.Sub);
            sub.TextWrapping = TextWrapping.Wrap;
            sub.Margin = new Thickness(0, 2, 0, 0);
            text.Children.Add(sub);
            dp.Children.Add(text);

            card.Child = dp;
            return card;
        }

        Border BuildHealthDetails(string header, List<string> items)
        {
            Border box = new Border
            {
                Background = Ui.SearchBg,
                BorderBrush = Ui.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(Ui.R.Sm),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, Ui.S.Xs, 0, Ui.S.Xs)
            };
            StackPanel sp = new StackPanel();
            sp.Children.Add(Ui.T(header, 11.5, Ui.Fg, FontWeights.SemiBold));
            int limit = Math.Min(items.Count, 8);
            for (int i = 0; i < limit; i++)
            {
                TextBlock row = Ui.T("• " + items[i], 11, Ui.Sub);
                row.TextTrimming = TextTrimming.CharacterEllipsis;
                row.ToolTip = items[i];
                row.Margin = new Thickness(0, 3, 0, 0);
                sp.Children.Add(row);
            }
            if (items.Count > limit)
            {
                TextBlock more = Ui.T("… 其余 " + (items.Count - limit) + " 项", 11, Ui.Sub);
                more.Margin = new Thickness(0, 3, 0, 0);
                sp.Children.Add(more);
            }
            box.Child = sp;
            return box;
        }

        Button MakeSheetActionButton(string text, bool primary, Action onClick)
        {
            Button btn = new Button
            {
                Content = Ui.T(text, 12, primary ? Brushes.White : Ui.Fg, primary ? FontWeights.SemiBold : FontWeights.Normal),
                Background = primary ? Ui.Accent : Ui.SearchBg,
                BorderBrush = primary ? Ui.Accent : Ui.Line,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 6, 12, 6),
                Cursor = Cursors.Hand,
                Template = UiButtons.Template(Ui.R.Sm)
            };
            btn.Click += delegate { if (onClick != null) onClick(); };
            return btn;
        }
    }
}
