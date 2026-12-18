using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Clover
{
    static class WindowInteractionEntry
    {
        [STAThread] static int Main()
        {
            UiDependencies.Ensure();
            return (int)typeof(WindowInteractionTest).GetMethod("Run", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
        }
    }
    static class WindowInteractionTest
    {
        static int passed, failed;
        static void Check(bool ok, string name) { if (ok) passed++; else failed++; Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name); }
        static void Pump() { Dispatcher.CurrentDispatcher.Invoke(new Action(delegate { }), DispatcherPriority.ApplicationIdle); }
        static T Find<T>(DependencyObject node) where T : DependencyObject
        {
            if (node is T) return (T)node;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) { T result = Find<T>(VisualTreeHelper.GetChild(node, i)); if (result != null) return result; }
            return null;
        }
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wparam, IntPtr lparam);
        static void Save(Window window, string name)
        {
            FrameworkElement visual = (FrameworkElement)window.Content;
            RenderTargetBitmap bitmap = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth), (int)Math.Ceiling(visual.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual); PngBitmapEncoder png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
            using (FileStream output = File.Create(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name))) png.Save(output);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static int Run()
        {
            Ui.ApplyTheme(Ui.ThemeMode.Light);
            new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            string temp = Path.Combine(Path.GetTempPath(), "clover-windows-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(temp);
            try
            {
                Window w = AppWindows.Create(AppWindowKind.Workspace); w.Title = "窗口回归"; w.Width = 700; w.Height = 480;
                w.Content = new TextBox { Text = "保持内容" }; AppWindows.ShowWorkspace("test", w); Pump();
                Check(w is Wpf.Ui.Controls.FluentWindow && w.ShowInTaskbar && w.Owner == null, "长期窗口使用成熟组件、独立任务栏、无悬浮Owner");
                Check(Find<TextBox>(w).Text == "保持内容", "宿主换装断开旧逻辑父级，不丢页面内容");
                Wpf.Ui.Controls.TitleBar bar = Find<Wpf.Ui.Controls.TitleBar>(w);
                Check(bar != null && bar.ShowMinimize && bar.ShowMaximize && bar.ShowClose && bar.ActualHeight > 0, "成熟标题栏完整渲染三个窗口动作");
                IntPtr hwnd = new WindowInteropHelper(w).Handle;
                SendMessage(hwnd, 0x0112, new IntPtr(0xF030), IntPtr.Zero); Pump();
                Check(w.WindowState == WindowState.Maximized, "系统最大化命令未被拦截（保留贴靠基础）");
                SendMessage(hwnd, 0x0112, new IntPtr(0xF020), IntPtr.Zero); Pump();
                Check(w.WindowState == WindowState.Minimized, "系统最小化命令可用且任务栏可找回");
                AppWindows.ActivateWorkspace("test"); Pump(); Check(w.WindowState != WindowState.Minimized, "重复入口恢复已最小化单例及原最大化状态");
                w.WindowState = WindowState.Normal; Pump();
                Window duplicate = AppWindows.Create(AppWindowKind.Workspace); AppWindows.ShowWorkspace("test", duplicate); Pump();
                Check(!duplicate.IsVisible && w.IsVisible, "重复窗口不产生第二个工作区");
                Ui.ApplyTheme(Ui.ThemeMode.Dark); Pump(); Check(!Ui.Fg.IsFrozen && !Ui.Bg.IsFrozen, "成熟标题栏不冻结现有主题刷子");
                Ui.ApplyTheme(Ui.ThemeMode.Light); w.Close(); Pump(); Check(!AppWindows.ActivateWorkspace("test"), "关闭解除单例登记");

                w = AppWindows.Create(AppWindowKind.Workspace); w.Title = "确认宿主"; w.Width = 700; w.Height = 480; w.Content = new TextBlock { Text = "底页" }; AppWindows.ShowWorkspace("dialog-test", w); Pump();
                System.Threading.Tasks.Task<bool> confirmation = AppDialogs.ConfirmAsync(w, "危险操作", "长结果可选择复制，取消不执行。", "执行"); Pump();
                Wpf.Ui.Controls.ContentDialog activeDialog = Find<Wpf.Ui.Controls.ContentDialog>(w);
                Check(AppDialogs.Busy(w) && !confirmation.IsCompleted && activeDialog != null, "成熟确认在同一宿主展示，异步等待不套窗口");
                Check(activeDialog.DefaultButton == Wpf.Ui.Controls.ContentDialogButton.Close && Find<TextBox>(activeDialog).IsReadOnly, "危险确认安全取消默认，长详情可选择复制");
                w.Close(); Check(w.IsVisible, "确认未结束时不误关宿主");
                activeDialog.Hide(Wpf.Ui.Controls.ContentDialogResult.None); Pump();
                DateTime dialogDeadline = DateTime.UtcNow.AddSeconds(5);
                while (!confirmation.IsCompleted && DateTime.UtcNow < dialogDeadline) { Pump(); System.Threading.Thread.Sleep(10); }
                Check(confirmation.IsCompleted && !confirmation.Result && !AppDialogs.Busy(w), "取消确认不执行，解除冲突锁");
                confirmation = AppDialogs.ConfirmAsync(w, "确认启动项修改", "禁用「隔离测试入口」？只修改此入口，不结束当前进程。", "禁用此入口"); Pump();
                activeDialog = Find<Wpf.Ui.Controls.ContentDialog>(w);
                Button primary = (Button)activeDialog.Template.FindName("PrimaryButton", activeDialog);
                Console.WriteLine("确认按钮诊断：enabled=" + primary.IsEnabled + " command=" + (primary.Command != null)
                    + " canExecute=" + (primary.Command != null && primary.Command.CanExecute(primary.CommandParameter))
                    + " background=" + primary.Background + " foreground=" + primary.Foreground);
                Check(primary.IsEnabled && primary.Command != null && primary.Command.CanExecute(primary.CommandParameter), "确认主按钮可执行真实模板命令");
                Check(ButtonContrast(primary) >= 4.5, "浅色确认主按钮有实色背景且文字对比达标");
                Save(w, "confirmation-light.png");
                Ui.ApplyTheme(Ui.ThemeMode.Dark); Pump();
                Check(ButtonContrast(primary) >= 4.5 && !Ui.Accent.IsFrozen, "打开确认框后切深色保持可读，不冻结主题");
                Save(w, "confirmation-dark.png"); Ui.ApplyTheme(Ui.ThemeMode.Light); Pump();
                ((IInvokeProvider)new ButtonAutomationPeer(primary).GetPattern(PatternInterface.Invoke)).Invoke();
                dialogDeadline = DateTime.UtcNow.AddSeconds(5);
                while (!confirmation.IsCompleted && DateTime.UtcNow < dialogDeadline) { Pump(); System.Threading.Thread.Sleep(10); }
                Check(confirmation.IsCompleted && confirmation.Result && !AppDialogs.Busy(w), "真实点击主按钮返回确认结果并解除冲突锁");
                if (!confirmation.IsCompleted) { activeDialog.Hide(); Pump(); }
                confirmation = AppDialogs.ConfirmAsync(w, "取消回归", "取消不得进入修改", "禁用此入口"); Pump();
                activeDialog = Find<Wpf.Ui.Controls.ContentDialog>(w);
                Button cancel = (Button)activeDialog.Template.FindName("CloseButton", activeDialog);
                Check(cancel.IsDefault && cancel.IsCancel && cancel.IsEnabled, "取消按钮默认、键盘可用且不被主动作覆盖");
                ((IInvokeProvider)new ButtonAutomationPeer(cancel).GetPattern(PatternInterface.Invoke)).Invoke();
                dialogDeadline = DateTime.UtcNow.AddSeconds(5);
                while (!confirmation.IsCompleted && DateTime.UtcNow < dialogDeadline) { Pump(); System.Threading.Thread.Sleep(10); }
                Check(confirmation.IsCompleted && !confirmation.Result && !AppDialogs.Busy(w), "真实点击取消返回不执行并解除锁");
                w.Close();

                StartupManagerWindow manager = new StartupManagerWindow(null, new StartupManagerUiTestPlatform(), null, null);
                manager.Dialog.Show(); Pump(); manager.Search.Text = "保留筛选";
                DateTime managerDeadline = DateTime.UtcNow.AddSeconds(5);
                while (!manager.Ready && DateTime.UtcNow < managerDeadline) { Pump(); System.Threading.Thread.Sleep(10); }
                manager.OpenEditor(null); Pump();
                Check(manager.Editor != null && manager.Editor.Dialog == manager.Dialog && Find<ListView>(manager.Dialog) == null, "添加自启使用管理窗口内编辑页，不新增模态窗口");
                StartupSetupWindow editing = manager.Editor; Check(!editing.Dirty, "初始表单无未保存警告");
                editing.Name.Text = "草稿"; Check(editing.Dirty, "输入变更纳入未保存保护");
                editing.Name.Clear(); editing.RequestClose(); Pump();
                Check(manager.Editor == null && manager.Search.Text == "保留筛选" && Find<ListView>(manager.Dialog) == manager.List, "编辑返回原列表实例、筛选和输入状态"); manager.Dialog.Close();
                DesktopOrganizeRulesDialog rules = new DesktopOrganizeRulesDialog(null, temp, new System.Collections.Generic.Dictionary<string, string>());
                Check(AppWindows.Kind(rules.WindowForTest) == AppWindowKind.Workspace && rules.WindowForTest.ShowInTaskbar, "整理规则也是可找回的长期管理窗口");
                rules.Show(); Pump();
                object originalRules = rules.WindowForTest.Content;
                System.Threading.Tasks.Task<DesktopOrganizeRule> ruleEdit = DesktopOrganizeRuleEditorDialog.Edit(rules.WindowForTest, new DesktopOrganizeRule(), new System.Collections.Generic.Dictionary<string, string>(), true); Pump();
                Check(!ruleEdit.IsCompleted && ReferenceEquals(originalRules, rules.WindowForTest.Content), "整理规则编辑使用同宿主内容页，不替换标题栏或新增窗口");
                Find<ScrollViewer>(rules.WindowForTest).RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(rules.WindowForTest), 0, Key.Escape) { RoutedEvent = Keyboard.KeyDownEvent }); Pump();
                Check(ruleEdit.IsCompleted && ruleEdit.Result == null && rules.WindowForTest.IsVisible, "规则编辑Esc返回缓存管理页，不保存、不关闭工作区"); rules.WindowForTest.Close();

                SettingsWindow settings = new SettingsWindow(null, Settings.Load(temp), null, temp, SettingsWindow.Section.General,
                    delegate { return new Autostart.State(); }, delegate(bool on) { return System.Threading.Tasks.Task.FromResult(new Autostart.Result { Success = true }); });
                w = settings.TestDialog; w.Show(); Pump(); w.UpdateLayout();
                SettingsNavigation nav = (SettingsNavigation)typeof(SettingsWindow).GetField("navigation", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(settings);
                Check(Find<Wpf.Ui.Controls.NavigationView>(w) != null && nav.Current == SettingsWindow.Section.General, "设置真实渲染成熟分类导航，不再长页");
                Check(Find<CheckBox>(w) != null, "分类导航内容宿主实际可见");
                Save(w, "windows-settings-light.png");
                nav.Search.Text = "系统任务栏"; Pump();
                Check(Find<ListBox>(w) != null && Find<ListBox>(w).Items.Count > 0, "设置搜索匹配选项文字，不仅分类名");
                Check(nav.HandleEscape() && nav.Search.Text == "", "Esc先清设置搜索，不关工作区");
                nav.Select(SettingsWindow.Section.Taskbar); Pump(); Check(nav.Current == SettingsWindow.Section.Taskbar, "切分类显示缓存页面");
                nav.Select(SettingsWindow.Section.General); Pump(); Check(settings.TestAutostart != null, "返回常规保留原控件实例与状态");
                w.Width = 620; w.Height = 460; Pump(); Ui.ApplyTheme(Ui.ThemeMode.Dark); Pump();
                Check(Find<Wpf.Ui.Controls.NavigationView>(w).PaneDisplayMode == Wpf.Ui.Controls.NavigationViewPaneDisplayMode.Top, "窄设置窗口使用顶部分类，不挤内容");
                Save(w, "windows-settings-narrow-dark.png");
                Ui.ApplyTheme(Ui.ThemeMode.Light); w.Close();

                TestLaunchEntryWindow(temp);
                TestLaunchEntryScope(temp);
                TestDirectLaunchEntryNavigation(temp);
                TestPanelIdentityTiles(temp);

                w = AppWindows.Create(AppWindowKind.Confirmation); w.Title = "确认"; w.Content = new TextBlock { Text = "安全确认" };
                DialogChrome.Attach(w); w.Show(); Pump(); bar = Find<Wpf.Ui.Controls.TitleBar>(w);
                Check(bar != null && !bar.ShowMinimize && !bar.ShowMaximize && bar.ShowClose, "短时确认统一宿主仅关闭，不提供无法找回的最小化"); w.Close();
                w = AppWindows.Create(AppWindowKind.Recovery); Check(!(w is Wpf.Ui.Controls.FluentWindow), "异常恢复保留无第三方组件的最小原生兜底"); w.Close();

                string repo = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", ".."));
                string[] sources = Directory.GetFiles(Path.Combine(repo, "src", "ui"), "*.cs", SearchOption.AllDirectories);
                Check(sources.Where(p => Path.GetFileName(p) != "AppWindows.cs").All(p => !System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(p), @"new\s+Window\s*[(\{]")),
                    "所有现有及未来普通窗口禁止绕过统一类型工厂");
                foreach (string name in new[] { "PanelWindow.cs", "TriggerWindow.cs", "StartButtonWindow.cs", "MiniTaskbarWindow.cs" })
                {
                    string match = sources.FirstOrDefault(p => string.Equals(Path.GetFileName(p), name, StringComparison.OrdinalIgnoreCase));
                    Check(match != null && File.ReadAllText(match).Contains("AppWindowKind.Overlay"), "专用悬浮类型登记：" + name);
                }
            }
            catch (Exception ex) { Check(false, "窗口回归异常：" + ex); }
            finally
            {
                foreach (Window window in Application.Current.Windows.Cast<Window>().ToArray()) window.Close();
                if (!Path.GetFullPath(temp).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("temp boundary");
                Directory.Delete(temp, true);
            }
            Console.WriteLine("通过 " + passed + " 项，失败 " + failed + " 项"); return failed == 0 ? 0 : 1;
        }
        static double ButtonContrast(Button button)
        {
            SolidColorBrush background = button.Background as SolidColorBrush, foreground = button.Foreground as SolidColorBrush;
            if (background == null || foreground == null || background.Color.A < 255) return 0;
            Color a = background.Color, b = foreground.Color;
            return WallpaperAppearance.Contrast((uint)(a.R << 16 | a.G << 8 | a.B), (uint)(b.R << 16 | b.G << 8 | b.B));
        }
        static T Tagged<T>(DependencyObject node, string tag) where T : FrameworkElement
        {
            T item = node as T; if (item != null && Equals(item.Tag, tag)) return item;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) { T found = Tagged<T>(VisualTreeHelper.GetChild(node, i), tag); if (found != null) return found; }
            return null;
        }
        static Button NamedButton(DependencyObject node, string name)
        {
            Button button = node as Button; if (button != null && System.Windows.Automation.AutomationProperties.GetName(button) == name) return button;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) { Button found = NamedButton(VisualTreeHelper.GetChild(node, i), name); if (found != null) return found; }
            return null;
        }
        static void TestPanelIdentityTiles(string temp)
        {
            string root = Path.Combine(temp, "tile-identity"); Directory.CreateDirectory(root);
            string exe = Path.Combine(root, "original.exe"), hans = Path.Combine(root, "app-hans.exe");
            File.WriteAllBytes(exe, new byte[] { 1 }); File.WriteAllBytes(hans, new byte[] { 2 });
            var owner = new AppItem { Name = "Antigravity", Path = exe, HasCompanionCandidate = true };
            var version = new AppItem { Name = "Magpie", Path = exe, DisplayQualifier = "0.1.4379" };
            var custom = new AppItem { Name = "Antigravity", Path = "clover-entry:preview", LaunchExecutable = hans, EntryPurpose = "汉化启动" };
            var panel = new PanelWindow(root, null, Settings.Load(root));
            var catalog = (Catalog)typeof(PanelWindow).GetField("catalog", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(panel);
            catalog.Apps = new System.Collections.Generic.List<AppItem> { owner, version, custom };
            var make = typeof(PanelWindow).GetMethod("MakeTile", BindingFlags.NonPublic | BindingFlags.Instance);
            Border originalTile = (Border)make.Invoke(panel, new object[] { owner, 0 });
            Border versionTile = (Border)make.Invoke(panel, new object[] { version, 0 });
            Border customTile = (Border)make.Invoke(panel, new object[] { custom, 0 });
            var wrap = new WrapPanel { Margin = new Thickness(16), Background = Ui.Bg }; wrap.Children.Add(originalTile); wrap.Children.Add(versionTile); wrap.Children.Add(customTile);
            Window preview = AppWindows.Create(AppWindowKind.Workspace); preview.Title = "入口标识回归"; preview.Width = 440; preview.Height = 230; preview.Content = wrap; AppWindows.ShowWorkspace("identity-preview", preview); Pump(); preview.UpdateLayout();
            Button badge = Tagged<Button>(originalTile, "companion-entry");
            Check(badge != null && badge.Visibility == Visibility.Visible && badge.ActualWidth >= 24 && badge.IsEnabled
                && System.Windows.Automation.AutomationProperties.GetName(badge).Contains("配套入口"), "配套入口标识是有可访问名称的真实可点击按钮");
            Check(badge.Content is TextBlock && ((TextBlock)badge.Content).Text == "+" && ((TextBlock)badge.Content).ActualWidth > 0, "配套标识文字真实渲染，不能只有空按钮");
            Check(Tagged<TextBlock>(versionTile, "entry-purpose").Text == "0.1.4379" && Tagged<TextBlock>(customTile, "entry-purpose").Text == "汉化启动", "真实磁贴第二行区分版本和汉化用途，不修改名称");
            Save(preview, "panel-identity-tiles-light.png"); Ui.ApplyTheme(Ui.ThemeMode.Dark); Pump(); Save(preview, "panel-identity-tiles-dark.png"); Ui.ApplyTheme(Ui.ThemeMode.Light);
            ((IInvokeProvider)new ButtonAutomationPeer(badge).GetPattern(PatternInterface.Invoke)).Invoke(); Pump();
            Window opened = Application.Current.Windows.Cast<Window>().FirstOrDefault(w => w.Title == "归位 · 启动入口");
            Check(opened != null && opened.IsVisible && !File.Exists(Path.Combine(root, "config", "launch-entries.json")), "点击发现标识打开核对页，不启动目标或自动登记");
            if (opened != null)
            {
                DateTime ready = DateTime.UtcNow.AddSeconds(5);
                while (Find<TextBox>(opened) == null && DateTime.UtcNow < ready) { Pump(); System.Threading.Thread.Sleep(10); }
                Check(Find<TextBox>(opened) != null && Tagged<TextBox>(opened, "entry-original-details") == null,
                    "真实点击单个候选直接预填表单，不经过空管理页");
            }
            if (opened != null) { DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (DateTime.UtcNow < deadline) { Pump(); opened.Close(); if (!opened.IsVisible) break; System.Threading.Thread.Sleep(10); } }
            owner.DisplayQualifier = "2.33.0";
            typeof(PanelWindow).GetMethod("UpdateTilePresentation", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(panel, new object[] { originalTile, owner });
            Check(Tagged<TextBlock>(originalTile, "entry-purpose").Visibility == Visibility.Visible && Tagged<TextBlock>(originalTile, "entry-purpose").Text == "2.33.0", "版本标识变化局部更新原磁贴，不重建控件");
            string alternateExe = Path.Combine(root, "old.exe"); File.WriteAllBytes(alternateExe, new byte[] { 3 });
            var alternate = new AppItem { Name = "Magpie", Path = alternateExe, DisplayQualifier = "0.1.4176" };
            var all = new System.Collections.Generic.List<AppItem> { version, alternate };
            version.ReviewNotice = "隐藏设置不同\n正式入口与登记的原设置均保留。";
            int changed = 0; var versions = new LaunchEntryWindow(root, version, delegate { changed++; }, all, LaunchEntryOpenIntent.Information);
            AppWindows.ShowWorkspace("versions-ui", versions.Dialog); Pump();
            versions.ShowSection(true); Pump();
            DateTime versionDeadline = DateTime.UtcNow.AddSeconds(5); while (versions.IsBusy && DateTime.UtcNow < versionDeadline) { Pump(); System.Threading.Thread.Sleep(10); }
            Button keep = NamedButton(versions.Dialog, "仅在面板保留所选版本…");
            Check(keep != null && keep.IsEnabled && Find<TextBox>(versions.Dialog) != null, "版本选择与来源冲突在同一维护宿主可达");
            ((IInvokeProvider)new ButtonAutomationPeer(keep).GetPattern(PatternInterface.Invoke)).Invoke(); Pump();
            var confirmation = Find<Wpf.Ui.Controls.ContentDialog>(versions.Dialog);
            Check(confirmation != null && AppDialogs.Busy(versions.Dialog), "仅保留版本先用成熟确认说明不删除程序");
            Button primary = (Button)confirmation.Template.FindName("PrimaryButton", confirmation);
            ((IInvokeProvider)new ButtonAutomationPeer(primary).GetPattern(PatternInterface.Invoke)).Invoke(); Pump();
            versionDeadline = DateTime.UtcNow.AddSeconds(5); while ((versions.IsBusy || changed == 0) && DateTime.UtcNow < versionDeadline) { Pump(); System.Threading.Thread.Sleep(10); }
            Check(changed == 1 && File.Exists(alternateExe) && File.Exists(Path.Combine(root, "config", "panel-versions.json")), "真实确认点击保存面板选择并保留版本文件");
            Button restore = NamedButton(versions.Dialog, "恢复这些版本显示"); ((IInvokeProvider)new ButtonAutomationPeer(restore).GetPattern(PatternInterface.Invoke)).Invoke(); Pump();
            versionDeadline = DateTime.UtcNow.AddSeconds(5); while ((versions.IsBusy || changed < 2) && DateTime.UtcNow < versionDeadline) { Pump(); System.Threading.Thread.Sleep(10); }
            PanelAppIdentity.Decorate(all, root);
            Check(changed == 2 && all.All(a => !a.PanelSuppressed), "真实恢复按钮撤销面板版本选择"); versions.Dialog.Close(); Pump();
            catalog.Apps = all; PanelAppIdentity.KeepOnly(root, all, version); PanelAppIdentity.Decorate(all, root);
            Check(alternate.Hidden && alternate.PanelSuppressed && panel.RestoreHidden(alternate), "隐藏列表可恢复被版本选择收起的单项");
            PanelAppIdentity.Decorate(all, root);
            Check(!alternate.PanelSuppressed && !alternate.Hidden, "单项恢复持久撤销版本选择，不被重新加载带回隐藏");
            preview.Close(); panel.Close(); Pump();
        }
        static void Wait(System.Threading.Tasks.Task task)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (!task.IsCompleted && DateTime.UtcNow < deadline) { Pump(); System.Threading.Thread.Sleep(10); }
            if (!task.IsCompleted) throw new TimeoutException("入口操作未完成");
            task.GetAwaiter().GetResult(); Pump();
        }
        static void TestLaunchEntryScope(string temp)
        {
            string root = Path.Combine(temp, "entry-scope"); Directory.CreateDirectory(root);
            string exe = Path.Combine(root, "pycharm.exe"), candidate = Path.Combine(root, "pycharm-hans.exe");
            string foreignExe = Path.Combine(root, "other.exe"), differentVersion = Path.Combine(root, "old.exe");
            foreach (string path in new[] { exe, candidate, foreignExe, differentVersion }) File.WriteAllBytes(path, new byte[] { 1 });
            var current = new AppItem { Name = "PyCharm", Path = exe, ReviewNotice = "当前应用的隐藏设置待核对" };
            var foreign = new AppItem { Name = "Ditto", Path = foreignExe, ReviewNotice = "外部应用说明不应出现" };
            var version = new AppItem { Name = "PyCharm", Path = differentVersion, ReviewNotice = "其他版本说明不应混入当前来源" };
            var all = new System.Collections.Generic.List<AppItem> { foreign, version, current };
            var window = new LaunchEntryWindow(root, current, null, all, LaunchEntryOpenIntent.Manage);
            AppWindows.ShowWorkspace("entry-scope-test", window.Dialog); Pump(); Wait(window.RefreshAsync());
            Check(!window.ShowingInfo && Find<TextBox>(window.Dialog) == null && Find<Expander>(window.Dialog) != null,
                "显式管理页技术信息默认折叠、不挡入口操作");
            Check(window.Entries.Visibility == Visibility.Collapsed && window.Candidates.Items.Count == 1
                && !NamedButton(window.Dialog, "编辑所选").IsEnabled && !NamedButton(window.Dialog, "核对所选候选…").IsEnabled,
                "未添加入口显示空态、不留空列表，无选择动作明确禁用");
            window.Candidates.SelectedIndex = 0;
            window.ShowSection(true); Pump();
            var detail = Tagged<TextBox>(window.Dialog, "entry-review-details");
            Check(window.Reviews.Items.Count == 1 && Equals(window.Reviews.Items[0], current.Name) && detail.Text == current.ReviewNotice,
                "来源核对严格对应当前目标，不混入其他应用或同名其他版本");
            Check(Tagged<TextBox>(window.Dialog, "entry-original-details").Text.Contains(exe), "信息页明确当前应用真实目标并可复制");
            var candidateList = window.Candidates; window.ShowSection(false); Pump();
            Check(ReferenceEquals(candidateList, window.Candidates) && candidateList.IsVisible
                && window.Candidates.SelectedIndex == 0 && NamedButton(window.Dialog, "核对所选候选…").IsEnabled,
                "返回启动方式保留候选控件、选择及动作状态");
            Wait(window.RefreshAsync()); Check(window.Candidates.SelectedIndex == 0, "刷新核对保留当前候选选择");
            window.Dialog.Width = 480; window.Dialog.Height = 440; Pump(); window.Dialog.UpdateLayout();
            Button add = NamedButton(window.Dialog, "添加启动方式…");
            Point position = add.TranslatePoint(new Point(0, 0), (UIElement)window.Dialog.Content);
            Check(add.IsVisible && add.ActualWidth > 0 && position.Y >= 0 && position.Y + add.ActualHeight <= ((FrameworkElement)window.Dialog.Content).ActualHeight,
                "窄窗口常用添加操作固定可达，不被内容滚动挤走");
            Save(window.Dialog, "launch-entry-scope-narrow-light.png");
            window.ShowSection(true); Pump(); Save(window.Dialog, "launch-entry-scope-info-light.png"); window.ShowSection(false); Pump();
            Ui.ApplyTheme(Ui.ThemeMode.Dark); Pump();
            Save(window.Dialog, "launch-entry-scope-narrow-dark.png"); Ui.ApplyTheme(Ui.ThemeMode.Light);
            LaunchEntries.Entry foreignEntry = LaunchEntries.Save(root, new LaunchEntries.Entry { Owner = foreignExe, Name = "其他应用", Purpose = "其他配置",
                Executable = candidate, Directory = root, Arguments = "--existing" }, null);
            window.Edit(null); window.Target.Text = candidate; window.Directory.Text = root; window.Arguments.Text = "--existing";
            Wait(window.SaveAsync());
            Check(window.Dirty && window.Status.Text.Contains("其他应用") && window.Name.Text == current.Name && window.Arguments.Text == "--existing"
                && LaunchEntries.Load(root).Single().Owner == foreignEntry.Owner,
                "跨应用重复不切入外国入口编辑、不改变所属关系且保留当前草稿");
            window.Arguments.Text = "--new"; Wait(window.SaveAsync()); window.Dialog.Close(); Pump();
            LaunchEntryWindow.OpenReviews(root, all, null); Pump();
            Window summary = Application.Current.Windows.Cast<Window>().Single(w => w.Title == "归位 · 应用来源待核对");
            ListBox reviewList = Find<ListBox>(summary); Check(reviewList.Items.Count == 3 && !NamedButton(summary, "查看所选应用").IsEnabled,
                "全局待核对单独汇总，未选择时不默认打开其他应用");
            reviewList.SelectedIndex = 2;
            ((IInvokeProvider)new ButtonAutomationPeer(NamedButton(summary, "查看所选应用")).GetPattern(PatternInterface.Invoke)).Invoke(); Pump();
            Window opened = Application.Current.Windows.Cast<Window>().Single(w => w.Title == "归位 · 启动入口");
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline) { Pump(); opened.Close(); if (!opened.IsVisible) break; System.Threading.Thread.Sleep(10); }
            Check(!opened.IsVisible && summary.IsVisible, "汇总选择打开应用专属窗口，关闭详情仍保留汇总"); summary.Close(); Pump();
        }
        static void WaitReady(LaunchEntryWindow window)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (!window.Ready && DateTime.UtcNow < deadline) { Pump(); System.Threading.Thread.Sleep(10); }
            Check(window.Ready, "当前应用入口后台读取安全完成"); Pump();
        }
        static void TestDirectLaunchEntryNavigation(string temp)
        {
            string root = Path.Combine(temp, "direct-entries"); Directory.CreateDirectory(root);
            string exe = Path.Combine(root, "pycharm64.exe"), helper = Path.Combine(root, "launcher.exe"), hans = Path.Combine(root, "app-hans.exe");
            File.WriteAllBytes(exe, new byte[] { 1 }); File.WriteAllBytes(helper, new byte[] { 2 });
            var app = new AppItem { Name = "PyCharm", Path = exe }; var apps = new System.Collections.Generic.List<AppItem> { app };
            PanelAppIdentity.Decorate(apps, root);
            Check(!app.HasCompanionCandidate && LaunchEntries.Discover(app).Count == 1, "IDE通用辅助只手动核对，不显示+标识");
            var direct = new LaunchEntryWindow(root, app, null, apps); AppWindows.ShowWorkspace("direct-empty", direct.Dialog); WaitReady(direct);
            Check(direct.IsEditing && direct.Target.Text == "" && !direct.Dirty && !direct.AppInfo.IsExpanded,
                "无已添加入口直接空白表单，不自动填内部launcher、无中转页");
            direct.ManualCandidates.IsExpanded = true; Pump();
            Check(direct.Candidates.IsVisible && direct.Candidates.Items.Count == 1 && direct.Target.Text == "",
                "不明辅助程序仍在手动展开核对区可查，不主动填目标"); direct.ManualCandidates.IsExpanded = false;
            direct.Name.Text = "保留草稿"; direct.RequestOpen(LaunchEntryOpenIntent.Add); Pump();
            Check(direct.Name.Text == "保留草稿" && direct.Dirty, "重复进入添加不重置当前草稿");
            var closing = direct.BackAsync(); Pump(); var confirm = Find<Wpf.Ui.Controls.ContentDialog>(direct.Dialog);
            Check(confirm != null && !closing.IsCompleted, "直接表单取消仍先确认未保存");
            confirm.Hide(Wpf.Ui.Controls.ContentDialogResult.None); Wait(closing);
            Check(direct.Dialog.IsVisible && direct.Name.Text == "保留草稿", "取消放弃后保留直接表单输入");
            direct.Edit(null, false); Wait(direct.BackAsync()); Check(!direct.Dialog.IsVisible, "直接添加取消关闭窗口，不退回空列表");
            File.WriteAllBytes(hans, new byte[] { 3 }); PanelAppIdentity.Decorate(apps, root);
            Check(app.HasCompanionCandidate, "独立hans词线索可提示待核对，仍不认证程序");
            direct = new LaunchEntryWindow(root, app, null, apps, LaunchEntryOpenIntent.Companion);
            AppWindows.ShowWorkspace("direct-candidate", direct.Dialog); WaitReady(direct);
            Check(direct.IsEditing && direct.Target.Text == hans && direct.Arguments.Text == "" && !direct.Dirty
                && !File.Exists(Path.Combine(root, "config", "launch-entries.json")), "单个配套候选直接预填、不猜参数、不自动保存或运行");
            direct.Arguments.Text = "--draft"; direct.ShowSection(true); Pump();
            Check(direct.IsEditing && direct.Arguments.Text == "--draft" && Tagged<TextBox>(direct.Dialog, "entry-original-details") != null,
                "表单内展开当前应用信息不切页面、不丢输入"); direct.ShowSection(false);
            direct.Dialog.Width = 480; direct.Dialog.Height = 460; Pump();
            Button save = NamedButton(direct.Dialog, "保存面板入口");
            Point location = save.TranslatePoint(new Point(0, 0), (UIElement)direct.Dialog.Content);
            Check(save.IsVisible && location.Y + save.ActualHeight <= ((FrameworkElement)direct.Dialog.Content).ActualHeight,
                "直接窄表单保存与取消固定底部可达");
            Save(direct.Dialog, "launch-entry-direct-light.png"); Ui.ApplyTheme(Ui.ThemeMode.Dark); Pump(); Save(direct.Dialog, "launch-entry-direct-dark.png"); Ui.ApplyTheme(Ui.ThemeMode.Light);
            Wait(direct.SaveAsync()); Check(direct.IsEditing && !direct.Dirty && direct.Entries.Items.Count == 1, "首次保存后保持同入口编辑，不跳空管理页");
            Wait(direct.BackAsync());
            direct = new LaunchEntryWindow(root, app, null, apps); AppWindows.ShowWorkspace("direct-one", direct.Dialog); WaitReady(direct);
            Check(direct.IsEditing && direct.Arguments.Text == "--draft", "仅一个已添加入口直接编辑已有配置");
            Wait(direct.ShowManagementAsync());
            ((IInvokeProvider)new ButtonAutomationPeer(NamedButton(direct.Dialog, "添加启动方式…")).GetPattern(PatternInterface.Invoke)).Invoke(); Pump();
            Check(direct.IsEditing && direct.Target.Text == "", "列表添加按钮直接空白表单，不误填已发现候选");
            Wait(direct.BackAsync()); Check(direct.Dialog.IsVisible && !direct.IsEditing, "从管理页进入的表单返回缓存原列表"); direct.Dialog.Close();
            LaunchEntries.Save(root, new LaunchEntries.Entry { Owner = exe, Name = app.Name, Purpose = "第二配置", Executable = hans, Arguments = "--second", Directory = root }, null);
            direct = new LaunchEntryWindow(root, app, null, apps); AppWindows.ShowWorkspace("direct-multiple", direct.Dialog); WaitReady(direct);
            Check(!direct.IsEditing && direct.Entries.Items.Count == 2, "多个已添加入口才默认显示管理列表"); direct.Dialog.Close(); Pump();
            string otherHint = Path.Combine(root, "second-hans.exe"); File.WriteAllBytes(otherHint, new byte[] { 4 });
            direct = new LaunchEntryWindow(root, app, null, apps, LaunchEntryOpenIntent.Companion);
            AppWindows.ShowWorkspace("direct-multiple-candidates", direct.Dialog); WaitReady(direct);
            Check(!direct.IsEditing && direct.Candidates.SelectedIndex == -1 && direct.Target.Text == "",
                "多个配套候选先由用户选择，不随意预填首项"); direct.Dialog.Close(); Pump();
        }
        static void TestLaunchEntryWindow(string temp)
        {
            string directory = Path.Combine(temp, "entries"); Directory.CreateDirectory(directory);
            string exe = Path.Combine(directory, "base.exe"), candidate = Path.Combine(directory, "launcher-hans.exe");
            File.WriteAllBytes(exe, new byte[] { 1 }); File.WriteAllBytes(candidate, new byte[] { 2 });
            var app = new AppItem { Name = "测试应用", Path = exe };
            int changed = 0;
            var entries = new LaunchEntryWindow(directory, app, delegate { changed++; });
            AppWindows.ShowWorkspace("entry-tests", entries.Dialog); Pump(); Wait(entries.RefreshAsync());
            Check(AppWindows.Kind(entries.Dialog) == AppWindowKind.Workspace && entries.Dialog.ShowInTaskbar && entries.Dialog.Owner == null, "独立入口管理使用可找回非模态宿主");
            Check(entries.Candidates.Items.Count == 1 && entries.Entries.Items.Count == 0 && changed == 0, "打开只发现候选，不自动登记或执行");
            Check(AppWindows.ActivateWorkspace("entry-tests"), "独立入口工作区可复用已有窗口");
            entries.Edit(null); entries.Name.Text = "测试应用"; entries.Purpose.Text = "汉化启动";
            entries.Target.Text = candidate; entries.Arguments.Text = "--profile Work"; entries.Directory.Text = directory;
            var saving = entries.SaveAsync();
            Check(entries.IsBusy && entries.Target.IsReadOnly && entries.Arguments.IsReadOnly, "后台保存锁住冲突输入，避免快照覆盖后续编辑");
            entries.Dialog.Close(); Check(entries.Dialog.IsVisible, "后台保存期间关闭等待安全收尾");
            Wait(saving);
            Check(entries.Entries.Items.Count == 1 && changed == 1 && !entries.Dirty, "确认保存后才新增入口，面板收到刷新通知");
            entries.Edit(null); entries.Name.Text = "另一个名字"; entries.Purpose.Text = "重复用途";
            entries.Target.Text = candidate; entries.Arguments.Text = "--profile Work"; entries.Directory.Text = directory;
            Wait(entries.SaveAsync());
            Check(entries.Entries.Items.Count == 1 && changed == 1 && entries.Arguments.Text == "--profile Work" && entries.Purpose.Text == "汉化启动"
                && entries.Status.Text.Contains("已转到已有入口") && !entries.Dirty, "重复添加转到已有入口且不写新名称、不新增磁贴");
            entries.Edit((LaunchEntries.Entry)entries.Entries.Items[0]);
            Check(entries.Arguments.Text == "--profile Work" && entries.Purpose.Text == "汉化启动", "编辑恢复原参数和用途输入");
            entries.Target.Text = Path.Combine(directory, "missing.exe"); Wait(entries.SaveAsync());
            Check(entries.Dirty && entries.Target.Text.EndsWith("missing.exe") && entries.Status.Text.StartsWith("未保存") && changed == 1, "保存失败保留输入，不刷新为成功");
            var leaving = entries.BackAsync(); Pump();
            var confirm = Find<Wpf.Ui.Controls.ContentDialog>(entries.Dialog);
            Check(confirm != null && !leaving.IsCompleted, "未保存返回使用成熟宿主确认");
            confirm.Hide(Wpf.Ui.Controls.ContentDialogResult.None); Wait(leaving);
            Check(entries.Dirty && entries.Target.Text.EndsWith("missing.exe") && entries.Dialog.IsVisible, "取消放弃保留编辑及工作区");
            entries.Target.Text = candidate; entries.Purpose.Text = "工作配置"; Wait(entries.SaveAsync());
            Check(entries.Entries.Items.Count == 1 && changed == 2, "编辑更新同一身份，不新增默认或替代入口");
            entries.Edit((LaunchEntries.Entry)entries.Entries.Items[0]);
            entries.Dialog.Width = 460; entries.Dialog.Height = 460; entries.Dialog.UpdateLayout(); Pump();
            Save(entries.Dialog, "launch-entries-light.png"); Ui.ApplyTheme(Ui.ThemeMode.Dark); Pump();
            Check(!Ui.Fg.IsFrozen && entries.Target.ActualWidth > 0, "窄入口表单仍可用，切深色不冻结主题");
            Save(entries.Dialog, "launch-entries-narrow-dark.png"); Ui.ApplyTheme(Ui.ThemeMode.Light);
            Wait(entries.BackAsync()); entries.Dialog.Close(); Pump();
            Check(!AppWindows.ActivateWorkspace("entry-tests"), "关闭解除独立入口工作区登记");
            var catalog = new Catalog(); catalog.Apps.Add(app); LaunchEntries.Apply(catalog, directory);
            var custom = catalog.Apps.Single(LaunchEntries.IsCustom);
            var search = new SearchResultList(new StackPanel()); search.CatalogProvider = delegate { return catalog.Apps; };
            var matches = (System.Collections.Generic.List<SearchResult>)typeof(SearchResultList).GetMethod("MatchCatalog", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(search, new object[] { "工作配置" });
            Check(matches.Count == 1 && matches[0].Path == custom.Path && matches[0].Name.Contains("工作配置"), "真实搜索按用途找到独立入口");
            catalog.Apps.Add(new AppItem { Name = custom.Name, Path = "clover-entry:other", LaunchExecutable = candidate, EntryPurpose = custom.EntryPurpose });
            matches = (System.Collections.Generic.List<SearchResult>)typeof(SearchResultList).GetMethod("MatchCatalog", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(search, new object[] { "工作配置" });
            typeof(SearchResultList).GetMethod("RenderMerged", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(search, new object[] { matches, null, "工作配置", true });
            Check(search.ShownCount == 2, "实际行渲染保留同名用途的不同独立身份"); catalog.Apps.RemoveAt(catalog.Apps.Count - 1);
            string actual = (string)typeof(SearchResultList).GetMethod("ActualPath", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(search, new object[] { custom.Path });
            Check(actual == candidate, "搜索复制和定位解析真实目标，不暴露虚拟身份路径");
            custom.Hidden = true;
            matches = (System.Collections.Generic.List<SearchResult>)typeof(SearchResultList).GetMethod("MatchCatalog", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(search, new object[] { "工作配置" });
            Check(matches.Count == 0, "独立入口隐藏语义仍覆盖搜索"); search.Shutdown();
        }
        sealed class StartupManagerUiTestPlatform : StartupManager.IPlatform
        {
            public StartupManager.Inventory Scan() { return new StartupManager.Inventory(); }
            public StartupManager.Entry Read(StartupManager.Entry entry) { return entry; }
            public void SetEnabled(StartupManager.Entry entry, bool enabled) { throw new InvalidOperationException("Read-only test"); }
        }
    }
}
