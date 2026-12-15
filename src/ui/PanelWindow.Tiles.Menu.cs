using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Clover
{
    partial class PanelWindow
    {
        void SetLowValue(AppItem a, bool low)
        {
            SetClassification(a, low ? AppRole.LowValue : AppRole.User);
        }

        /// <summary>
        /// 收集「全部」页里被判为低价值的应用（带原因），供清单窗口显示。
        ///
        /// 与底部统计用同一份数据（catalog.Apps 过滤 Hidden），
        /// 这样「其中 9 个低价值」点开就是那 9 个，数字不会对不上。
        /// </summary>
        List<AppItem> LowValueApps()
        {
            List<AppItem> list = new List<AppItem>();
            try
            {
                if (catalog == null) return list;
                foreach (AppItem a in catalog.Apps)
                {
                    if (a == null || a.Hidden || a.ExcludedEntry || a.Role == AppRole.Computer) continue;
                    if (a.LowValue) list.Add(a);
                }
            }
            catch (Exception ex) { Ui.LogError(ex, "收集低价值应用"); }
            return list;
        }

        /// <summary>
        /// 打开「低价值清单」窗口；用户勾选并确认后，批量写入 LowValueUnmarked。
        ///
        /// 为什么批量写一次 Save 而不是逐个调 SetLowValue：
        /// SetLowValue 每次都 Save + 局部协调，勾 9 项就是 9 次磁盘写 + 9 次
        /// 全量重建（每次约 100+ 个磁贴）。这里攒完一次写、一次渲染。
        /// </summary>
        void ShowLowValueList()
        {
            try
            {
                if (settings == null) return;
                List<AppItem> low = LowValueApps();
                if (low.Count == 0) { ShowToast("当前没有低价值应用"); return; }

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
                header.Children.Add(Ui.T("低价值应用（" + low.Count + " 个）", 15, Ui.Fg, FontWeights.SemiBold));
                root.Children.Add(header);

                TextBlock hint = Ui.T("勾选要恢复为正常显示的应用，点击确定后立即生效（按 Esc 关闭）：", 12, Ui.Sub);
                hint.TextWrapping = TextWrapping.Wrap;
                hint.Margin = new Thickness(0, 0, 0, Ui.S.Sm);
                Grid.SetRow(hint, 1);
                root.Children.Add(hint);

                StackPanel list = new StackPanel();
                List<KeyValuePair<AppItem, CheckBox>> boxes = new List<KeyValuePair<AppItem, CheckBox>>();
                foreach (AppItem a in low)
                {
                    CheckBox cb = new CheckBox
                    {
                        Content = Ui.T(a.Name + (string.IsNullOrEmpty(a.RoleDetail) ? "" : "  ·  " + a.RoleDetail), 12.5, Ui.Fg),
                        Margin = new Thickness(0, 4, 0, 4),
                        VerticalContentAlignment = VerticalAlignment.Center
                    };
                    list.Children.Add(cb);
                    boxes.Add(new KeyValuePair<AppItem, CheckBox>(a, cb));
                }
                ScrollViewer scroller = new ScrollViewer { Content = list, MaxHeight = 280, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                Grid.SetRow(scroller, 2);
                root.Children.Add(scroller);

                DockPanel footer = new DockPanel { Margin = new Thickness(0, Ui.S.Md, 0, 0) };
                Button selectAll = new Button
                {
                    Content = Ui.T("全选", 12, Ui.Fg),
                    Background = Ui.SearchBg,
                    BorderBrush = Ui.Line,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(12, 6, 12, 6),
                    Cursor = Cursors.Hand,
                    Template = UiButtons.Template(Ui.R.Sm)
                };
                selectAll.Click += delegate
                {
                    bool anyUnchecked = boxes.Exists(p => p.Value.IsChecked != true);
                    foreach (KeyValuePair<AppItem, CheckBox> p in boxes) p.Value.IsChecked = anyUnchecked;
                };
                DockPanel.SetDock(selectAll, Dock.Left);
                footer.Children.Add(selectAll);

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
                Button apply = new Button
                {
                    Content = Ui.T("恢复为正常应用", 12, Brushes.White, FontWeights.SemiBold),
                    Background = Ui.Accent,
                    BorderBrush = Ui.Accent,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(14, 6, 14, 6),
                    Cursor = Cursors.Hand,
                    Template = UiButtons.Template(Ui.R.Sm)
                };
                apply.Click += delegate
                {
                    List<AppItem> chosen = new List<AppItem>();
                    foreach (KeyValuePair<AppItem, CheckBox> p in boxes)
                        if (p.Value.IsChecked == true) chosen.Add(p.Key);
                    ClosePanelSheet();
                    ApplyLowValueSelection(chosen);
                };
                rightBtns.Children.Add(cancel);
                rightBtns.Children.Add(apply);
                footer.Children.Add(rightBtns);
                Grid.SetRow(footer, 3);
                root.Children.Add(footer);

                ShowPanelSheet(root, 520);
            }
            catch (Exception ex) { Ui.LogError(ex, "显示低价值清单"); }
        }
        void ApplyLowValueSelection(List<AppItem> chosen)
        {
            try
            {
                if (chosen == null || chosen.Count == 0) return;

                if (settings.LowValueMarked == null) settings.LowValueMarked = new List<string>();
                if (settings.LowValueUnmarked == null) settings.LowValueUnmarked = new List<string>();

                foreach (AppItem a in chosen)
                {
                    if (a == null || string.IsNullOrEmpty(a.Path)) continue;

                    SetClassification(a, AppRole.User, false);
                }

                settings.Save();
                Ui.Log("批量取消低价值标记: " + chosen.Count + " 项");
                if (!TryRefreshCurrentTilesInPlace()) RenderApps();
            }
            catch (Exception ex) { Ui.LogError(ex, "打开低价值清单"); }
        }


        /// <summary>
        /// 普通常用项可以暂时移除；固定项必须先明确取消固定。
        /// </summary>
        internal static CommonMenuAction CommonMenuFor(bool showingCommon, int usage, bool pinned = false)
        {
            if (showingCommon && usage > 0 && !pinned) return CommonMenuAction.DismissRecent;
            return CommonMenuAction.None;
        }

        bool SetCommonPinned(AppItem app, bool pinned)
        {
            if (settings == null || app == null || string.IsNullOrEmpty(app.Path)) return false;
            if (pinned && !CommonUsagePolicy.CanPin(app)) return false;
            CancelTileDrag();
            lock (settings)
            {
                List<string> before = settings.PinnedCommon;
                List<string> updated = before == null ? new List<string>() : new List<string>(before);
                bool altered = false;
                foreach (string alias in app.AliasPaths) altered |= updated.RemoveAll(p => string.Equals(p, alias, StringComparison.OrdinalIgnoreCase)) > 0;
                altered |= CommonUsagePolicy.SetPinned(updated, app.Path, pinned);
                if (!altered) return true;
                settings.PinnedCommon = updated;
                if (!settings.SaveChecked("pinnedCommon"))
                {
                    settings.PinnedCommon = before;
                    ShowToast("固定设置保存失败，原状态已保留");
                    return false;
                }
            }
            RefreshNavCountsInPlace();
            if (current != SoftwareCategory && !IsDeskTab(current))
            {
                // Search ranking is intentionally unchanged; the next common render uses pins.
                if (searchBox == null || searchBox.Text.Trim().Length == 0)
                    if (!TryRefreshCurrentTilesInPlace()) RenderApps();
            }
            ShowToast((pinned ? "已固定到常用：" : "已取消固定，启动记录已保留：") + app.Name);
            return true;
        }

        MenuItem MakeCommonPinMenuItem(AppItem app)
        {
            bool pinned = IsCommonPinned(app);
            MenuItem item = new MenuItem
            {
                Header = pinned ? "取消固定到常用" : "固定到常用", IsEnabled = pinned || CommonUsagePolicy.CanPin(app),
                ToolTip = pinned ? "只取消固定；有近期使用记录的应用仍在常用，不删除应用或启动历史"
                    : CommonUsagePolicy.CanPin(app) ? "常用页优先显示，三天不用也保留；不改变应用分类或启动记录"
                    : "仅可固定未隐藏的用户应用；请先在应用分类中核对角色"
            };
            item.Click += delegate { SetCommonPinned(app, !pinned); };
            return item;
        }

        internal MenuItem TestCommonPinMenu(string path) { return MakeCommonPinMenuItem(FindAppByPath(path)); }
        internal bool TestPinCommon(string path, bool pinned) { return SetCommonPinned(FindAppByPath(path), pinned); }


        /// <summary>
        /// 从人工顺序移除路径，不改变其它应用的个人顺序。
        /// </summary>
        internal static bool UpdateCommonOrder(List<string> order, string path)
        {
            if (order == null || string.IsNullOrEmpty(path)) return false;

            int removed = order.RemoveAll(delegate(string p)
            { return string.Equals(p, path, StringComparison.OrdinalIgnoreCase); });

            return removed > 0;
        }


        /// <summary>从常用移除时同步人工顺序并按需存盘。</summary>
        void SyncCommonOrder(string path)
        {
            List<string> order;
            if (!customOrders.TryGetValue("常用", out order) || order == null)
            {
                return;
            }

            if (UpdateCommonOrder(order, path)) SaveCustomOrders();
        }


        /// <summary>
        /// 从「最近常用」移除：保存 LastUsed 快照，绝不删除 usage.json。
        /// 下次真实启动产生更晚的 LastUsed 后，条目会自然重新出现。
        /// </summary>
        void DismissRecentCommon(AppItem a)
        {
            try
            {
                if (a == null || settings == null || string.IsNullOrEmpty(a.Path)) return;
                if (IsCommonPinned(a)) return;
                lock (settings)
                {
                if (settings.CommonDismissed == null)
                    settings.CommonDismissed = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

                long last = a.LastUsed;
                if (usage != null) last = Math.Max(last, usage.GetLast(a.Path));
                if (last <= 0) last = DateTime.UtcNow.Ticks;
                settings.CommonDismissed[a.Path] = last;
                settings.Save();
                }
                SyncCommonOrder(a.Path);

                RefreshNavCountsInPlace();
                if (!TryRefreshCurrentTilesInPlace()) RenderApps();
                ShowToast("已从常用移除，启动记录已保留：" + a.Name);
            }
            catch (Exception ex) { Ui.LogError(ex, "从最近常用移除"); }
        }

        ContextMenu activeTileMenu;

        void ShowTileMenu(AppItem a, Border sourceTile, bool keyboard = false)
        {
            if (a == null || string.IsNullOrEmpty(a.Path)) return;
            ContextMenu cm = new ContextMenu();

            // ---- 同软件多入口快捷启动与默认切换 ----
            if (a.EntryVariants != null && a.EntryVariants.Count >= 2)
            {
                foreach (AppEntryVariant v in a.EntryVariants)
                {
                    if (v.IsDefault) continue;
                    AppEntryVariant captured = v;
                    MenuItem runAlt = new MenuItem
                    {
                        Header = "用「" + v.Label + "」启动",
                        ToolTip = string.IsNullOrEmpty(v.Target) ? v.Path : v.Target
                    };
                    runAlt.Click += delegate { LaunchVariant(a, captured); };
                    cm.Items.Add(runAlt);
                }

                MenuItem defaultSub = new MenuItem { Header = "默认启动入口（当前：" + (string.IsNullOrEmpty(a.DefaultEntryLabel) ? "原版" : a.DefaultEntryLabel) + "）" };
                foreach (AppEntryVariant v in a.EntryVariants)
                {
                    AppEntryVariant captured = v;
                    MenuItem opt = new MenuItem
                    {
                        Header = v.Label,
                        IsCheckable = true,
                        IsChecked = v.IsDefault,
                        ToolTip = string.IsNullOrEmpty(v.Target) ? v.Path : v.Target
                    };
                    opt.Click += delegate { SetDefaultEntryVariant(a, captured); };
                    defaultSub.Items.Add(opt);
                }
                cm.Items.Add(defaultSub);
                cm.Items.Add(new Separator());
            }

            // ---- 打开文件所在位置（所有分类都有）----
            MenuItem openDir = new MenuItem();
            openDir.Header = "打开文件所在位置";
            openDir.Click += delegate { OpenContainingFolder(a); };
            cm.Items.Add(openDir);

            MenuItem copyPath = new MenuItem { Header = "复制路径" };
            copyPath.Click += delegate
            {
                string target = LaunchEntries.IsCustom(a)
                    ? a.LaunchExecutable
                    : (!string.IsNullOrEmpty(a.DefaultEntryPath) && File.Exists(a.DefaultEntryPath))
                        ? a.DefaultEntryPath
                        : a.Path;
                if (!string.IsNullOrEmpty(target) && target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    string resolved = ShortcutResolver.Resolve(target);
                    if (!string.IsNullOrEmpty(resolved)) target = resolved;
                }
                string err;
                if (ClipboardService.TrySetText(target ?? "", out err)) ShowToast("已复制路径");
                else ShowToast(err);
            };
            cm.Items.Add(copyPath);

            if (!AppPaths.IsShellPath(a.Path))
            {
                MenuItem runAdmin = new MenuItem { Header = "以管理员身份运行" };
                runAdmin.Click += delegate { LaunchAsAdmin(a); };
                cm.Items.Add(runAdmin);
            }
            MenuItem entries = new MenuItem { Header = "启动入口…", IsEnabled = !string.IsNullOrEmpty(LaunchEntries.Target(a)), ToolTip = "查看正式入口、核对汉化／第三方启动器；仅支持本地EXE，不设置默认或自启" };
            entries.Click += delegate { HandoffToWorkspace(delegate { LaunchEntryWindow.Open(baseDir, a, delegate { CatalogPreloader.Invalidate(); RefreshCatalogQuiet(); }, catalog.Apps); }); };
            cm.Items.Add(entries);
            if (IsInAllApps(a))
            {
                var software = new MenuItem { Header = "软件详情…" };
                software.Click += delegate { OpenSoftwareForTile(a); };
                cm.Items.Add(software);
            }
            MenuItem startup = new MenuItem { Header = "自启设置…", ToolTip = "添加登录自启、延迟或受支持的显示／后台策略；已有入口先核对。" };
            startup.Click += delegate { HandoffToWorkspace(delegate { StartupSetupWindow.Open(this, null, a); }); };
            cm.Items.Add(startup);

            // ---- 隐藏 / 取消隐藏 ----
            //
            // 「移到分类」和「恢复自动分类」已移除：分类标签只剩两个，
            // 手工归类没有意义了。数据层（category-overrides.json）保留，
            // 已有的覆盖记录仍然生效（Catalog 加载时照常应用），
            // 只是界面上不再提供修改入口。
            cm.Items.Add(new Separator());
            if (a.Hidden)
            {
                MenuItem show = new MenuItem();
                show.Header = "取消隐藏";
                show.Click += delegate { SetAppHidden(a, false); };
                cm.Items.Add(show);
            }
            else
            {
                MenuItem hide = new MenuItem();
                hide.Header = "从面板隐藏";
                hide.ToolTip = "不在普通页面或搜索中显示；从右下角已隐藏数量恢复";
                hide.Click += delegate { SetAppHidden(a, true); };
                cm.Items.Add(hide);
            }

            MenuItem role = new MenuItem { Header = "应用分类" };
            MenuItem active = new MenuItem { Header = "用户用的", IsCheckable = true,
                IsChecked = a.Role == AppRole.User };
            active.Click += delegate { SetClassification(a, AppRole.User); };
            MenuItem auxiliary = new MenuItem { Header = "低价值", IsCheckable = true,
                IsChecked = a.Role == AppRole.LowValue };
            auxiliary.Click += delegate { SetClassification(a, AppRole.LowValue); };
            MenuItem computer = new MenuItem { Header = "电脑用的（仅搜索显示）", IsCheckable = true,
                IsChecked = a.Role == AppRole.Computer };
            computer.Click += delegate { SetClassification(a, AppRole.Computer); };
            role.Items.Add(active);
            role.Items.Add(auxiliary);
            role.Items.Add(computer);
            cm.Items.Add(role);

            cm.Items.Add(new Separator());
            cm.Items.Add(MakeCommonPinMenuItem(a));
            switch (CommonMenuFor(showingCommon, a.Usage, IsCommonPinned(a)))
            {
                case CommonMenuAction.DismissRecent:
                    cm.Items.Add(new Separator());

                    MenuItem rm = new MenuItem();
                    rm.Header = "从常用移除";
                    rm.ToolTip = AppBrand.Text("保留启动次数；下次从四叶草启动后会重新出现");
                    rm.Click += delegate { DismissRecentCommon(a); };
                    cm.Items.Add(rm);
                    break;
            }

            // 分类只从上述统一子菜单修改，不重复提供低价值开关。

            // ---- 保留在桌面（「全部」「常用」都有，同一位置切换）----
            //
            // 总开关关闭时也显示 —— 先设置好，以后开启也生效。
            if (a != null && !string.IsNullOrEmpty(a.Path))
            {
                cm.Items.Add(new Separator());

                // 目标解析不出（UWP / 商店应用）→ 置灰
                string target = DesktopKeep.ResolveTarget(a.Path);
                bool resolvable = !string.IsNullOrEmpty(target);

                bool kept = resolvable && IsKeptOnDesktop(target);

                MenuItem keep = new MenuItem();
                keep.Header = kept ? "取消保留在桌面" : "保留在桌面";

                if (!resolvable)
                {
                    keep.IsEnabled = false;
                    keep.ToolTip = "无法识别目标";
                }
                else
                {
                    keep.ToolTip = kept
                        ? "移出保留名单，以后桌面上的这个快捷方式会被自动移除"
                        : "加入保留名单，桌面上的这个快捷方式不会被移除；桌面上没有就自动创建";
                    keep.Click += delegate { ToggleKeepOnDesktop(a, target, kept); };
                }

                cm.Items.Add(keep);
            }

            // ---- 显示在任务栏（钉到迷你任务栏）----
            //
            // 为什么放在磁贴菜单：面板改成顶部横条布局后，原来那个
            // "打开的窗口"任务列表不再显示，「显示在任务栏」失去了入口，
            // 迷你任务栏功能成了死功能。这里把它接到磁贴上。
            //
            // 三种状态：
            //   · 迷你任务栏开关关闭  → 置灰，提示去设置里开
            //   · 应用未运行          → 置灰，提示"应用未运行"
            //   · 应用运行中          → 可点，钉上去
            if (a != null && !string.IsNullOrEmpty(a.Path))
            {
                cm.Items.Add(new Separator());

                bool miniOn = settings != null && settings.EffectiveMiniTaskbar;
                List<TaskWindow> wins = null;
                if (miniOn) wins = TaskList.GetWindowsOfApp(a.Path, a.Name);

                MenuItem pin = new MenuItem();
                pin.Header = "显示在任务栏";

                if (!miniOn)
                {
                    pin.IsEnabled = false;
                    pin.ToolTip = Settings.SafeModeActive
                        ? "安全模式下迷你任务栏已停用"
                        : "迷你任务栏未启用。先到「设置…」→ 任务栏 → 勾选「迷你任务栏」";
                }
                else if (wins == null || wins.Count == 0)
                {
                    pin.IsEnabled = false;
                    pin.ToolTip = "应用未运行（先打开它，再钉到任务栏）";
                }
                else
                {
                    pin.ToolTip = wins.Count == 1
                        ? ("钉到迷你任务栏：" + wins[0].Title)
                        : ("钉 " + wins.Count + " 个窗口到迷你任务栏");

                    List<TaskWindow> captured = wins;
                    pin.Click += delegate
                    {
                        try
                        {
                            MiniTaskbarWindow bar = EnsureMiniBar();
                            if (bar == null) return;
                            foreach (TaskWindow w in captured) bar.Add(w.Hwnd);
                            Ui.Log("钉到迷你任务栏: " + a.Name + " (" + captured.Count + " 个窗口)");
                        }
                        catch (Exception ex) { Ui.LogError(ex, "钉到迷你任务栏"); }
                    };
                }

                cm.Items.Add(pin);
            }

            taskMenuOpen = true;
            activeTileMenu = cm;
            cm.Closed += delegate
            {
                taskMenuOpen = false;
                if (keyboard && tilePanel != null && tilePanel.IsVisible) tilePanel.Focus();

                // ContextMenu 在独立窗口中显示，打开/关闭会打断原磁贴的鼠标状态序列。
                // 显式按当前状态复原，避免菜单关掉后残留按下/悬停色块；键盘选中态
                // 优先，不能被鼠标状态抹掉。
                try
                {
                    if (sourceTile == null) return;
                    if (ReferenceEquals(sourceTile, selectedTile))
                        sourceTile.Background = Ui.AccentSoft;
                    else
                        sourceTile.Background = sourceTile.IsMouseOver
                            ? Ui.TileHover : Brushes.Transparent;
                }
                catch { }
            };
            cm.PlacementTarget = sourceTile;
            cm.Placement = keyboard ? PlacementMode.Bottom : PlacementMode.MousePoint;
            cm.IsOpen = true;
        }


        // MovableCategories() 已删除：它只服务「移动应用到其他分类」菜单，
        // 该菜单随分类系统下线一并移除。

        /// <summary>读某应用的覆盖分类；无覆盖返回 null。</summary>
        string GetOverride(string appPath)
        {
            try
            {
                return overrides == null ? null : overrides.Get(appPath);
            }
            catch { return null; }
        }


        /// <summary>
        /// 把应用移到指定分类（category 传 null 表示恢复自动分类）。
        /// 写入 category-overrides.json，然后重新加载目录并刷新界面。
        /// </summary>
        void MoveAppToCategory(AppItem a, string category)
        {
            try
            {
                if (a == null || string.IsNullOrEmpty(a.Path)) return;
                if (overrides == null) overrides = CategoryOverrides.Load(baseDir);

                bool changed;
                if (string.IsNullOrEmpty(category))
                {
                    changed = overrides.Remove(a.Path);
                    Ui.Log("恢复自动分类: " + a.Name);
                }
                else
                {
                    changed = overrides.Set(a.Path, category);
                    Ui.Log("移到分类: " + a.Name + " -> " + category);
                }

                if (!changed) return;

                // 重新加载目录（会重新应用覆盖表），保持当前选中分类
                ReloadCatalog();
                RebuildNav();
                RenderApps();
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "移到分类");
            }
        }


        /// <summary>
        /// 隐藏 / 取消隐藏一个应用。
        /// 写入 hidden-apps.json，标记内存中的条目，然后只移除受影响的磁贴。
        /// </summary>
        void SetAppHidden(AppItem a, bool hidden)
        {
            try
            {
                if (a == null || string.IsNullOrEmpty(a.Path)) return;
                if (hiddenApps == null) hiddenApps = HiddenApps.Load(baseDir);
                if (!hidden && (a.PanelSuppressed || a.AliasPaths.Exists(hiddenApps.IsHidden))) { RestoreHidden(a); return; }

                bool changed = hidden ? hiddenApps.Hide(a.Path)
                    : hiddenApps.ReasonOf(a.Path).RetainOnRestore
                        ? hiddenApps.ShowWithException(a.Path) : hiddenApps.Show(a.Path);
                if (!changed) return;

                // 就地改标记即可，不必全量重载目录：
                // Catalog.Load 也会重新读 hidden-apps.json，但那样会丢掉 usage 的本次更新。
                a.Hidden = hidden;
                Ui.Log((hidden ? "隐藏" : "取消隐藏") + "应用: " + a.Name);

                // 取消隐藏最后一个后，「隐藏的项目」分类会消失——
                // 若正停在那里，得先离开，否则界面停在空分类上。
                if (!hidden && current == HiddenCategory && catalog.HiddenItems().Count == 0)
                {
                    current = "";
                    SaveLastCategory();
                }

                RefreshHiddenDisplay();

                // 单个隐藏后弹轻提示（不抢焦点）
                if (hidden) ShowHiddenTip(a);
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "隐藏应用");
            }
        }


        /// <summary>
        /// 在资源管理器里打开该应用所在目录并选中它。
        /// 应用路径可能是 .exe（便携识别）或 .lnk（开始菜单），两种情况都要能定位。
        /// </summary>
        void OpenContainingFolder(AppItem a)
        {
            try
            {
                string path = a == null ? null : LaunchEntries.IsCustom(a) ? a.LaunchExecutable : a.Path;
                if (string.IsNullOrEmpty(path))
                {
                    MessageBox.Show("这个应用没有可定位的路径。", AppBrand.Text("四叶草面板"));
                    return;
                }

                string arg;
                string err;
                if (!TryBuildExplorerArgs(path, out arg, out err))
                {
                    MessageBox.Show(err, AppBrand.Text("四叶草面板"));
                    return;
                }

                Process.Start("explorer.exe", arg);
                Ui.Log("打开文件位置: " + path + "  参数: " + arg);
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "打开文件所在位置");
                try
                {
                    MessageBox.Show("无法打开文件位置：" + ex.Message, AppBrand.Text("四叶草面板"));
                }
                catch { }
            }
        }


        /// <summary>
        /// 根据应用路径生成 explorer.exe 的参数（纯逻辑，可单测）。
        ///
        /// 三种情况：
        ///   1. 是存在的文件（.exe / .lnk 解析后的目标）→ `/select,"目标"` 打开父目录并选中
        ///   2. 文件不存在但目录还在 → `"目录"` 直接打开目录
        ///   3. 都不行 → 返回 false，err 里是给用户看的提示
        ///
        /// .lnk 会先解析真实目标；解析失败就退回到 .lnk 自身所在目录。
        /// </summary>
        public static bool TryBuildExplorerArgs(string path, out string args, out string error)
        {
            args = null;
            error = null;

            if (string.IsNullOrEmpty(path))
            {
                error = "这个应用没有可定位的路径。";
                return false;
            }

            // ---- 商店应用：没有文件系统位置 ----
            //
            // shell:AppsFolder\<AUMID> 是 Shell 命名空间路径，不对应任何文件/目录。
            // 直接返回提示，避免 Path.GetDirectoryName 拼出非法参数、
            // 或者 explorer 打开一个奇怪的位置。
            if (AppPaths.IsShellPath(path))
            {
                error = "商店应用没有文件位置。\r\n\r\n"
                      + "它由 Microsoft Store 管理，安装文件在受保护的 WindowsApps 目录下。\r\n"
                      + "如需管理，请打开「设置 → 应用 → 已安装的应用」。";
                return false;
            }

            string target = path;
            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                string real = ResolveShortcutTarget(path);
                if (!string.IsNullOrEmpty(real) && File.Exists(real)) target = real;
            }

            // 情况 1：文件存在 → 打开父目录并选中它
            if (File.Exists(target))
            {
                args = "/select,\"" + target + "\"";
                return true;
            }

            // 情况 2：文件没了，但目录还在 → 直接打开目录
            string dir = Path.GetDirectoryName(target);
            if (string.IsNullOrEmpty(dir)) dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                args = "\"" + dir + "\"";
                return true;
            }

            // 情况 3：都找不到
            error = "找不到这个文件：\r\n" + target;
            return false;
        }


        /// <summary>解析 .lnk 的目标路径；无效或解析失败返回 null（不会返回空字符串）。</summary>
        public static string ResolveShortcutTarget(string lnk)
        {
            try
            {
                if (string.IsNullOrEmpty(lnk)) return null;
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return null;
                object shell = Activator.CreateInstance(shellType);
                object sc = shellType.InvokeMember("CreateShortcut",
                    System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                if (sc == null) return null;
                object tp = sc.GetType().InvokeMember("TargetPath",
                    System.Reflection.BindingFlags.GetProperty, null, sc, null);
                string s = tp as string;
                // WScript.Shell 对无效/不存在的快捷方式返回空字符串而不是 null，
                // 这里统一成 null，避免调用方误以为"解析成功但目标为空"。
                return string.IsNullOrEmpty(s) ? null : s;
            }
            catch
            {
                return null;
            }
        }
    }
}
