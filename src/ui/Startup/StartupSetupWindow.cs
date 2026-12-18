using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Clover
{
    /// <summary>添加入口的同一张表单；基本与高级分层，支持情况不伪装成保证。</summary>
    sealed class StartupSetupWindow
    {
        internal readonly Window Dialog;
        internal readonly UIElement Content;
        internal readonly TextBox Target, Name, Arguments, Delay, RetryCount, RetryMinutes, Reference;
        internal readonly ComboBox Display;
        internal readonly CheckBox Boot, Unattended, Silent, Keep, Direct;
        internal readonly TextBox Dependencies;
        internal readonly TextBlock Status;
        internal readonly TextBlock TargetError;
        readonly Button save;
        readonly ManagedStartup.IPlatform platform;
        readonly Action changed;
        readonly StartupManager.Entry expected;
        readonly Func<string> runnerPath;
        readonly AppItem sourceApp;
        bool busy;
        bool closed;
        bool saved;
        string initialInput;
        readonly Action closePage;
        System.ComponentModel.CancelEventHandler closingHandler;
        ManagedStartup.Plan pendingPlan;
        internal StartupSetupWindow(Window owner, ManagedStartup.IPlatform platform, Action changed, AppItem app = null, StartupManager.Entry expected = null, Func<string> runnerPath = null, Action closePage = null)
        {
            this.platform = platform; this.changed = changed;
            sourceApp = app;
            this.closePage = closePage;
            this.expected = expected == null ? null : expected.Copy();
            this.runnerPath = runnerPath ?? delegate { return Process.GetCurrentProcess().MainModule.FileName; };
            Dialog = closePage != null ? owner : AppWindows.Create(AppWindowKind.Editor);
            if (closePage == null)
            {
                Dialog.Title = "归位 · 添加应用自启"; Dialog.Width = 580; Dialog.Height = Math.Min(650, SystemParameters.WorkArea.Height);
                Dialog.MinWidth = 440; Dialog.MinHeight = 380; Dialog.Background = Ui.Bg; Dialog.Foreground = Ui.Fg;
                Dialog.FontFamily = Ui.YaHei; Dialog.FontSize = 13; Dialog.Owner = owner; Dialog.ShowInTaskbar = false;
                Dialog.WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
            }
            DockPanel root = new DockPanel { Margin = new Thickness(Ui.S.Lg) };
            StackPanel footer = new StackPanel(); DockPanel.SetDock(footer, Dock.Bottom);
            Status = Ui.T("仅设置以后自动启动，不立即打开。已有入口先核对，不重复添加。", 12, Ui.Sub); Status.TextWrapping = TextWrapping.Wrap; footer.Children.Add(Status);
            WrapPanel buttons = new WrapPanel { Margin = new Thickness(0, Ui.S.Sm, 0, 0) };
            save = Button("添加自启", async delegate { await SaveAsync(); }); buttons.Children.Add(save);
            buttons.Children.Add(Button(closePage == null ? "取消" : "返回启动项列表", delegate { RequestClose(); })); footer.Children.Add(buttons); root.Children.Add(footer);
            StackPanel content = new StackPanel();
            content.Children.Add(Ui.T("选择应用与启动方式", 18, Ui.Fg));
            Name = Field(content, "名称（可留空，使用程序文件名）", app == null ? "" : app.Name);
            Target = Field(content, "本地程序 EXE", app == null ? "" : app.Path);
            TargetError = Ui.T("", 12, Ui.Sub); TargetError.TextWrapping = TextWrapping.Wrap; TargetError.Visibility = Visibility.Collapsed;
            AutomationProperties.SetHelpText(Target, "完整本地 EXE 路径，可带一对外层引号；启动参数单独填写。"); content.Children.Add(TargetError);
            Target.TextChanged += delegate { TargetError.Visibility = Visibility.Collapsed; };
            content.Children.Add(Button("选择程序…", delegate
            {
                Microsoft.Win32.OpenFileDialog picker = new Microsoft.Win32.OpenFileDialog { Filter = "应用程序 (*.exe)|*.exe", CheckFileExists = true };
                if (picker.ShowDialog(Dialog) == true) { Target.Text = picker.FileName; if (Name.Text.Length == 0) Name.Text = Path.GetFileNameWithoutExtension(picker.FileName); }
            }));
            Display = new ComboBox { ItemsSource = new[] { "正常启动（应用默认）", "请求最小化（应用可能忽略）", "应用静默参数（需确认官方支持）" }, SelectedIndex = 0,
                Background = Ui.SearchBg, Foreground = Ui.Fg, MinHeight = 32, Margin = new Thickness(0, Ui.S.Sm, 0, Ui.S.Sm) };
            Display.Template = StartupManagerWindow.ComboTemplate(); AutomationProperties.SetName(Display, "启动显示方式"); content.Children.Add(Display);
            Delay = Field(content, "登录后延迟秒数（0–86400）", "0");
            Arguments = Field(content, "启动参数（不执行 Shell 命令）", "");
            Reference = Field(content, "静默参数官方说明地址（HTTPS，仅记录不自动访问）", "");
            Silent = Check(content, "已核对应用支持这些静默参数；不保证更新、报错或授权窗口不出现");
            StackPanel advanced = new StackPanel();
            Boot = Check(advanced, "系统启动后运行，无需登录（配置可能需管理员）");
            Unattended = Check(advanced, "已确认程序可无人值守：S4U 当前账户、无桌面交互／网络凭据／EFS访问");
            RetryCount = Field(advanced, "失败恢复次数（0关闭，最多10次）", "0");
            RetryMinutes = Field(advanced, "重试间隔分钟（最少1分钟）", "1");
            Keep = Check(advanced, "保持运行：手动退出也重新拉起，耗尽次数即暂停；禁用入口停止守护");
            Direct = Check(advanced, "已确认目标是实际运行进程，不是立即退出的启动器；注销后会话守护停止");
            TextBlock info = Ui.T("不会自动安装服务或用 SYSTEM 运行。服务依赖顺序使用系统／WinSW 原有配置，不保证桌面应用就绪顺序。应用升级后目标指纹变化会停止启动，请重新核对。", 12, Ui.Sub); info.TextWrapping = TextWrapping.Wrap; advanced.Children.Add(info);
            Dependencies = Field(advanced, "WinSW后台服务依赖（实际服务名，逗号分隔；非桌面应用顺序）", "");
            advanced.Children.Add(Button("导出WinSW服务配置…", delegate { ExportService(); }));
            content.Children.Add(new Expander { Header = "高级后台与恢复策略", Content = advanced, Margin = new Thickness(0, Ui.S.Md, 0, Ui.S.Md), Foreground = Ui.Fg });
            ScrollViewer scroll = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; root.Children.Add(scroll);
            Content = root; if (closePage == null) Dialog.Content = root;
            Action capabilities = delegate
            {
                Display.IsEnabled = Boot.IsChecked != true;
                if (Boot.IsChecked == true) Display.SelectedIndex = 0;
                bool silent = Display.SelectedIndex == 2;
                Reference.IsEnabled = Silent.IsEnabled = silent;
            };
            Boot.Checked += delegate { capabilities(); }; Boot.Unchecked += delegate { capabilities(); }; Display.SelectionChanged += delegate { capabilities(); }; capabilities();
            closingHandler = delegate(object s, System.ComponentModel.CancelEventArgs e) { if (!CanLeave()) e.Cancel = true; };
            Dialog.Closing += closingHandler;
            root.KeyDown += async delegate(object s, System.Windows.Input.KeyEventArgs e)
            {
                if (e.Key == System.Windows.Input.Key.Escape) { RequestClose(); e.Handled = true; }
                else if (e.Key == System.Windows.Input.Key.S && System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control)
                { e.Handled = true; await SaveAsync(); }
            };
            root.Loaded += async delegate
            {
                Target.Focus();
                if (app != null && app.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    try { string[] resolved = await StartupManager.RunSta(delegate { return ResolveLink(app.Path); }); if (!closed) { Target.Text = resolved[0]; Arguments.Text = resolved[1]; initialInput = Input(); } }
                    catch (Exception ex) { if (!closed) Status.Text = "快捷方式未能核对：" + ex.Message; }
                }
            };
            if (closePage == null) Dialog.Closed += delegate { closed = true; };
            if (closePage == null) DialogChrome.Attach(Dialog);
            if (expected != null && expected.ManagedPlan != null)
            {
                ManagedStartup.Plan p = expected.ManagedPlan;
                if (closePage == null) Dialog.Title = "归位 · 编辑自有自启"; Name.Text = p.Name; Target.Text = p.Executable; Arguments.Text = p.Arguments;
                Display.SelectedIndex = (int)p.Window; Delay.Text = p.DelaySeconds.ToString(); RetryCount.Text = p.RestartCount.ToString(); RetryMinutes.Text = p.RestartMinutes.ToString();
                Boot.IsChecked = p.Boot; Unattended.IsChecked = p.UnattendedConfirmed; Silent.IsChecked = p.SilentConfirmed; Reference.Text = p.SilentReference;
                Keep.IsChecked = p.KeepRunning; Direct.IsChecked = p.DirectProcessConfirmed;
                Status.Text = "编辑只作用于归位自有入口，保留原启用状态；保存会重新核对程序指纹。";
                save.Content = Ui.T("保存自启策略", 12, Ui.Fg); AutomationProperties.SetName(save, "保存自启策略");
            }
            initialInput = Input();
            if (LaunchEntries.IsCustom(app))
            {
                Target.Text = app.LaunchExecutable; Arguments.Text = app.LaunchArguments;
                initialInput = Input();
            }
        }
        string Input()
        {
            return string.Join("\u001f", new[] { Name.Text, Target.Text, Arguments.Text, Delay.Text, RetryCount.Text, RetryMinutes.Text,
                Reference.Text, Dependencies.Text, Display.SelectedIndex.ToString(), Boot.IsChecked.ToString(), Unattended.IsChecked.ToString(),
                Silent.IsChecked.ToString(), Keep.IsChecked.ToString(), Direct.IsChecked.ToString() });
        }
        internal bool Dirty { get { return !saved && Input() != initialInput; } }
        internal bool CanLeave()
        {
            if (busy) { Status.Text = "正在登记并核对，请等待结果后关闭。"; return false; }
            if (!Dirty && pendingPlan == null) return true;
            string message = pendingPlan != null ? "登记结果尚未确认。离开不会撤销可能已登记的任务；请刷新列表或打开任务计划程序核对，不要重复添加。仍要离开？"
                : "输入尚未保存。返回／关闭会放弃这次输入，已有自启配置不变。放弃输入？";
            return MessageBox.Show(Dialog, message, "归位 · 离开编辑", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
        }
        internal void RequestClose()
        {
            if (closePage == null) { Dialog.Close(); return; }
            if (!CanLeave()) return;
            Detach(); closePage();
        }
        internal void Detach()
        { closed = true; Dialog.Closing -= closingHandler; }
        void Complete()
        {
            saved = true; pendingPlan = null;
            if (closePage == null) Dialog.Close(); else { Detach(); closePage(); }
        }
        void ExportService()
        {
            if (busy) return;
            try
            {
                string executable = NormalizeTarget();
                ManagedStartup.Plan p = new ManagedStartup.Plan { Name = Name.Text.Trim(), Executable = executable, Arguments = Arguments.Text,
                    WorkingDirectory = StartingDirectory(executable), UserSid = ManagedStartup.CurrentSid(), Runner = runnerPath(), UnattendedConfirmed = Unattended.IsChecked == true,
                    RestartCount = int.Parse(RetryCount.Text), RestartMinutes = int.Parse(RetryMinutes.Text), DirectProcessConfirmed = Direct.IsChecked == true };
                string xml = ManagedStartup.ServiceXml(p, Dependencies.Text.Split(','));
                Microsoft.Win32.SaveFileDialog picker = new Microsoft.Win32.SaveFileDialog { Filter = "WinSW配置 (*.xml)|*.xml", FileName = "CloverStartApp.xml", OverwritePrompt = true };
                if (picker.ShowDialog(Dialog) != true) return;
                JsonIO.WriteResult written = JsonIO.WriteAtomicStrict(picker.FileName, xml);
                Status.Text = written.Success ? "已导出，尚未安装／启用。默认手动启动、LocalService账户；请使用官方WinSW并核对目标访问权限、依赖和服务配置后安装，不等于归位已经设置登录前自启。" : "导出失败：" + written.ErrorMessage;
            }
            catch (Exception ex) { Status.Text = "导出未完成：" + ex.Message; }
        }
        static string[] ResolveLink(string path)
        {
            object shell = null, shortcut = null;
            try
            {
                shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
                shortcut = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
                Func<string, string> get = delegate(string name) { return Convert.ToString(shortcut.GetType().InvokeMember(name, BindingFlags.GetProperty, null, shortcut, null)); };
                return new[] { get("TargetPath"), get("Arguments") };
            }
            finally { if (shortcut != null) Marshal.FinalReleaseComObject(shortcut); if (shell != null) Marshal.FinalReleaseComObject(shell); }
        }
        internal async Task SaveAsync()
        {
            if (busy || closed) return;
            busy = true; save.IsEnabled = false; Status.Text = "正在核对目标与重复入口，并登记计划任务…";
            try
            {
                if (pendingPlan != null)
                {
                    Status.Text = "正在只读核对本次任务；不会再次登记，当前表单改动不会写入…";
                    StartupManager.Result reconciled = await StartupManager.RunSta(delegate { return ManagedStartup.Reconcile(platform, pendingPlan,
                        expected == null ? StartupManager.State.Enabled : expected.State); });
                    Status.Text = reconciled.Message;
                    if (reconciled.Success) { busy = false; if (changed != null) changed(); Complete(); }
                    return;
                }
                string executable = NormalizeTarget();
                ManagedStartup.Plan p = new ManagedStartup.Plan { Name = Name.Text.Trim(), Executable = executable, Arguments = Arguments.Text,
                    Window = (ManagedStartup.Display)Display.SelectedIndex, Boot = Boot.IsChecked == true, UnattendedConfirmed = Unattended.IsChecked == true,
                    SilentConfirmed = Silent.IsChecked == true, SilentReference = Reference.Text.Trim(), KeepRunning = Keep.IsChecked == true, DirectProcessConfirmed = Direct.IsChecked == true,
                    DelaySeconds = int.Parse(Delay.Text), RestartCount = int.Parse(RetryCount.Text), RestartMinutes = int.Parse(RetryMinutes.Text), UserSid = ManagedStartup.CurrentSid(),
                    Runner = runnerPath() };
                p.WorkingDirectory = StartingDirectory(p.Executable);
                if (expected != null) { p.Id = expected.ManagedPlan.Id; p.Runner = expected.ManagedPlan.Runner; }
                ManagedStartup.Validate(p);
                p.FileHash = await StartupManager.RunSta(delegate { return ManagedStartup.FileHash(p.Executable); });
                StartupManager.Result r = await StartupManager.RunSta(delegate { return expected == null ? ManagedStartup.Add(platform, p) : ManagedStartup.Update(platform, expected, p); });
                if (r.AccessDenied && !r.Unconfirmed && MessageBox.Show(Dialog, "配置此入口需要管理员授权，是否只授权本次已核对的应用自启？\n当前账户不变，主程序不整体提权。", "归位 · 授权添加自启",
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK)
                    r = await StartupManager.RunSta(delegate { return StartupElevation.Change(p.Runner, expected, false, p); });
                if (r.Unconfirmed)
                {
                    pendingPlan = p.Copy(); save.Content = Ui.T("核对登记结果", 12, Ui.Fg); AutomationProperties.SetName(save, "核对登记结果");
                    AutomationProperties.SetHelpText(save, "仅回读本次任务，不重复添加，也不保存当前表单改动。");
                }
                if (r.Changed || r.Unconfirmed) StartupStateHub.Publish();
                Status.Text = r.Message + (r.AccessDenied ? " 请在当前账户的管理员任务计划程序中配置；归位不会整体提权或保存密码。" : "");
                if (r.Success) { busy = false; if (changed != null) changed(); Complete(); }
            }
            catch (Exception ex) { Status.Text = "未完成：" + ex.GetBaseException().Message; }
            finally { busy = false; save.IsEnabled = true; }
        }
        string StartingDirectory(string executable)
        {
            return LaunchEntries.IsCustom(sourceApp) && AppPaths.Normalize(executable) == AppPaths.Normalize(sourceApp.LaunchExecutable)
                ? sourceApp.LaunchDirectory : Path.GetDirectoryName(executable);
        }
        string NormalizeTarget()
        {
            try
            {
                string path = ManagedStartup.ExecutablePath(Target.Text); Target.Text = path;
                if (string.IsNullOrWhiteSpace(Name.Text)) Name.Text = Path.GetFileNameWithoutExtension(path);
                return path;
            }
            catch (Exception ex)
            {
                TargetError.Text = ex.GetBaseException().Message; TargetError.Visibility = Visibility.Visible;
                AutomationProperties.SetHelpText(Target, TargetError.Text); Target.BringIntoView(); Target.Focus(); throw;
            }
        }
        static TextBox Field(Panel panel, string label, string value)
        {
            panel.Children.Add(Ui.T(label, 12, Ui.Sub)); TextBox box = new TextBox { Text = value, Background = Ui.SearchBg, Foreground = Ui.Fg,
                CaretBrush = Ui.Fg, BorderBrush = Ui.Line, Padding = new Thickness(Ui.S.Sm, Ui.S.Xs, Ui.S.Sm, Ui.S.Xs), Margin = new Thickness(0, Ui.S.Xs, 0, Ui.S.Sm) };
            AutomationProperties.SetName(box, label); panel.Children.Add(box); return box;
        }
        static CheckBox Check(Panel panel, string label)
        { CheckBox box = new CheckBox { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Fg }, Margin = new Thickness(0, Ui.S.Sm, 0, Ui.S.Sm) }; AutomationProperties.SetName(box, label); panel.Children.Add(box); return box; }
        static Button Button(string label, Action action)
        { Button b = new Button { Content = Ui.T(label, 12, Ui.Fg), Template = UiButtons.Template(Ui.R.Sm), Background = Ui.SearchBg, BorderBrush = Ui.Line, BorderThickness = new Thickness(1), Padding = new Thickness(Ui.S.Sm), Margin = new Thickness(0, 0, Ui.S.Sm, 0) }; b.Click += delegate { action(); }; AutomationProperties.SetName(b, label); return b; }
        internal static void Open(Window owner, Action changed, AppItem app = null)
        { StartupManagerWindow.AddApplication(owner, app); }
    }
}
