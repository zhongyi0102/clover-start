using System;
using System.Threading.Tasks;
using System.IO;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>
    /// 任务栏里的独立按钮：44x48，跟随任务栏图标组末尾，样式与原生任务栏按钮一致。
    /// </summary>
    partial class TriggerWindow : Window
    {
        PanelWindow panel;
        Func<PanelWindow> panelFactory;
        bool panelLoading;
        DispatcherTimer desktopDragReveal;
        string baseDir;
        string exePath;
        readonly Func<Autostart.State> readStartup;
        readonly Func<bool, Task<Autostart.Result>> writeStartup;
        StartupRefreshBinding activeStartupMenu;
        Button root;
        Border panelIndicator;
        IntPtr hwnd;
        HwndSource hwndSource;
        bool shellHookRegistered;
        bool hotkeyRegistered;
        int hotkeyErrorCode;
        int hotkeyId = 1;
        string shortcut = PanelHotkey.Default;
        double lastLeft = double.NaN;
        double lastTop = double.NaN;
        bool hideTaskbar;
        string settingsPath;
        Settings settings;
        StartButtonWindow startWin;

        /// <summary>TaskbarCreated 消息号（explorer 重启后广播）。</summary>
        static uint taskbarCreatedMsg;
        /// <summary>Shell Hook 消息号（顶层窗口创建/销毁）。</summary>
        static uint shellHookMsg;
        static readonly Brush HoverBg = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255));
        static readonly Brush IdleBg = new SolidColorBrush(Color.FromArgb(1, 255, 255, 255));

        /// <summary>事件丢失时的低频兜底；正常定位由 Shell Hook 驱动。</summary>
        internal const int TaskbarFallbackIntervalMs = 30000;
        /// <summary>合并窗口密集创建/销毁事件，等任务栏动画和布局稳定后只校准一次。</summary>
        internal const int ShellLayoutDebounceMs = 350;
        /// <summary>UIAutomation 瞬时失败时只做两次一次性重试，不恢复高频常驻轮询。</summary>
        internal const int LayoutProbeRetryLimit = 2;

        public TriggerWindow(string baseDir, Settings settings)
            : this(baseDir, settings, null, null) { }

        internal TriggerWindow(string baseDir, Settings settings, Func<Autostart.State> readStartup,
            Func<bool, Task<Autostart.Result>> writeStartup)
        {
            AppWindows.Register(this, AppWindowKind.Overlay);
            this.baseDir = baseDir;
            this.settings = settings ?? Settings.Load(baseDir);
            this.exePath = Autostart.ExecutablePath(baseDir);
            this.readStartup = readStartup ?? delegate { return Autostart.Inspect(exePath); };
            this.writeStartup = writeStartup ?? delegate(bool enabled)
            { return StartupManager.RunSta(delegate { return enabled ? Autostart.Enable(exePath) : Autostart.Disable(); }); };
            this.settingsPath = Path.Combine(baseDir, "config", "settings.json");
            // 功能被关掉时强制视为“不隐藏”，避免配置文件里留着旧的 true 却无法取消。
            // 用 EffectiveHideTaskbar：安全模式下自动为 false。
            this.hideTaskbar = this.settings.EffectiveHideTaskbar;

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Title = AppBrand.Text("四叶草");
            Width = 44;
            Height = 48;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Reposition();

            root = new Button();
            root.Template = MakeTaskbarButtonTemplate();
            root.Background = IdleBg;
            root.BorderBrush = Brushes.Transparent;
            root.BorderThickness = new Thickness(0);
            root.Padding = new Thickness(0);
            root.Cursor = Cursors.Hand;
            root.Focusable = true;
            KeyboardNavigation.SetIsTabStop(root, true);
            root.FocusVisualStyle = null;

            Image img = new Image();
            img.Source = Ui.LoadCloverIcon(Path.Combine(baseDir, "res", "clover.png"));
            img.Width = 26;
            img.Height = 26;
            img.Stretch = Stretch.Uniform;
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            img.HorizontalAlignment = HorizontalAlignment.Center;
            img.VerticalAlignment = VerticalAlignment.Center;

            Grid iconLayer = new Grid();
            iconLayer.Children.Add(img);

            // 面板打开时只加一条克制的 2px 强调色指示，不改变任务栏按钮尺寸与图标。
            // 颜色沿用项目令牌，圆头用 Pill，深浅主题和自定义强调色会自动同步。
            panelIndicator = new Border();
            panelIndicator.Width = 20;
            panelIndicator.Height = 2;
            panelIndicator.CornerRadius = new CornerRadius(Ui.R.Pill);
            panelIndicator.Background = Ui.Accent;
            panelIndicator.HorizontalAlignment = HorizontalAlignment.Center;
            panelIndicator.VerticalAlignment = VerticalAlignment.Bottom;
            panelIndicator.Margin = new Thickness(0, 0, 0, Ui.S.Xs);
            panelIndicator.IsHitTestVisible = false;
            panelIndicator.Visibility = Visibility.Collapsed;
            iconLayer.Children.Add(panelIndicator);
            root.Content = iconLayer;
            UpdatePanelState();

            root.MouseEnter += delegate { ApplyRootVisualState(); };
            root.MouseLeave += delegate { ApplyRootVisualState(); };
            root.GotKeyboardFocus += delegate { ApplyRootVisualState(); };
            root.LostKeyboardFocus += delegate { ApplyRootVisualState(); };
            // 原生 Button.Click 同时覆盖鼠标、Enter、Space 与 UIAutomation InvokePattern。
            root.Click += delegate { TogglePanel(); };
            root.AllowDrop = true;
            desktopDragReveal = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            desktopDragReveal.Tick += delegate
            {
                desktopDragReveal.Stop();
                WithPanel(delegate(PanelWindow p) { p.ShowDesktopForDrag(); });
            };
            root.DragEnter += delegate(object sender, DragEventArgs e)
            {
                string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (paths == null || paths.Length == 0) return;
                foreach (string path in paths) if (!DeskImporter.IsFromDesktop(path)) return;
                desktopDragReveal.Start();
                e.Effects = DragDropEffects.None;
                e.Handled = true;
            };
            root.DragLeave += delegate { desktopDragReveal.Stop(); };
            root.DragOver += delegate(object sender, DragEventArgs e) { e.Effects = DragDropEffects.None; e.Handled = true; };
            root.Drop += delegate(object sender, DragEventArgs e) { desktopDragReveal.Stop(); e.Handled = true; };
            root.MouseRightButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; ShowMenu(); };
            root.PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (!Ui.IsContextMenuKey(Ui.EffectiveKey(e), Keyboard.Modifiers)) return;
                ShowMenu(); e.Handled = true;
            };

            Content = root;
            TaskbarGeometry.LayoutChanged += OnTaskbarLayoutChanged;
            Closed += delegate
            {
                desktopDragReveal.Stop();
                if (hwnd != IntPtr.Zero && hotkeyRegistered) Native.UnregisterHotKey(hwnd, hotkeyId);
                TaskbarGeometry.LayoutChanged -= OnTaskbarLayoutChanged;
            };

            // Shell Hook 负责及时跟随任务栏图标变化；定时器只在事件丢失时低频兜底。
            DispatcherTimer follow = new DispatcherTimer();
            follow.Interval = TimeSpan.FromMilliseconds(TaskbarFallbackIntervalMs);
            follow.Tick += delegate { if (!ErrorLog.ShuttingDown) Reposition(); };
            follow.Start();
            followTimer = follow;   // 存成字段，退出时要停

            layoutEventTimer = new DispatcherTimer(DispatcherPriority.Background);
            layoutEventTimer.Interval = TimeSpan.FromMilliseconds(ShellLayoutDebounceMs);
            layoutEventTimer.Tick += delegate
            {
                layoutEventTimer.Stop();
                if (ErrorLog.ShuttingDown) return;
                lastLeft = double.NaN;
                lastTop = double.NaN;
                Reposition(true);
            };

            // 窗口关闭时停掉任务栏监听，避免关停期间继续碰已关闭的窗口。
            Closed += delegate
            {
                try { if (followTimer != null) { followTimer.Stop(); followTimer = null; } } catch { }
                try { if (layoutEventTimer != null) { layoutEventTimer.Stop(); layoutEventTimer = null; } } catch { }
                try { if (panel != null) panel.IsVisibleChanged -= PanelVisibilityChanged; } catch { }
                try { if (shellHookRegistered && hwnd != IntPtr.Zero) Native.DeregisterShellHookWindow(hwnd); } catch { }
                try { if (hwndSource != null) hwndSource.RemoveHook(OnHook); } catch { }
                shellHookRegistered = false;
                hwndSource = null;
                OverlayGate.Maintenance = null;
                try { if (startWin != null) startWin.Close(); } catch { }
            };
        }

        DispatcherTimer followTimer;
        DispatcherTimer layoutEventTimer;

        public void AttachPanel(PanelWindow p)
        {
            try { if (panel != null) panel.IsVisibleChanged -= PanelVisibilityChanged; } catch { }
            panel = p;
            try { if (panel != null) panel.IsVisibleChanged += PanelVisibilityChanged; } catch { }
            UpdatePanelState();
        }

        void PanelVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            UpdatePanelState();
        }

        /// <summary>
        /// 注册主面板工厂。开机只显示 44x48 的四叶草按钮；完整面板、目录合并、
        /// 背景和磁贴树留到用户第一次打开时再创建。
        /// </summary>
        public void AttachPanelFactory(Func<PanelWindow> factory)
        {
            panelFactory = factory;
        }

        /// <summary>已创建的“开始”浮动按钮；读取不会隐式构造。</summary>
        public StartButtonWindow StartButton { get { return startWin; } }

        public bool HideTaskbar { get { return hideTaskbar; } }

        public bool HotkeyRegistered { get { return hotkeyRegistered; } }
        public int HotkeyErrorCode { get { return hotkeyErrorCode; } }
        public string HotkeyStatus { get { return FormatHotkeyStatus(hotkeyRegistered, hotkeyErrorCode, shortcut); } }

        internal static string FormatHotkeyStatus(bool registered, int errorCode, string value = PanelHotkey.Default)
        {
            string label = PanelHotkey.Display(value);
            if (registered) return label + " · 已注册";
            if (errorCode == 1409)
                return label + " · 不可用（已被其他程序占用，错误 1409）";
            if (errorCode == 0) return label + " · 尚未注册";
            return label + " · 注册失败（错误 " + errorCode + "）";
        }

        internal string SetPanelShortcut(string value)
        {
            uint mods, key;
            if (!PanelHotkey.Parse(value, out mods, out key)) return "请填写有效组合，例如 Ctrl+Alt+空格 或 Ctrl+Shift+F9。";
            if (hwnd == IntPtr.Zero) return "面板启动后可修改快捷键。";
            string candidate = PanelHotkey.Canonical(mods, key);
            if (candidate == shortcut && hotkeyRegistered) return null;
            int candidateId = hotkeyRegistered && hotkeyId == 1 ? 2 : 1;
            if (!Native.RegisterHotKey(hwnd, candidateId, mods | Native.MOD_NOREPEAT, key))
                return FormatHotkeyStatus(false, Marshal.GetLastWin32Error(), candidate);
            string previous = settings.PanelShortcut;
            settings.PanelShortcut = candidate;
            if (!settings.SaveChecked("panelShortcut"))
            {
                Native.UnregisterHotKey(hwnd, candidateId);
                settings.PanelShortcut = previous;
                return "快捷键未保存，原设置仍然有效。";
            }
            if (hotkeyRegistered) Native.UnregisterHotKey(hwnd, hotkeyId);
            hotkeyId = candidateId;
            shortcut = candidate;
            hotkeyRegistered = true;
            hotkeyErrorCode = 0;
            UpdatePanelState();
            return null;
        }

        StartButtonWindow EnsureStartButton()
        {
            if (startWin != null) return startWin;

            startWin = new StartButtonWindow();
            OverlayGate.Register(startWin,
                delegate { return TaskbarGeometry.StartButtonRectPx(); },
                delegate { return hideTaskbar; },
                delegate { return startWin != null && !startWin.GatePaused; });
            return startWin;
        }

        internal bool TestHasStartButton()
        {
            return startWin != null;
        }

        void Reposition()
        {
            Reposition(false);
        }

        /// <summary>
        /// 重算按钮位置。UIAutomation、任务栏矩形、显示器与 DPI 都由
        /// TaskbarGeometry 的统一快照提供；本窗口只消费物理像素结果。
        /// </summary>
        void Reposition(bool forceLayoutProbe)
        {
            try
            {
                TaskbarGeometry.Refresh(forceLayoutProbe);
                Native.RECT rect = TaskbarGeometry.CloverRectPx();
                ApplyPhysicalRect(rect);
                if (startWin != null) startWin.ApplyTaskbarPosition();
            }
            catch { }
        }

        void OnTaskbarLayoutChanged()
        {
            if (ErrorLog.ShuttingDown) return;
            try
            {
                if (!Dispatcher.CheckAccess())
                {
                    Dispatcher.BeginInvoke(new Action(OnTaskbarLayoutChanged));
                    return;
                }
                Native.RECT rect = TaskbarGeometry.CloverRectPx();
                ApplyPhysicalRect(rect);
                if (startWin != null) startWin.ApplyTaskbarPosition();
            }
            catch { }
        }

        void ApplyPhysicalRect(Native.RECT rect)
        {
            if (rect.Right <= rect.Left || rect.Bottom <= rect.Top) return;
            if (!double.IsNaN(lastLeft) && !double.IsNaN(lastTop)
                && Math.Abs(rect.Left - lastLeft) <= 0.5
                && Math.Abs(rect.Top - lastTop) <= 0.5) return;

            TaskbarGeometry.PositionWindow(this, hwnd, rect, true);
            lastLeft = rect.Left;
            lastTop = rect.Top;
        }

        /// <summary>兼容旧面板调用；返回值实际是四叶草左缘。</summary>
        public static bool TryGetButtonRight(out double rightDip)
        {
            return TaskbarGeometry.TryGetButtonLeft(out rightDip);
        }

        public Native.RECT ActualWindowRectPx()
        {
            Native.RECT r = TaskbarGeometry.ActualWindowRectPx(this);
            return r.Right > r.Left && r.Bottom > r.Top ? r : TaskbarGeometry.CloverRectPx();
        }

        /// <summary>四叶草实际窗口矩形（供现有诊断文字使用）。</summary>
        public Rect ActualWindowRect()
        {
            Native.RECT r = ActualWindowRectPx();
            double scale = TaskbarGeometry.Current.Scale;
            return new Rect(r.Left / scale, r.Top / scale,
                (r.Right - r.Left) / scale, (r.Bottom - r.Top) / scale);
        }

        /// <summary>当前四叶草位置所采用的数据来源，供诊断页显示。</summary>
        public string PositionSource
        {
            get
            {
                TaskbarGeometry.Snapshot s = TaskbarGeometry.Current;
                if (hideTaskbar) return "统一任务栏快照（隐藏模式）";
                if (s.TaskButtonsLocated) return "统一任务栏快照（UIAutomation 应用按钮组）";
                if (s.StartLocated) return "统一任务栏快照（UIAutomation 开始按钮）";
                return "统一任务栏快照（" + TaskbarGeometry.SourceDisplayName(s.Source) + "）";
            }
        }

        public static DateTime LastLayoutCalibrated { get { return TaskbarGeometry.LastCalibrated; } }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            hwnd = new WindowInteropHelper(this).Handle;
            Native.SetWindowLong(hwnd, -20, Native.GetWindowLong(hwnd, -20) | 0x80);
            ApplyPhysicalRect(TaskbarGeometry.CloverRectPx());
            hwndSource = HwndSource.FromHwnd(hwnd);
            if (hwndSource != null) hwndSource.AddHook(OnHook);
            uint mods, key;
            if (!PanelHotkey.Parse(settings.PanelShortcut, out mods, out key)) PanelHotkey.Parse(PanelHotkey.Default, out mods, out key);
            shortcut = PanelHotkey.Canonical(mods, key);
            hotkeyRegistered = Native.RegisterHotKey(hwnd, hotkeyId, mods | Native.MOD_NOREPEAT, key);
            hotkeyErrorCode = hotkeyRegistered ? 0 : Marshal.GetLastWin32Error();
            if (!hotkeyRegistered)
                ErrorLog.Warn("全局快捷键 " + shortcut + " 注册失败，错误 " + hotkeyErrorCode
                    + "；任务栏按钮仍可正常使用。");

            // 注册 explorer 重启广播消息（任务栏重建后重新应用隐藏状态）
            try { taskbarCreatedMsg = Native.RegisterWindowMessage("TaskbarCreated"); }
            catch { taskbarCreatedMsg = 0; }

            // 顶层窗口创建/销毁会改变任务栏应用按钮组。Shell Hook 负责即时通知，
            // 350ms 防抖后才跑一次 UIA；30 秒定时器只是兜底。
            try { shellHookMsg = Native.RegisterWindowMessage("SHELLHOOK"); }
            catch { shellHookMsg = 0; }
            RegisterShellHook(false);
            QueueTaskbarLayoutRefresh();

            // 置顶与可见性统一由 OverlayGate 的 700ms Tick 管理；这里仅复用它处理
            // 看门狗恢复标记，不再额外创建 1.2 秒置顶定时器。
            OverlayGate.Maintenance = delegate
            {
                MaintainTaskbarSafety();
            };
            if (hideTaskbar)
            {
                // 先把安全网启动，再动系统任务栏；主进程异常退出时才有恢复保障。
                Heartbeat.Start(baseDir);
                Guard.SetRequired(baseDir, true);
                StartButtonWindow start = EnsureStartButton();
                if (start != null) start.Show();
            }
            ApplyTaskbarVisibility(hideTaskbar);
        }

        void RegisterShellHook(bool force)
        {
            try
            {
                if (hwnd == IntPtr.Zero || shellHookMsg == 0) return;
                if (force && shellHookRegistered)
                {
                    try { Native.DeregisterShellHookWindow(hwnd); } catch { }
                    shellHookRegistered = false;
                }
                if (!shellHookRegistered)
                    shellHookRegistered = Native.RegisterShellHookWindow(hwnd);
            }
            catch { shellHookRegistered = false; }
        }

        /// <summary>HSHELL_WINDOWCREATED / HSHELL_WINDOWDESTROYED 会改变任务栏应用按钮组。</summary>
        internal static bool IsTaskbarLayoutShellEvent(int code)
        {
            return code == 1 || code == 2;
        }

        void QueueTaskbarLayoutRefresh()
        {
            try
            {
                if (layoutEventTimer == null) return;
                layoutEventTimer.Stop();
                layoutEventTimer.Start();
            }
            catch { }
        }

        void MaintainTaskbarSafety()
        {
            if (ErrorLog.ShuttingDown || !hideTaskbar) return;
            if (!WatchdogResume.TryConsumeRehidePermission()) return;

            try
            {
                TaskbarVisibility.Apply(true);
                lastLeft = double.NaN;
                lastTop = double.NaN;
                Reposition();
                Ui.Log("卡死恢复：已按用户设置重新隐藏任务栏（本次运行仅此 1 次）");
            }
            catch (Exception ex)
            {
                ErrorLog.Warn("卡死恢复后重新隐藏失败: " + ex.Message);
            }
        }

        IntPtr OnHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == 0x0312)
            {
                if (hotkeyRegistered && wParam.ToInt64() == hotkeyId) TogglePanel();
                handled = true;
                return IntPtr.Zero;
            }

            if (msg == shellHookMsg && shellHookMsg != 0
                && IsTaskbarLayoutShellEvent(unchecked((int)wParam.ToInt64())))
            {
                QueueTaskbarLayoutRefresh();
                return IntPtr.Zero;
            }

            // 显示器布局、DPI 或任务栏设置改变时同样重新校准。事件合并后执行，
            // 避免系统切换缩放时一串消息触发重复 UIA。
            if (msg == 0x007E || msg == 0x02E0 || msg == 0x001A) // WM_DISPLAYCHANGE / WM_DPICHANGED / WM_SETTINGCHANGE
            {
                QueueTaskbarLayoutRefresh();
            }
            if (msg == 0x0219 && panel != null) panel.QueueDeskLocationCheck(); // WM_DEVICECHANGE

            // explorer 重启后任务栏窗口是新建的：原来隐藏的状态会丢，按钮定位也会失效。
            // 这里收到 TaskbarCreated 就重新应用当前设置并重新定位，不报错、不进入崩溃循环。
            if (msg == taskbarCreatedMsg && taskbarCreatedMsg != 0)
            {
                Ui.Log("收到 TaskbarCreated（资源管理器重启），重新应用任务栏状态");
                try
                {
                    // 任务栏是全新的窗口，上次那条"定位正常"的日志状态已经过时。
                    // 清掉它，好让下一次 Refresh 重新报一条真实结果，
                    // 否则 explorer 重启后若定位降级，日志会一直沉默。
                    TaskbarGeometry.Reset();
                    RegisterShellHook(true);
                    ApplyTaskbarVisibility(hideTaskbar);
                    lastLeft = double.NaN;
                    lastTop = double.NaN;
                    Reposition(true);
                    OverlayGate.Refresh();
                }
                catch (Exception ex)
                {
                    ErrorLog.Warn("处理 TaskbarCreated 失败: " + ex.Message);
                }
                handled = true;
            }
            return IntPtr.Zero;
        }

        public void TogglePanel()
        {
            Ui.Log("TogglePanel, panel=null? " + (panel == null) + " visible=" + (panel != null && panel.IsVisible));
            if (panel != null && panel.IsVisible) panel.HidePanel();
            else ShowPanel();
        }

        /// <summary>显示主面板；第一次调用时先异步排到首帧之后构造。</summary>
        public void ShowPanel()
        {
            WithPanel(delegate(PanelWindow p) { p.ShowPanel(); });
        }

        /// <summary>
        /// 在主面板可用后执行动作。用 Background 优先级排队，让“正在加载”光标先画出来，
        /// 避免首次构造 UI 树时按钮看起来像没有响应。
        /// </summary>
        void WithPanel(Action<PanelWindow> action)
        {
            if (panel != null)
            {
                if (action != null) action(panel);
                return;
            }
            if (panelLoading) return;

            panelLoading = true;
            SetPanelLoading(true);
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
            {
                try
                {
                    PanelWindow ready = EnsurePanel();
                    if (ready != null && action != null) action(ready);
                }
                finally
                {
                    panelLoading = false;
                    SetPanelLoading(false);
                }
            }));
        }

        PanelWindow EnsurePanel()
        {
            if (panel != null) return panel;
            if (panelFactory == null) return null;
            try
            {
                PanelWindow created = panelFactory();
                if (created != null) AttachPanel(created);
            }
            catch (Exception ex)
            {
                ErrorLog.Hook(ex, "首次加载主面板");
                try
                {
                    MessageBox.Show(this,
                        "主面板加载失败：" + ex.Message + "\r\n详细信息已写入 config\\error.log。",
                        AppBrand.Text("四叶草"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                catch { }
            }
            return panel;
        }

        void SetPanelLoading(bool loading)
        {
            try
            {
                if (root == null) return;
                root.Cursor = loading ? Cursors.Wait : Cursors.Hand;
                root.Opacity = loading ? 0.62 : 1;
                UpdatePanelState();
            }
            catch { }
        }

        static ControlTemplate MakeTaskbarButtonTemplate()
        {
            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.BackgroundProperty,
                new TemplateBindingExtension(Control.BackgroundProperty));
            border.SetValue(Border.BorderBrushProperty,
                new TemplateBindingExtension(Control.BorderBrushProperty));
            border.SetValue(Border.BorderThicknessProperty,
                new TemplateBindingExtension(Control.BorderThicknessProperty));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(Ui.R.Sm));

            FrameworkElementFactory presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(ContentPresenter.ContentProperty,
                new TemplateBindingExtension(ContentControl.ContentProperty));
            presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
            presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Stretch);
            border.AppendChild(presenter);

            ControlTemplate template = new ControlTemplate(typeof(Button));
            template.VisualTree = border;
            return template;
        }

        /// <summary>
        /// 键盘焦点必须清晰可见。高对比度模式使用系统 HighlightBrush；普通主题复用
        /// Accent，不引入第二套颜色。状态仍同时写入名称和 Tooltip，不只靠颜色。
        /// </summary>
        void ApplyRootVisualState()
        {
            ApplyRootVisualState(root != null && root.IsKeyboardFocused);
        }

        void ApplyRootVisualState(bool focused)
        {
            if (root == null) return;
            root.Background = focused
                ? (SystemParameters.HighContrast ? SystemColors.HighlightBrush : Ui.AccentSoft)
                : (root.IsMouseOver ? HoverBg : IdleBg);
            root.BorderBrush = focused
                ? (SystemParameters.HighContrast ? SystemColors.HighlightTextBrush : Ui.Accent)
                : Brushes.Transparent;
            root.BorderThickness = focused ? new Thickness(2) : new Thickness(0);
        }

        /// <summary>同步任务栏按钮的打开指示、Tooltip 与辅助功能名称。</summary>
        void UpdatePanelState()
        {
            try
            {
                if (root == null) return;

                bool open = panel != null && panel.IsVisible;
                if (panelIndicator != null)
                    panelIndicator.Visibility = open ? Visibility.Visible : Visibility.Collapsed;

                string name;
                string tip;
                if (panelLoading)
                {
                    name = AppBrand.Text("正在加载四叶草面板");
                    tip = "正在加载主面板…";
                }
                else if (open)
                {
                    name = AppBrand.Text("收起四叶草面板");
                    tip = AppBrand.Text("收起四叶草面板");
                }
                else
                {
                    name = AppBrand.Text("打开四叶草面板");
                    tip = AppBrand.Text("打开四叶草面板");
                }

                AutomationProperties.SetName(root, name);
                AutomationProperties.SetHelpText(root, "左键" + (open ? "收起" : "打开")
                    + "主面板，右键打开菜单");
                AutomationProperties.SetName(this, name);
                AutomationProperties.SetHelpText(this, "左键" + (open ? "收起" : "打开")
                    + "主面板，右键打开菜单");
                root.ToolTip = tip;
            }
            catch { }
        }

        internal Border TestPanelIndicator { get { return panelIndicator; } }
        internal Button TestRootButton { get { return root; } }
        internal string TestAccessibleName { get { return root == null ? "" : AutomationProperties.GetName(root); } }
        internal void TestApplyFocusVisual(bool focused) { ApplyRootVisualState(focused); }

        /// <summary>上次构建的菜单（仅测试用；生产代码不读它）。</summary>
        internal ContextMenu lastMenu;

    }
}
