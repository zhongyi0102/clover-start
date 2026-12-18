using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>
    /// 搜索结果列表（系统级搜索的界面部分）。
    ///
    /// 与磁贴区分开：结果还可能来自开始菜单或注册表，不一定有 AppItem。
    /// 因此使用独立列表，提供启动、打开所在位置和复制路径。
    ///
    /// 两级加载：目录中的应用从内存立即匹配；开始菜单与注册表从内存索引
    /// 在后台补充。图标也异步加载，首次冷建索引不会阻塞界面线程。
    ///
    /// 取消机制：每次输入新词就取消上一次的搜索，
    /// 避免连续打字累积成多个并发搜索。
    /// </summary>
    partial class SearchResultList
    {
        /// 一行搜索结果：图标 + 名字 + 路径。
        ///
        /// 图标列**固定 30px 宽、内容居中**：
        /// 第一版让图标自适应尺寸，结果 exe 图标（18px）和文件字形（15px）
        /// 大小不一，左列参差不齐 —— 看起来乱。固定列宽后所有行对齐。
        /// </summary>
        Border MakeRow(SearchResult r)
        {
            Border b = new Border();
            b.CornerRadius = new CornerRadius(Ui.R.Sm);
            b.Margin = new Thickness(0, 1, 0, 1);
            // 行高略放松：两行文字（名称 + 来源）紧贴上下边会显得拥挤。
            b.Padding = new Thickness(Ui.S.Xs, 7, Ui.S.Md, 7);
            b.Background = Brushes.Transparent;
            b.Cursor = Cursors.Hand;
            b.Tag = r;
            b.Focusable = true;
            System.Windows.Automation.AutomationProperties.SetName(b, r.Name + "，" + ResultDetail(r));
            b.GotKeyboardFocus += delegate { b.Background = Ui.Hover; };
            b.LostKeyboardFocus += delegate
            {
                b.Background = b.IsMouseOver || (activeMenu != null && activeMenu.PlacementTarget == b)
                    ? Ui.Hover : Brushes.Transparent;
            };
            b.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key == Key.Enter) { Open(r); e.Handled = true; }
                if (Ui.IsContextMenuKey(Ui.EffectiveKey(e), Keyboard.Modifiers))
                { ShowRowMenu(r, b, true); e.Handled = true; }
            };

            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions[0].Width = new GridLength(34);   // 固定：图标列对齐
            g.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);

            // 图标位
            FrameworkElement ico = MakeIcon(r);
            ico.HorizontalAlignment = HorizontalAlignment.Center;
            ico.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(ico, 0);
            g.Children.Add(ico);

            // 文字：名字（主）+ 路径（次）
            StackPanel text = new StackPanel();
            text.VerticalAlignment = VerticalAlignment.Center;

            TextBlock name = Ui.T(r.Name, 13, Ui.Fg, FontWeights.Medium);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            text.Children.Add(name);

            TextBlock sub = Ui.T(ResultDetail(r), 11, Ui.Sub);
            sub.Margin = new Thickness(0, 1, 0, 0);
            sub.TextTrimming = TextTrimming.CharacterEllipsis;
            text.Children.Add(sub);

            Grid.SetColumn(text, 1);
            g.Children.Add(text);

            b.Child = g;

            b.MouseEnter += delegate { b.Background = Ui.Hover; };
            b.MouseLeave += delegate
            {
                // 鼠标离开不能抹掉键盘焦点，否则方向键/Tab 用户看不见当前位置。
                b.Background = b.IsKeyboardFocused || (activeMenu != null && activeMenu.PlacementTarget == b)
                    ? Ui.Hover : Brushes.Transparent;
            };
            b.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e)
            {
                if (!IsCurrentResult(r)) return;
                b.Focus();
                b.Background = Ui.Pressed;
                // 与应用磁贴一致：单击只选择，双击才启动，避免搜索结果误触。
                if (ResolveClickAction(e.ClickCount) == SearchResultClickAction.Open)
                {
                    Open(r);
                    e.Handled = true;
                }
            };
            b.MouseLeftButtonUp += delegate
            {
                b.Background = b.IsMouseOver || b.IsKeyboardFocused
                    ? Ui.Hover : Brushes.Transparent;
            };
            b.MouseRightButtonDown += delegate
            {
                if (IsCurrentResult(r)) b.Focus();
            };
            b.MouseRightButtonUp += delegate(object sender, MouseButtonEventArgs e)
            {
                if (!IsCurrentResult(r)) return;
                b.Focus();
                e.Handled = true;
                ShowRowMenu(r, b);
            };

            return b;
        }

        internal enum SearchResultClickAction
        {
            Select,
            Open
        }

        /// <summary>
        /// 搜索结果的鼠标语义：只有完整双击才打开；单击、三击以及异常计数都只选择。
        /// 单独提取为纯逻辑，防止以后在事件处理里误改回“松手即启动”。
        /// </summary>
        internal static SearchResultClickAction ResolveClickAction(int clickCount)
        {
            return clickCount == 2 ? SearchResultClickAction.Open : SearchResultClickAction.Select;
        }

        /// <summary>图标：exe/lnk 用应用图标缓存，文件夹用字形，其他用文件字形。</summary>
        FrameworkElement MakeIcon(SearchResult r)
        {
            try
            {
                // 文件夹
                if (r.IsFolder)
                {
                    TextBlock t = new TextBlock();
                    t.Text = "\uE8B7";   // Folder
                    t.FontFamily = Ui.Mdl;
                    t.FontSize = 15;
                    t.Foreground = Ui.AccentText;
                    t.Width = 22;
                    t.TextAlignment = TextAlignment.Center;
                    return t;
                }

                // exe / lnk：复用应用图标缓存（已有）
                if (r.Ext == ".exe" || r.Ext == ".lnk" || r.Ext == ".url" || r.Ext == ".appref-ms")
                {
                    List<AppItem> available = CatalogProvider == null ? null : CatalogProvider();
                    AppItem appIcon = available == null ? null : available.Find(a => a.Path == r.Path);
                    string iconPath = appIcon == null ? r.Path : LaunchEntries.Icon(appIcon);
                    ImageSource src;
                    if (!AppIcons.TryGetCached(iconPath, out src))
                    {
                        Grid holder = new Grid { Width = 22, Height = 22 };
                        TextBlock wait = new TextBlock();
                        wait.Text = "\uE7C3";
                        wait.FontFamily = Ui.Mdl;
                        wait.FontSize = 14;
                        wait.Foreground = Ui.Sub;
                        wait.Opacity = 0.55;
                        wait.HorizontalAlignment = HorizontalAlignment.Center;
                        wait.VerticalAlignment = VerticalAlignment.Center;
                        holder.Children.Add(wait);
                        int ownGeneration = generation;
                        AppIcons.GetAsync(iconPath, delegate(ImageSource loaded)
                        {
                            try
                            {
                                host.Dispatcher.BeginInvoke(new Action(delegate
                                {
                                    if (ownGeneration != generation || loaded == null) return;
                                    holder.Children.Clear();
                                    holder.Children.Add(MakeIconImage(loaded));
                                }));
                            }
                            catch { }
                        });
                        return holder;
                    }
                    if (src != null)
                        return MakeIconImage(src);
                }

                // 其他文件：按扩展名给个字形
                TextBlock f = new TextBlock();
                f.Text = "\uE7C3";   // Page
                f.FontFamily = Ui.Mdl;
                f.FontSize = 14;
                f.Foreground = Ui.Sub;
                f.Width = 22;
                f.TextAlignment = TextAlignment.Center;
                return f;
            }
            catch
            {
                return new Border { Width = 18, Height = 18 };
            }
        }

        static Image MakeIconImage(ImageSource src)
        {
            Image img = new Image();
            img.Source = src;
            img.Width = 18;
            img.Height = 18;
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            return img;
        }

        void ShowEmpty(string query)
        {
            if (host == null || resultCount != 0) return;
            StackPanel empty = new StackPanel();
            empty.Margin = new Thickness(Ui.S.Xl, Ui.S.Xl + Ui.S.Sm, 0, 0);
            TextBlock icon = Ui.T("\uE721", 22, Ui.Sub);
            icon.FontFamily = Ui.Mdl;
            icon.Opacity = 0.55;
            empty.Children.Add(icon);
            TextBlock title = Ui.T("没有找到「" + (query ?? "") + "」", 13.5, Ui.Fg,
                FontWeights.SemiBold);
            title.Margin = new Thickness(0, Ui.S.Sm, 0, 0);
            title.TextWrapping = TextWrapping.Wrap;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            title.MaxWidth = 520;
            title.MaxHeight = 44;
            title.ToolTip = title.Text;
            empty.Children.Add(title);
            TextBlock hint = Ui.T("换个说法试试，或者用拼音首字母（如 wx → 微信）", 12, Ui.Sub);
            hint.Margin = new Thickness(0, Ui.S.Xs, 0, 0);
            empty.Children.Add(hint);
            host.Children.Add(empty);
        }

        void NotifyChanged()
        {
            try { if (ResultsChanged != null) ResultsChanged(); }
            catch { }
        }

        /// <summary>路径缩写：只显示最后两级，太长会撑爆行宽。</summary>
        static string ShortPath(SearchResult r)
        {
            try
            {
                string p = r.Path;
                if (string.IsNullOrEmpty(p)) return r.Source;

                if (r.IsFolder) return p;

                // 文件：显示"目录\文件名.扩展名"
                string dir = Path.GetDirectoryName(p);
                if (string.IsNullOrEmpty(dir)) return p;

                string[] parts = dir.Split(new char[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length <= 2) return dir;

                return "...\\" + parts[parts.Length - 2] + "\\" + parts[parts.Length - 1];
            }
            catch { return r.Source; }
        }

        static string ResultDetail(SearchResult r)
        {
            if (r == null) return "";
            string role = r.RoleRank == 2 ? "电脑用的" : r.RoleRank == 1 ? "低价值" : "用户用的";
            string path = ShortPath(r);
            if (string.IsNullOrWhiteSpace(r.Source)) return role + " · " + path;
            if (string.IsNullOrWhiteSpace(path)
                || string.Equals(path, r.Source, StringComparison.OrdinalIgnoreCase))
                return role + " · " + r.Source;
            return role + " · " + r.Source + " · " + path;
        }

        /// <summary>打开：文件夹用资源管理器，文件用默认程序。</summary>
        async void Open(SearchResult r)
        {
            bool ownsPending = false;
            try
            {
                if (!IsCurrentResult(r) || string.IsNullOrEmpty(r.Path)) return;
                if (BuiltInActions.IsActionPath(r.Path))
                {
                    if (BuiltInActionInvoked != null) BuiltInActionInvoked(BuiltInActions.ActionIdOf(r.Path));
                    return;
                }
                AppItem entry = CatalogEntry(r.Path);
                if (LaunchEntries.IsCustom(entry))
                {
                    if (pendingEntryLaunches.Contains(r.Path) || entryLaunchThrottle.IsBlocked(r.Path, Stopwatch.GetTimestamp())) return;
                    pendingEntryLaunches.Add(r.Path);
                    ownsPending = true;
                    using (var custom = await StartupManager.RunSta(delegate { return LaunchEntries.Prepare(entry); }))
                    {
                        if (!IsCurrentResult(r)) return;
                        Process.Start(custom.Info); entryLaunchThrottle.MarkSent(r.Path, Stopwatch.GetTimestamp());
                        if (ResultOpened != null) ResultOpened(r.Path); return;
                    }
                }
                if (r.IsFolder)
                {
                    if (Directory.Exists(r.Path)) Process.Start("explorer.exe", "\"" + r.Path + "\"");
                }
                else if (AppPaths.IsShellPath(r.Path))
                {
                    ProcessStartInfo shell = new ProcessStartInfo("explorer.exe");
                    shell.Arguments = r.Path;
                    shell.UseShellExecute = true;
                    Process.Start(shell);
                    if (ResultOpened != null) ResultOpened(r.Path);
                }
                else
                {
                    string targetPath = (entry != null && !string.IsNullOrEmpty(entry.DefaultEntryPath) && File.Exists(entry.DefaultEntryPath))
                        ? entry.DefaultEntryPath
                        : r.Path;
                    if (File.Exists(targetPath))
                    {
                        Process.Start(new ProcessStartInfo(targetPath) { UseShellExecute = true });
                        if (ResultOpened != null) ResultOpened(r.Path);
                    }
                }
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "打开搜索结果");
                if (Notice != null) Notice("未启动：" + ex.GetBaseException().Message);
            }
            finally { if (ownsPending && r != null) pendingEntryLaunches.Remove(r.Path); }
        }

        /// <summary>
        /// 「打开所在位置」应该打开哪个目录。
        ///
        /// 商店应用（shell:AppsFolder\...）没有文件系统位置，返回 null ——
        /// 调用方据此弹提示，不尝试打开。
        ///
        /// 抽成静态方法是为了可单测：不需要真的弹菜单、不需要真的打开资源管理器。
        /// </summary>
        public static string LocationDirOf(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return null;
                if (AppPaths.IsShellPath(path)) return null;
                string dir = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(dir)) return null;
                return Directory.Exists(dir) ? dir : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// 「复制路径」应该复制什么。
        ///
        /// 商店应用复制 AppUserModelID（唯一能标识它的字符串），
        /// 而不是 shell:AppsFolder\... 整个前缀 —— 后者对用户没用。
        /// </summary>
        public static string CopyTextOf(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return "";
                if (AppPaths.IsShellPath(path))
                {
                    string aumid = AppPaths.ExtractAumid(path);
                    return string.IsNullOrEmpty(aumid) ? path : aumid;
                }
                return path;
            }
            catch { return path ?? ""; }
        }

        /// <summary>右键：打开 / 打开所在位置 / 复制路径。</summary>
        void ShowRowMenu(SearchResult r, FrameworkElement anchor, bool keyboard = false)
        {
            try
            {
                if (!IsCurrentResult(r)) return;
                int selectionTicket = ++selectionGeneration;
                Func<bool> valid = delegate { return selectionTicket == selectionGeneration && IsCurrentResult(r); };
                if (activeMenu != null) activeMenu.IsOpen = false;
                ContextMenu cm = new ContextMenu();
                AppItem multiApp = CatalogEntry(r.Path);
                if (multiApp != null && multiApp.EntryVariants != null && multiApp.EntryVariants.Count >= 2)
                {
                    foreach (AppEntryVariant v in multiApp.EntryVariants)
                    {
                        if (v.IsDefault) continue;
                        AppEntryVariant captured = v;
                        MenuItem runAlt = new MenuItem
                        {
                            Header = "用「" + v.Label + "」启动",
                            ToolTip = string.IsNullOrEmpty(v.Target) ? v.Path : v.Target
                        };
                        runAlt.Click += delegate
                        {
                            if (!valid()) return;
                            if (EntryVariantLaunched != null) EntryVariantLaunched(multiApp, captured);
                            else if (File.Exists(captured.Path)) Process.Start(new ProcessStartInfo(captured.Path) { UseShellExecute = true });
                        };
                        cm.Items.Add(runAlt);
                    }
                    if (EntryVariantSelected != null)
                    {
                        MenuItem defSub = new MenuItem { Header = "默认启动入口（当前：" + (string.IsNullOrEmpty(multiApp.DefaultEntryLabel) ? "原版" : multiApp.DefaultEntryLabel) + "）" };
                        foreach (AppEntryVariant v in multiApp.EntryVariants)
                        {
                            AppEntryVariant captured = v;
                            MenuItem opt = new MenuItem
                            {
                                Header = v.Label,
                                IsCheckable = true,
                                IsChecked = v.IsDefault,
                                ToolTip = string.IsNullOrEmpty(v.Target) ? v.Path : v.Target
                            };
                            opt.Click += delegate { if (valid()) EntryVariantSelected(multiApp, captured); };
                            defSub.Items.Add(opt);
                        }
                        cm.Items.Add(defSub);
                    }
                    cm.Items.Add(new Separator());
                }
                if (ClassificationChanged != null)
                {
                    MenuItem category = new MenuItem { Header = "应用分类" };
                    foreach (AppRole value in new[] { AppRole.User, AppRole.LowValue, AppRole.Computer })
                    {
                        AppRole selected = value;
                        MenuItem option = new MenuItem { Header = value == AppRole.User ? "用户用的" : value == AppRole.LowValue ? "低价值" : "电脑用的（仅搜索显示）",
                            IsCheckable = true, IsChecked = r.RoleRank == (int)value };
                        option.Click += delegate { if (valid()) ClassificationChanged(r, selected); };
                        category.Items.Add(option);
                    }
                    cm.Items.Add(category);
                }

                MenuItem open = new MenuItem();
                open.Header = "打开";
                open.Click += delegate { if (valid()) Open(r); };
                cm.Items.Add(open);

                var inspect = SoftwareDetailsAction == null ? null : SoftwareDetailsAction(r);
                if (inspect != null)
                {
                    var details = new MenuItem { Header = "软件详情…" };
                    details.Click += delegate { if (valid()) inspect(); };
                    cm.Items.Add(details);
                }

                // ---- 打开所在位置 ----
                //
                // 商店应用（shell:AppsFolder\...）没有文件系统位置，
                // Path.GetDirectoryName 会返回 "shell:AppsFolder" 这种非法目录。
                // 这里与面板磁贴保持一致：弹提示，不尝试打开。
                MenuItem loc = new MenuItem();
                loc.Header = "打开所在位置";
                loc.Click += delegate
                {
                    try
                    {
                        if (!valid()) return;
                        if (AppPaths.IsShellPath(r.Path))
                        {
                            MessageBox.Show("商店应用没有文件位置。\r\n\r\n"
                                + "它由 Microsoft Store 管理，安装文件在受保护的 WindowsApps 目录下。\r\n"
                                + "如需管理，请打开「设置 → 应用 → 已安装的应用」。", AppBrand.Text("四叶草"));
                            return;
                        }

                        string dir = Path.GetDirectoryName(ActualPath(r.Path));
                        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                            Process.Start("explorer.exe", "\"" + dir + "\"");
                    }
                    catch { }
                };
                cm.Items.Add(loc);

                MenuItem copy = new MenuItem();
                copy.Header = "复制路径";
                copy.Click += delegate
                {
                    if (!valid()) return;
                    string error;
                    if (ClipboardService.TrySetText(CopyTextOf(ActualPath(r.Path)), out error))
                    {
                        if (Notice != null) Notice("已复制到剪贴板");
                    }
                    else
                    {
                        Ui.LogError(new InvalidOperationException(error), "复制搜索结果路径");
                        if (Notice != null) Notice(error);
                    }
                };
                cm.Items.Add(copy);

                cm.PlacementTarget = anchor;
                cm.Placement = keyboard ? System.Windows.Controls.Primitives.PlacementMode.Bottom
                    : System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                activeMenu = cm;
                cm.Closed += delegate
                {
                    if (ReferenceEquals(activeMenu, cm)) activeMenu = null;
                    if (valid()) anchor.Focus();
                };
                cm.IsOpen = true;
            }
            catch { }
        }
    }
}
