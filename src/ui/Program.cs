using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace Clover
{
    static class Program
    {
        const string MutexName = "CloverStart_SingleInstance_7f3a9c";
        const string ShowEventName = "CloverStart_ShowPanel_7f3a9c";
        const string ExitEventName = "CloverStart_Exit_7f3a9c";

        [STAThread]
        static void Main(string[] args)
        {
            UiDependencies.Ensure();
            // 自有任务运行器在日志、单实例及桌面接管之前运行，无界面、不启动归位面板。
            if (args != null && args.Length == 2 && args[0] == "--startup-run")
            { Environment.ExitCode = ManagedStartup.Run(args[1]); return; }
            // 指定项目授权辅助进程：在日志、迁移、单实例、系统接管之前退出。
            if (args != null && args.Length == 2 && args[0] == "--startup-change")
            {
                Environment.ExitCode = StartupElevation.RunHelper(args[1]);
                return;
            }
            // Embedded full license keeps single-file distribution compliant.
            if (args != null && Array.Exists(args, delegate(string a) { return a == "--licenses"; }))
            {
                System.Reflection.Assembly assembly = typeof(Program).Assembly;
                using (Stream stream = assembly.GetManifestResourceStream("CloverStart.MaterialColors.License.txt"))
                using (StreamReader reader = stream == null ? null : new StreamReader(stream))
                    if (reader != null) MessageBox.Show(reader.ReadToEnd(), AppBrand.Text("四叶草 · Material Color Utilities · Apache-2.0"));
                foreach (string name in new[] { "WPF-UI-MIT.txt", "DotNet-MIT.txt" })
                    using (Stream stream = assembly.GetManifestResourceStream("CloverStart.Licenses." + name))
                    using (StreamReader reader = stream == null ? null : new StreamReader(stream))
                        if (reader != null) MessageBox.Show(reader.ReadToEnd(), "归位 · " + name);
                return;
            }
            Stopwatch startupWatch = Stopwatch.StartNew();
            bool rescan = false;
            bool show = false;
            bool exitRequest = false;
            bool forceSafeMode = false;
            bool restoreOnly = false;
            bool resetAll = false;
            bool resetKeepConfig = false;
            bool enableAutostart = false;
            bool disableAutostart = false;
            bool startMenuEntry = false;
            bool showRestoreResult = false;
            bool guard = false;
            int guardPid = 0;
            string guardBaseDir = null;
            string guardStopEvent = null;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Compare(a, "--rescan", true) == 0) rescan = true;
                else if (string.Compare(a, "--show", true) == 0) show = true;
                else if (string.Compare(a, "--exit", true) == 0) exitRequest = true;
                else if (string.Compare(a, "--safe-mode", true) == 0) forceSafeMode = true;
                else if (string.Compare(a, "--restore-system", true) == 0) restoreOnly = true;
                else if (string.Compare(a, "--reset-all", true) == 0) resetAll = true;
                else if (string.Compare(a, "--keep-config", true) == 0) resetKeepConfig = true;
                else if (string.Compare(a, "--enable-autostart", true) == 0) enableAutostart = true;
                else if (string.Compare(a, "--disable-autostart", true) == 0) disableAutostart = true;
                else if (string.Compare(a, "--add-start-menu", true) == 0) startMenuEntry = true;
                else if (a == "--profile-restore-result") showRestoreResult = true;
                else if (string.Compare(a, "--guard", true) == 0)
                {
                    guard = true;
                    if (i + 1 < args.Length) int.TryParse(args[i + 1], out guardPid);
                    if (i + 2 < args.Length) guardBaseDir = args[i + 2];
                    if (i + 3 < args.Length) guardStopEvent = args[i + 3];
                }
            }

            // ---------- 程序根目录 ----------
            // 两种分发形态都要支持：
            //   A. 免安装包：exe 在 <根>\app\ 下，根目录放 config\ 和 res\  → 取上一级
            //   B. 单文件 exe：exe 直接放在任意目录，config\ 和 res\ 与它同级 → 取 exe 所在目录
            // 判定依据：exe 所在目录名是 "app" 就用上一级，否则用当前目录。
            string exeDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            string baseDir;
            if (string.Equals(Path.GetFileName(exeDir), "app", StringComparison.OrdinalIgnoreCase))
            {
                baseDir = Path.GetFullPath(Path.Combine(exeDir, ".."));
            }
            else
            {
                baseDir = exeDir;
            }

            // ---------- 日志接线（必须在任何 core 层调用之前）----------
            // core 层只依赖 Log 抽象，真实实现（error.log / clover.log）在这里注入。
            // 这样 core 层保持零 WPF 依赖，可以单独编译成 DLL。
            Log.Wire(
                delegate(string msg) { ErrorLog.Log(msg); },
                delegate(string msg) { ErrorLog.Warn(msg); },
                delegate(Exception ex, string where) { ErrorLog.Hook(ex, where); },
                delegate(string dir) { ErrorLog.Init(dir); },
                delegate(string msg) { ErrorLog.Diagnostic(msg); });
            Settings.Warn = delegate(string msg) { ErrorLog.Warn(msg); };
            CategoryOverrides.Warn = delegate(string msg) { ErrorLog.Warn(msg); };
            JsonIO.Warn = delegate(string msg) { ErrorLog.Warn(msg); };

            if (startMenuEntry)
            {
                try { PanelStartShortcut.Install(typeof(Program).Assembly.Location); }
                catch (Exception ex)
                {
                    if (!show) Environment.ExitCode = 1;
                    else MessageBox.Show("未能添加开始菜单入口：" + ex.GetBaseException().Message, "归位");
                }
                if (!show) return;
            }

            // ---------- 只切换开机自启然后退出（安装/维护脚本用） ----------
            // 放在单实例锁之前：程序已经运行时，维护命令也必须能完成，不能被
            // “通知现有实例显示面板”的分支吃掉。
            if (enableAutostart || disableAutostart)
            {
                ErrorLog.Init(baseDir);
                Autostart.Result result = enableAutostart
                    ? Autostart.Enable(Autostart.ExecutablePath(baseDir))
                    : Autostart.Disable();
                if (result.Success) ErrorLog.Log(result.Message);
                else ErrorLog.Warn(result.Message);
                Environment.ExitCode = result.Success ? 0 : 1;
                return;
            }

            // ---------- 看门狗模式：无界面，只等主进程退出后还原系统状态 ----------
            if (guard)
            {
                Guard.Run(guardPid, string.IsNullOrEmpty(guardBaseDir) ? baseDir : guardBaseDir,
                    guardStopEvent);
                return;
            }

            // ---------- 一键回滚所有系统改动然后退出 ----------
            if (resetAll)
            {
                Log.Init(baseDir);
                TaskbarVisibility.Init(baseDir);
                SystemState.Init(baseDir);
                int failed = 1;
                try
                {
                    failed = ResetAll.Run(baseDir, resetKeepConfig);
                }
                catch (Exception ex)
                {
                    ErrorLog.Hook(ex, "一键回滚");
                    try { Console.Error.WriteLine("一键回滚失败: " + ex.Message); } catch { }
                }
                Environment.Exit(failed == 0 ? 0 : 1);
                return;
            }

            // ---------- 只还原系统状态然后退出（紧急恢复用） ----------
            if (restoreOnly)
            {
                ErrorLog.Init(baseDir);
                TaskbarVisibility.Init(baseDir);
                SystemState.Init(baseDir);
                TaskbarVisibility.RecoverLeftover(baseDir, "--restore-system");
                TaskbarVisibility.RestoreSystemState("--restore-system");
                ErrorLog.Log(BuildInfo.Describe + " 已还原系统状态（--restore-system）");
                return;
            }

            // ---------- 只扫描 ----------
            if (rescan)
            {
                ErrorLog.Init(baseDir);
                IconCache.Init(baseDir);
                ErrorLog.Log(BuildInfo.Describe + " 手动扫描 (--rescan)");
                AppScan.Run(baseDir);
                return;
            }

            bool created;
            Mutex instanceMutex = new Mutex(true, MutexName, out created);
            if (!created)
            {
                // 已经有实例在运行：只发信号给它，然后自己退出。
                //
                // --exit 走优雅退出（触发正常的 OnExit 清理），
                // 这样 dev-run.ps1 重启程序时不会累积假的"异常退出"计数
                // ——强杀 3 次就会误触发安全模式。
                try
                {
                    using (EventWaitHandle ev = EventWaitHandle.OpenExisting(
                        exitRequest ? ExitEventName : ShowEventName))
                    {
                        ev.Set();
                    }
                }
                catch { }
                GC.KeepAlive(instanceMutex);
                return;
            }

            // 没有实例在跑、但用户要的是"退出"：无事可做
            if (exitRequest)
            {
                GC.KeepAlive(instanceMutex);
                return;
            }

            AppWatcher watcher = null;
            MiniTaskbarWindow miniBar = null;
            EventWaitHandle showEvent = null, exitEvent = null;
            try
            {
                ErrorLog.Init(baseDir);
                FileOperationLifetime.Init(baseDir);
                Native.Diagnostic = delegate(string msg) { ErrorLog.Diagnostic(msg); };
                IconCache.Init(baseDir);
                SystemState.Init(baseDir);
                TaskbarVisibility.Init(baseDir);
                CrashGuard.Init(baseDir);
                WatchdogResume.Init(baseDir);
                Settings.Warn = delegate(string msg) { ErrorLog.Warn(msg); };

                ErrorLog.Log(BuildInfo.Describe + " 启动，目录 " + baseDir);

                // ---------- 1) 先还原上次残留的系统状态（在任何窗口创建之前） ----------
                TaskbarVisibility.RecoverLeftover(baseDir, "启动");

                // 清理上次遗留的"看门狗已还原"标记：新一次运行重新计数
                WatchdogResume.Cleanup(baseDir);

                // ---------- 2) 运行标记：处理上次是否正常退出 ----------
                // 必须在 ShouldEnterSafeMode 之前，因为残留标记会补记一次异常退出。
                // 注意：看门狗拉起的还原不算异常退出（那条路径不经过这里）。
                CrashGuard.BeginRun();

                // ---------- 3) 崩溃循环保护 ----------
                string migrationRecovery = DeskMigrationJournal.Recover(baseDir);
                if (migrationRecovery != null) ErrorLog.Warn(migrationRecovery);
                if (ProfileBackup.HasPending(baseDir))
                {
                    string restoredProfile;
                    try { restoredProfile = ProfileBackup.ApplyQueued(baseDir); }
                    catch (Exception ex) { restoredProfile = "备份尚未恢复：" + ex.Message; }
                    if (restoredProfile != null && restoredProfile.StartsWith("备份尚未恢复", StringComparison.Ordinal))
                    { ProfileBackup.RecordIssue(baseDir, restoredProfile); ErrorLog.Warn(restoredProfile); }
                }
                Settings settings = Settings.Load(baseDir);
                bool safeMode = migrationRecovery != null || forceSafeMode || settings.SafeMode || CrashGuard.ShouldEnterSafeMode(baseDir, forceSafeMode);
                if (safeMode)
                {
                    // 安全模式下强制关闭所有会动系统状态的功能。
                    //
                    // **不再改写 settings 的字段**（原来是 settings.MiniTaskbar = false 等）。
                    // 原因：Save() 会写全部字段，而安全模式期间用户只要动任意一个设置，
                    // 那几项降级就会被永久固化进 settings.json —— 其中
                    // fullscreenDetect / hoverReveal 没有界面开关，一旦固化就永久失效。
                    // 现在改为只置运行时门控，用户的偏好原封不动留在文件里，
                    // 消费方读 Effective* 系列即可（见 Settings.cs 的说明）。
                    Settings.SafeModeActive = true;

                    TaskbarVisibility.RestoreSystemState("进入安全模式");
                    ErrorLog.Warn("进入安全模式：不隐藏任务栏、不启用迷你任务栏、不移动桌面快捷方式、不做全屏检测。"
                        + "（2 分钟内连续异常退出 " + 3 + " 次触发，或用 --safe-mode 强制）"
                        + "。你的设置没被改动，退出安全模式后即恢复。");
                }

                // ---------- 4) 应用主题（必须在任何窗口创建之前）----------
                // 颜色刷子是全局对象，窗口构造时就把它们挂到控件上了；
                // 这里先定好颜色，后续所有窗口一建出来就是对的。
                Ui.ApplyTheme(Ui.ParseTheme(settings.Theme));

                // 自定义强调色（settings.glassAccent）：空 = 用主题默认
                byte ar, ag, ab;
                if (!string.IsNullOrEmpty(settings.GlassAccent)
                    && Settings.TryParseHexColor(settings.GlassAccent, out ar, out ag, out ab))
                {
                    Ui.SetAccentOverride(System.Windows.Media.Color.FromRgb(ar, ag, ab));
                }
                ErrorLog.Log("主题: " + Ui.ThemeDisplayName(Ui.ParseTheme(settings.Theme))
                    + "（实际应用 " + Ui.ThemeDisplayName(Ui.AppliedTheme) + "）");

                Application app = new Application();
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                ErrorLog.Bind(app, delegate { OnExit(baseDir, watcher, miniBar); });

                // 所有退出路径统一走 RestoreSystemState + 清除运行标记
                app.Exit += delegate { OnExit(baseDir, watcher, miniBar); };
                app.SessionEnding += delegate
                {
                    TaskbarVisibility.RestoreSystemState("会话结束");
                    CrashGuard.EndRun("会话结束");
                };

                showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
                exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);

                TriggerWindow trigger = new TriggerWindow(baseDir, settings);
                PanelWindow panel = null;
                watcher = new AppWatcher(baseDir, null, settings);

                Func<MiniTaskbarWindow> ensureMiniBar = delegate
                {
                    if (miniBar != null) return miniBar;

                    MiniTaskbarWindow createdBar = new MiniTaskbarWindow();
                    createdBar.Enabled = settings.EffectiveMiniTaskbar;
                    miniBar = createdBar;
                    if (panel != null) panel.AttachMiniBar(createdBar);

                    OverlayGate.Register(createdBar,
                        delegate { return TaskbarGeometry.MiniBarRectPx(createdBar.Count); },
                        delegate { return createdBar.Count > 0; }, null);
                    return createdBar;
                };

                // 开机关键路径只创建四叶草按钮。完整主面板（目录合并、虚拟桌面、
                // 背景与磁贴树）以及当前为空的迷你任务栏，都在第一次使用时再建。
                Func<PanelWindow> ensurePanel = delegate
                {
                    if (panel != null) return panel;

                    Stopwatch panelWatch = Stopwatch.StartNew();
                    PanelWindow createdPanel = new PanelWindow(baseDir, trigger, settings);

                    createdPanel.AttachMiniBarFactory(ensureMiniBar);
                    createdPanel.AttachWatcher(watcher);

                    panel = createdPanel;
                    watcher.AttachPanel(createdPanel);
                    trigger.AttachPanel(createdPanel);

                    panelWatch.Stop();
                    ErrorLog.Log("主面板首次加载完成，用时 " + panelWatch.ElapsedMilliseconds + "ms");
                    return createdPanel;
                };
                trigger.AttachPanelFactory(ensurePanel);

                // 全屏视频/游戏时隐藏悬浮按钮，鼠标移到按钮位置再临时显示
                OverlayGate.HoldVisible = delegate { return panel != null && panel.IsVisible; };
                OverlayGate.Enabled = settings.EffectiveFullscreenDetect;
                OverlayGate.HoverReveal = settings.EffectiveHoverReveal;
                OverlayGate.Register(trigger,
                    delegate { return trigger.ActualWindowRectPx(); },
                    delegate { return true; }, null);
                OverlayGate.Start();

                app.Startup += delegate
                {
                    // 先让四叶草按钮完成首帧，再启动监听与自检。
                    // 这些功能仍在启动后立即生效，只是不再阻塞可见反馈。
                    app.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
                    {
                        if (ErrorLog.ShuttingDown) return;
                        watcher.Start();
                        // 旧版使用启动文件夹快捷方式，会被 Explorer 分批延迟。
                        // 首帧后在后台升级为零延迟的用户登录计划任务；新任务
                        // 注册和回读校验成功前绝不删除旧快捷方式。
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            Autostart.Result migration = Autostart.MigrateLegacy(
                                Autostart.ExecutablePath(baseDir));
                            if (!migration.Success || migration.UsingLegacyFallback)
                                ErrorLog.Warn(migration.Message);
                            else if (migration.Changed)
                                ErrorLog.Log(migration.Message);
                        });
                        // 不提前创建任何 WPF 面板对象；只在首帧后预读纯数据目录。
                        CatalogPreloader.WarmAsync(baseDir);
                        SystemSearch.WarmAsync();
                        ResourceWatch.Start();
                        ResourceWatch.Check();
                        if (safeMode) ShowSafeModeTip();
                        if (migrationRecovery != null) MessageBox.Show(migrationRecovery + "\r\n\r\n已进入安全模式；桌面收纳当前只读，不自动创建目录或改写根目录。请先核对新旧目录和记录。", "目录迁移需要核对", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }));
                };

                // 稳定运行 5 分钟后清除崩溃计数
                StartStableTimer();

                Thread waiter = new Thread(delegate()
                {
                    WaitHandle[] events = new WaitHandle[] { showEvent, exitEvent };
                    while (true)
                    {
                        try
                        {
                            // WaitAny 返回下标：0 = 显示面板，1 = 请求退出
                            int which = WaitHandle.WaitAny(events);
                            if (ErrorLog.ShuttingDown) return;
                            if (which == 1)
                            {
                                // 优雅退出：走 Shutdown 才会触发 app.Exit -> OnExit 清理，
                                // 清除运行标记，下次启动不算异常退出。
                                app.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(delegate
                                {
                                    Ui.Log("收到 --exit 请求，正常退出");
                                    Application.Current.Shutdown();
                                }));
                                return;
                            }
                            app.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(delegate
                            {
                                if (ErrorLog.ShuttingDown) return;
                                trigger.ShowPanel();
                            }));
                        }
                        catch { if (ErrorLog.ShuttingDown) return; }
                    }
                });
                waiter.IsBackground = true;
                waiter.Start();

                trigger.Show();
                startupWatch.Stop();
                ErrorLog.Log(AppBrand.Text("启动就绪：四叶草按钮已显示，用时 ")
                    + startupWatch.ElapsedMilliseconds + "ms；主面板将在首次打开时加载");
                if (showRestoreResult) trigger.ShowRestoreSettings();
                else if (show) trigger.ShowPanel();

                app.Run();
            }
            catch (Exception ex)
            {
                ErrorLog.ShuttingDown = true;
                FileOps.RequestShutdown();
                ErrorLog.Hook(ex, "启动");
                CrashGuard.RecordCrash();
                TaskbarVisibility.RestoreSystemState("启动失败");
                try
                {
                    MessageBox.Show(
                        AppBrand.Text("四叶草启动失败：") + ex.Message + Environment.NewLine +
                        "版本 " + BuildInfo.Version + Environment.NewLine +
                        "详细信息已写入 config\\error.log",
                        AppBrand.Text("四叶草"));
                }
                catch { }
            }
            finally
            {
                // 最后一道保险：无论怎么退出都还原系统状态
                OnExit(baseDir, watcher, miniBar);
                // UI is already closed. Give submitted batches a bounded opportunity
                // to persist results, then release the single-instance lock BEFORE restart.
                bool drained = FileOperationLifetime.WaitForPending(2000);
                if (!drained) ErrorLog.Warn("退出时搬运、删除或撤销仍未返回；记录保留在 config\\file-operation-state.json，请核对原位置、目标和回收站，不会自动重试");
                if (exitEvent != null) Cleanup(delegate { exitEvent.Set(); });
                if (showEvent != null) showEvent.Dispose();
                if (exitEvent != null) exitEvent.Dispose();
                try { instanceMutex.ReleaseMutex(); } catch { }
                instanceMutex.Dispose();
                string restartArgs = ErrorLog.Recovery.RestartRequested ? "--safe-mode --show"
                    : ProfileBackup.RestartRequested ? "--show --profile-restore-result" : null;
                if (restartArgs != null && drained)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(typeof(Program).Assembly.Location, restartArgs)
                        { UseShellExecute = false, WorkingDirectory = exeDir });
                    }
                    catch (Exception ex) { ErrorLog.Hook(ex, "重新启动归位失败"); }
                }
                else if (restartArgs != null)
                {
                    try { MessageBox.Show("文件操作尚未返回，已退出但未自动重启。请核对记录和文件位置，再手动打开归位。", "未自动重启", MessageBoxButton.OK, MessageBoxImage.Warning); } catch { }
                }
            }
        }

        /// <summary>统一的退出清理：停监听、还原系统状态、清除运行标记。</summary>
        static void OnExit(string baseDir, AppWatcher watcher, MiniTaskbarWindow miniBar)
        {
            // 先禁止迟到回调和新文件操作，再逐项清理；某项失败不能跳过系统还原。
            ErrorLog.ShuttingDown = true;
            FileOps.RequestShutdown();
            Cleanup(OverlayGate.Stop);
            if (watcher != null) Cleanup(watcher.Stop);
            if (miniBar != null) Cleanup(miniBar.StopRefresh);
            Cleanup(ResourceWatch.Stop);
            Cleanup(delegate { TaskbarVisibility.RestoreSystemState("程序退出"); });
            Cleanup(Guard.Stop);
            Cleanup(Heartbeat.Stop);
            Cleanup(delegate { Heartbeat.Cleanup(baseDir); });
            // 已经记录的崩溃历史保留；只清除运行标记，避免下次启动重复计数。
            Cleanup(delegate { CrashGuard.EndRun(ErrorLog.Recovery.IsFaulted ? "界面异常后退出" : "程序退出"); });
        }

        static void Cleanup(Action action)
        {
            try { action(); } catch (Exception ex) { ErrorLog.Warn("退出清理失败: " + ex.Message); }
        }

        /// <summary>安全模式提示：弹一次，告知已降级运行。</summary>
        static void ShowSafeModeTip()
        {
            try
            {
                MessageBox.Show(
                    AppBrand.Text("四叶草已进入【安全模式】。\n\n")
                    + "原因：2 分钟内连续异常退出 3 次，或使用了 --safe-mode。\n\n"
                    + "安全模式下已自动关闭：\n"
                    + "  · 隐藏系统任务栏\n"
                    + "  · 迷你任务栏\n"
                    + "  · 自动移走桌面快捷方式\n"
                    + "  · 全屏检测与悬停唤出\n\n"
                    + "面板和按钮仍可正常使用。稳定运行 5 分钟后会自动解除。\n"
                    + "详细日志见 config\\error.log",
                    AppBrand.Text("四叶草 · 安全模式"));
            }
            catch { }
        }

        /// <summary>稳定运行 5 分钟后清除崩溃计数。</summary>
        static void StartStableTimer()
        {
            try
            {
                DispatcherTimer t = new DispatcherTimer();
                t.Interval = TimeSpan.FromSeconds(CrashGuard.StableSeconds);
                t.Tick += delegate
                {
                    t.Stop();
                    if (ErrorLog.ShuttingDown) return;
                    CrashGuard.MarkStable();
                };
                t.Start();
            }
            catch { }
        }
    }
}
