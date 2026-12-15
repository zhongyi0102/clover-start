using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Clover
{
    enum LaunchEntryOpenIntent { Automatic, Add, Companion, Information, Manage }
    sealed class LaunchEntryWindow
    {
        internal readonly Window Dialog;
        internal readonly ListBox Entries = new ListBox(), Candidates = new ListBox();
        internal readonly TextBox Name, Purpose, Target, Arguments, Directory;
        internal readonly TextBlock Status;
        internal readonly ListBox Reviews = new ListBox();
        readonly string baseDir;
        readonly AppItem owner;
        readonly Action changed;
        readonly Grid pages = new Grid();
        readonly StackPanel listPage = new StackPanel(), form = new StackPanel();
        readonly ScrollViewer formPage;
        readonly Button save;
        readonly Grid overview = new Grid();
        readonly ContentControl overviewInfo = new ContentControl(), editorInfo = new ContentControl();
        internal readonly Expander AppInfo = new Expander { Header = "应用信息（路径、来源与版本）", Foreground = Ui.Fg, Margin = new Thickness(0, Ui.S.Md, 0, 0) };
        readonly ScrollViewer infoPage;
        readonly ScrollViewer entryPage;
        readonly StackPanel candidateSection = new StackPanel();
        readonly ContentControl overviewCandidates = new ContentControl();
        internal readonly Expander ManualCandidates = new Expander { Header = "手动核对配套程序（含不明辅助程序）", Foreground = Ui.Fg,
            Margin = new Thickness(0, Ui.S.Md, 0, 0) };
        readonly WrapPanel listActions = new WrapPanel();
        readonly TextBlock entriesEmpty, candidatesEmpty;
        readonly AppItem sourceOwner;
        internal bool ShowingInfo { get { return AppInfo.IsExpanded; } }
        internal bool IsEditing { get { return pages.Children[1].Visibility == Visibility.Visible; } }
        internal bool Ready { get { return initialized && !busy; } }
        readonly LaunchEntryOpenIntent initialIntent;
        Task refreshTask;
        readonly TextBlock formTitle = Ui.T("添加启动方式", 16, Ui.Fg);
        readonly TextBlock candidateEvidence = Ui.T("", 12, Ui.Sub);
        readonly Button back, manage;
        bool initialized, returnToList = true;
        LaunchEntryOpenIntent? queuedIntent;
        static readonly Dictionary<string, LaunchEntryWindow> openedWindows = new Dictionary<string, LaunchEntryWindow>();
        LaunchEntries.Entry editing;
        bool busy, closed, dirty, leaveApproved, askingLeave;
        readonly List<Button> actions = new List<Button>();

        internal static void Open(string baseDir, AppItem app, Action changed, List<AppItem> allApps = null, LaunchEntryOpenIntent intent = LaunchEntryOpenIntent.Automatic)
        {
            string key = "launch-entries:" + LaunchEntries.Group(app);
            LaunchEntryWindow existing;
            if (openedWindows.TryGetValue(key, out existing))
            {
                AppWindows.ActivateWorkspace(key); existing.RequestOpen(intent); return;
            }
            var opened = new LaunchEntryWindow(baseDir, app, changed, allApps, intent);
            openedWindows[key] = opened; opened.Dialog.Closed += delegate { openedWindows.Remove(key); };
            AppWindows.ShowWorkspace(key, opened.Dialog);
        }
        internal static void OpenReviews(string baseDir, List<AppItem> apps, Action changed)
        {
            const string key = "launch-source-reviews";
            if (AppWindows.ActivateWorkspace(key)) return;
            var reviews = apps.Where(a => a != null && !string.IsNullOrEmpty(a.ReviewNotice)).ToList();
            Window window = AppWindows.Create(AppWindowKind.Workspace);
            window.Title = "归位 · 应用来源待核对"; window.Width = 680; window.Height = 550; window.MinWidth = 420; window.MinHeight = 360;
            window.Background = Ui.Bg; window.Foreground = Ui.Fg; window.FontFamily = Ui.YaHei;
            Grid root = new Grid { Margin = new Thickness(Ui.S.Lg) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var heading = new StackPanel(); heading.Children.Add(Ui.T("应用来源待核对", 18, Ui.Fg));
            var explanation = Ui.T("这是全部应用的汇总。选择应用后打开它自己的详情；不会自动修改设置。", 12, Ui.Sub);
            explanation.TextWrapping = TextWrapping.Wrap; heading.Children.Add(explanation); root.Children.Add(heading);
            var list = new ListBox { Background = Ui.SearchBg, Foreground = Ui.Fg, BorderBrush = Ui.Line, Margin = new Thickness(0, Ui.S.Md, 0, Ui.S.Sm) };
            list.ItemsSource = reviews.Select(a => LaunchEntries.Label(a)).ToArray();
            AutomationProperties.SetName(list, "选择待核对的应用"); Grid.SetRow(list, 1); root.Children.Add(list);
            var open = new Button { Content = Ui.T("查看所选应用…", 12, Ui.Fg), Background = Ui.SearchBg, BorderBrush = Ui.Line,
                BorderThickness = new Thickness(1), Padding = new Thickness(12, 8, 12, 8), HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = false };
            open.Template = UiButtons.Template(Ui.R.Sm); AutomationProperties.SetName(open, "查看所选应用");
            Action show = delegate { if (list.SelectedIndex >= 0) Open(baseDir, reviews[list.SelectedIndex], changed, apps, LaunchEntryOpenIntent.Information); };
            list.SelectionChanged += delegate { open.IsEnabled = list.SelectedIndex >= 0; }; open.Click += delegate { show(); };
            list.MouseDoubleClick += delegate { show(); }; list.KeyDown += delegate(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; show(); } };
            Grid.SetRow(open, 2); root.Children.Add(open); window.Content = root; AppWindows.ShowWorkspace(key, window);
            window.KeyDown += delegate(object sender, KeyEventArgs e) { if (!e.Handled && e.Key == Key.Escape) { e.Handled = true; window.Close(); } };
        }
        internal LaunchEntryWindow(string baseDir, AppItem owner, Action changed, List<AppItem> allApps = null, LaunchEntryOpenIntent intent = LaunchEntryOpenIntent.Automatic)
        {
            this.baseDir = baseDir; this.owner = owner; this.changed = changed; initialIntent = intent;
            var sources = PanelAppIdentity.RelatedSources(allApps, owner);
            sourceOwner = LaunchEntries.IsCustom(owner) ? sources.FirstOrDefault() ?? new AppItem { Name = owner.Name, Path = owner.EntryOwner } : owner;
            Dialog = AppWindows.Create(AppWindowKind.Workspace); Dialog.Title = "归位 · 启动入口";
            Dialog.Width = 660; Dialog.Height = 620; Dialog.MinWidth = 440; Dialog.MinHeight = 400;
            Dialog.Background = Ui.Bg; Dialog.Foreground = Ui.Fg; Dialog.FontFamily = Ui.YaHei;
            DockPanel root = new DockPanel { Margin = new Thickness(Ui.S.Lg) };
            StackPanel footer = new StackPanel(); DockPanel.SetDock(footer, Dock.Bottom);
            Status = Ui.T("面板入口独立使用，不替换原入口，不创建快捷方式或开机自启。", 12, Ui.Sub);
            Status.TextWrapping = TextWrapping.Wrap; footer.Children.Add(Status);
            root.Children.Add(footer);
            var header = new StackPanel { Margin = new Thickness(0, 0, 0, Ui.S.Md) }; DockPanel.SetDock(header, Dock.Top);
            var appTitle = Ui.T(LaunchEntries.Label(owner), 20, Ui.Fg); appTitle.TextWrapping = TextWrapping.Wrap; header.Children.Add(appTitle);
            var scope = Ui.T("只管理此应用的面板启动方式，不替换原入口或修改系统自启。", 12, Ui.Sub); scope.TextWrapping = TextWrapping.Wrap;
            header.Children.Add(scope); root.Children.Add(header); root.Children.Add(pages); Dialog.Content = root;
            var information = new StackPanel();
            var link = !LaunchEntries.IsCustom(sourceOwner) && sourceOwner.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ShortcutResolver.Read(sourceOwner.Path) : null;
            string originalPath = LaunchEntries.IsCustom(sourceOwner) ? owner.EntryOwner : sourceOwner.Path;
            string originalTarget = LaunchEntries.IsCustom(sourceOwner) ? owner.EntryOwner : LaunchEntries.Target(sourceOwner);
            information.Children.Add(Ui.T("原有启动方式", 16, Ui.Fg));
            TextBox original = ReadOnlyDetails("入口：" + originalPath + "\n程序：" + originalTarget
                + (link == null ? "" : "\n启动参数：" + (string.IsNullOrEmpty(link.Arguments) ? "无" : link.Arguments)
                    + "\n起始文件夹：" + (string.IsNullOrEmpty(link.WorkingDirectory) ? "由系统决定" : link.WorkingDirectory)
                    + "\n窗口显示：" + WindowStyleLabel(link.WindowStyle) + "\n管理员权限：" + (link.RunAs ? "启动时请求" : "不请求"))
                + "\n点原磁贴仍按以上方式启动；这里只读展示。");
            original.Tag = "entry-original-details"; information.Children.Add(original);
            var aliases = sources.SelectMany(a => a.AliasPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (aliases.Count > 0)
            {
                information.Children.Add(Ui.T("已合并的扫描来源", 16, Ui.Fg));
                information.Children.Add(ReadOnlyDetails(string.Join("\n", aliases)));
            }
            var reviews = sources.Where(a => !string.IsNullOrEmpty(a.ReviewNotice)).ToList();
            if (reviews.Count > 0)
            {
                information.Children.Add(Ui.T("此应用的来源设置待核对", 16, Ui.Fg));
                var reviewList = Reviews; reviewList.MinHeight = 36; reviewList.MaxHeight = 90; reviewList.Background = Ui.SearchBg; reviewList.Foreground = Ui.Fg;
                AutomationProperties.SetName(reviewList, "当前应用的来源设置待核对");
                // AppItem.Name is a field, so use explicit readable rows.
                reviewList.ItemsSource = reviews.Select(a => a.Name).ToArray();
                var detail = ReadOnlyDetails(""); detail.Tag = "entry-review-details";
                reviewList.SelectionChanged += delegate { if (reviewList.SelectedIndex >= 0) detail.Text = reviews[reviewList.SelectedIndex].ReviewNotice; };
                information.Children.Add(reviewList); information.Children.Add(detail); reviewList.SelectedIndex = 0;
            }
            var versions = PanelAppIdentity.Alternatives(allApps, sourceOwner);
            if (versions.Select(LaunchEntries.Group).Distinct().Count() > 1)
            {
                information.Children.Add(Ui.T("此应用的其他版本／位置", 16, Ui.Fg));
                var versionList = new ListBox { ItemsSource = versions.Select(a => LaunchEntries.Label(a) + "\n" + LaunchEntries.Target(a)).ToArray(),
                    MinHeight = 70, MaxHeight = 110, Background = Ui.SearchBg, Foreground = Ui.Fg, SelectedIndex = versions.IndexOf(sourceOwner) };
                AutomationProperties.SetName(versionList, "选择保留在面板的版本"); information.Children.Add(versionList);
                information.Children.Add(ActionButton("仅在面板保留所选版本…", async delegate
                {
                    if (versionList.SelectedIndex < 0) return;
                    var selected = versions[versionList.SelectedIndex];
                    if (!await AppDialogs.ConfirmAsync(Dialog, "选择面板显示版本", "只在归位面板保留：\n" + LaunchEntries.Label(selected) + "\n" + LaunchEntries.Target(selected)
                        + "\n其他列出的版本仅收起；不删除程序、不改默认、自启或已确认的汉化入口。可用“恢复这些版本显示”撤销。", "保留所选版本")) return;
                    Busy(true);
                    try { await StartupManager.RunSta(delegate { PanelAppIdentity.KeepOnly(baseDir, versions, selected); return true; }); if (changed != null) changed(); Status.Text = "面板显示版本已保存，程序文件未修改。"; }
                    catch (Exception ex) { Status.Text = "版本选择未保存：" + ex.Message; }
                    finally { Busy(false); }
                }));
                information.Children.Add(ActionButton("恢复这些版本显示", async delegate
                {
                    Busy(true);
                    try { await StartupManager.RunSta(delegate { PanelAppIdentity.ShowAll(baseDir, versions); return true; }); if (changed != null) changed(); Status.Text = "已恢复版本显示选择；原有人工隐藏设置仍保留。"; }
                    catch (Exception ex) { Status.Text = "恢复未完成：" + ex.Message; }
                    finally { Busy(false); }
                }));
            }
            listPage.Children.Add(Ui.T("已添加的启动方式", 16, Ui.Fg));
            entriesEmpty = Ui.T("尚未添加其他启动方式。原应用仍可从面板正常启动。", 12, Ui.Sub); entriesEmpty.TextWrapping = TextWrapping.Wrap;
            listPage.Children.Add(entriesEmpty); Entries.DisplayMemberPath = ""; Entries.MinHeight = 40; Entries.MaxHeight = 160;
            AutomationProperties.SetName(Entries, "当前应用已添加的启动方式");
            Entries.Background = Ui.SearchBg; Entries.Foreground = Ui.Fg; listPage.Children.Add(Entries);
            listActions.Children.Add(ActionButton("编辑所选", delegate { if (Entries.SelectedItem is LaunchEntries.Entry) Edit((LaunchEntries.Entry)Entries.SelectedItem); }));
            listActions.Children.Add(ActionButton("移除面板入口", async delegate { await RemoveAsync(); }));
            listPage.Children.Add(listActions);
            candidateSection.Margin = new Thickness(0, Ui.S.Lg, 0, 0);
            candidateSection.Children.Add(Ui.T("可能的配套程序 · 尚未确认", 16, Ui.Fg));
            var candidateHelp = Ui.T("仅凭同目录和文件名发现，不代表汉化可用或安全。选择核对只填写表单，不运行程序。", 12, Ui.Sub);
            candidateHelp.TextWrapping = TextWrapping.Wrap; candidateSection.Children.Add(candidateHelp);
            candidatesEmpty = Ui.T("没有发现配套候选。你仍可通过“添加启动方式…”自己选择程序。", 12, Ui.Sub); candidatesEmpty.TextWrapping = TextWrapping.Wrap;
            candidateSection.Children.Add(candidatesEmpty);
            Candidates.MinHeight = 40; Candidates.MaxHeight = 130; Candidates.Background = Ui.SearchBg; Candidates.Foreground = Ui.Fg;
            AutomationProperties.SetName(Candidates, "当前应用的配套程序候选"); candidateSection.Children.Add(Candidates);
            candidateSection.Children.Add(ActionButton("核对所选候选…", async delegate
            {
                var candidate = Candidates.SelectedItem as LaunchEntries.Candidate;
                if (candidate == null) return;
                if (dirty && !await ConfirmLeaveAsync()) return;
                EditCandidate(candidate, IsEditing ? returnToList : true);
            })); overviewCandidates.Content = candidateSection; listPage.Children.Add(overviewCandidates);
            infoPage = new ScrollViewer { Content = information, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, Ui.S.Md, Ui.S.Sm, 0) };
            infoPage.MaxHeight = 270; AppInfo.Content = infoPage; overviewInfo.Content = AppInfo; listPage.Children.Add(overviewInfo);
            entryPage = new ScrollViewer { Content = listPage, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = infoPage.Padding };
            overview.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); overview.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            overview.Children.Add(entryPage);
            WrapPanel toolbar = new WrapPanel(); toolbar.Children.Add(ActionButton("添加启动方式…", delegate { Edit(null); })); toolbar.Children.Add(ActionButton("刷新核对", async delegate { await RefreshAsync(); }));
            Grid.SetRow(toolbar, 1); overview.Children.Add(toolbar); pages.Children.Add(overview);
            Entries.SelectionChanged += delegate { UpdateSelectionActions(); }; Candidates.SelectionChanged += delegate { UpdateSelectionActions(); };
            formTitle.Margin = new Thickness(0, 0, 0, Ui.S.Sm);
            form.Children.Add(formTitle);
            candidateEvidence.TextWrapping = TextWrapping.Wrap; candidateEvidence.Margin = new Thickness(0, 0, 0, Ui.S.Md);
            candidateEvidence.Visibility = Visibility.Collapsed; form.Children.Add(candidateEvidence);

            // 显示名称 + 用途标识并排两列，节省纵向空间
            Grid identityRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            identityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            identityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            identityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            StackPanel nameCol = new StackPanel();
            Name = MakeField(nameCol, "显示名称", owner.Name, "面板上显示的名称");
            identityRow.Children.Add(nameCol);
            StackPanel purposeCol = new StackPanel();
            Purpose = MakeField(purposeCol, "用途标识", "自定义启动", "如汉化启动、工作配置");
            Grid.SetColumn(purposeCol, 2);
            identityRow.Children.Add(purposeCol);
            form.Children.Add(identityRow);

            // 程序路径：输入框与「选择程序…」「用原程序」按钮同行，支持拖放 .exe / .lnk
            DockPanel targetHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            TextBlock dropHint = Ui.T("支持直接拖入 .exe 或快捷方式", 11, Ui.Sub);
            dropHint.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(dropHint, Dock.Right);
            targetHeader.Children.Add(dropHint);
            targetHeader.Children.Add(Ui.T("程序路径", 12.5, Ui.Fg));
            form.Children.Add(targetHeader);

            DockPanel targetRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            string ownerTarget = LaunchEntries.ApplicationTarget(sourceOwner);
            Button browseBtn = ActionButton("选择程序…", delegate
            {
                var picker = new Microsoft.Win32.OpenFileDialog { Filter = "本地应用 (*.exe)|*.exe", CheckFileExists = true };
                if (picker.ShowDialog(Dialog) == true) { Target.Text = picker.FileName; Directory.Text = Path.GetDirectoryName(picker.FileName); }
            });
            browseBtn.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(browseBtn, Dock.Right);
            targetRow.Children.Add(browseBtn);
            if (!string.IsNullOrEmpty(ownerTarget) && File.Exists(ownerTarget))
            {
                Button useOrigin = ActionButton("用原程序", delegate
                {
                    Target.Text = ownerTarget;
                    Directory.Text = Path.GetDirectoryName(ownerTarget);
                });
                useOrigin.Margin = new Thickness(6, 0, 0, 0);
                useOrigin.ToolTip = "填入原应用路径：" + ownerTarget;
                DockPanel.SetDock(useOrigin, Dock.Right);
                targetRow.Children.Add(useOrigin);
            }
            Target = MakeTextBox("", "本地 EXE 路径（参数单独填写）", "本地 EXE（参数单独填写）");
            targetRow.Children.Add(Target);
            form.Children.Add(targetRow);

            Arguments = Field("启动参数", "", "可选，按工具说明填写（不自动猜测）");
            Directory = Field("起始位置", "", "默认使用程序所在目录");
            form.Children.Add(ManualCandidates);
            form.Children.Add(editorInfo);

            // 底部固定操作栏：加顶部分隔线，主操作使用强调色突出
            WrapPanel editActions = new WrapPanel();
            save = ActionButton("保存面板入口", async delegate { await SaveAsync(); });
            save.Background = Ui.Accent; save.BorderBrush = Ui.Accent;
            save.Content = Ui.T("保存面板入口", 12, System.Windows.Media.Brushes.White, FontWeights.SemiBold);
            editActions.Children.Add(save);
            back = ActionButton("取消", async delegate { await BackAsync(); }); editActions.Children.Add(back);
            manage = ActionButton("管理已添加的启动方式…", async delegate { await ShowManagementAsync(); }); editActions.Children.Add(manage);
            editActions.Children.Add(ActionButton("测试启动…", async delegate { await TestLaunchAsync(); }));

            Border footerBar = new Border
            {
                BorderBrush = Ui.Line,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(0, 8, 0, 0),
                Margin = new Thickness(0, 6, 0, 0),
                Child = editActions
            };

            // Footer actions remain reachable even when a small display scrolls the form.
            DockPanel editor = new DockPanel { AllowDrop = true };
            editor.DragEnter += OnFormDragOver;
            editor.DragOver += OnFormDragOver;
            editor.Drop += OnFormDrop;
            DockPanel.SetDock(footerBar, Dock.Bottom); editor.Children.Add(footerBar);
            formPage = new ScrollViewer
            {
                Content = form,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Padding = new Thickness(0, 2, 14, 8)
            };
            editor.Children.Add(formPage);
            editor.Visibility = Visibility.Collapsed; pages.Children.Add(editor);
            foreach (TextBox field in new[] { Name, Purpose, Target, Arguments, Directory }) field.TextChanged += delegate { dirty = true; };
            Dialog.Closing += async delegate(object sender, System.ComponentModel.CancelEventArgs e)
            {
                if (busy || askingLeave || AppDialogs.Busy(Dialog)) { e.Cancel = true; Status.Text = "正在核对和保存或确认，请等待安全收尾。"; return; }
                if (dirty && !leaveApproved)
                { e.Cancel = true; if (await ConfirmLeaveAsync()) { leaveApproved = true; Dialog.Close(); } }
            };
            Dialog.Closed += delegate { closed = true; };
            Dialog.KeyDown += async delegate(object sender, KeyEventArgs e)
            {
                if (e.Handled || AppDialogs.Busy(Dialog)) return;
                if (e.Key == Key.Escape) { e.Handled = true; if (pages.Children[1].Visibility == Visibility.Visible) await BackAsync(); else Dialog.Close(); }
                else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && pages.Children[1].Visibility == Visibility.Visible)
                { e.Handled = true; await SaveAsync(); }
            };
            pages.Visibility = Visibility.Collapsed; Status.Text = "正在核对当前应用的入口…";
            Dialog.Loaded += async delegate
            {
                await RefreshAsync(); if (closed) return;
                initialized = true; pages.Visibility = Visibility.Visible;
                if (Entries.ItemsSource != null) ApplyIntent(queuedIntent ?? initialIntent);
            };
        }
        internal void ShowSection(bool information)
        {
            AppInfo.IsExpanded = information;
        }
        internal async void RequestOpen(LaunchEntryOpenIntent intent)
        {
            if (closed || AppDialogs.Busy(Dialog) || askingLeave) return;
            if (!initialized) { queuedIntent = intent; return; }
            if (busy) return;
            // Re-entering the same action preserves a live draft; no implicit reset.
            if (IsEditing && (intent == LaunchEntryOpenIntent.Automatic || intent == LaunchEntryOpenIntent.Companion || intent == LaunchEntryOpenIntent.Add)) return;
            if (dirty && !await ConfirmLeaveAsync()) return;
            ApplyIntent(intent);
        }
        void ApplyIntent(LaunchEntryOpenIntent intent)
        {
            if (intent == LaunchEntryOpenIntent.Information || intent == LaunchEntryOpenIntent.Manage)
            { ShowManagement(); ShowSection(intent == LaunchEntryOpenIntent.Information); return; }
            var candidates = Candidates.Items.Cast<LaunchEntries.Candidate>().Where(c => c.SuggestOnTile).ToList();
            if (intent == LaunchEntryOpenIntent.Companion)
            {
                if (candidates.Count == 1) { EditCandidate(candidates[0], false); return; }
                if (candidates.Count > 1) { ShowManagement(); Candidates.SelectedItem = null; return; }
                Edit(null, false); return;
            }
            if (intent == LaunchEntryOpenIntent.Add) { Edit(null, false); return; }
            if (Entries.Items.Count > 1) { ShowManagement(); return; }
            if (Entries.Items.Count == 1) { Edit((LaunchEntries.Entry)Entries.Items[0], false); return; }
            if (candidates.Count == 1) { EditCandidate(candidates[0], false); return; }
            Edit(null, false);
        }
        void ShowManagement()
        {
            editorInfo.Content = null; overviewInfo.Content = AppInfo;
            ManualCandidates.Content = null; overviewCandidates.Content = candidateSection;
            pages.Children[1].Visibility = Visibility.Collapsed; pages.Children[0].Visibility = Visibility.Visible;
            dirty = false; returnToList = true; Entries.Focus();
        }
        internal async Task ShowManagementAsync()
        {
            if (busy || !await ConfirmLeaveAsync()) return;
            ShowManagement();
        }
        internal void EditCandidate(LaunchEntries.Candidate candidate, bool returnToManagement = false)
        {
            if (candidate == null || busy) return;
            Edit(null, returnToManagement); Target.Text = candidate.Executable; Directory.Text = Path.GetDirectoryName(candidate.Executable);
            candidateEvidence.Text = candidate.Evidence; candidateEvidence.Visibility = Visibility.Visible;
            // A discovered file is a prefill, not user confirmation or unsaved input yet.
            dirty = false; Status.Text = "候选尚未确认。请核对用途和参数；保存不运行程序。";
        }
        static string WindowStyleLabel(int style) { return style == 1 ? "正常窗口" : style == 3 ? "最大化" : style == 7 ? "请求最小化" : "由原入口指定（" + style + "）"; }
        static TextBox ReadOnlyDetails(string text)
        {
            var detail = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
                Background = Ui.Bg, Foreground = Ui.Sub, Margin = new Thickness(0, Ui.S.Sm, 0, Ui.S.Lg) };
            AutomationProperties.SetName(detail, "可选择复制的应用信息"); return detail;
        }
        void UpdateSelectionActions()
        {
            foreach (Button button in actions)
            {
                string name = AutomationProperties.GetName(button);
                if (name == "编辑所选" || name == "移除面板入口") button.IsEnabled = !busy && Entries.SelectedItem is LaunchEntries.Entry;
                if (name == "核对所选候选…") button.IsEnabled = !busy && Candidates.SelectedItem is LaunchEntries.Candidate;
            }
        }
        void OnFormDragOver(object sender, DragEventArgs e)
        {
            if (busy || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;
            string ext = Path.GetExtension(files[0] ?? "").ToLowerInvariant();
            if (ext == ".exe" || ext == ".lnk") { e.Effects = DragDropEffects.Copy; e.Handled = true; }
        }
        void OnFormDrop(object sender, DragEventArgs e)
        {
            if (busy || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;
            string dropped = files[0];
            if (string.IsNullOrWhiteSpace(dropped) || !File.Exists(dropped)) return;
            string ext = Path.GetExtension(dropped).ToLowerInvariant();
            if (ext == ".exe")
            {
                Target.Text = dropped;
                Directory.Text = Path.GetDirectoryName(dropped);
                Status.Text = "已填入拖入的程序路径；请核对用途和参数，保存不运行。";
                e.Handled = true;
            }
            else if (ext == ".lnk")
            {
                string resolved = ShortcutResolver.Resolve(dropped);
                if (!string.IsNullOrEmpty(resolved) && resolved.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    Target.Text = resolved;
                    Directory.Text = Path.GetDirectoryName(resolved);
                    Status.Text = "已从快捷方式解析目标程序；请核对参数后保存。";
                    e.Handled = true;
                }
            }
        }
        static TextBox MakeTextBox(string value, string placeholder, string accessibleName)
        {
            Wpf.Ui.Controls.TextBox field = new Wpf.Ui.Controls.TextBox
            {
                Text = value,
                PlaceholderText = placeholder,
                MinHeight = 32,
                Background = Ui.SearchBg,
                Foreground = Ui.Fg,
                CaretBrush = Ui.Fg,
                BorderBrush = Ui.Line
            };
            AutomationProperties.SetName(field, accessibleName);
            return field;
        }
        static TextBox MakeField(Panel host, string label, string value, string placeholder)
        {
            host.Children.Add(Ui.T(label, 12.5, Ui.Fg));
            TextBox field = MakeTextBox(value, placeholder, label);
            field.Margin = new Thickness(0, 4, 0, 0);
            host.Children.Add(field);
            return field;
        }
        TextBox Field(string label, string value, string placeholder = "")
        {
            form.Children.Add(Ui.T(label, 12.5, Ui.Fg));
            TextBox field = MakeTextBox(value, placeholder, label);
            field.Margin = new Thickness(0, 4, 0, 10);
            form.Children.Add(field);
            return field;
        }
        Button ActionButton(string label, Action action)
        {
            Button button = new Button { Content = Ui.T(label, 12, Ui.Fg), Margin = new Thickness(0, 4, 8, 4), Padding = new Thickness(12, 6, 12, 6), Cursor = Cursors.Hand };
            button.Template = UiButtons.Template(Ui.R.Sm); button.Background = Ui.SearchBg; button.BorderBrush = Ui.Line; button.BorderThickness = new Thickness(1);
            AutomationProperties.SetName(button, label); button.Click += delegate { if (!busy) action(); }; actions.Add(button); return button;
        }
        void Busy(bool value)
        {
            busy = value; foreach (Button button in actions) button.IsEnabled = !value;
            foreach (TextBox field in new[] { Name, Purpose, Target, Arguments, Directory }) field.IsReadOnly = value;
            UpdateSelectionActions();
        }
        internal bool IsBusy { get { return busy; } }
        internal bool Dirty { get { return dirty; } }
        internal Task RefreshAsync()
        {
            if (refreshTask != null && !refreshTask.IsCompleted) return refreshTask;
            if (busy || closed) return Task.FromResult(false);
            refreshTask = RefreshCoreAsync();
            return refreshTask;
        }
        async Task RefreshCoreAsync()
        {
            Busy(true);
            string selectedEntry = (Entries.SelectedItem as LaunchEntries.Entry) == null ? null : ((LaunchEntries.Entry)Entries.SelectedItem).Id;
            string selectedCandidate = (Candidates.SelectedItem as LaunchEntries.Candidate) == null ? null : ((LaunchEntries.Candidate)Candidates.SelectedItem).Executable;
            try
            {
                var entries = await StartupManager.RunSta(delegate { return LaunchEntries.Load(baseDir).Where(e => LaunchEntries.IsOwner(sourceOwner, e.Owner)).ToList(); });
                var candidates = await StartupManager.RunSta(delegate { return LaunchEntries.Discover(sourceOwner); });
                if (closed) return;
                Entries.ItemsSource = entries; Candidates.ItemsSource = candidates;
                Entries.SelectedItem = entries.FirstOrDefault(e => e.Id == selectedEntry);
                Candidates.SelectedItem = candidates.FirstOrDefault(c => c.Executable == selectedCandidate);
                Entries.Visibility = entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                listActions.Visibility = entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                entriesEmpty.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                Candidates.Visibility = candidates.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                candidatesEmpty.Visibility = candidates.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                manage.Visibility = entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                Status.Text = "此应用：已添加 " + entries.Count + " 种启动方式，" + candidates.Count + " 个候选待核对。保存不运行程序。";
            }
            catch (Exception ex) { if (!closed) Status.Text = "核对未完成：" + ex.Message; }
            finally { refreshTask = null; Busy(false); }
        }
        internal void Edit(LaunchEntries.Entry entry, bool returnToManagement = true)
        {
            if (busy) return;
            if (entry != null && !LaunchEntries.IsOwner(sourceOwner, entry.Owner))
            { Status.Text = "该入口属于其他应用，不能在当前应用中编辑。"; return; }
            editing = entry; returnToList = returnToManagement;
            overviewInfo.Content = null; editorInfo.Content = AppInfo; AppInfo.IsExpanded = false;
            overviewCandidates.Content = null; ManualCandidates.Content = candidateSection; ManualCandidates.IsExpanded = false;
            candidateEvidence.Visibility = Visibility.Collapsed;
            formTitle.Text = entry == null ? "添加启动方式" : "编辑启动方式";
            back.Content = Ui.T(returnToList ? "返回入口列表" : "取消", 12, Ui.Fg);
            AutomationProperties.SetName(back, returnToList ? "返回入口列表" : "取消添加或编辑");
            Name.Text = entry == null ? owner.Name : entry.Name; Purpose.Text = entry == null ? "自定义启动" : entry.Purpose;
            Target.Text = entry == null ? "" : entry.Executable; Arguments.Text = entry == null ? "" : entry.Arguments;
            Directory.Text = entry == null ? "" : entry.Directory;
            pages.Children[0].Visibility = Visibility.Collapsed; pages.Children[1].Visibility = Visibility.Visible;
            dirty = false; Name.Focus(); Status.Text = "填写并保存只添加面板入口，不运行、不替换原入口、不设为默认。";
        }
        LaunchEntries.Entry Definition()
        {
            return new LaunchEntries.Entry { Id = editing == null ? Guid.NewGuid().ToString("N") : editing.Id,
                Owner = editing == null ? LaunchEntries.Group(owner) : editing.Owner, OwnerName = owner.Name, Name = Name.Text.Trim(), Purpose = Purpose.Text.Trim(),
                Executable = Target.Text, Arguments = Arguments.Text, Directory = Directory.Text };
        }
        async Task TestLaunchAsync()
        {
            if (busy || closed || AppDialogs.Busy(Dialog)) return;
            var definition = Definition();
            if (!await AppDialogs.ConfirmAsync(Dialog, "测试独立入口", "这次会立即运行指定EXE，不保存面板入口、不设默认、不改自启。\n" + definition.Executable + "\n参数：" + definition.Arguments + "\n起始位置：" + definition.Directory, "立即测试启动")) return;
            Busy(true);
            try
            {
                using (var prepared = await StartupManager.RunSta(delegate
                {
                    string target = Path.GetFullPath(definition.Executable.Trim().Trim('"'));
                    return LaunchEntries.Prepare(new AppItem { LaunchExecutable = target, LaunchArguments = definition.Arguments,
                        LaunchDirectory = string.IsNullOrWhiteSpace(definition.Directory) ? Path.GetDirectoryName(target) : Path.GetFullPath(definition.Directory.Trim().Trim('"')),
                        EntryFingerprint = LaunchEntries.Fingerprint(target) });
                }))
                { if (closed) return; Process.Start(prepared.Info); }
                Status.Text = "测试启动请求已发送；是否汉化成功和版本兼容需自行核对，输入尚未保存。";
            }
            catch (Exception ex) { Status.Text = "测试未启动：" + ex.Message; }
            finally { Busy(false); }
        }
        internal async Task SaveAsync()
        {
            if (busy || closed || AppDialogs.Busy(Dialog)) return;
            var definition = Definition();
            string revision = editing == null ? null : editing.Revision; Busy(true); Status.Text = "正在后台核对文件并保存…";
            try
            {
                await StartupManager.RunSta(delegate { return LaunchEntries.Save(baseDir, definition, revision); });
                if (closed) return;
                dirty = false; if (changed != null) { try { changed(); } catch (Exception ex) { Log.Warn("入口已保存，面板刷新失败：" + ex.Message); } }
                Busy(false); await RefreshAsync();
                if (Entries.Items.Count > 1 || returnToList) ShowManagement();
                else if (Entries.Items.Count == 1) Edit((LaunchEntries.Entry)Entries.Items[0], false);
                Status.Text = "面板入口已保存；未运行程序或改动自启。";
            }
            catch (LaunchEntries.DuplicateEntryException ex)
            {
                Busy(false);
                if (LaunchEntries.IsOwner(sourceOwner, ex.Existing.Owner)) { Edit(ex.Existing, returnToList); Status.Text = ex.Message; }
                else Status.Text = "此启动方式已在其他应用下添加，未重复保存。请从对应应用打开；当前输入已保留。";
            }
            catch (Exception ex) { Status.Text = "未保存：" + ex.Message; Target.Focus(); }
            finally { Busy(false); }
        }
        async Task<bool> ConfirmLeaveAsync()
        {
            if (!dirty) return true;
            if (askingLeave || AppDialogs.Busy(Dialog)) return false;
            askingLeave = true;
            try { return await AppDialogs.ConfirmAsync(Dialog, "放弃未保存输入", "离开会放弃本次输入，已有入口不变。", "放弃输入"); }
            finally { askingLeave = false; }
        }
        internal async Task BackAsync()
        {
            if (busy || !await ConfirmLeaveAsync()) return;
            dirty = false;
            if (returnToList) ShowManagement();
            else { leaveApproved = true; Dialog.Close(); }
        }
        async Task RemoveAsync()
        {
            var entry = Entries.SelectedItem as LaunchEntries.Entry;
            if (entry == null || busy || !await AppDialogs.ConfirmAsync(Dialog, "移除面板入口", "仅移除「" + entry.Name + " · " + entry.Purpose + "」的归位入口，不删除EXE、不停止程序、不改系统自启。", "移除面板入口")) return;
            Busy(true);
            try
            {
                await StartupManager.RunSta(delegate { LaunchEntries.Remove(baseDir, entry); return true; });
                if (closed) return;
                if (changed != null) { try { changed(); } catch (Exception ex) { Log.Warn("入口已移除，面板刷新失败：" + ex.Message); } }
                Busy(false); await RefreshAsync(); Status.Text = "面板入口已移除，EXE和原有入口保留。";
            }
            catch (Exception ex) { Status.Text = "移除未完成：" + ex.Message; }
            finally { Busy(false); }
        }
    }
}
