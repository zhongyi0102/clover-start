using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace Clover
{
    /// <summary>同软件多入口提醒条、面板内浮层选择抽屉、跨页返回条及磁贴多入口数量角标。</summary>
    partial class PanelWindow
    {
        Border entryGroupBanner;
        TextBlock entryGroupBannerText;
        Border returnBackBanner;
        TextBlock returnBackLabel;
        string returnCategory;
        Grid panelSheetHost;
        Border panelSheetCard;

        internal bool IsPanelSheetOpen { get { return panelSheetHost != null && panelSheetHost.Visibility == Visibility.Visible; } }

        Grid BuildPanelSheetHost()
        {
            panelSheetHost = new Grid
            {
                Background = new SolidColorBrush(Color.FromArgb(0x48, 0x00, 0x00, 0x00)),
                Visibility = Visibility.Collapsed
            };
            Panel.SetZIndex(panelSheetHost, 40);
            panelSheetHost.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (ReferenceEquals(e.OriginalSource, panelSheetHost))
                {
                    ClosePanelSheet();
                    e.Handled = true;
                }
            };
            return panelSheetHost;
        }

        void ShowPanelSheet(FrameworkElement content, double maxWidth)
        {
            if (panelSheetHost == null) return;
            panelSheetHost.Children.Clear();
            panelSheetCard = new Border
            {
                Background = Ui.SolidBg,
                BorderBrush = Ui.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(Ui.R.Lg),
                Padding = new Thickness(Ui.S.Lg),
                MaxWidth = maxWidth,
                MaxHeight = Math.Max(300, ActualHeight - 96),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Opacity = 0.22, Color = Colors.Black },
                Child = content
            };
            panelSheetHost.Children.Add(panelSheetCard);
            panelSheetHost.Visibility = Visibility.Visible;
            if (!Ui.ReducedMotion)
            {
                panelSheetHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(140)) { EasingFunction = FrozenCubic() });
            }
            else
            {
                panelSheetHost.Opacity = 1.0;
            }
        }

        void ClosePanelSheet()
        {
            if (panelSheetHost == null || panelSheetHost.Visibility != Visibility.Visible) return;
            panelSheetHost.BeginAnimation(OpacityProperty, null);
            panelSheetHost.Opacity = 1.0;
            panelSheetHost.Visibility = Visibility.Collapsed;
            panelSheetHost.Children.Clear();
            panelSheetCard = null;
        }

        Border BuildReturnBackBanner()
        {
            StackPanel row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            returnBackLabel = Ui.T("← 返回", 12, Ui.AccentText, FontWeights.SemiBold);
            returnBackLabel.VerticalAlignment = VerticalAlignment.Center;
            Button backBtn = new Button
            {
                Content = returnBackLabel,
                Background = Ui.AccentSoft,
                BorderBrush = Ui.Accent,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 3, 12, 3),
                Cursor = Cursors.Hand,
                ToolTip = "返回上一页（Alt+← / Esc）",
                Template = UiButtons.Template(Ui.R.Sm)
            };
            AutomationProperties.SetName(backBtn, "返回上一页");
            backBtn.Click += delegate { NavigateBack(); };
            row.Children.Add(backBtn);

            TextBlock hint = Ui.T("  Alt+← 或按 Esc 返回刚才的位置", 11.5, Ui.Sub);
            hint.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(hint);

            returnBackBanner = new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(Ui.S.Md, Ui.S.Xs, Ui.S.Md, 2),
                Visibility = Visibility.Collapsed,
                Child = row
            };
            return returnBackBanner;
        }

        void SetReturnCategory(string fromCat)
        {
            returnCategory = fromCat;
            UpdateReturnBackBanner();
        }

        void UpdateReturnBackBanner()
        {
            if (returnBackBanner == null || returnBackLabel == null) return;
            if (returnCategory == null || current != SoftwareCategory)
            {
                returnBackBanner.Visibility = Visibility.Collapsed;
                return;
            }
            returnBackLabel.Text = "← 返回" + DisplayCategoryName(returnCategory);
            returnBackBanner.Visibility = Visibility.Visible;
        }

        bool NavigateBack()
        {
            if (returnCategory == null) return false;
            string target = returnCategory;
            returnCategory = null;
            UpdateReturnBackBanner();
            SwitchCategory(target);
            return true;
        }

        void HandoffToWorkspace(Action openWindow)
        {
            if (openWindow == null) return;
            ClosePanelSheet();
            HidePanel();
            openWindow();
        }

        Border BuildEntryGroupBanner()
        {
            DockPanel bar = new DockPanel { LastChildFill = true };

            Button closeBtn = new Button
            {
                Content = Ui.T("×", 13, Ui.Sub),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(Ui.S.Xs, 0, 0, 0),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "不再提醒（可随时右键磁贴切换入口）",
                Template = UiButtons.Template(Ui.R.Sm)
            };
            AutomationProperties.SetName(closeBtn, "关闭多入口提醒");
            closeBtn.Click += delegate
            {
                List<AppItem> pending = PendingEntryGroupApps();
                if (pending.Count > 0) AppEntryGroups.AcknowledgeAll(baseDir, pending);
                UpdateEntryGroupBanner();
            };
            DockPanel.SetDock(closeBtn, Dock.Right);
            bar.Children.Add(closeBtn);

            Button chooseBtn = new Button
            {
                Content = Ui.T("选择默认入口", 11.5, Ui.AccentText, FontWeights.SemiBold),
                Background = Ui.AccentSoft,
                BorderBrush = Ui.Accent,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 3, 10, 3),
                Margin = new Thickness(Ui.S.Sm, 0, 0, 0),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                Template = UiButtons.Template(Ui.R.Sm)
            };
            AutomationProperties.SetName(chooseBtn, "选择默认启动入口");
            chooseBtn.Click += delegate { ShowEntryGroupsDialog(); };
            DockPanel.SetDock(chooseBtn, Dock.Right);
            bar.Children.Add(chooseBtn);

            entryGroupBannerText = Ui.T("", 12, Ui.Fg);
            entryGroupBannerText.VerticalAlignment = VerticalAlignment.Center;
            entryGroupBannerText.TextTrimming = TextTrimming.CharacterEllipsis;
            bar.Children.Add(entryGroupBannerText);

            entryGroupBanner = new Border
            {
                Background = Ui.SolidBg,
                BorderBrush = Ui.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(Ui.R.Md),
                Padding = new Thickness(Ui.S.Md, 6, Ui.S.Sm, 6),
                Margin = new Thickness(Ui.S.Md, Ui.S.Xs, Ui.S.Md, 2),
                Visibility = Visibility.Collapsed,
                Child = bar
            };
            return entryGroupBanner;
        }

        List<AppItem> PendingEntryGroupApps()
        {
            if (catalog == null) return new List<AppItem>();
            return catalog.Apps.Where(a => a != null && !a.Hidden && a.NeedsEntryChoice
                && a.EntryVariants != null && a.EntryVariants.Count >= 2).ToList();
        }

        List<AppItem> AllMultiEntryApps()
        {
            if (catalog == null) return new List<AppItem>();
            return catalog.Apps.Where(a => a != null && !a.Hidden
                && a.EntryVariants != null && a.EntryVariants.Count >= 2).ToList();
        }

        void UpdateEntryGroupBanner()
        {
            if (entryGroupBanner == null || entryGroupBannerText == null) return;
            bool onAppsTab = current != SoftwareCategory && !IsDeskTab(current);
            bool searching = searchBox != null && searchBox.Text.Trim().Length > 0;
            if (!onAppsTab || searching)
            {
                entryGroupBanner.Visibility = Visibility.Collapsed;
                return;
            }
            List<AppItem> pending = PendingEntryGroupApps();
            if (pending.Count == 0)
            {
                entryGroupBanner.Visibility = Visibility.Collapsed;
                return;
            }
            string names = string.Join("、", pending.Take(3).Select(a => a.Name));
            if (pending.Count > 3) names += " 等";
            entryGroupBannerText.Text = "检测到 " + pending.Count + " 个软件有多个入口（" + names + "），已合并为单个磁贴，右键可随时切换";
            entryGroupBanner.Visibility = Visibility.Visible;
        }

        void RefreshEntryVariantTileInPlace(AppItem app)
        {
            if (app == null || renderedApps == null || renderedTiles == null) return;
            int idx = renderedApps.IndexOf(app);
            if (idx >= 0 && idx < renderedTiles.Count)
            {
                Border tile = renderedTiles[idx];
                UpdateEntryVariantBadge(tile, app);
                if (app.EntryVariants != null && app.EntryVariants.Count >= 2)
                {
                    string extra = "共 " + app.EntryVariants.Count + " 个入口 · 默认：" + (string.IsNullOrEmpty(app.DefaultEntryLabel) ? "原版" : app.DefaultEntryLabel) + "（右键可切换）";
                    tile.ToolTip = extra;
                }
            }
        }

        void SetDefaultEntryVariant(AppItem app, AppEntryVariant variant)
        {
            if (app == null || variant == null) return;
            if (!AppEntryGroups.SaveChoice(baseDir, app, variant.Path))
            {
                ShowToast("保存默认入口失败");
                return;
            }
            UpdateEntryGroupBanner();
            RefreshEntryVariantTileInPlace(app);
            ShowToast("已将「" + app.Name + "」默认入口设为：" + variant.Label);
        }

        /// <summary>面板内浮层抽屉：原地选择多入口默认启动方式，不另弹独立窗口、不丢失主面板焦点。</summary>
        void ShowEntryGroupsDialog()
        {
            List<AppItem> items = AllMultiEntryApps();
            if (items.Count == 0) return;

            Grid root = new Grid { MinWidth = 440 };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            DockPanel header = new DockPanel { Margin = new Thickness(0, 0, 0, Ui.S.Xs) };
            Button closeX = new Button
            {
                Content = Ui.T("×", 14, Ui.Sub),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6, 2, 6, 2),
                Cursor = Cursors.Hand,
                Template = UiButtons.Template(Ui.R.Sm)
            };
            closeX.Click += delegate { ClosePanelSheet(); };
            DockPanel.SetDock(closeX, Dock.Right);
            header.Children.Add(closeX);
            header.Children.Add(Ui.T("选择默认启动入口", 15, Ui.Fg, FontWeights.SemiBold));
            root.Children.Add(header);

            TextBlock hint = Ui.T("以下软件存在多个入口，面板已合并为 1 个磁贴。选择双击时的默认启动方式（右键磁贴可随时切换）：", 12, Ui.Sub);
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Margin = new Thickness(0, 0, 0, Ui.S.Md);
            Grid.SetRow(hint, 1);
            root.Children.Add(hint);

            StackPanel list = new StackPanel();
            List<KeyValuePair<AppItem, ComboBox>> selectors = new List<KeyValuePair<AppItem, ComboBox>>();
            foreach (AppItem app in items)
            {
                Border card = new Border
                {
                    Background = Ui.SearchBg,
                    BorderBrush = Ui.Line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(Ui.R.Md),
                    Padding = new Thickness(Ui.S.Md, Ui.S.Sm, Ui.S.Md, Ui.S.Sm),
                    Margin = new Thickness(0, 0, 0, Ui.S.Sm)
                };
                DockPanel row = new DockPanel();
                ComboBox combo = new ComboBox
                {
                    MinWidth = 200,
                    MinHeight = 32,
                    VerticalAlignment = VerticalAlignment.Center,
                    Template = StartupManagerWindow.ComboTemplate(),
                    Background = Ui.Bg,
                    Foreground = Ui.Fg,
                    BorderBrush = Ui.Line
                };
                int selectedIndex = 0;
                for (int i = 0; i < app.EntryVariants.Count; i++)
                {
                    AppEntryVariant v = app.EntryVariants[i];
                    combo.Items.Add(v.Label);
                    if (v.IsDefault) selectedIndex = i;
                }
                combo.SelectedIndex = selectedIndex;
                DockPanel.SetDock(combo, Dock.Right);
                row.Children.Add(combo);

                StackPanel left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, Ui.S.Md, 0) };
                left.Children.Add(Ui.T(app.Name, 13.5, Ui.Fg, FontWeights.SemiBold));
                left.Children.Add(Ui.T("共 " + app.EntryVariants.Count + " 个入口", 11.5, Ui.Sub));
                row.Children.Add(left);

                card.Child = row;
                list.Children.Add(card);
                selectors.Add(new KeyValuePair<AppItem, ComboBox>(app, combo));
            }

            ScrollViewer scroller = new ScrollViewer { Content = list, MaxHeight = 280, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            Grid.SetRow(scroller, 2);
            root.Children.Add(scroller);

            StackPanel footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, Ui.S.Md, 0, 0) };
            Button cancel = new Button
            {
                Content = Ui.T("取消", 12, Ui.Fg),
                Background = Ui.SearchBg,
                BorderBrush = Ui.Line,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 6, 14, 6),
                Margin = new Thickness(0, 0, Ui.S.Sm, 0),
                Cursor = Cursors.Hand,
                Template = UiButtons.Template(Ui.R.Sm)
            };
            cancel.Click += delegate { ClosePanelSheet(); };
            Button save = new Button
            {
                Content = Ui.T("保存默认入口", 12, Brushes.White, FontWeights.SemiBold),
                Background = Ui.Accent,
                BorderBrush = Ui.Accent,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 6, 14, 6),
                Cursor = Cursors.Hand,
                Template = UiButtons.Template(Ui.R.Sm)
            };
            save.Click += delegate
            {
                foreach (KeyValuePair<AppItem, ComboBox> pair in selectors)
                {
                    int idx = pair.Value.SelectedIndex;
                    if (idx >= 0 && idx < pair.Key.EntryVariants.Count)
                    {
                        AppEntryGroups.SaveChoice(baseDir, pair.Key, pair.Key.EntryVariants[idx].Path);
                        RefreshEntryVariantTileInPlace(pair.Key);
                    }
                }
                ClosePanelSheet();
                UpdateEntryGroupBanner();
                ShowToast("已保存多入口默认启动方式");
            };
            footer.Children.Add(cancel);
            footer.Children.Add(save);
            Grid.SetRow(footer, 3);
            root.Children.Add(footer);

            ShowPanelSheet(root, 520);
        }

        void UpdateEntryVariantBadge(Border tile, AppItem a)
        {
            if (tile == null || a == null) return;
            StackPanel sp = tile.Child as StackPanel;
            Grid iconBox = sp != null && sp.Children.Count > 0 ? sp.Children[0] as Grid : null;
            if (iconBox == null) return;

            Border existing = null;
            foreach (UIElement child in iconBox.Children)
            {
                Border b = child as Border;
                if (b != null && Equals(b.Tag, "entry-variant-badge")) { existing = b; break; }
            }

            int count = a.EntryVariants == null ? 0 : a.EntryVariants.Count;
            if (count < 2)
            {
                if (existing != null) existing.Visibility = Visibility.Collapsed;
                return;
            }

            if (existing == null)
            {
                existing = new Border
                {
                    Tag = "entry-variant-badge",
                    CornerRadius = new CornerRadius(8),
                    MinWidth = 16,
                    Height = 16,
                    Padding = new Thickness(4, 0, 4, 0),
                    Background = Ui.Accent,
                    BorderBrush = Ui.SolidBg,
                    BorderThickness = new Thickness(1),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, -2, -2),
                    IsHitTestVisible = false
                };
                TextBlock num = Ui.T("", 9.5, Brushes.White, FontWeights.SemiBold);
                num.HorizontalAlignment = HorizontalAlignment.Center;
                num.VerticalAlignment = VerticalAlignment.Center;
                existing.Child = num;
                iconBox.Children.Add(existing);
            }
            TextBlock label = existing.Child as TextBlock;
            if (label != null) label.Text = count.ToString();
            existing.Visibility = Visibility.Visible;
        }

        /// <summary>面板内浮层抽屉：管理自定义便携软件扫描目录（追加到默认扫描目录之上）。</summary>
        void ShowPortableRootsSheet()
        {
            string cfgPath = System.IO.Path.Combine(baseDir, "config", "portable-roots.json");
            List<string> dirs = new List<string>();
            try
            {
                if (System.IO.File.Exists(cfgPath))
                {
                    string text = JsonIO.Read(cfgPath);
                    var ser = new System.Web.Script.Serialization.JavaScriptSerializer();
                    var d = ser.Deserialize<Dictionary<string, object>>(text);
                    object arr;
                    if (d != null && d.TryGetValue("extraRoots", out arr) && arr != null)
                        foreach (string s in JsonIO.AsStringArray(arr))
                            if (!string.IsNullOrWhiteSpace(s)) dirs.Add(s);
                }
            }
            catch { }

            Grid root = new Grid { MinWidth = 460 };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            DockPanel header = new DockPanel { Margin = new Thickness(0, 0, 0, Ui.S.Xs) };
            Button closeX = new Button
            {
                Content = Ui.T("×", 14, Ui.Sub),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6, 2, 6, 2),
                Cursor = Cursors.Hand,
                Template = UiButtons.Template(Ui.R.Sm)
            };
            closeX.Click += delegate { ClosePanelSheet(); };
            DockPanel.SetDock(closeX, Dock.Right);
            header.Children.Add(closeX);
            header.Children.Add(Ui.T("便携软件扫描目录", 15, Ui.Fg, FontWeights.SemiBold));
            root.Children.Add(header);

            TextBlock hint = Ui.T("已默认扫描 %LocalAppData%\\Programs 及各盘根目录下的 Software / Portable / Tools 等目录。在此添加你的其他绿色软件文件夹：", 12, Ui.Sub);
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Margin = new Thickness(0, 0, 0, Ui.S.Md);
            Grid.SetRow(hint, 1);
            root.Children.Add(hint);

            StackPanel listPanel = new StackPanel();
            Action rebuildList = null;
            rebuildList = delegate
            {
                listPanel.Children.Clear();
                if (dirs.Count == 0)
                {
                    listPanel.Children.Add(Ui.T("尚未添加自定义目录。点击左下角「添加目录…」选择文件夹。", 12, Ui.Sub));
                    return;
                }
                foreach (string dir in dirs.ToArray())
                {
                    string captured = dir;
                    Border card = new Border
                    {
                        Background = Ui.SearchBg,
                        BorderBrush = Ui.Line,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(Ui.R.Sm),
                        Padding = new Thickness(10, 6, 8, 6),
                        Margin = new Thickness(0, 0, 0, 6)
                    };
                    DockPanel row = new DockPanel();
                    Button rm = new Button
                    {
                        Content = Ui.T("移除", 11.5, Ui.Sub),
                        Background = Brushes.Transparent,
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(8, 2, 8, 2),
                        Cursor = Cursors.Hand,
                        Template = UiButtons.Template(Ui.R.Sm)
                    };
                    rm.Click += delegate { dirs.Remove(captured); rebuildList(); };
                    DockPanel.SetDock(rm, Dock.Right);
                    row.Children.Add(rm);
                    TextBlock pathTxt = Ui.T(captured, 12.5, Ui.Fg);
                    pathTxt.TextTrimming = TextTrimming.CharacterEllipsis;
                    pathTxt.VerticalAlignment = VerticalAlignment.Center;
                    pathTxt.ToolTip = captured;
                    row.Children.Add(pathTxt);
                    card.Child = row;
                    listPanel.Children.Add(card);
                }
            };
            rebuildList();

            ScrollViewer scroller = new ScrollViewer { Content = listPanel, MaxHeight = 240, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            Grid.SetRow(scroller, 2);
            root.Children.Add(scroller);

            DockPanel footer = new DockPanel { Margin = new Thickness(0, Ui.S.Md, 0, 0) };
            Button addBtn = new Button
            {
                Content = Ui.T("+ 添加目录…", 12, Ui.Fg),
                Background = Ui.SearchBg,
                BorderBrush = Ui.Line,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 6, 12, 6),
                Cursor = Cursors.Hand,
                Template = UiButtons.Template(Ui.R.Sm)
            };
            addBtn.Click += delegate
            {
                suppressDeactivate = DateTime.Now.AddSeconds(60);
                try
                {
                    using (var pick = new System.Windows.Forms.FolderBrowserDialog { Description = "选择存放便携/绿色软件的文件夹" })
                    {
                        if (pick.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(pick.SelectedPath))
                        {
                            string p = pick.SelectedPath.Trim();
                            if (!dirs.Any(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase)))
                            {
                                dirs.Add(p);
                                rebuildList();
                            }
                        }
                    }
                }
                finally { suppressDeactivate = DateTime.Now.AddMilliseconds(500); }
            };
            DockPanel.SetDock(addBtn, Dock.Left);
            footer.Children.Add(addBtn);

            StackPanel rightBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            Button cancel = new Button
            {
                Content = Ui.T("取消", 12, Ui.Fg),
                Background = Ui.SearchBg,
                BorderBrush = Ui.Line,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 6, 14, 6),
                Margin = new Thickness(0, 0, Ui.S.Sm, 0),
                Cursor = Cursors.Hand,
                Template = UiButtons.Template(Ui.R.Sm)
            };
            cancel.Click += delegate { ClosePanelSheet(); };
            Button save = new Button
            {
                Content = Ui.T("保存并扫描", 12, Brushes.White, FontWeights.SemiBold),
                Background = Ui.Accent,
                BorderBrush = Ui.Accent,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 6, 14, 6),
                Cursor = Cursors.Hand,
                Template = UiButtons.Template(Ui.R.Sm)
            };
            save.Click += delegate
            {
                try
                {
                    var ser = new System.Web.Script.Serialization.JavaScriptSerializer();
                    var payload = new Dictionary<string, object> { { "extraRoots", dirs.ToArray() } };
                    JsonIO.WriteAtomicStrict(cfgPath, ser.Serialize(payload));
                    ClosePanelSheet();
                    Rescan();
                }
                catch (Exception ex) { ShowToast("保存失败：" + ex.Message); }
            };
            rightBtns.Children.Add(cancel);
            rightBtns.Children.Add(save);
            footer.Children.Add(rightBtns);
            Grid.SetRow(footer, 3);
            root.Children.Add(footer);

            ShowPanelSheet(root, 520);
        }
    }
}
