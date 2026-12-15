using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>
    /// 主面板。为便于排查，按职责拆成 partial 文件：
    ///   PanelWindow.cs         窗口生命周期、显示/隐藏、布局存取、启动应用
    ///   PanelWindow.Ui.cs      控件搭建（BuildUi 及通用小控件）
    ///   PanelWindow.Nav.cs     分类切换、键盘导航与内容层协调
    ///   PanelWindow.Search.cs  搜索防抖与搜索状态
    ///   PanelWindow.Tiles.cs   应用磁贴渲染、图标与右键菜单
    ///   PanelWindow.TileDrag.cs 磁贴拖拽排序与动画
    ///   PanelWindow.Desks.cs   桌面收纳与自定义桌面
    ///   PanelWindow.Tasks.cs   左侧“任务栏”列表（当前打开的窗口）
    ///   PanelWindow.Data.cs    目录/配置加载、刷新、对外接口
    /// </summary>
    partial class PanelWindow : Window
    {
        public void ShowPanel()
        {
            // 抑制窗口必须在 Show() 之前武装：Show() 会同步派发 Deactivated，
            // 之前放在 Show() 之后赋值，导致第一次 Deactivated 完全绕过抑制、面板秒收。
            suppressDeactivate = DateTime.Now.AddMilliseconds(600);

            // 清空搜索框会触发 TextChanged -> OnSearchChanged -> RenderApps，
            // 所以先解除事件、清空、再重挂，避免每次打开面板都强制重建全部磁贴。
            if (current != SoftwareCategory && searchBox != null && searchBox.Text.Length > 0)
            {
                searchSuppress = true;
                try { searchBox.Text = ""; }
                finally { searchSuppress = false; }
                if (IsDeskTab(current))
                {
                    if (deskView != null) deskView.ApplyFilter("");
                    if (pinnedFilesView != null) pinnedFilesView.ApplyFilter("");
                    UpdateDeskFooter();
                }
                else
                {
                    if (searchDebounce != null) searchDebounce.Stop();
                    if (searchResults != null) searchResults.Clear();
                    ShowContentLayer(ContentLayer.Tiles);
                    UpdateContextChrome();
                    RefreshFooterCount(false);
                    if (renderedTiles.Count == 0) RenderApps();
                }
            }
            if (IsDeskTab(current) && pinnedFilesView != null)
                pinnedFilesView.RefreshAvailability();
            if (searchHint != null) searchHint.Visibility = searchBox == null || searchBox.Text.Length == 0
                ? Visibility.Visible : Visibility.Collapsed;

            if (!IsVisible)
            {
                // 首次显示前才定位：此时 TaskbarGeometry 已探测完毕
                if (needPosition)
                {
                    // 注意：这里**不清** needPosition。
                    // 首次定位用的是估算几何值（UIA 探测是异步的，还没回来），
                    // 要让 GeometryRefined 回调有机会再精修一次。
                    // 用户手动拖动面板时 SaveLayout 才把 needPosition 清掉。
                    PositionPanel();
                }
                Opacity = Ui.ReducedMotion ? 1 : 0;
                Show();
                // 句柄建立后再用物理像素校正一次：构造阶段只能做逻辑坐标预定位，
                // 混合 DPI 或负坐标副屏必须以这里的 SetWindowPos 结果为准。
                if (expanded) RefitPanelToScreen();
                else if (needPosition) PositionPanel();
                else if (hasSavedLayoutPx) ApplySavedPhysicalLayout();
                else WindowPos.EnsureVisible(this);
            }
            Activate();
            IntPtr h = new WindowInteropHelper(this).Handle;
            if (h != IntPtr.Zero) Native.SetForegroundWindow(h);

            if (Ui.ReducedMotion)
            {
                BeginAnimation(OpacityProperty, null);
                Opacity = 1;
                if (showShift != null)
                {
                    showShift.BeginAnimation(TranslateTransform.YProperty, null);
                    showShift.Y = 0;
                }
            }
            else
            {
                // 复用动画对象，避免反复开关面板持续制造 Clock。
                if (showAnim == null) showAnim = Ui.ReusableEnter(1, 150);
                showAnim.From = 0;
                BeginAnimation(OpacityProperty, showAnim);

                // 只动 RenderTransform，不触发布局重排。
                if (showShift != null)
                {
                    if (showShiftAnim == null) showShiftAnim = Ui.ReusableEnter(0, 160);
                    showShiftAnim.From = ShowShiftPx;
                    showShift.BeginAnimation(TranslateTransform.YProperty, showShiftAnim);
                }
            }

            if (searchBox != null) searchBox.Focus();

            // Show/Activate 已经完成，此时再排内容。Dispatcher 的 Render 优先级高于
            // Background，所以窗口骨架会先获得一次真实绘制机会。
            SchedulePanelContentLoad();

            // 毛玻璃背景：在**动画结束后**再截屏。
            //
            // 为什么不能立即做：此刻面板正从透明淡入 + 从下方上移，
            // 窗口位置还没稳定，截到的背景会错位。
            // 160 ms 是 showShiftAnim 的时长，加一点余量。
            RefreshGlassSoon(Ui.ReducedMotion ? 20 : 220);

            // 面板已显示：立即按当前环境恢复/保持暂停；后续变化由自适应定时器接管。
            RefreshVideoPolicy();
        }

        /// <summary>
        /// 首次显示后加载内容；重复打开只在签名变化时重建。
        /// </summary>
        void SchedulePanelContentLoad()
        {
            try
            {
                if (panelClosed || panelContentScheduled) return;
                panelContentScheduled = true;
                int loadGeneration;
                unchecked
                {
                    panelContentLoadGeneration++;
                    if (panelContentLoadGeneration <= 0) panelContentLoadGeneration = 1;
                    loadGeneration = panelContentLoadGeneration;
                }
                if (!firstContentEverReady && !firstContentTimer.Running)
                    firstContentGeneration = firstContentTimer.Begin();

                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
                {
                    if (loadGeneration != panelContentLoadGeneration) return;
                    panelContentScheduled = false;
                    if (panelClosed || !IsVisible)
                    {
                        CancelVisibleContentLoad();
                        return;
                    }

                    RenderAppsIfNeeded();
                    ScheduleDeferredPanelServices();
                }));
            }
            catch (Exception ex) { Ui.LogError(ex, "安排主面板内容加载"); }
        }

        /// <summary>
        /// 取消当前可见周期。若磁贴只创建了一部分，同时让内容签名失效：下一次显示
        /// 必须从完整快照重建，不能把半成品误认成“内容没变”并提前结束首屏计时。
        /// </summary>
        void CancelVisibleContentLoad()
        {
            try
            {
                unchecked
                {
                    panelContentLoadGeneration++;
                    if (panelContentLoadGeneration <= 0) panelContentLoadGeneration = 1;
                }
                panelContentScheduled = false;
                firstContentTimer.Cancel();

                if (tileRenderPending || pendingRenderApps != null)
                {
                    StopDeferredRendering();
                    renderedSig = "";
                }
            }
            catch { }
        }

        /// <summary>
        /// 不影响首帧的服务：外观背景。
        /// ApplicationIdle 低于磁贴批次的 Background，输入和绘制始终可以插队。
        /// </summary>
        void ScheduleDeferredPanelServices()
        {
            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate
                {
                    if (panelClosed || !IsVisible) return;

                    if (!deferredAppearanceApplied)
                    {
                        deferredAppearanceApplied = true;
                        try { ApplyGlassSetting(); }
                        catch (Exception ex) { Ui.LogError(ex, "首帧后应用背景设置"); }
                    }

                }));
            }
            catch (Exception ex) { Ui.LogError(ex, "安排首帧后服务"); }
        }

        /// <summary>磁贴批次完成时记一条真实的首次可用耗时。</summary>
        void MarkFirstContentReady()
        {
            MarkFirstContentReady(firstContentGeneration);
        }

        void MarkFirstContentReady(int expectedGeneration)
        {
            try
            {
                if (firstContentEverReady) return;
                if (!IsVisible) { firstContentTimer.Cancel(); return; }
                long elapsed;
                if (!firstContentTimer.TryComplete(expectedGeneration, out elapsed)) return;
                firstContentEverReady = true;
                ErrorLog.Log("主面板内容加载完成，用时 " + elapsed + "ms");
            }
            catch { }
        }

        /// <summary>
        /// 跨页面的撤销和通知条统一挂在 toastHost。
        /// </summary>
        UndoBar EnsureGeneralUndoBar()
        {
            try
            {
                if (undoBarForDesktop != null) return undoBarForDesktop;
                if (toastHost == null) return null;

                undoBarForDesktop = new UndoBar(toastHost);
                undoBarForDesktop.OnFocusBack = delegate
                {
                    try { if (tilePanel != null) tilePanel.Focus(); } catch { }
                };
                undoBarForDesktop.OnVisibilityChanged = delegate(bool on)
                {
                    try
                    {
                        if (toastHost == null) return;
                        bool otherVisible = dropTipBar != null && dropTipBar.IsVisible;
                        toastHost.IsHitTestVisible = on || otherVisible;
                    }
                    catch { }
                };
                return undoBarForDesktop;
            }
            catch { return null; }
        }

        /// <summary>
        /// 把焦点与前台激活状态抢回面板。
        ///
        /// ── 什么时候需要 ──
        ///
        /// 调用任何 Shell 模态操作之后：`SHFileOperation`（回收站删除）、
        /// `SHObjectProperties`（属性对话框）、`OpenAs_RunDLL`（打开方式）。
        /// 这些操作由 explorer.exe 代理执行，会让面板失去前台激活状态 ——
        /// 表现就是"删完文件后键盘不响应、面板标题栏变灰"。
        ///
        /// ── 为什么不能只调 Activate() ──
        ///
        /// WPF 的 `Activate()` 走的是 `SetForegroundWindow`，但 Windows 有
        /// **前台锁定**（foreground lock）：非前台进程调它会被静默忽略。
        /// 实测删除后立刻 `Activate()` 经常无效。
        ///
        /// 可靠做法是组合：
        ///   1. `Activate()` —— 常规路径
        ///   2. `ShowWindow(SW_RESTORE)` —— 防御性（若被最小化）
        ///   3. `SetForegroundWindow` —— 真正抢前台
        ///   4. 仍失败 → `Topmost` 抖动，强制提到 Z 序顶端
        ///
        /// 最后把焦点还给操作来源；没有指定来源时默认回到搜索框。
        /// </summary>
        public void ReActivate(IInputElement focusTarget = null)
        {
            try
            {
                if (!IsVisible) return;

                Activate();

                IntPtr h = IntPtr.Zero;
                try { h = new WindowInteropHelper(this).Handle; }
                catch { }

                if (h != IntPtr.Zero)
                {
                    try { Native.ShowWindow(h, 9 /* SW_RESTORE */); } catch { }

                    bool ok = false;
                    try { ok = Native.SetForegroundWindow(h); } catch { }

                    if (!ok)
                    {
                        try
                        {
                            bool wasTop = Topmost;
                            Topmost = true;
                            Topmost = wasTop;
                        }
                        catch { }
                    }
                }

                if (focusTarget != null)
                {
                    try { Keyboard.Focus(focusTarget); } catch { }
                }
                else if (searchBox != null)
                {
                    try { searchBox.Focus(); } catch { }
                }
            }
            catch (Exception ex)
            {
                try { Ui.LogError(ex, "重新激活面板"); } catch { }
            }
        }

        /// <summary>
        /// 按毛玻璃开关调整面板背景的不透明度。
        ///
        /// 核心问题：面板背景（root.Background = Ui.Bg）是**不透明**的，
        /// 它会盖在毛玻璃图上面，让图完全看不见。
        /// 所以开毛玻璃时必须把背景改成半透明 —— 但要保留足够的不透明度，
        /// 否则文字会直接压在模糊的壁纸上、对比度不够。
        ///
        /// 取值依据：
        ///   · 毛玻璃 80% → 背景留 72% 不透明 → 壁纸色透出约 28%
        ///     这个比例下背景色仍主导，文字对比度基本不受影响
        ///   · 毛玻璃越浓，背景越透
        ///   · 关闭毛玻璃（0）→ 背景恢复完全不透明
        /// </summary>
        void ApplyGlassTint()
        {
            try
            {
                Border root = rootBorder;
                if (root == null) return;

                if (settings != null && settings.AutoAppearance)
                { root.Background = Ui.Bg; return; }

                int g = settings == null ? 0 : settings.GlassOpacity;
                if (g <= 0)
                {
                    // 关闭：恢复不透明纯色
                    root.Background = Ui.Bg;
                    return;
                }

                // 底色不透明度 = 多少"面板色"盖在壁纸上。
                //
                // ── 系数为什么从 0.50 提到 0.68 ──
                //
                // 0.50 时壁纸只透出 22%（glassOpacity=45），叠上 12px 视觉模糊
                // 和 10% 染色后，背景只剩一层极淡色晕 —— 实测把面板从 471,223
                // 移到 211,223，背景图确实换了（采样 R255→R204），
                // 但肉眼完全看不出，用户会以为"自适应没生效"。
                //
                // 0.68 后的透过率：
                //   浓度 20 → 14%    45 → 31%    60 → 41%
                //   浓度 80 → 54%   100 → 68%
                // 比 0.50 明显更透，但没到 0.78 那种"亮壁纸全白"的程度。
                //
                // 注意：这是与具体壁纸相关的经验值。壁纸极亮时仍会偏白，
                // 那属于"用户该换个壁纸或调低浓度"的范围，不是代码问题。
                double alpha = 1.0 - (g / 100.0) * 0.68;
                // 下限 0.30（透过 70%）：浓度拉到 100 时也不至于完全透明。
                if (alpha < 0.30) alpha = 0.30;

                // 用 Ui.Bg 的颜色 + 自定义 alpha 建一个新刷子。
                // 不能直接改 Ui.Bg 的 Color —— 那是全局共享刷子，
                // 改了会影响所有窗口。
                Color c = Ui.Bg.Color;
                SolidColorBrush b = new SolidColorBrush(
                    Color.FromArgb((byte)Math.Round(alpha * 255), c.R, c.G, c.B));
                b.Freeze();
                root.Background = b;
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "应用毛玻璃底色");
            }
        }

        /// <summary>
        /// 背景重取景的合并调度：250ms 内的多次尺寸/位置变化只触发一次刷新。
        ///
        /// 与 RefreshGlassSoon(220) 的区别：那个用于弹出动画后的首次取景，
        /// 这个用于拖动/缩放过程中的持续跟随 —— 间隔更短、且不注入参数
        /// （外观参数没变，只换背景图）。
        /// </summary>
        DispatcherTimer reframeTimer;
        void ScheduleBackdropReframe()
        {
            try
            {
                if (glassBackdrop == null || settings == null || EffectiveGlassOpacity <= 0) return;
                if (!IsVisible) return;

                if (reframeTimer == null)
                {
                    reframeTimer = new DispatcherTimer();
                    reframeTimer.Interval = TimeSpan.FromMilliseconds(160);
                    reframeTimer.Tick += delegate
                    {
                        reframeTimer.Stop();
                        // 直接 Refresh()：外层 ScheduleBackdropReframe 已经
                        // 做过 250ms 合并，再走 RefreshSoon 的 1.2s 定时器会把
                        // 灵敏度吃掉（拖完后背景要近 1.5 秒才对齐）。
                        try { glassBackdrop.Refresh(); } catch { }
                    };
                }
                reframeTimer.Stop();
                reframeTimer.Start();
            }
            catch { }
        }
        /// <summary>
        /// 延迟刷新毛玻璃背景。
        ///
        /// 用 DispatcherTimer 而不是 Thread.Sleep：界面线程不能阻塞。
        /// 延迟是为了等弹出动画（160 ms）跑完、窗口位置稳定后再截屏。
        /// </summary>
        void RefreshGlassSoon(int delayMs)
        {
            try
            {
                if (glassBackdrop == null) return;
                if (settings == null || EffectiveGlassOpacity <= 0) return;

                // 外观参数必须在这里也注入 —— 否则启动后 blur/tint/brightness 全是默认值
                InjectGlassParams();
                glassBackdrop.OpacityPercent = EffectiveGlassOpacity;
                glassBackdrop.CornerRadius = Ui.R.Lg;
                ApplyGlassTint();

                DispatcherTimer t = new DispatcherTimer();
                t.Interval = TimeSpan.FromMilliseconds(delayMs);
                t.Tick += delegate
                {
                    t.Stop();
                    if (!IsVisible) return;
                    glassBackdrop.Refresh();

                    // ★ 毛玻璃层刚建出来（Refresh 里 Attach），此时它在索引 0，
                    //   会把之前插好的视频层盖住 —— 立刻重新校正层级
                    if (videoBackdrop != null) videoBackdrop.VerifyLayer();
                };
                t.Start();
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "调度毛玻璃刷新");
            }
        }

        /// <summary>弹出时面板从下方升起的距离（像素）。</summary>
        const double ShowShiftPx = 8;

        DoubleAnimation showAnim;
        /// <summary>面板整体的位移变换（弹出/收起动画用），由 BuildUi 建立。</summary>
        TranslateTransform showShift;
        DoubleAnimation showShiftAnim;
        DoubleAnimation hideShiftAnim;

        /// <summary>
        /// 原来的自动收起：延迟到本调度周期之后确认，仍非激活才收起。
        /// </summary>
        void ScheduleAutoHide()
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
            {
                try
                {
                    if (!IsVisible) return;
                    if (taskMenuOpen) return;
                    if (DeskTransferPending || (deskView != null && deskView.IsInteracting)) return;
                    if (DateTime.Now < suppressDeactivate) return;
                    if (trigger != null && trigger.IsActive) return;
                    if (!everActivated) return;
                    if (IsActive) return;
                    if (dragOverPanel) return;          // 拖拽在面板上，别收
                    if (Native.IsLeftButtonDown()) { StartDragWatch(); return; }
                    HidePanel();
                }
                catch (Exception ex) { Ui.LogError(ex, "自动收起面板"); }
            }));
        }

        /// <summary>
        /// 左键按住时启动短周期轮询：每 80ms 看一次左键是否松开。
        ///
        /// 松手后：面板重新激活 / 鼠标仍在面板内 / 拖拽仍在面板上 → 不收起；
        /// 否则走原来的隐藏逻辑。
        ///
        /// 兜底：轮询超过 DragWatchLimit（30 秒）强制停表并按常规逻辑判断，
        /// 避免 GetAsyncKeyState 状态异常时面板永远收不起来。
        /// </summary>
        void StartDragWatch()
        {
            try
            {
                if (dragWatchTimer == null)
                {
                    dragWatchTimer = new DispatcherTimer();
                    dragWatchTimer.Interval = TimeSpan.FromMilliseconds(80);
                    dragWatchTimer.Tick += delegate { OnDragWatchTick(); };
                }

                dragWatchStart = DateTime.Now;
                if (!dragWatchTimer.IsEnabled) dragWatchTimer.Start();
            }
            catch (Exception ex) { Ui.LogError(ex, "启动拖放轮询"); }
        }

        void StopDragWatch()
        {
            try { if (dragWatchTimer != null) dragWatchTimer.Stop(); } catch { }
        }

        void OnDragWatchTick()
        {
            try
            {
                if (!IsVisible) { StopDragWatch(); return; }

                // 兜底超时：标志可能卡住，强制结束轮询
                if (DateTime.Now - dragWatchStart > DragWatchLimit)
                {
                    Ui.Log("拖放轮询超时（" + DragWatchLimit.TotalSeconds + "s），强制结束");
                    StopDragWatch();
                    dragOverPanel = false;
                    ScheduleAutoHide();
                    return;
                }

                // 左键还按着 → 继续等
                if (Native.IsLeftButtonDown()) return;

                // ---- 松手了 ----
                StopDragWatch();

                // 拖拽标志清掉（Drop 可能没触发，这里兜底）
                dragOverPanel = false;

                // 面板重新激活 → 不收
                if (IsActive) { Ui.Log("松手后面板已激活，不收起"); return; }
                if (DeskTransferPending || (deskView != null && deskView.IsInteracting)) return;

                // 鼠标仍在面板范围内 → 不收
                if (IsMouseOverPanel()) { Ui.Log("松手后鼠标仍在面板内，不收起"); return; }

                Ui.Log("松手后鼠标在面板外，收起");
                HidePanel();
            }
            catch (Exception ex) { Ui.LogError(ex, "拖放轮询"); StopDragWatch(); }
        }

        /// <summary>鼠标光标当前是否落在面板窗口范围内（屏幕坐标）。</summary>
        /// <summary>
        /// 拖拽经过时在内容区画一圈虚线，提示"可以放这里"。
        ///
        /// 用 Border 而不是改面板边框：面板的边框是玻璃层的一部分，
        /// 改它会影响圆角与阴影。
        /// </summary>
        // ========== 拖放事件处理 ==========
        //
        // 全部挂在窗口级（见构造里的接线），所以整个客户区只有一个拖放目标。
        // 高亮层是常驻的，这里只切 Visibility，不增删子元素。

    }
}
