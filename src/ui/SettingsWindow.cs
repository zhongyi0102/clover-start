using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace Clover
{
    /// <summary>
    /// 「设置」单例非模态窗口：分类导航、缓存页面与设置搜索。
    ///
    /// ── 为什么需要它 ──
    ///
    /// 右键菜单之前有 4 个级联子菜单（主题 / 任务栏 / 设置 / 维护与诊断），
    /// 配置项和动作混在一起，找一个开关要点三层。现在菜单只留动作 + 最常用的
    /// 两个开关，其余全收进这里。
    ///
    /// ── 风格 ──
    ///
    /// 单列纯色设置行、左侧名称说明与右侧原生开关；诊断详情默认折叠。
    /// 深浅色跟随主题（所有颜色走 Ui.* 刷子），修改即时生效。
    ///
    /// ── 单例 ──
    ///
    /// 重复点击「设置…」只激活已有窗口，不重复创建。
    ///
    /// ── 即时生效 ──
    ///
    /// 所有开关改动立即写盘并生效，没有「确定 / 应用」按钮。
    /// </summary>
    partial class SettingsWindow
    {
        // ========== 单例 ==========

        static SettingsWindow instance;

        /// <summary>定位到哪个区块。</summary>
        public enum Section
        {
            General = 0,
            Taskbar = 1,
            DeskFiles = 2,
            Maintenance = 3,
        }

        Window dlg;
        readonly TriggerWindow owner;
        readonly Settings settings;
        readonly PanelWindow panel;
        readonly string baseDir;

        CheckBox chkFullscreen;
        CheckBox chkHover;
        CheckBox chkAutostart;
        TextBlock autostartStatus;
        StartupRefreshBinding startupRefresh;
        bool startupBusy, startupClosed, syncingStartup, startupWriting;
        readonly Func<Autostart.State> readStartup;
        readonly Func<bool, Task<Autostart.Result>> writeStartup;
        CheckBox chkHideTaskbar;
        CheckBox chkMiniTaskbar;

        TextBlock locationValue;
        TextBlock healthValue;
        TextBlock hotkeyValue;
        TextBlock deskRootValue;
        TextBlock deskOperationStatus;
        Button deskChangeButton, deskResetButton;
        TextBlock statusValue;
        TextBlock hoverHint;
        ScrollViewer scroll;
        SettingsNavigation navigation;
        Section pendingSection = Section.General;

        /// <summary>
        /// 每个区块的锚点元素。滚动定位靠它在滚动内容里的实际位置，
        /// 而不是写死像素偏移 —— 前面加一行说明就会全错位。
        /// </summary>
        readonly Dictionary<Section, FrameworkElement> sectionAnchors =
            new Dictionary<Section, FrameworkElement>();

        // ========== 打开 ==========

        /// <summary>
        /// 打开设置窗口（单例）。已打开时只激活并滚到指定区块。
        /// </summary>
        public static void Open(TriggerWindow owner, Settings settings, PanelWindow panel,
            string baseDir, Section section)
        {
            try
            {
                if (instance != null && instance.dlg != null && instance.dlg.IsVisible)
                {
                    // 已有窗口 → 激活 + 定位，不重复创建
                    instance.pendingSection = section;
                    AppWindows.RestoreAndActivate(instance.dlg);
                    instance.ScrollToSection(section);
                    instance.RefreshValues();
                    return;
                }

                instance = new SettingsWindow(owner, settings, panel, baseDir, section);
                SettingsWindow opened = instance;
                opened.dlg.Closed += delegate { if (instance == opened) instance = null; };
                AppWindows.ShowWorkspace("settings", opened.dlg);
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "打开设置窗口");
                instance = null;
            }
        }

        SettingsWindow(TriggerWindow owner, Settings settings, PanelWindow panel,
            string baseDir, Section section)
            : this(owner, settings, panel, baseDir, section, null, null) { }

        internal SettingsWindow(TriggerWindow owner, Settings settings, PanelWindow panel,
            string baseDir, Section section, Func<Autostart.State> readStartup, Func<bool, Task<Autostart.Result>> writeStartup)
        {
            this.owner = owner;
            this.settings = settings;
            this.panel = panel;
            this.baseDir = baseDir;
            this.pendingSection = section;
            this.readStartup = readStartup ?? delegate { return Autostart.Inspect(Autostart.ExecutablePath(baseDir)); };
            this.writeStartup = writeStartup ?? delegate(bool on) { return owner != null ? owner.SetAutostartPublicAsync(on)
                : StartupManager.RunSta(delegate { return on ? Autostart.Enable(Autostart.ExecutablePath(baseDir)) : Autostart.Disable(); }); };

            BuildUi();
        }

        // ========== 构建 ==========

        void BuildUi()
        {
            dlg = AppWindows.Create(AppWindowKind.Workspace);
            dlg.Title = AppBrand.Text("四叶草 · 设置");
            dlg.Width = 860;
            dlg.Height = 740;
            dlg.FontFamily = Ui.YaHei;
            dlg.UseLayoutRounding = true;
            dlg.WindowStartupLocation = owner != null
                ? WindowStartupLocation.CenterOwner
                : WindowStartupLocation.CenterScreen;
            dlg.Owner = owner;
            dlg.Background = Ui.Bg;
            dlg.ResizeMode = ResizeMode.CanResize;
            dlg.ShowInTaskbar = true;
            dlg.MinWidth = 420;
            dlg.MinHeight = 400;

            // 位置记忆：有记录就恢复（此时不要再 CenterOwner），没记录保持居中
            if (WindowPos.Attach(baseDir, WindowPos.Settings, dlg))
                dlg.WindowStartupLocation = WindowStartupLocation.Manual;
            ApplyWorkAreaLimits();
            dlg.LocationChanged += delegate { ApplyWorkAreaLimits(); };

            scroll = new ScrollViewer();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            scroll.Padding = new Thickness(Ui.S.Xl, Ui.S.Lg, Ui.S.Xl, Ui.S.Xl);
            scroll.Name = "SettingsScroll";
            scroll.Foreground = Ui.Sub;
            scroll.Template = SettingsScrollTemplate();

            StackPanel col = new StackPanel();
            col.Orientation = Orientation.Vertical;

            // ---------- 常规 ----------
            StackPanel generalHeader = SectionHeader("常规", null);
            generalHeader.Margin = new Thickness(0, 0, 0, Ui.S.Md);
            sectionAnchors[Section.General] = generalHeader;
            col.Children.Add(generalHeader);

            chkFullscreen = MakeCheck("全屏时隐藏悬浮按钮",
                "看视频、玩游戏时不遮挡全屏画面。",
                settings.FullscreenDetect,
                delegate(bool on)
                {
                    settings.FullscreenDetect = on;
                    settings.Save();
                    OverlayGate.Enabled = settings.EffectiveFullscreenDetect;
                    OverlayGate.Refresh();
                    Ui.Log("全屏检测 -> " + on);
                    UpdateHoverEnabled();
                });
            col.Children.Add(chkFullscreen);

            chkHover = MakeCheck("鼠标移到按钮位置时临时显示",
                " ",
                settings.HoverReveal,
                delegate(bool on)
                {
                    settings.HoverReveal = on;
                    settings.Save();
                    OverlayGate.HoverReveal = settings.EffectiveHoverReveal;
                    OverlayGate.Refresh();
                    Ui.Log("悬停唤出 -> " + on);
                },
                out hoverHint);
            // 缩进子选项，提示文字收在卡片内部，不再飘在卡片外面。
            chkHover.Margin = new Thickness(Ui.S.Xl, 2, 0, Ui.S.Sm);
            col.Children.Add(chkHover);

            // 开机自启 + 状态 + 启动项管理合为一张连体卡片。
            StackPanel autostartCard = new StackPanel();
            chkAutostart = MakeCheck("开机自启",
                "登录 Windows 后自动启动归位。",
                false,
                async delegate(bool on)
                {
                    if (!syncingStartup) await SetStartupAsync(on);
                },
                embedded: true);
            chkAutostart.IsEnabled = false;
            autostartCard.Children.Add(chkAutostart);
            autostartCard.Children.Add(MakeCardDivider());

            Grid autostartFooter = new Grid { Margin = new Thickness(Ui.S.Lg, Ui.S.Sm, Ui.S.Lg, Ui.S.Sm) };
            autostartFooter.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            autostartFooter.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            autostartStatus = Ui.T("正在读取 Windows 启动状态…", 12, Ui.Sub);
            autostartStatus.TextWrapping = TextWrapping.Wrap;
            autostartStatus.VerticalAlignment = VerticalAlignment.Center;
            autostartStatus.Margin = new Thickness(0, 0, Ui.S.Md, 0);
            Grid.SetColumn(autostartStatus, 0);
            autostartFooter.Children.Add(autostartStatus);
            startupRefresh = new StartupRefreshBinding(dlg, RefreshStartupAsync, delegate { return startupBusy; });
            dlg.Closed += delegate { startupClosed = true; startupRefresh.Dispose(); };
            dlg.Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e)
            { if (startupWriting) { e.Cancel = true; autostartStatus.Text = "正在修改并核对自启，请等待结果后关闭。"; } };

            Button startupManager = SmallButton("启动项管理…", delegate
            {
                StartupManagerWindow.Open(dlg, delegate { startupRefresh.Request(); });
            });
            startupManager.VerticalAlignment = VerticalAlignment.Center;
            startupManager.ToolTip = "管理当前账户与机器级自启项目；不是只管理归位自身。";
            Grid.SetColumn(startupManager, 1);
            autostartFooter.Children.Add(startupManager);
            autostartCard.Children.Add(autostartFooter);
            col.Children.Add(MakeCard(autostartCard, false));
            AddPanelOpeningSettings(col);

            // ---------- 任务栏 ----------
            StackPanel taskbarHeader = SectionHeader("任务栏", null);
            taskbarHeader.Margin = new Thickness(0, 0, 0, Ui.S.Md);
            sectionAnchors[Section.Taskbar] = taskbarHeader;
            col.Children.Add(taskbarHeader);

            chkMiniTaskbar = MakeCheck("迷你任务栏",
                "在面板左下角显示已加入任务栏的窗口。",
                settings.MiniTaskbar,
                delegate(bool on)
                {
                    settings.MiniTaskbar = on;
                    settings.Save();
                    if (panel != null) panel.ApplyMiniTaskbarSetting();
                    Ui.Log("迷你任务栏开关 -> " + on);
                });
            col.Children.Add(chkMiniTaskbar);

            string hideTaskbarTip = settings.EffectiveTaskbarHiding
                ? "由归位接管位置；关闭开关或退出即可恢复。"
                : (Settings.SafeModeActive
                    ? "安全模式下已禁用（避免程序异常时系统任务栏回不来）"
                    : "「允许隐藏系统任务栏」已关闭，当前不可用");
            chkHideTaskbar = MakeCheck("隐藏系统任务栏",
                hideTaskbarTip,
                settings.HideTaskbar,
                delegate(bool on) { SetHideTaskbar(on); });

            // 安全模式 / 功能被关时禁用
            if (!settings.EffectiveTaskbarHiding)
            {
                chkHideTaskbar.IsEnabled = false;
                chkHideTaskbar.ToolTip = hideTaskbarTip;
            }
            col.Children.Add(chkHideTaskbar);

            // ---------- 桌面收纳 ----------
            StackPanel deskHeader = SectionHeader("桌面收纳",
                "收纳内容保存在此目录，可更换存放位置。");
            deskHeader.Margin = new Thickness(0, 0, 0, Ui.S.Md);
            sectionAnchors[Section.DeskFiles] = deskHeader;
            col.Children.Add(deskHeader);

            StackPanel deskCard = new StackPanel();
            Grid deskRow = InfoRow("存放目录", out deskRootValue,
                delegate { CopyText(deskRootValue.Text); });
            deskRow.Margin = new Thickness(Ui.S.Lg, Ui.S.Md, Ui.S.Lg, Ui.S.Md);
            deskCard.Children.Add(deskRow);
            deskCard.Children.Add(MakeCardDivider());

            StackPanel deskActionsBox = new StackPanel { Margin = new Thickness(Ui.S.Lg, Ui.S.Md, Ui.S.Lg, Ui.S.Sm) };
            WrapPanel deskBtns = new WrapPanel();

            Button changeBtn = SmallButton("更改目录…", delegate { ChangeDeskRoot(); });
            deskChangeButton = changeBtn;
            changeBtn.Margin = new Thickness(0, 0, Ui.S.Sm, Ui.S.Xs);
            deskBtns.Children.Add(changeBtn);

            Button openBtn = SmallButton("打开目录", delegate { OpenDeskRoot(); });
            openBtn.Margin = new Thickness(0, 0, Ui.S.Sm, Ui.S.Xs);
            deskBtns.Children.Add(openBtn);

            Button resetBtn = SmallButton("恢复默认", delegate { ResetDeskRoot(); });
            deskResetButton = resetBtn;
            resetBtn.Background = Brushes.Transparent;
            resetBtn.BorderThickness = new Thickness(0);
            resetBtn.Margin = new Thickness(0, 0, 0, Ui.S.Xs);
            deskBtns.Children.Add(resetBtn);

            deskActionsBox.Children.Add(deskBtns);
            deskOperationStatus = Ui.T("", 12, Ui.Sub);
            deskOperationStatus.TextWrapping = TextWrapping.Wrap;
            deskOperationStatus.Margin = new Thickness(0, Ui.S.Xs, 0, 0);
            deskOperationStatus.Visibility = Visibility.Collapsed;
            deskActionsBox.Children.Add(deskOperationStatus);
            deskCard.Children.Add(deskActionsBox);
            deskCard.Children.Add(MakeCardDivider());

            Grid deskRulesRow = new Grid { Margin = new Thickness(Ui.S.Lg, Ui.S.Md, Ui.S.Lg, Ui.S.Md) };
            deskRulesRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            deskRulesRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            StackPanel deskRulesInfo = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, Ui.S.Md, 0) };
            deskRulesInfo.Children.Add(Ui.T("桌面规则与记录", 13, Ui.Fg, FontWeights.Medium));
            TextBlock deskRulesTip = Ui.T("管理自动保持桌面空、例外名单、移动记录与已移除快捷方式。", 12, Ui.Sub);
            deskRulesTip.TextWrapping = TextWrapping.Wrap;
            deskRulesTip.Margin = new Thickness(0, 2, 0, 0);
            deskRulesInfo.Children.Add(deskRulesTip);
            Grid.SetColumn(deskRulesInfo, 0);
            deskRulesRow.Children.Add(deskRulesInfo);

            Button deskRulesBtn = SmallButton("打开桌面设置…", delegate
            {
                if (panel != null) panel.ShowDesktopSettings();
                else new OrganizeDialog(dlg, baseDir, settings, null, null, null, OrganizeDialog.Tab.Desktop).Show();
            });
            deskRulesBtn.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(deskRulesBtn, 1);
            deskRulesRow.Children.Add(deskRulesBtn);
            deskCard.Children.Add(deskRulesRow);
            col.Children.Add(MakeCard(deskCard, false));

            // ---------- 维护 ----------
            StackPanel maintHeader = SectionHeader("维护与诊断", null);
            maintHeader.Margin = new Thickness(0, 0, 0, Ui.S.Md);
            sectionAnchors[Section.Maintenance] = maintHeader;
            col.Children.Add(maintHeader);
            AddBackupSettings(col);

            col.Children.Add(SectionHeader("运行状态与诊断", null, true));
            StackPanel diagCard = new StackPanel();
            statusValue = Ui.T("读取运行状态…", 13, Ui.Fg);
            statusValue.TextWrapping = TextWrapping.Wrap;
            statusValue.Margin = new Thickness(0, 0, 0, Ui.S.Sm);
            diagCard.Children.Add(statusValue);

            Expander details = new Expander();
            details.Name = "SettingsDiagnostics";
            details.Header = "诊断详情";
            details.Foreground = Ui.Fg;
            details.FontSize = 13;
            details.IsExpanded = false;
            details.Template = DiagnosticsTemplate();
            System.Windows.Automation.AutomationProperties.SetName(details, "诊断详情");
            StackPanel diagnosticRows = new StackPanel();
            diagnosticRows.Margin = new Thickness(Ui.S.Md, Ui.S.Sm, 0, 0);

            // 任务栏定位
            Grid locRow = InfoRow("任务栏定位", out locationValue,
                delegate { CopyText(locationValue.Text); });
            locationValue.TextWrapping = TextWrapping.Wrap;
            locationValue.TextTrimming = TextTrimming.None;
            diagnosticRows.Children.Add(locRow);

            Grid hotkeyRow = InfoRow("全局快捷键", out hotkeyValue,
                delegate { CopyText(hotkeyValue.Text); });
            hotkeyValue.TextWrapping = TextWrapping.Wrap;
            hotkeyValue.TextTrimming = TextTrimming.None;
            diagnosticRows.Children.Add(hotkeyRow);

            // 运行状态
            Grid healthRow = InfoRow("运行状态", out healthValue,
                delegate { CopyText(healthValue.Text); });
            healthValue.TextWrapping = TextWrapping.Wrap;
            healthValue.TextTrimming = TextTrimming.None;
            diagnosticRows.Children.Add(healthRow);
            details.Content = diagnosticRows;
            diagCard.Children.Add(details);

            // 复制全部
            Button copyAll = SmallButton("复制全部诊断信息", delegate { CopyAllDiagnostics(); });
            copyAll.HorizontalAlignment = HorizontalAlignment.Left;
            copyAll.Margin = new Thickness(0, Ui.S.Sm, 0, 0);
            diagCard.Children.Add(copyAll);
            col.Children.Add(MakeCard(diagCard));

            // 先说明后操作：危险操作按钮放在说明之后、页面最底部，滚到底总能看到。
            StackPanel rollbackCard = new StackPanel();
            TextBlock rollbackHint = Ui.T(
                "恢复系统任务栏，移除自启等系统改动。保留设置和应用清单，执行前需确认。",
                12, Ui.Sub);
            rollbackHint.TextWrapping = TextWrapping.Wrap;
            rollbackCard.Children.Add(rollbackHint);

            Button rollback = SmallButton("撤销系统改动", delegate { DoRollback(); });
            rollback.HorizontalAlignment = HorizontalAlignment.Left;
            rollback.Margin = new Thickness(0, Ui.S.Sm, 0, 0);
            rollbackCard.Children.Add(rollback);
            col.Children.Add(MakeCard(rollbackCard));

            navigation = new SettingsNavigation(dlg, col, sectionAnchors, scroll);

            // 共用成熟工作区标题栏，支持任务栏找回和系统窗口操作。
            Grid body = new Grid();
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.Children.Add(navigation.Root);
            Border footer = new Border { Background = Ui.Card, BorderBrush = Ui.Edge, BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(Ui.S.Xl, Ui.S.Sm, Ui.S.Xl, Ui.S.Sm) };
            footer.Child = Ui.T("修改即时生效", 12, Ui.Sub);
            Grid.SetRow(footer, 1);
            body.Children.Add(footer);
            DialogChrome.UseCloseOnlyTitleBar(dlg, body);

            // Esc 关闭
            AppWindows.Escape(dlg, delegate { return navigation.HandleEscape(); });

            dlg.Loaded += delegate
            {
                ApplyWorkAreaLimits();
                RefreshValues();
                UpdateHoverEnabled();
                ScrollToSection(pendingSection);
            };
        }

        // ========== 控件工厂 ==========

        /// <summary>区块标题 + 灰色小字说明。返回 StackPanel（标题在上、说明在下）。</summary>
        static StackPanel SectionHeader(string title, string sub, bool subSection = false)
        {
            StackPanel sp = new StackPanel();
            sp.Orientation = Orientation.Vertical;
            sp.Margin = subSection
                ? new Thickness(0, Ui.S.Lg, 0, Ui.S.Sm)
                : new Thickness(0, Ui.S.Xl, 0, Ui.S.Sm);

            TextBlock t = Ui.T(title, subSection ? 13.5 : 16, subSection ? Ui.Sub : Ui.Fg);
            t.FontWeight = FontWeights.SemiBold;
            sp.Children.Add(t);

            if (!string.IsNullOrEmpty(sub))
            {
                TextBlock d = Ui.T(sub, 12, Ui.Sub);
                d.TextWrapping = TextWrapping.Wrap;
                d.Margin = new Thickness(0, 2, 0, 0);
                sp.Children.Add(d);
            }

            return sp;
        }

        /// <summary>设置页统一卡片容器（Windows 11 设置风格）：轻底色 + 发丝边框 + 8px 圆角。</summary>
        static Border MakeCard(UIElement child, bool padded = true)
        {
            Border card = new Border();
            card.Background = Ui.Card;
            card.BorderBrush = Ui.Edge;
            card.BorderThickness = new Thickness(1);
            card.CornerRadius = new CornerRadius(Ui.R.Sm);
            if (padded) card.Padding = new Thickness(Ui.S.Lg, Ui.S.Md, Ui.S.Lg, Ui.S.Md);
            card.Margin = new Thickness(0, 0, 0, Ui.S.Sm);
            card.Child = child;
            return card;
        }

        static Border MakeCardDivider()
        {
            return new Border { Height = 1, Background = Ui.Edge, Margin = new Thickness(Ui.S.Lg, 0, Ui.S.Lg, 0) };
        }

        static CheckBox MakeCheck(string label, string tip, bool isChecked, Action<bool> onToggle, bool embedded = false)
        {
            TextBlock ignored;
            return MakeCheck(label, tip, isChecked, onToggle, out ignored, embedded);
        }

        static CheckBox MakeCheck(string label, string tip, bool isChecked, Action<bool> onToggle, out TextBlock hintBlock, bool embedded = false)
        {
            CheckBox c = new CheckBox();
            StackPanel text = new StackPanel();
            TextBlock title = Ui.T(label, 13, Ui.Fg);
            title.TextWrapping = TextWrapping.Wrap;
            text.Children.Add(title);
            hintBlock = null;
            if (!string.IsNullOrEmpty(tip))
            {
                TextBlock hint = Ui.T(tip, 12, Ui.Sub);
                hint.TextWrapping = TextWrapping.Wrap;
                hint.Margin = new Thickness(0, 2, 0, 0);
                text.Children.Add(hint);
                hintBlock = hint;
            }
            c.Content = text;
            c.IsChecked = isChecked;
            c.Foreground = Ui.Fg;
            c.FontFamily = Ui.YaHei;
            c.FontSize = 13;
            c.MinHeight = 52;
            c.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            c.Padding = new Thickness(Ui.S.Lg, Ui.S.Md, Ui.S.Lg, Ui.S.Md);
            c.Margin = embedded ? new Thickness(0) : new Thickness(0, 0, 0, Ui.S.Sm);
            c.Cursor = Cursors.Hand;
            c.Template = SettingToggleTemplate(embedded);
            System.Windows.Automation.AutomationProperties.SetName(c, label);
            System.Windows.Automation.AutomationProperties.SetHelpText(c, tip ?? "");
            if (!string.IsNullOrEmpty(tip) && !string.IsNullOrWhiteSpace(tip)) c.ToolTip = tip;
            c.Checked += delegate { try { if (onToggle != null) onToggle(true); } catch (Exception ex) { Ui.LogError(ex, "设置开关"); } };
            c.Unchecked += delegate { try { if (onToggle != null) onToggle(false); } catch (Exception ex) { Ui.LogError(ex, "设置开关"); } };
            return c;
        }

        Grid InfoRow(string label, out TextBlock valueText, Action onCopy)
        {
            Grid g = new Grid();
            g.Margin = new Thickness(0, Ui.S.Xs, 0, Ui.S.Sm);
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            TextBlock l = Ui.T(label, 12, Ui.Sub);
            l.Margin = new Thickness(0, 0, 0, Ui.S.Xs);
            l.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(l, 0);
            g.Children.Add(l);

            TextBlock v = Ui.T("—", 13, Ui.Fg);
            v.TextTrimming = TextTrimming.CharacterEllipsis;
            v.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(v, 1);
            g.Children.Add(v);
            valueText = v;

            Button copy = SmallButton("复制", onCopy);
            copy.Background = Brushes.Transparent;
            copy.BorderThickness = new Thickness(0);
            System.Windows.Automation.AutomationProperties.SetName(copy, "复制" + label);
            copy.Margin = new Thickness(Ui.S.Sm, 0, 0, 0);
            Grid.SetColumn(copy, 1);
            Grid.SetRow(copy, 1);
            g.Children.Add(copy);

            return g;
        }

        static Button SmallButton(string label, Action onClick)
        {
            Button b = new Button();
            b.Template = UiButtons.Template(Ui.R.Sm);
            b.Padding = new Thickness(Ui.S.Md, Ui.S.Xs, Ui.S.Md, Ui.S.Xs);
            b.MinHeight = 32;
            b.VerticalAlignment = VerticalAlignment.Center;
            b.Cursor = Cursors.Hand;
            b.Background = Ui.SearchBg;
            b.BorderBrush = Ui.Line;
            b.BorderThickness = new Thickness(1);
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            b.VerticalContentAlignment = VerticalAlignment.Center;

            TextBlock t = Ui.T(label, 12, Ui.Fg);
            t.VerticalAlignment = VerticalAlignment.Center;
            b.Content = t;
            System.Windows.Automation.AutomationProperties.SetName(b, label);

            b.Click += delegate
            {
                try { if (onClick != null) onClick(); }
                catch (Exception ex) { Ui.LogError(ex, "设置按钮"); }
            };
            return b;
        }

    }
}
